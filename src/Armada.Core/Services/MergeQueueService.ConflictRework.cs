namespace Armada.Core.Services
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Text;
    using System.Text.Json;
    using System.Threading;
    using System.Threading.Tasks;
    using Armada.Core.Enums;
    using Armada.Core.Models;

    /// <summary>
    /// Landing-conflict rework for parallel plan slices. A slice that owns declared paths can still conflict with a
    /// sibling slice that landed first (shared imports, generated lists). Such a slice gets one bounded rework round on
    /// its own branch, with the conflicted files named in its brief, before the ordinary failure and recovery path runs.
    /// </summary>
    public partial class MergeQueueService
    {
        #region Public-Members

        /// <summary>Event recorded when a conflicted slice is sent back for its rework round.</summary>
        public const string LandingConflictReworkEventType = "mission.landing_conflict_rework";

        /// <summary>Heading of the rework note appended to the slice's description.</summary>
        public const string LandingConflictReworkHeading = "## Landing Conflict Rework";

        /// <summary>Merge entry test output for an entry closed by a rework round.</summary>
        public const string LandingConflictReworkOutput = "landing_conflict_rework";

        #endregion

        #region Private-Members

        private const int _ConflictReworkMaxListedFiles = 100;
        private const int _ConflictReworkEventScanLimit = 500;

        #endregion

        #region Internal-Methods

        /// <summary>
        /// True when a content conflict on this mission qualifies for the one rework round: a parallel slice (it owns
        /// declared paths) that produced work, is not an evaluation run, reported at least one conflicted file, and has
        /// not had its rework round yet.
        /// </summary>
        internal static bool QualifiesForConflictRework(Mission? mission, bool isContentConflict, IReadOnlyCollection<string>? conflictedFiles, bool reworkAlreadyUsed)
        {
            if (mission == null) return false;
            if (!isContentConflict) return false;
            if (reworkAlreadyUsed) return false;
            if (mission.IsEvaluation) return false;
            if (mission.Status != MissionStatusEnum.WorkProduced) return false;
            if (mission.OwnedPaths == null || mission.OwnedPaths.Count == 0) return false;
            if (conflictedFiles == null || conflictedFiles.Count == 0) return false;
            return true;
        }

        /// <summary>
        /// True when the mission already used its rework round: its description carries the rework note, or a rework
        /// event was recorded for it.
        /// </summary>
        internal static bool ConflictReworkAlreadyUsed(Mission mission, IEnumerable<ArmadaEvent>? events)
        {
            if (mission == null) throw new ArgumentNullException(nameof(mission));
            if (!String.IsNullOrEmpty(mission.Description)
                && mission.Description!.Contains(LandingConflictReworkHeading, StringComparison.Ordinal))
                return true;
            if (events == null) return false;
            return events.Any(e => e != null && String.Equals(e.EventType, LandingConflictReworkEventType, StringComparison.Ordinal));
        }

        /// <summary>
        /// Build the rework note appended to the slice's description.
        /// </summary>
        internal static string BuildConflictReworkNote(string? targetBranch, IReadOnlyList<string> conflictedFiles)
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine(LandingConflictReworkHeading);
            sb.AppendLine();
            sb.AppendLine("Your branch conflicted with `" + (targetBranch ?? "the target branch") + "` in the merge queue. "
                + "A sibling slice landed first. Bring the target branch into your branch, resolve the conflicts below so "
                + "both changes survive, keep your slice's scope, and commit. This is the only rework round: a second "
                + "conflict fails the landing.");
            sb.AppendLine();
            sb.AppendLine("Conflicted files:");
            int listed = 0;
            foreach (string file in conflictedFiles)
            {
                if (listed >= _ConflictReworkMaxListedFiles) break;
                sb.AppendLine("- `" + file + "`");
                listed++;
            }
            if (conflictedFiles.Count > listed)
                sb.AppendLine("- (" + (conflictedFiles.Count - listed) + " more not listed)");
            return sb.ToString();
        }

        #endregion

        #region Private-Methods

        /// <summary>
        /// Try the one rework round for a content conflict. On success the entry is closed as Cancelled, the slice is
        /// back in Pending on its own branch with the rework note, and the rework event is recorded; the caller then
        /// skips the recovery handler. Returns false, leaving the caller's failure path unchanged, when the mission does
        /// not qualify or any write fails.
        /// </summary>
        internal async Task<bool> TryLandingConflictReworkAsync(MergeEntry entry, bool isContentConflict, List<string> conflictedFiles, CancellationToken token)
        {
            if (!isContentConflict || String.IsNullOrEmpty(entry.MissionId)) return false;

            Mission? mission;
            List<ArmadaEvent> events;
            try
            {
                mission = !String.IsNullOrEmpty(entry.TenantId)
                    ? await _Database.Missions.ReadAsync(entry.TenantId!, entry.MissionId!, token).ConfigureAwait(false)
                    : await _Database.Missions.ReadAsync(entry.MissionId!, token).ConfigureAwait(false);
                if (mission == null) return false;
                events = await _Database.Events.EnumerateByMissionAsync(mission.Id, _ConflictReworkEventScanLimit, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && token.IsCancellationRequested))
            {
                _Logging.Warn(_Header + "landing conflict rework skipped for entry " + entry.Id + ": " + ex.Message);
                return false;
            }

            bool used = ConflictReworkAlreadyUsed(mission, events);
            if (!QualifiesForConflictRework(mission, isContentConflict, conflictedFiles, used))
            {
                if (used && mission.OwnedPaths != null && mission.OwnedPaths.Count > 0)
                    _Logging.Info(_Header + "slice " + mission.Id + " conflicted again after its rework round; landing fails");
                return false;
            }

            string? previousCaptainId = mission.CaptainId;
            string note = BuildConflictReworkNote(entry.TargetBranch, conflictedFiles);
            mission.Description = String.IsNullOrEmpty(mission.Description)
                ? note
                : mission.Description!.TrimEnd() + Environment.NewLine + Environment.NewLine + note;
            if (String.IsNullOrWhiteSpace(mission.BranchName) && !String.IsNullOrWhiteSpace(entry.BranchName))
                mission.BranchName = entry.BranchName;
            mission.Status = MissionStatusEnum.Pending;
            mission.AssignmentState = MissionAssignmentStateEnum.Pending;
            mission.CaptainId = null;
            mission.DockId = null;
            mission.ProcessId = null;
            mission.StartedUtc = null;
            mission.ProcessStartedUtc = null;
            mission.CompletedUtc = null;
            mission.AgentOutput = null;
            mission.LastUpdateUtc = DateTime.UtcNow;
            try
            {
                // A status another writer changed since the read wins: the rework does not run.
                if (!await MissionStatusWrites.TryWriteAsync(_Database.Missions, mission, token).ConfigureAwait(false))
                {
                    _Logging.Info(_Header + "landing conflict rework skipped for mission " + mission.Id
                        + ": its status moved to " + mission.Status + " after it was read");
                    return false;
                }
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && token.IsCancellationRequested))
            {
                _Logging.Warn(_Header + "landing conflict rework could not requeue mission " + mission.Id + ": " + ex.Message);
                return false;
            }

            entry.Status = MergeStatusEnum.Cancelled;
            entry.TestOutput = LandingConflictReworkOutput + ": " + conflictedFiles.Count + " conflicted file(s) with " + entry.TargetBranch;
            entry.CompletedUtc = DateTime.UtcNow;
            entry.LastUpdateUtc = DateTime.UtcNow;
            try
            {
                await _Database.MergeEntries.UpdateAsync(entry, token).ConfigureAwait(false);
                await UpdateLandingJobFromEntryAsync(entry, entry.TestOutput, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && token.IsCancellationRequested))
            {
                _Logging.Warn(_Header + "could not close entry " + entry.Id + " for its conflict rework: " + ex.Message);
            }

            LandingConflictReworkPayload payload = new LandingConflictReworkPayload
            {
                MergeEntryId = entry.Id,
                TargetBranch = entry.TargetBranch,
                ConflictedFiles = conflictedFiles.Take(_ConflictReworkMaxListedFiles).ToList()
            };
            try
            {
                ArmadaEvent evt = new ArmadaEvent(LandingConflictReworkEventType, "Landing conflict sent back for rework: " + mission.Title);
                EventOwnerScope.ApplyFromMission(evt, mission);
                evt.EntityType = "mission";
                evt.EntityId = mission.Id;
                evt.CaptainId = previousCaptainId;
                evt.MissionId = mission.Id;
                evt.VesselId = mission.VesselId;
                evt.VoyageId = mission.VoyageId;
                evt.Payload = JsonSerializer.Serialize(payload);
                await _Database.Events.CreateAsync(evt, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && token.IsCancellationRequested))
            {
                _Logging.Warn(_Header + "could not record " + LandingConflictReworkEventType + " for mission " + mission.Id + ": " + ex.Message);
            }

            _Logging.Info(_Header + "slice " + mission.Id + " sent back for one conflict rework round (" + conflictedFiles.Count + " file(s))");
            return true;
        }

        #endregion
    }
}
