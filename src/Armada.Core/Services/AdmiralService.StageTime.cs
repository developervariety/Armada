namespace Armada.Core.Services
{
    using System.Collections.Concurrent;
    using System.Linq;
    using Armada.Core.Database;
    using Armada.Core.Enums;
    using Armada.Core.Models;

    /// <summary>
    /// Stage time budgets and the first-response timeout. A health loop step measures every running mission against
    /// the limits its stage, persona, captain, model endpoint or the server set, then warns, reroutes the stage to
    /// another captain, raises its tier floor, or fails it. The stall rule is separate and unchanged; captain
    /// quarantine is never touched by an overrun; a dispatch hold, which refuses only new dispatches, does not stop a
    /// reroute of work already in flight.
    /// </summary>
    public partial class AdmiralService
    {
        #region Private-Members

        private StageTimeBudgetService? _StageTimeBudgets;
        private StageRunStore? _StageRunStore;
        private bool _StageRunStoreUnavailable = false;
        private readonly ConcurrentDictionary<string, StageRunTrack> _StageRunTracks =
            new ConcurrentDictionary<string, StageRunTrack>(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, byte> _StageTimeActed =
            new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);

        #endregion

        #region Internal-Members

        /// <summary>
        /// Store for <c>missions.stage_run_ms</c>. Tests set it; by default it is created from the database settings.
        /// </summary>
        internal StageRunStore? StageRunStoreOverride { get; set; } = null;

        #endregion

        #region Internal-Methods

        /// <summary>
        /// Measure every running mission against its stage time limits and act on each overrun once.
        /// </summary>
        /// <param name="token">Cancellation token.</param>
        /// <returns>Task.</returns>
        internal async Task CheckStageTimeBudgetsAsync(CancellationToken token = default)
        {
            StageTimeObservations.WindowSize = _Settings.StageTime.FirstResponseObservationWindow;
            if (_StageTimeBudgets == null) _StageTimeBudgets = new StageTimeBudgetService(_Database, _Settings, _Logging);

            List<Mission> running = await _Database.Missions.EnumerateByStatusAsync(MissionStatusEnum.InProgress, token).ConfigureAwait(false);
            HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
            DateTime nowUtc = DateTime.UtcNow;

            foreach (Mission mission in running)
            {
                token.ThrowIfCancellationRequested();
                if (String.IsNullOrWhiteSpace(mission.CaptainId)) continue;
                seen.Add(mission.Id);
                try
                {
                    await CheckStageTimeAsync(mission, nowUtc, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _Logging.Warn(_Header + "stage time check failed for mission " + mission.Id + ": " + ex.GetType().Name + ": " + ex.Message);
                }
            }

            foreach (string missionId in _StageRunTracks.Keys.ToList())
            {
                if (!seen.Contains(missionId)) _StageRunTracks.TryRemove(missionId, out _);
            }

            foreach (string missionId in StageTimeObservations.OverBudgetMissionIds())
            {
                if (!seen.Contains(missionId)) StageTimeObservations.ClearOverBudget(missionId);
            }

            foreach (string key in _StageTimeActed.Keys.ToList())
            {
                string missionId = key.Split('|')[0];
                if (!seen.Contains(missionId)) _StageTimeActed.TryRemove(key, out _);
            }
        }

        #endregion

        #region Private-Methods

        private async Task CheckStageTimeAsync(Mission mission, DateTime nowUtc, CancellationToken token)
        {
            Captain? captain = await _Database.Captains.ReadAsync(mission.CaptainId!, token).ConfigureAwait(false);
            if (captain == null || !String.Equals(captain.CurrentMissionId, mission.Id, StringComparison.Ordinal)) return;
            DateTime? runStart = StageTimeBudget.RunStartUtc(mission);
            if (!runStart.HasValue) return;

            StageTimeContext context = await _StageTimeBudgets!.ResolveAsync(mission, captain, token).ConfigureAwait(false);
            await TrackStageRunAsync(mission, captain, runStart.Value, context.EndpointId, nowUtc, token).ConfigureAwait(false);

            StageTimeVerdict verdict = StageTimeBudget.Evaluate(context.Resolution, mission, captain.LastHeartbeatUtc, nowUtc);
            if (verdict.Kind == StageTimeOverrunKindEnum.None)
            {
                StageTimeObservations.ClearOverBudget(mission.Id);
                return;
            }

            // A first-response timeout belongs to one run; a budget overrun belongs to the stage on this captain.
            string actedKey = mission.Id + "|" + captain.Id + "|" + verdict.Kind
                + (verdict.Kind == StageTimeOverrunKindEnum.FirstResponseTimeout ? "|" + runStart.Value.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture) : String.Empty);
            if (!_StageTimeActed.TryAdd(actedKey, 0)) return;

            if (verdict.Kind == StageTimeOverrunKindEnum.FirstResponseTimeout)
                StageTimeObservations.RecordTimeout(captain.Id, context.EndpointId);

            CaptainTierEnum tier = CaptainTierSelector.EffectiveTier(captain);
            StageOverrunDecisionEnum decision = StageTimeBudget.Decide(context.Resolution.OverrunAction, mission, tier,
                context.ReroutesSoFar, _Settings.StageTime.MaxReroutesPerStage);
            string description = DescribeOverrun(verdict, context.Resolution);

            await EmitEventAsync(StageTimeBudget.OverBudgetEventType,
                "Mission " + mission.Id + " " + description + "; action " + decision + ": " + mission.Title,
                entityType: "mission", entityId: mission.Id, captainId: captain.Id, missionId: mission.Id,
                vesselId: mission.VesselId, voyageId: mission.VoyageId, token: token).ConfigureAwait(false);
            _Logging.Warn(_Header + "mission " + mission.Id + " on captain " + captain.Id + " " + description + "; action " + decision);

            switch (decision)
            {
                case StageOverrunDecisionEnum.Reroute:
                    await RerouteForStageTimeAsync(mission, captain, description, null, token).ConfigureAwait(false);
                    return;
                case StageOverrunDecisionEnum.Escalate:
                    string? selector = StageTimeBudget.NextTierSelector(tier, mission.PreferredModel);
                    await RerouteForStageTimeAsync(mission, captain, description, selector, token).ConfigureAwait(false);
                    return;
                case StageOverrunDecisionEnum.Fail:
                    await FailForStageTimeAsync(mission, captain, description, token).ConfigureAwait(false);
                    return;
                default:
                    if (verdict.Kind == StageTimeOverrunKindEnum.OverBudget)
                    {
                        string reason = decision == StageOverrunDecisionEnum.ReportOnly
                            ? (StageTimeBudget.CanReroute(mission)
                                ? "no higher tier is left to escalate to"
                                : "the mission is pinned to its captain or model, or is evaluation work")
                            : "the overrun action is WarnOnly";
                        StageTimeObservations.MarkOverBudget(new StageOverBudgetEntry
                        {
                            MissionId = mission.Id,
                            CaptainId = captain.Id,
                            Detail = description + "; the stage stays on captain " + captain.Id + " because " + reason,
                            DetectedUtc = nowUtc
                        });
                    }
                    return;
            }
        }

        private async Task TrackStageRunAsync(Mission mission, Captain captain, DateTime runStart, string? endpointId, DateTime nowUtc, CancellationToken token)
        {
            bool hasOutput = captain.LastHeartbeatUtc.HasValue && captain.LastHeartbeatUtc.Value > runStart;
            if (!_StageRunTracks.TryGetValue(mission.Id, out StageRunTrack? track))
            {
                track = new StageRunTrack { CaptainId = captain.Id, RunStartUtc = runStart, LastSeenUtc = nowUtc };
                _StageRunTracks[mission.Id] = track;
            }
            else if (!String.Equals(track.CaptainId, captain.Id, StringComparison.Ordinal))
            {
                // Another captain took the stage: it starts with a full budget.
                await ResetStageRunAsync(mission, token).ConfigureAwait(false);
                track = new StageRunTrack { CaptainId = captain.Id, RunStartUtc = runStart, LastSeenUtc = nowUtc };
                _StageRunTracks[mission.Id] = track;
            }
            else if (track.RunStartUtc != runStart)
            {
                // The same captain relaunched: the ended run counts against the stage budget.
                long endedMs = Math.Max(0L, (long)(Math.Min(track.LastSeenUtc.Ticks, runStart.Ticks) - track.RunStartUtc.Ticks) / TimeSpan.TicksPerMillisecond);
                await AddStageRunAsync(mission, endedMs, token).ConfigureAwait(false);
                track = new StageRunTrack { CaptainId = captain.Id, RunStartUtc = runStart, LastSeenUtc = nowUtc };
                _StageRunTracks[mission.Id] = track;
            }
            else
            {
                track.LastSeenUtc = nowUtc;
            }

            if (hasOutput && !track.FirstResponseRecorded)
            {
                track.FirstResponseRecorded = true;
                long elapsed = (long)(captain.LastHeartbeatUtc!.Value - runStart).TotalMilliseconds;
                StageTimeObservations.RecordFirstResponse(captain.Id, endpointId, elapsed);
            }
        }

        private async Task AddStageRunAsync(Mission mission, long deltaMs, CancellationToken token)
        {
            if (deltaMs <= 0) return;
            StageRunStore? store = ResolveStageRunStore();
            if (store == null) return;
            try
            {
                if (await store.AddAsync(mission.Id, deltaMs, token).ConfigureAwait(false))
                    mission.StageRunMs += deltaMs;
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                _Logging.Warn(_Header + "could not add " + deltaMs + " ms to the stage run time of mission " + mission.Id
                    + "; the stage budget counts only the current run: " + ex.Message);
            }
        }

        private async Task ResetStageRunAsync(Mission mission, CancellationToken token)
        {
            StageRunStore? store = ResolveStageRunStore();
            if (store == null) return;
            try
            {
                await store.ResetAsync(mission.Id, token).ConfigureAwait(false);
                mission.StageRunMs = 0;
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                _Logging.Warn(_Header + "could not reset the stage run time of mission " + mission.Id + ": " + ex.Message);
            }
        }

        private StageRunStore? ResolveStageRunStore()
        {
            if (StageRunStoreOverride != null) return StageRunStoreOverride;
            if (_StageRunStore != null) return _StageRunStore;
            if (_StageRunStoreUnavailable) return null;
            try
            {
                _StageRunStore = StageRunStore.Create(_Settings.Database);
                return _StageRunStore;
            }
            catch (Exception ex)
            {
                _StageRunStoreUnavailable = true;
                _Logging.Warn(_Header + "stage run time store unavailable; stage budgets count only the current run: " + ex.Message);
                return null;
            }
        }

        /// <summary>
        /// Give the stage to another captain. The running process is stopped as superseded, the dock and branch stay
        /// with the mission, the captain is added to the mission's retry skip list and released (never quarantined),
        /// and the next captain starts with a full budget. With a tier selector the mission's tier floor is raised first.
        /// </summary>
        private async Task RerouteForStageTimeAsync(Mission mission, Captain captain, string description, string? tierSelector, CancellationToken token)
        {
            if (captain.ProcessId.HasValue)
                await StopSupersededProcessAsync(captain, captain.ProcessId.Value, "for a stage time reroute", token).ConfigureAwait(false);
            _ProviderProgress?.Clear(captain.Id);

            string? previousPreferred = mission.PreferredModel;
            if (!String.IsNullOrWhiteSpace(tierSelector)) mission.PreferredModel = tierSelector;

            await RetainRetryDockAsync(captain, mission, token).ConfigureAwait(false);
            AppendStageTimeSkipCaptain(mission, captain.Id);
            mission.Status = MissionStatusEnum.Pending;
            mission.AssignmentState = MissionAssignmentStateEnum.Pending;
            mission.CaptainId = null;
            mission.ProcessId = null;
            mission.StartedUtc = null;
            mission.CompletedUtc = null;
            mission.LastUpdateUtc = DateTime.UtcNow;
            await MissionStatusWrites.WriteAsync(_Database.Missions, mission, _Logging, token).ConfigureAwait(false);
            await ResetStageRunAsync(mission, token).ConfigureAwait(false);
            _StageRunTracks.TryRemove(mission.Id, out _);
            StageTimeObservations.ClearOverBudget(mission.Id);
            await _Captains.ReleaseAsync(captain, token).ConfigureAwait(false);

            if (!String.IsNullOrWhiteSpace(tierSelector))
            {
                await EmitEventAsync(StageTimeBudget.EscalatedEventType,
                    "Mission " + mission.Id + " tier floor raised from " + (previousPreferred ?? "none") + " to " + tierSelector
                    + " after " + description + ": " + mission.Title,
                    entityType: "mission", entityId: mission.Id, captainId: captain.Id, missionId: mission.Id,
                    vesselId: mission.VesselId, voyageId: mission.VoyageId, token: token).ConfigureAwait(false);
            }
            else
            {
                await EmitEventAsync(StageTimeBudget.ReroutedEventType,
                    "Mission " + mission.Id + " rerouted from captain " + captain.Id + " after " + description + ": " + mission.Title,
                    entityType: "mission", entityId: mission.Id, captainId: captain.Id, missionId: mission.Id,
                    vesselId: mission.VesselId, voyageId: mission.VoyageId, token: token).ConfigureAwait(false);
            }

            if (!String.IsNullOrEmpty(mission.VesselId))
                QueueVoyageAssignments(mission.VoyageId, mission.VesselId!, new List<string> { mission.Id });
            else
                _RetryDispatchNeeded = true;
        }

        private async Task FailForStageTimeAsync(Mission mission, Captain captain, string description, CancellationToken token)
        {
            if (captain.ProcessId.HasValue)
                await StopSupersededProcessAsync(captain, captain.ProcessId.Value, "for a stage time failure", token).ConfigureAwait(false);
            _ProviderProgress?.Clear(captain.Id);

            mission.Status = MissionStatusEnum.Failed;
            mission.FailureReason = "stage_time_exceeded: " + description;
            mission.ProcessId = null;
            mission.CompletedUtc = DateTime.UtcNow;
            mission.LastUpdateUtc = DateTime.UtcNow;
            await MissionStatusWrites.WriteAsync(_Database.Missions, mission, _Logging, token).ConfigureAwait(false);
            StageTimeObservations.ClearOverBudget(mission.Id);
            _StageRunTracks.TryRemove(mission.Id, out _);

            await MissionAttemptFactRecorder.RecordAsync(_Database, mission, MissionAttemptFactTypeEnum.Failed, "stage_time_exceeded", _Logging, token).ConfigureAwait(false);
            await EmitEventAsync("mission.failed", "Mission failed: " + mission.Title + " (" + description + ")",
                entityType: "mission", entityId: mission.Id, captainId: captain.Id, missionId: mission.Id,
                vesselId: mission.VesselId, voyageId: mission.VoyageId, token: token).ConfigureAwait(false);
            await CancelDirectDependentsAsync(mission, mission.FailureReason, token).ConfigureAwait(false);

            DockWorkSnapshot? snapshot = await SnapshotStalledDockWorkAsync(captain, mission, "a stage time failure", token).ConfigureAwait(false);
            if (snapshot != null && snapshot.Status == DockWorkSnapshotStatusEnum.Failed)
            {
                _Logging.Warn(_Header + "keeping the dock of mission " + mission.Id + " after a stage time failure: its uncommitted work was not saved (" + snapshot.Message + ")");
                await _Captains.ReleaseAsync(captain, token).ConfigureAwait(false);
                return;
            }

            await ReclaimDockAsync(captain, mission, token).ConfigureAwait(false);
            await _Captains.ReleaseAsync(captain, token).ConfigureAwait(false);
        }

        private static string DescribeOverrun(StageTimeVerdict verdict, StageTimeResolution resolution)
        {
            if (verdict.Kind == StageTimeOverrunKindEnum.FirstResponseTimeout)
                return "produced no output within its first-response timeout of " + StageTimeBudget.Describe(verdict.LimitMs)
                    + " (" + resolution.FirstResponseTimeoutSource + ")";
            return "used " + StageTimeBudget.Describe(verdict.StageElapsedMs) + " of its stage budget of "
                + StageTimeBudget.Describe(verdict.LimitMs) + " (" + resolution.StageBudgetSource + ")";
        }

        private static void AppendStageTimeSkipCaptain(Mission mission, string captainId)
        {
            if (MissionService.IsCaptainOnRetrySkipList(mission.RetrySkipCaptainIds, captainId)) return;
            mission.RetrySkipCaptainIds = String.IsNullOrWhiteSpace(mission.RetrySkipCaptainIds)
                ? captainId
                : mission.RetrySkipCaptainIds + "," + captainId;
        }

        #endregion

        #region Private-Classes

        private sealed class StageRunTrack
        {
            public string CaptainId { get; set; } = String.Empty;
            public DateTime RunStartUtc { get; set; }
            public DateTime LastSeenUtc { get; set; }
            public bool FirstResponseRecorded { get; set; } = false;
        }

        #endregion
    }
}
