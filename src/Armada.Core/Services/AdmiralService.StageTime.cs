namespace Armada.Core.Services
{
    using System.Collections.Concurrent;
    using System.Linq;
    using Armada.Core.Authorization;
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

        /// <summary>
        /// Give the stage to another captain. The running process is stopped as superseded, the dock and branch stay
        /// with the mission, the captain is added to the mission's retry skip list and released (never quarantined),
        /// and the next captain starts with a full budget. With a tier selector the mission's tier floor is raised first.
        /// Returns false without running downstream side effects if the mission moved out of InProgress concurrently.
        /// </summary>
        internal Task<bool> RerouteForStageTimeAsync(Mission mission, Captain captain, string description, string? tierSelector, CancellationToken token = default)
        {
            return RerouteForStageTimeAsync(mission, captain, description, tierSelector, null, token);
        }

        /// <summary>
        /// Fail an active stage for stage time overrun. Returns false without recording a failed attempt, cancelling
        /// dependents, reclaiming the dock or releasing the captain when the mission concurrently moved out of InProgress.
        /// </summary>
        internal Task<bool> FailForStageTimeAsync(Mission mission, Captain captain, string description, CancellationToken token = default)
        {
            return FailForStageTimeAsync(mission, captain, description, null, token);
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

            // A first-response timeout belongs to one run; a budget overrun belongs to the stage on this captain. If a
            // silent captain stayed past its first-response timeout (already reported under WarnOnly/ReportOnly) and
            // now crosses its stage budget, evaluate and surface OverBudget too.
            string actedKey = BuildStageTimeActedKey(mission.Id, captain.Id, verdict.Kind, runStart.Value);
            if (!_StageTimeActed.TryAdd(actedKey, 0))
            {
                if (verdict.Kind != StageTimeOverrunKindEnum.FirstResponseTimeout) return;
                StageTimeVerdict budgetVerdict = StageTimeBudget.Evaluate(
                    context.Resolution, mission, captain.LastHeartbeatUtc, nowUtc, includeFirstResponseTimeout: false);
                if (budgetVerdict.Kind != StageTimeOverrunKindEnum.OverBudget) return;
                string budgetActedKey = BuildStageTimeActedKey(mission.Id, captain.Id, budgetVerdict.Kind, runStart.Value);
                if (!_StageTimeActed.TryAdd(budgetActedKey, 0)) return;
                verdict = budgetVerdict;
            }

            if (verdict.Kind == StageTimeOverrunKindEnum.FirstResponseTimeout)
                StageTimeObservations.RecordTimeout(captain.Id, context.EndpointId);

            CaptainTierEnum tier = CaptainTierSelector.EffectiveTier(captain);
            StageOverrunDecisionEnum decision = StageTimeBudget.Decide(context.Resolution.OverrunAction, mission, tier,
                context.ReroutesSoFar, _Settings.StageTime.MaxReroutesPerStage);
            string description = DescribeOverrun(verdict, context.Resolution);
            string overBudgetMessage = "Mission " + mission.Id + " " + description + "; action " + decision + ": " + mission.Title;

            switch (decision)
            {
                case StageOverrunDecisionEnum.Reroute:
                    await RerouteForStageTimeAsync(mission, captain, description, null, overBudgetMessage, token).ConfigureAwait(false);
                    return;
                case StageOverrunDecisionEnum.Escalate:
                    string? selector = StageTimeBudget.NextTierSelector(tier, mission.PreferredModel);
                    await RerouteForStageTimeAsync(mission, captain, description, selector, overBudgetMessage, token).ConfigureAwait(false);
                    return;
                case StageOverrunDecisionEnum.Fail:
                    await FailForStageTimeAsync(mission, captain, description, overBudgetMessage, token).ConfigureAwait(false);
                    return;
                default:
                    Mission? fresh = await _Database.Missions.ReadAsync(mission.Id, token).ConfigureAwait(false);
                    if (fresh == null || fresh.Status != MissionStatusEnum.InProgress
                        || !String.Equals(fresh.CaptainId, captain.Id, StringComparison.Ordinal))
                    {
                        return;
                    }

                    await EmitEventAsync(StageTimeBudget.OverBudgetEventType, overBudgetMessage,
                        entityType: "mission", entityId: mission.Id, captainId: captain.Id, missionId: mission.Id,
                        vesselId: mission.VesselId, voyageId: mission.VoyageId, token: token).ConfigureAwait(false);
                    _Logging.Warn(_Header + "mission " + mission.Id + " on captain " + captain.Id + " " + description + "; action " + decision);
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

        private async Task<bool> RerouteForStageTimeAsync(Mission mission, Captain captain, string description, string? tierSelector, string? overBudgetMessage, CancellationToken token)
        {
            Mission? current = await _Database.Missions.ReadAsync(mission.Id, token).ConfigureAwait(false);
            if (current == null || current.Status != MissionStatusEnum.InProgress
                || !String.Equals(current.CaptainId, captain.Id, StringComparison.Ordinal))
            {
                _Logging.Info(_Header + "stage time reroute skipped for mission " + mission.Id
                    + ": stored state is " + (current?.Status.ToString() ?? "missing"));
                return false;
            }

            Dock? matchingDock = await FindMatchingRetryDockAsync(captain, current, token).ConfigureAwait(false);

            if (captain.ProcessId.HasValue)
                await StopSupersededProcessAsync(captain, captain.ProcessId.Value, "for a stage time reroute", token).ConfigureAwait(false);
            _ProviderProgress?.Clear(captain.Id);

            string? previousPreferred = current.PreferredModel;
            if (!String.IsNullOrWhiteSpace(tierSelector)) current.PreferredModel = tierSelector;
            current.DockId = matchingDock?.Id;
            AppendStageTimeSkipCaptain(current, captain.Id);
            current.Status = MissionStatusEnum.Pending;
            current.AssignmentState = MissionAssignmentStateEnum.Pending;
            current.CaptainId = null;
            current.ProcessId = null;
            current.StartedUtc = null;
            current.ProcessStartedUtc = null;
            current.CompletedUtc = null;
            current.LastUpdateUtc = DateTime.UtcNow;

            if (!await MissionStatusWrites.TryWriteAsync(_Database.Missions, current, token).ConfigureAwait(false))
            {
                mission.Status = current.Status;
                mission.StoredStatus = current.StoredStatus;
                _Logging.Info(_Header + "stage time reroute skipped for mission " + mission.Id
                    + ": its status moved to " + current.Status + " after it was read");
                return false;
            }

            mission.Status = current.Status;
            mission.StoredStatus = current.StoredStatus;
            mission.PreferredModel = current.PreferredModel;
            mission.DockId = current.DockId;
            mission.CaptainId = null;

            if (matchingDock != null)
            {
                matchingDock.CaptainId = null;
                matchingDock.LastUpdateUtc = DateTime.UtcNow;
                await _Database.Docks.UpdateAsync(matchingDock, token).ConfigureAwait(false);
            }

            await ResetStageRunAsync(current, token).ConfigureAwait(false);
            _StageRunTracks.TryRemove(current.Id, out _);
            StageTimeObservations.ClearOverBudget(current.Id);
            (_Missions as MissionService)?.ReleaseSliceReservation(current.Id);
            await _Captains.ReleaseAsync(captain, token).ConfigureAwait(false);

            if (!String.IsNullOrEmpty(overBudgetMessage))
            {
                await EmitEventAsync(StageTimeBudget.OverBudgetEventType, overBudgetMessage,
                    entityType: "mission", entityId: current.Id, captainId: captain.Id, missionId: current.Id,
                    vesselId: current.VesselId, voyageId: current.VoyageId, token: token).ConfigureAwait(false);
                _Logging.Warn(_Header + "mission " + current.Id + " on captain " + captain.Id + " " + description
                    + "; action " + (!String.IsNullOrWhiteSpace(tierSelector) ? StageOverrunDecisionEnum.Escalate : StageOverrunDecisionEnum.Reroute));
            }

            if (!String.IsNullOrWhiteSpace(tierSelector))
            {
                await EmitEventAsync(StageTimeBudget.EscalatedEventType,
                    "Mission " + current.Id + " tier floor raised from " + (previousPreferred ?? "none") + " to " + tierSelector
                    + " after " + description + ": " + current.Title,
                    entityType: "mission", entityId: current.Id, captainId: captain.Id, missionId: current.Id,
                    vesselId: current.VesselId, voyageId: current.VoyageId, token: token).ConfigureAwait(false);
            }
            else
            {
                await EmitEventAsync(StageTimeBudget.ReroutedEventType,
                    "Mission " + current.Id + " rerouted from captain " + captain.Id + " after " + description + ": " + current.Title,
                    entityType: "mission", entityId: current.Id, captainId: captain.Id, missionId: current.Id,
                    vesselId: current.VesselId, voyageId: current.VoyageId, token: token).ConfigureAwait(false);
            }

            if (!String.IsNullOrEmpty(current.VesselId))
                QueueVoyageAssignments(current.VoyageId, current.VesselId!, new List<string> { current.Id });
            else
                _RetryDispatchNeeded = true;

            return true;
        }

        private async Task<bool> FailForStageTimeAsync(Mission mission, Captain captain, string description, string? overBudgetMessage, CancellationToken token)
        {
            Mission? current = await _Database.Missions.ReadAsync(mission.Id, token).ConfigureAwait(false);
            if (current == null || current.Status != MissionStatusEnum.InProgress
                || !String.Equals(current.CaptainId, captain.Id, StringComparison.Ordinal))
            {
                _Logging.Info(_Header + "stage time failure skipped for mission " + mission.Id
                    + ": stored state is " + (current?.Status.ToString() ?? "missing"));
                return false;
            }

            if (captain.ProcessId.HasValue)
                await StopSupersededProcessAsync(captain, captain.ProcessId.Value, "for a stage time failure", token).ConfigureAwait(false);
            _ProviderProgress?.Clear(captain.Id);

            current.Status = MissionStatusEnum.Failed;
            current.FailureReason = "stage_time_exceeded: " + description;
            current.ProcessId = null;
            current.CompletedUtc = DateTime.UtcNow;
            current.LastUpdateUtc = DateTime.UtcNow;
            if (!await MissionStatusWrites.TryWriteAsync(_Database.Missions, current, token).ConfigureAwait(false))
            {
                mission.Status = current.Status;
                mission.StoredStatus = current.StoredStatus;
                _Logging.Info(_Header + "stage time failure skipped for mission " + mission.Id
                    + ": its status moved to " + current.Status + " after it was read");
                return false;
            }

            mission.Status = current.Status;
            mission.StoredStatus = current.StoredStatus;
            mission.FailureReason = current.FailureReason;
            mission.ProcessId = null;
            mission.CompletedUtc = current.CompletedUtc;

            StageTimeObservations.ClearOverBudget(current.Id);
            _StageRunTracks.TryRemove(current.Id, out _);
            (_Missions as MissionService)?.ReleaseSliceReservation(current.Id);

            if (!String.IsNullOrEmpty(overBudgetMessage))
            {
                await EmitEventAsync(StageTimeBudget.OverBudgetEventType, overBudgetMessage,
                    entityType: "mission", entityId: current.Id, captainId: captain.Id, missionId: current.Id,
                    vesselId: current.VesselId, voyageId: current.VoyageId, token: token).ConfigureAwait(false);
                _Logging.Warn(_Header + "mission " + current.Id + " on captain " + captain.Id + " " + description + "; action " + StageOverrunDecisionEnum.Fail);
            }

            await MissionAttemptFactRecorder.RecordAsync(_Database, current, MissionAttemptFactTypeEnum.Failed, "stage_time_exceeded", _Logging, token).ConfigureAwait(false);
            await EmitEventAsync("mission.failed", "Mission failed: " + current.Title + " (" + description + ")",
                entityType: "mission", entityId: current.Id, captainId: captain.Id, missionId: current.Id,
                vesselId: current.VesselId, voyageId: current.VoyageId, token: token).ConfigureAwait(false);
            await CancelDirectDependentsAsync(current, current.FailureReason, token).ConfigureAwait(false);

            DockWorkSnapshot? snapshot = await SnapshotStalledDockWorkAsync(captain, current, "a stage time failure", token).ConfigureAwait(false);
            if (snapshot != null && snapshot.Status == DockWorkSnapshotStatusEnum.Failed)
            {
                _Logging.Warn(_Header + "keeping the dock of mission " + current.Id + " after a stage time failure: its uncommitted work was not saved (" + snapshot.Message + ")");
                await _Captains.ReleaseAsync(captain, token).ConfigureAwait(false);
                return true;
            }

            await ReclaimDockAsync(captain, current, token).ConfigureAwait(false);
            await _Captains.ReleaseAsync(captain, token).ConfigureAwait(false);
            return true;
        }

        private async Task<Dock?> FindMatchingRetryDockAsync(Captain captain, Mission mission, CancellationToken token)
        {
            string? retainedDockId = mission.DockId ?? captain.CurrentDockId;
            if (String.IsNullOrEmpty(retainedDockId)) return null;
            Dock? retainedDock = await _Database.Docks.ReadAsync(retainedDockId, token).ConfigureAwait(false);
            if (retainedDock != null && retainedDock.Active
                && retainedDock.VesselId == mission.VesselId
                && OwnershipPolicy.SameTenant(retainedDock.TenantId, mission.TenantId)
                && OwnershipPolicy.UserOfRecord(retainedDock.UserId) == OwnershipPolicy.UserOfRecord(mission.UserId)
                && retainedDock.BranchName == mission.BranchName
                && retainedDock.CaptainId == captain.Id)
            {
                return retainedDock;
            }

            return null;
        }

        private static string BuildStageTimeActedKey(string missionId, string captainId, StageTimeOverrunKindEnum kind, DateTime runStartUtc)
        {
            return missionId + "|" + captainId + "|" + kind
                + (kind == StageTimeOverrunKindEnum.FirstResponseTimeout
                    ? "|" + runStartUtc.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    : String.Empty);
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
