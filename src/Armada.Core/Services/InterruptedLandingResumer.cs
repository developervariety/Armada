namespace Armada.Core.Services
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Linq;
    using System.Text.Json;
    using System.Threading;
    using System.Threading.Tasks;
    using SyslogLogging;
    using Armada.Core.Database;
    using Armada.Core.Enums;
    using Armada.Core.Models;

    /// <summary>
    /// Runs again a direct landing (LocalMerge, MergeAndPush or PullRequest) that an Admiral restart cut off. Such a
    /// mission stays WorkProduced with nothing to land it: merge-queue landings have their own startup recovery, but a
    /// direct landing runs inside the completion handler and dies with the process.
    /// </summary>
    /// <remarks>
    /// <para>The landing handler records a <see cref="LandingStartedEventType"/> event, with the commit it publishes,
    /// before it publishes anything, and registers the landing with <see cref="TrackLanding"/> while it runs. A mission
    /// is an interrupted landing when it is still WorkProduced, a start event exists, no landing or landing retry for it
    /// runs in this process, the start is older than <see cref="Grace"/>, and the mission still carries the commit the
    /// landing started to publish. A mission that never started a direct landing (merge queue, LandingMode None, a hold
    /// before landing) is never touched.</para>
    /// <para>The resume count is read from <see cref="LandingResumedEventType"/> events, so it survives restarts and needs
    /// no schema change. The resume event is written before the landing runs again, so a landing that takes the Admiral
    /// down again still counts. After <see cref="MaxResumes"/> resumes the mission is marked LandingFailed for the
    /// operator. A resumed landing runs the full landing again, gates and evidence included, through the landing
    /// service's retry; it never publishes on old evidence.</para>
    /// <para>Thread safety: the in-process landing registry is safe from any thread. One instance runs one sweep at a
    /// time; concurrent sweeps are refused.</para>
    /// </remarks>
    public sealed class InterruptedLandingResumer
    {
        #region Public-Members

        /// <summary>
        /// Event recorded when a direct landing starts, before anything is published. Its payload is an
        /// <see cref="InterruptedLandingStartRecord"/>.
        /// </summary>
        public const string LandingStartedEventType = "mission.landing_started";

        /// <summary>
        /// Event recorded each time an interrupted landing is run again; counted against <see cref="MaxResumes"/>.
        /// </summary>
        public const string LandingResumedEventType = "mission.landing_resumed";

        /// <summary>
        /// Event recorded when an interrupted landing used every allowed resume and was marked LandingFailed.
        /// </summary>
        public const string LandingResumeExhaustedEventType = "mission.landing_resume_exhausted";

        /// <summary>
        /// Failure reason code written when the resumes are used up.
        /// </summary>
        public const string ResumeExhaustedReasonCode = "landing_resume_exhausted";

        /// <summary>
        /// How many times one mission's interrupted landing is run again before it is marked LandingFailed. Default 3;
        /// 0 marks an interrupted landing LandingFailed at once. Values outside [0, 10] are clamped.
        /// </summary>
        public int MaxResumes
        {
            get
            {
                return _MaxResumes;
            }
            set
            {
                _MaxResumes = Math.Clamp(value, 0, 10);
            }
        }

        /// <summary>
        /// How old a landing start and the mission's last update must be before the landing counts as interrupted.
        /// Default 5 minutes; values outside [0, 1 day] are clamped. A landing that still runs in this process is never
        /// resumed whatever its age, so the grace only guards landings started by code paths this process does not track.
        /// </summary>
        public TimeSpan Grace
        {
            get
            {
                return _Grace;
            }
            set
            {
                if (value < TimeSpan.Zero) value = TimeSpan.Zero;
                if (value > TimeSpan.FromDays(1)) value = TimeSpan.FromDays(1);
                _Grace = value;
            }
        }

        /// <summary>
        /// Most interrupted landings acted on in one sweep. Default 5; values outside [1, 100] are clamped.
        /// </summary>
        public int MaxPerSweep
        {
            get
            {
                return _MaxPerSweep;
            }
            set
            {
                _MaxPerSweep = Math.Clamp(value, 1, 100);
            }
        }

        #endregion

        #region Private-Members

        private static readonly ConcurrentDictionary<string, int> _ActiveLandings = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);

        private readonly string _Header = "[InterruptedLandingResumer] ";
        private readonly DatabaseDriver _Database;
        private readonly LoggingModule _Logging;
        private readonly Func<string, CancellationToken, Task<bool>> _ResumeLanding;
        private readonly Func<DateTime> _UtcNow;
        private readonly SemaphoreSlim _SweepGate = new SemaphoreSlim(1, 1);
        private int _MaxResumes = 3;
        private TimeSpan _Grace = TimeSpan.FromMinutes(5);
        private int _MaxPerSweep = 5;

        #endregion

        #region Constructors-and-Factories

        /// <summary>
        /// Instantiate.
        /// </summary>
        /// <param name="database">Database.</param>
        /// <param name="logging">Logging.</param>
        /// <param name="resumeLanding">Runs a mission's landing again (the landing service's retry); returns whether it landed.</param>
        /// <param name="utcNow">Clock; defaults to <see cref="DateTime.UtcNow"/>.</param>
        /// <exception cref="ArgumentNullException">Thrown when database, logging or resumeLanding is null.</exception>
        public InterruptedLandingResumer(DatabaseDriver database, LoggingModule logging, Func<string, CancellationToken, Task<bool>> resumeLanding, Func<DateTime>? utcNow = null)
        {
            _Database = database ?? throw new ArgumentNullException(nameof(database));
            _Logging = logging ?? throw new ArgumentNullException(nameof(logging));
            _ResumeLanding = resumeLanding ?? throw new ArgumentNullException(nameof(resumeLanding));
            _UtcNow = utcNow ?? (() => DateTime.UtcNow);
        }

        #endregion

        #region Public-Methods

        /// <summary>
        /// Register a landing that runs in this process. A registered mission is never treated as interrupted. Dispose
        /// the result when the landing has written its outcome.
        /// </summary>
        /// <param name="missionId">Mission id.</param>
        /// <returns>A registration to dispose.</returns>
        /// <exception cref="ArgumentNullException">Thrown when missionId is null or empty.</exception>
        public static IDisposable TrackLanding(string missionId)
        {
            if (String.IsNullOrEmpty(missionId)) throw new ArgumentNullException(nameof(missionId));
            _ActiveLandings.AddOrUpdate(missionId, 1, (_, count) => count + 1);
            return new LandingRegistration(missionId);
        }

        /// <summary>
        /// Whether a landing of the mission runs in this process right now.
        /// </summary>
        /// <param name="missionId">Mission id.</param>
        /// <returns>True while a registration from <see cref="TrackLanding"/> is held.</returns>
        public static bool IsLandingInProcess(string? missionId)
        {
            return !String.IsNullOrEmpty(missionId) && _ActiveLandings.TryGetValue(missionId, out int count) && count > 0;
        }

        /// <summary>
        /// Record that a direct landing starts publishing a mission's work. Call it before the first publishing step.
        /// A failed write is logged and does not stop the landing; only the recovery of that one landing is lost.
        /// </summary>
        /// <param name="database">Database.</param>
        /// <param name="mission">The mission being landed.</param>
        /// <param name="landingMode">The publishing mode.</param>
        /// <param name="logging">Logging for a failed write.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>True when the event was written.</returns>
        /// <exception cref="ArgumentNullException">Thrown when database or mission is null.</exception>
        public static async Task<bool> RecordLandingStartedAsync(DatabaseDriver database, Mission mission, string landingMode, LoggingModule? logging, CancellationToken token = default)
        {
            if (database == null) throw new ArgumentNullException(nameof(database));
            if (mission == null) throw new ArgumentNullException(nameof(mission));

            bool written = false;
            try
            {
                InterruptedLandingStartRecord record = new InterruptedLandingStartRecord
                {
                    CommitHash = mission.CommitHash?.Trim() ?? String.Empty,
                    BranchName = mission.BranchName?.Trim() ?? String.Empty,
                    LandingMode = landingMode ?? String.Empty
                };
                ArmadaEvent evt = new ArmadaEvent(LandingStartedEventType,
                    "The " + record.LandingMode + " landing of branch " + record.BranchName + " started.");
                evt.EntityType = "mission";
                evt.EntityId = mission.Id;
                evt.MissionId = mission.Id;
                evt.VesselId = mission.VesselId;
                evt.VoyageId = mission.VoyageId;
                evt.Payload = JsonSerializer.Serialize(record);
                EventOwnerScope.ApplyFromMission(evt, mission);
                await database.Events.CreateAsync(evt, token).ConfigureAwait(false);
                written = true;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logging?.Warn("[InterruptedLandingResumer] could not record the landing start of mission " + mission.Id
                    + "; an Admiral restart during this landing will not run it again: " + ex.Message);
            }

            CrashPoints.Hit(CrashPointNames.DirectLandingStarted);
            return written;
        }

        /// <summary>
        /// Find interrupted direct landings and run each again, or mark it LandingFailed once its resumes are used up.
        /// </summary>
        /// <param name="token">Cancellation token.</param>
        /// <returns>What the sweep did; all zero when another sweep of this instance is running.</returns>
        public async Task<InterruptedLandingSweepResult> SweepAsync(CancellationToken token = default)
        {
            InterruptedLandingSweepResult result = new InterruptedLandingSweepResult();
            if (!await _SweepGate.WaitAsync(0, token).ConfigureAwait(false)) return result;
            try
            {
                DateTime now = _UtcNow();
                DateTime cutoff = now - _Grace;
                List<Mission> produced = await _Database.Missions.EnumerateByStatusAsync(MissionStatusEnum.WorkProduced, token).ConfigureAwait(false);
                int acted = 0;
                foreach (Mission mission in produced
                    .Where(m => m.LastUpdateUtc <= cutoff && !String.IsNullOrWhiteSpace(m.BranchName))
                    .OrderBy(m => m.LastUpdateUtc))
                {
                    if (acted >= _MaxPerSweep) break;
                    token.ThrowIfCancellationRequested();
                    if (IsLandingInProcess(mission.Id) || LandingRetryRuns.IsRunning(mission.Id)) continue;
                    if (mission.HeldForOperatorReview) continue;
                    if (MissionLandingEligibility.RefusalReason(mission) != null) continue;

                    result.Examined++;
                    try
                    {
                        if (await HandleCandidateAsync(mission, cutoff, result, token).ConfigureAwait(false)) acted++;
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _Logging.Warn(_Header + "could not decide the interrupted landing of mission " + mission.Id + ": " + ex.Message);
                    }
                }

                return result;
            }
            finally
            {
                _SweepGate.Release();
            }
        }

        #endregion

        #region Private-Methods

        // Returns true when the mission was acted on (run again or marked LandingFailed).
        private async Task<bool> HandleCandidateAsync(Mission mission, DateTime cutoff, InterruptedLandingSweepResult result, CancellationToken token)
        {
            ArmadaEvent? started = await ReadLatestEventAsync(mission.Id, LandingStartedEventType, token).ConfigureAwait(false);
            if (started == null || started.CreatedUtc > cutoff) return false;

            InterruptedLandingStartRecord? record = ReadRecord(started.Payload);
            if (record == null || String.IsNullOrWhiteSpace(record.CommitHash)) return false;

            // The work changed since that landing started (a restart produced a new commit, or the branch moved): the
            // new work still has to pass its own completion handling, so it is not landed from here.
            if (!String.Equals(record.CommitHash, mission.CommitHash?.Trim(), StringComparison.OrdinalIgnoreCase)) return false;
            if (!String.Equals(record.BranchName, mission.BranchName?.Trim(), StringComparison.Ordinal)) return false;
            if (await DirectLandingAdmission.IsCancelledAsync(_Database, mission, token).ConfigureAwait(false)) return false;
            if (await IsWaitingOnGeneratedCandidateAsync(mission, token).ConfigureAwait(false)) return false;

            int resumes = await CountEventsAsync(mission.Id, LandingResumedEventType, token).ConfigureAwait(false);
            if (resumes >= _MaxResumes)
            {
                if (await MarkExhaustedAsync(mission, record, resumes, token).ConfigureAwait(false))
                {
                    result.Exhausted++;
                    return true;
                }

                return false;
            }

            string message = "The " + record.LandingMode + " landing of branch " + record.BranchName + " was cut off before it finished "
                + "(an Admiral restart ends a landing in progress); running it again (" + (resumes + 1) + " of " + _MaxResumes + ").";
            _Logging.Info(_Header + "mission " + mission.Id + ": " + message);
            await WriteEventAsync(mission, LandingResumedEventType, message, token).ConfigureAwait(false);
            CrashPoints.Hit(CrashPointNames.LandingResumeRecorded);
            result.Resumed++;

            try
            {
                await _ResumeLanding(mission.Id, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // The landing records its own outcome; a throw here is counted as a used resume.
                _Logging.Warn(_Header + "running the interrupted landing of mission " + mission.Id + " again failed: " + ex.Message);
            }

            return true;
        }

        private async Task<bool> MarkExhaustedAsync(Mission mission, InterruptedLandingStartRecord record, int resumes, CancellationToken token)
        {
            string reason = "The " + record.LandingMode + " landing of branch " + record.BranchName + " was cut off before it finished and was run again "
                + resumes + " time" + (resumes == 1 ? "" : "s") + " without finishing. Inspect the preserved branch and retry landing.";
            using (await DirectLandingAdmission.AcquireAsync(_Database, mission.TenantId, mission.VoyageId, mission.Id, token).ConfigureAwait(false))
            {
                Mission? current = await _Database.Missions.ReadAsync(mission.Id, token).ConfigureAwait(false);
                if (current == null || current.Status != MissionStatusEnum.WorkProduced) return false;
                if (IsLandingInProcess(current.Id) || LandingRetryRuns.IsRunning(current.Id)) return false;
                if (await DirectLandingAdmission.IsCancelledAsync(_Database, current, token).ConfigureAwait(false)) return false;
                if (current.HeldForOperatorReview) return false;
                if (await IsWaitingOnGeneratedCandidateAsync(current, token).ConfigureAwait(false)) return false;

                current.Status = MissionStatusEnum.LandingFailed;
                current.FailureReason = reason;
                current.LastUpdateUtc = _UtcNow();
                if (!await _Database.Missions.TryUpdateIfStatusAsync(current, MissionStatusEnum.WorkProduced, token).ConfigureAwait(false)) return false;
            }

            _Logging.Warn(_Header + "mission " + mission.Id + ": " + reason);
            await WriteEventAsync(mission, LandingResumeExhaustedEventType, reason, token).ConfigureAwait(false);
            return true;
        }

        private async Task<ArmadaEvent?> ReadLatestEventAsync(string missionId, string eventType, CancellationToken token)
        {
            EnumerationResult<ArmadaEvent> page = await _Database.Events.EnumerateAsync(new EnumerationQuery
            {
                MissionId = missionId,
                EventType = eventType,
                PageSize = 1,
                Order = EnumerationOrderEnum.CreatedDescending
            }, token).ConfigureAwait(false);
            return page.Objects.FirstOrDefault();
        }

        private async Task<int> CountEventsAsync(string missionId, string eventType, CancellationToken token)
        {
            EnumerationResult<ArmadaEvent> page = await _Database.Events.EnumerateAsync(new EnumerationQuery
            {
                MissionId = missionId,
                EventType = eventType,
                PageSize = 1
            }, token).ConfigureAwait(false);
            return (int)Math.Min(Int32.MaxValue, page.TotalRecords);
        }

        private async Task<bool> IsWaitingOnGeneratedCandidateAsync(Mission mission, CancellationToken token)
        {
            if (GeneratedArtifactReviewRule.IsTemporaryPreparationWait(mission.FailureReason)) return true;
            if (String.Equals(mission.FailureReason, "generated_candidate_target_drift", StringComparison.Ordinal)) return true;
            if (String.Equals(mission.FailureReason, "generated_candidate_source_changed", StringComparison.Ordinal)) return true;

            Mission? candidateJudge = await GeneratedArtifactReviewResolver.ResolveJudgeAsync(_Database, mission, token).ConfigureAwait(false);
            if (GeneratedArtifactReviewRule.IsAwaitingApproval(candidateJudge) || candidateJudge?.HeldForOperatorReview == true) return true;
            if (candidateJudge == null
                && (String.Equals(mission.FailureReason, "generated_candidate_review_pending", StringComparison.Ordinal)
                    || String.Equals(mission.FailureReason, "generated_candidate_operator_hold", StringComparison.Ordinal)))
            {
                return true;
            }

            return false;
        }

        private async Task WriteEventAsync(Mission mission, string eventType, string message, CancellationToken token)
        {
            ArmadaEvent evt = new ArmadaEvent(eventType, message);
            evt.EntityType = "mission";
            evt.EntityId = mission.Id;
            evt.MissionId = mission.Id;
            evt.VesselId = mission.VesselId;
            evt.VoyageId = mission.VoyageId;
            EventOwnerScope.ApplyFromMission(evt, mission);
            await _Database.Events.CreateAsync(evt, token).ConfigureAwait(false);
        }

        private static InterruptedLandingStartRecord? ReadRecord(string? payload)
        {
            if (String.IsNullOrWhiteSpace(payload)) return null;
            try
            {
                return JsonSerializer.Deserialize<InterruptedLandingStartRecord>(payload!);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        private sealed class LandingRegistration : IDisposable
        {
            private string? _MissionId;

            public LandingRegistration(string missionId)
            {
                _MissionId = missionId;
            }

            public void Dispose()
            {
                string? missionId = Interlocked.Exchange(ref _MissionId, null);
                if (missionId == null) return;
                while (_ActiveLandings.TryGetValue(missionId, out int count))
                {
                    if (count <= 1)
                    {
                        if (((ICollection<KeyValuePair<string, int>>)_ActiveLandings).Remove(new KeyValuePair<string, int>(missionId, count))) return;
                    }
                    else if (_ActiveLandings.TryUpdate(missionId, count - 1, count))
                    {
                        return;
                    }
                }
            }
        }

        #endregion
    }
}
