namespace Armada.Server
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Threading;
    using System.Threading.Tasks;
    using Armada.Core.Authorization;
    using Armada.Core.Database;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Core.Services.Interfaces;
    using Armada.Core.Settings;
    using SyslogLogging;

    /// <summary>
    /// The operator operations on missions and voyages that REST, WebSocket and MCP all expose. Each operation owns its
    /// rule, its state change, its event and its broadcast; a surface reads the record under its caller's scope, calls
    /// the operation, and only turns the result into its own response shape.
    /// </summary>
    public sealed class MissionOperations
    {
        #region Public-Members

        /// <summary>
        /// Where the operations report what they changed.
        /// </summary>
        public OperationNotifier Notifier { get; }

        #endregion

        #region Private-Members

        private const string _Header = "[MissionOperations] ";

        private readonly DatabaseDriver _Database;
        private readonly ArmadaSettings _Settings;
        private readonly IDockService? _Docks;
        private readonly Func<string, CancellationToken, Task>? _RecallCaptain;
        private readonly LoggingModule? _Logging;

        #endregion

        #region Constructors-and-Factories

        /// <summary>
        /// Instantiate.
        /// </summary>
        /// <param name="database">Database driver.</param>
        /// <param name="settings">Server settings (log directory, capacity limits).</param>
        /// <param name="docks">Dock service that removes a dock record and its worktree under its ownership guard.</param>
        /// <param name="recallCaptain">Captain recall, which stops the captain's agent process and releases it.</param>
        /// <param name="notifier">Event and broadcast sink.</param>
        /// <param name="logging">Optional logging module.</param>
        public MissionOperations(
            DatabaseDriver database,
            ArmadaSettings settings,
            IDockService? docks,
            Func<string, CancellationToken, Task>? recallCaptain,
            OperationNotifier? notifier,
            LoggingModule? logging = null)
        {
            _Database = database ?? throw new ArgumentNullException(nameof(database));
            _Settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _Docks = docks;
            _RecallCaptain = recallCaptain;
            Notifier = notifier ?? OperationNotifier.None;
            _Logging = logging;
        }

        #endregion

        #region Public-Methods

        /// <summary>
        /// Cancel one mission through <see cref="MissionCancellation"/>, then write a <c>mission.cancelled</c> event
        /// and broadcast the change, and do the same with <c>mission.cancelled_dependency</c> for each waiting stage
        /// cancelled with it.
        /// </summary>
        /// <param name="mission">Mission, already read under the caller's scope.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>What changed, or the refusal.</returns>
        public async Task<MissionCancellationResult> CancelMissionAsync(Mission mission, CancellationToken token = default)
        {
            if (mission == null) throw new ArgumentNullException(nameof(mission));
            MissionCancellationResult result = await MissionCancellation.CancelAsync(
                _Database, mission, MissionCancellation.OperatorCancelReason, _RecallCaptain, token).ConfigureAwait(false);
            if (!result.Succeeded)
            {
                _Logging?.Info(_Header + "cancel of mission " + mission.Id + " refused (" + result.Code + "): " + result.Message);
                return result;
            }

            Mission cancelled = result.Mission;
            await Notifier.EmitAsync("mission.cancelled", "Mission " + cancelled.Id + " cancelled by operator",
                "mission", cancelled.Id, result.RecalledCaptainId, cancelled.Id, cancelled.VesselId, cancelled.VoyageId).ConfigureAwait(false);
            Notifier.MissionChanged(cancelled);

            foreach (Mission dependent in result.CancelledDependents)
            {
                await Notifier.EmitAsync("mission.cancelled_dependency",
                    "Mission cancelled: blocked by cancelled dependency " + cancelled.Id,
                    "mission", dependent.Id, null, dependent.Id, dependent.VesselId, dependent.VoyageId).ConfigureAwait(false);
                Notifier.MissionChanged(dependent);
            }

            return result;
        }

        /// <summary>
        /// Permanently delete one mission and its resources, then write a <c>mission.deleted</c> event.
        /// <para>
        /// A mission a captain is working (Assigned, InProgress, Testing, Review, or still held by its captain) is
        /// refused and keeps its worktree. Otherwise the mission's dock record and worktree are removed through the
        /// dock service, which leaves a worktree another active dock now owns; its log files and saved diff are
        /// deleted; its typed stage submissions are deleted; and the mission row is deleted.
        /// </para>
        /// </summary>
        /// <param name="mission">Mission, already read under the caller's scope.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>What was deleted, or the refusal.</returns>
        public async Task<WorkPurgeResult> PurgeMissionAsync(Mission mission, CancellationToken token = default)
        {
            if (mission == null) throw new ArgumentNullException(nameof(mission));
            WorkPurgeResult? refusal = await FindMissionPurgeRefusalAsync(mission, token).ConfigureAwait(false);
            if (refusal != null) return refusal;

            await DeleteMissionAsync(mission, token).ConfigureAwait(false);
            await Notifier.EmitAsync("mission.deleted", "Mission " + mission.Id + " permanently deleted",
                "mission", mission.Id, null, null, null, null).ConfigureAwait(false);
            return WorkPurgeResult.Deleted(mission.Id, 1);
        }

        /// <summary>
        /// Permanently delete several missions by the rule of <see cref="PurgeMissionAsync"/>, skipping each one it
        /// refuses, then write one <c>mission.batch_deleted</c> event.
        /// </summary>
        /// <param name="ids">Requested mission identifiers.</param>
        /// <param name="readInScope">The surface's caller-scoped mission read; a mission outside the scope reads as absent.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>Deleted count and skipped entries with their reasons.</returns>
        public async Task<DeleteMultipleResult> PurgeMissionsAsync(
            IEnumerable<string?> ids,
            Func<string, Task<Mission?>> readInScope,
            CancellationToken token = default)
        {
            if (ids == null) throw new ArgumentNullException(nameof(ids));
            if (readInScope == null) throw new ArgumentNullException(nameof(readInScope));
            CollectionLimits.RequireRequestItems(ids, "Ids");

            DeleteMultipleResult result = new DeleteMultipleResult();
            foreach (string? id in ids)
            {
                if (String.IsNullOrEmpty(id))
                {
                    result.Skipped.Add(new DeleteMultipleSkipped(id ?? "", "Empty ID"));
                    continue;
                }
                Mission? mission = await readInScope(id).ConfigureAwait(false);
                if (mission == null)
                {
                    result.Skipped.Add(new DeleteMultipleSkipped(id, "Not found"));
                    continue;
                }
                WorkPurgeResult? refusal = await FindMissionPurgeRefusalAsync(mission, token).ConfigureAwait(false);
                if (refusal != null)
                {
                    result.Skipped.Add(new DeleteMultipleSkipped(id, refusal.Message ?? "Refused"));
                    continue;
                }
                await DeleteMissionAsync(mission, token).ConfigureAwait(false);
                result.Deleted++;
            }

            await Notifier.EmitAsync("mission.batch_deleted", "Batch deleted " + result.Deleted + " missions",
                "mission", null, null, null, null, null).ConfigureAwait(false);
            result.ResolveStatus();
            return result;
        }

        /// <summary>
        /// Permanently delete a voyage and every mission in it, then write a <c>voyage.deleted</c> event. A live voyage
        /// (Open or InProgress) is refused, and so is a voyage holding a mission a captain is working; otherwise each
        /// mission is deleted with its resources by the rule of <see cref="PurgeMissionAsync"/>.
        /// </summary>
        /// <param name="voyage">Voyage, already read under the caller's scope.</param>
        /// <param name="enumerateMissions">The surface's caller-scoped read of the voyage's missions; null reads them all.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>What was deleted, or the refusal.</returns>
        public async Task<WorkPurgeResult> PurgeVoyageAsync(
            Voyage voyage,
            Func<string, Task<List<Mission>>>? enumerateMissions = null,
            CancellationToken token = default)
        {
            if (voyage == null) throw new ArgumentNullException(nameof(voyage));
            VoyagePurgePlan plan = await PlanVoyagePurgeAsync(voyage, enumerateMissions, token).ConfigureAwait(false);
            if (plan.Refusal != null) return plan.Refusal;

            await DeleteVoyageAsync(voyage, plan.Missions, token).ConfigureAwait(false);
            await Notifier.EmitAsync("voyage.deleted", "Voyage " + voyage.Id + " permanently deleted with " + plan.Missions.Count + " missions",
                "voyage", voyage.Id, null, null, null, null).ConfigureAwait(false);
            return WorkPurgeResult.Deleted(voyage.Id, plan.Missions.Count);
        }

        /// <summary>
        /// Permanently delete several voyages by the rule of <see cref="PurgeVoyageAsync"/>, skipping each one it
        /// refuses, then write one <c>voyage.batch_deleted</c> event.
        /// </summary>
        /// <param name="ids">Requested voyage identifiers.</param>
        /// <param name="readInScope">The surface's caller-scoped voyage read.</param>
        /// <param name="enumerateMissions">The surface's caller-scoped read of a voyage's missions; null reads them all.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>Deleted count and skipped entries with their reasons.</returns>
        public async Task<DeleteMultipleResult> PurgeVoyagesAsync(
            IEnumerable<string?> ids,
            Func<string, Task<Voyage?>> readInScope,
            Func<string, Task<List<Mission>>>? enumerateMissions = null,
            CancellationToken token = default)
        {
            if (ids == null) throw new ArgumentNullException(nameof(ids));
            if (readInScope == null) throw new ArgumentNullException(nameof(readInScope));
            CollectionLimits.RequireRequestItems(ids, "Ids");

            DeleteMultipleResult result = new DeleteMultipleResult();
            foreach (string? id in ids)
            {
                if (String.IsNullOrEmpty(id))
                {
                    result.Skipped.Add(new DeleteMultipleSkipped(id ?? "", "Empty ID"));
                    continue;
                }
                Voyage? voyage = await readInScope(id).ConfigureAwait(false);
                if (voyage == null)
                {
                    result.Skipped.Add(new DeleteMultipleSkipped(id, "Not found"));
                    continue;
                }
                VoyagePurgePlan plan = await PlanVoyagePurgeAsync(voyage, enumerateMissions, token).ConfigureAwait(false);
                if (plan.Refusal != null)
                {
                    result.Skipped.Add(new DeleteMultipleSkipped(id, plan.Refusal.Message ?? "Refused"));
                    continue;
                }
                await DeleteVoyageAsync(voyage, plan.Missions, token).ConfigureAwait(false);
                result.Deleted++;
            }

            await Notifier.EmitAsync("voyage.batch_deleted", "Batch deleted " + result.Deleted + " voyages",
                "voyage", null, null, null, null, null).ConfigureAwait(false);
            result.ResolveStatus();
            return result;
        }

        /// <summary>
        /// Restart one mission: return a Failed or Cancelled mission to Pending through
        /// <see cref="MissionRestartService"/>, which owns the eligibility rule and the capacity gate, then record a
        /// restart signal owned by the mission's owner, write a <c>mission.restarted</c> event, and broadcast the
        /// change. A LandingFailed mission is refused with a pointer to retry-landing. A mission whose voyage has ended
        /// (Complete, Failed or Cancelled) is refused with the voyage's status and a pointer to a new voyage, because
        /// assignment cancels a Pending mission of an ended voyage. The exception is a Failed voyage's failed stage, or a
        /// downstream stage cancelled behind it: it is restarted on the last verified stage's commit, the later stages
        /// cancelled behind it return to Pending, and the voyage is reopened
        /// (<see cref="MissionRestartService.PlanUpstreamFailureReopenAsync"/>), with a voyage.reopened event.
        /// A refusal changes nothing.
        /// </summary>
        /// <param name="mission">Mission, already read under the caller's scope.</param>
        /// <param name="title">Optional new title; blank keeps the current one.</param>
        /// <param name="description">Optional new description; blank keeps the current one.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The restarted mission, or the refusal.</returns>
        /// <exception cref="FleetCapacityAdmissionException">The fleet or vessel has no capacity for the restarted work.</exception>
        public Task<MissionRestartResult> RestartMissionAsync(Mission mission, string? title, string? description, CancellationToken token = default)
        {
            return RestartMissionAsync(mission, title, description, null, token);
        }

        /// <summary>
        /// Restart one mission as <see cref="RestartMissionAsync(Mission, string?, string?, CancellationToken)"/> does,
        /// and apply the restart options: a requested captain, written before the mission returns to Pending and put
        /// back when the restart is refused, and a stage time budget, recorded as a <c>mission.stage_budget_override</c>
        /// event once the restart succeeds. The restarted stage starts with no stored stage run time.
        /// </summary>
        /// <param name="mission">Mission, already read under the caller's scope.</param>
        /// <param name="title">Optional new title; blank keeps the current one.</param>
        /// <param name="description">Optional new description; blank keeps the current one.</param>
        /// <param name="options">Restart options, or null.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The restarted mission, or the refusal.</returns>
        /// <exception cref="FleetCapacityAdmissionException">The fleet or vessel has no capacity for the restarted work.</exception>
        public async Task<MissionRestartResult> RestartMissionAsync(Mission mission, string? title, string? description, MissionRestartOptions? options, CancellationToken token = default)
        {
            if (mission == null) throw new ArgumentNullException(nameof(mission));
            if (options != null && options.RequestedCaptainId != null)
            {
                string? captainRefusal = await ValidateRequestedCaptainAsync(mission, options.RequestedCaptainId, token).ConfigureAwait(false);
                if (captainRefusal != null) return MissionRestartResult.Refused(mission, "requested_captain_invalid", captainRefusal);
            }

            string? previousRequested = mission.RequestedCaptainId;
            bool requestedWritten = false;
            if (options != null && options.RequestedCaptainId != null && MissionRestartService.FindIneligibility(mission, out _) == null)
            {
                string? requested = String.IsNullOrWhiteSpace(options.RequestedCaptainId) ? null : options.RequestedCaptainId.Trim();
                if (!String.Equals(requested, mission.RequestedCaptainId, StringComparison.Ordinal))
                {
                    mission.RequestedCaptainId = requested;
                    await _Database.Missions.UpdateAsync(mission, token).ConfigureAwait(false);
                    requestedWritten = true;
                }
            }

            MissionRestartResult result;
            try
            {
                result = await RestartMissionCoreAsync(mission, title, description, token).ConfigureAwait(false);
            }
            catch
            {
                if (requestedWritten) await RestoreRequestedCaptainAsync(mission.Id, previousRequested, token).ConfigureAwait(false);
                throw;
            }

            if (!result.Succeeded)
            {
                if (requestedWritten) await RestoreRequestedCaptainAsync(mission.Id, previousRequested, token).ConfigureAwait(false);
                return result;
            }

            await ApplyStageTimeRestartAsync(result.Mission, options, token).ConfigureAwait(false);
            return result;
        }

        private async Task<MissionRestartResult> RestartMissionCoreAsync(Mission mission, string? title, string? description, CancellationToken token)
        {
            string? ineligible = MissionRestartService.FindIneligibility(mission, out string? code);
            if (ineligible != null) return MissionRestartResult.Refused(mission, code ?? MissionRestartService.NotRestartableCode, ineligible);

            MissionRestartService restarter = new MissionRestartService(_Database, _Settings, _Logging);
            Voyage? voyage = await restarter.ReadVoyageAsync(mission, token).ConfigureAwait(false);
            string? voyageEnded = await restarter.FindVoyageIneligibilityAsync(mission, voyage, token).ConfigureAwait(false);
            if (voyageEnded != null)
            {
                _Logging?.Info(_Header + "restart of mission " + mission.Id + " refused: " + voyageEnded);
                return MissionRestartResult.Refused(mission, MissionRestartService.VoyageEndedCode, voyageEnded);
            }

            Mission restarted;
            try
            {
                restarted = await restarter.RestartAsync(mission, title, description, token).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex) when (ex is not FleetCapacityAdmissionException)
            {
                return MissionRestartResult.Refused(mission,
                    ex.Message.StartsWith("active_rescue_descendant:", StringComparison.Ordinal)
                        ? "active_rescue_descendant" : MissionRestartService.NotRestartableCode, ex.Message);
            }

            // The restart signal belongs to the mission it reports, so the mission's owner sees it.
            Signal signal = new Signal(SignalTypeEnum.Progress, "Mission " + restarted.Id + " restarted");
            signal.TenantId = restarted.TenantId;
            signal.UserId = restarted.UserId;
            await _Database.Signals.CreateAsync(signal, token).ConfigureAwait(false);

            await Notifier.EmitAsync("mission.restarted", "Mission " + restarted.Id + " restarted",
                "mission", restarted.Id, null, restarted.Id, restarted.VesselId, restarted.VoyageId).ConfigureAwait(false);
            Notifier.MissionChanged(restarted);

            if (voyage != null && TerminalVoyageMissionRule.IsTerminalVoyage(voyage.Status))
            {
                Voyage? reopened = await restarter.ReadVoyageAsync(restarted, token).ConfigureAwait(false);
                await Notifier.EmitAsync("voyage.reopened",
                    "Voyage " + voyage.Id + " reopened from " + voyage.Status + " to restart mission " + restarted.Id
                    + (String.IsNullOrWhiteSpace(restarted.DependsOnMissionId) ? " from its own start" : " on " + restarted.DependsOnMissionId),
                    "voyage", voyage.Id, null, restarted.Id, restarted.VesselId, voyage.Id).ConfigureAwait(false);
                if (reopened != null) Notifier.VoyageChanged(reopened);
            }

            return MissionRestartResult.Restarted(restarted);
        }

        private async Task<string?> ValidateRequestedCaptainAsync(Mission mission, string requestedCaptainId, CancellationToken token)
        {
            if (String.IsNullOrWhiteSpace(requestedCaptainId)) return null;
            string captainId = requestedCaptainId.Trim();
            Captain? captain = await _Database.Captains.ReadAsync(captainId, token).ConfigureAwait(false);
            if (captain != null && !OwnershipPolicy.SameTenant(captain.TenantId, mission.TenantId))
                captain = null;

            CaptainEligibilityFinding? finding = RequestedCaptainAssignmentRule.EvaluateAssignment(
                captain, mission.Persona, mission.TenantId, _Settings.ModelTier);
            if (finding == null) return null;
            return "Requested captain " + captainId + " is " + finding.Reason + ".";
        }

        private async Task RestoreRequestedCaptainAsync(string missionId, string? previousRequested, CancellationToken token)
        {
            try
            {
                Mission? current = await _Database.Missions.ReadAsync(missionId, token).ConfigureAwait(false);
                if (current == null || String.Equals(current.RequestedCaptainId, previousRequested, StringComparison.Ordinal)) return;
                current.RequestedCaptainId = previousRequested;
                await _Database.Missions.UpdateAsync(current, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                _Logging?.Warn(_Header + "could not restore the requested captain of mission " + missionId + " after a refused restart: " + ex.Message);
            }
        }

        private async Task ApplyStageTimeRestartAsync(Mission restarted, MissionRestartOptions? options, CancellationToken token)
        {
            try
            {
                await StageRunStore.Create(_Settings.Database).ResetAsync(restarted.Id, token).ConfigureAwait(false);
                restarted.StageRunMs = 0;
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                _Logging?.Warn(_Header + "could not reset the stage run time of restarted mission " + restarted.Id + ": " + ex.Message);
            }

            if (options?.StageBudgetMinutes == null) return;
            int minutes = options.StageBudgetMinutes.Value;
            string message = minutes > 0
                ? "Mission " + restarted.Id + " restarted with a stage budget of " + StageTimeLimits.ClampStageBudgetMinutes(minutes) + " min"
                : "Mission " + restarted.Id + " restarted with its restart stage budget cleared";
            ArmadaEvent evt = new ArmadaEvent(StageTimeBudget.BudgetOverrideEventType, message);
            evt.EntityType = "mission";
            evt.EntityId = restarted.Id;
            evt.MissionId = restarted.Id;
            evt.VesselId = restarted.VesselId;
            evt.VoyageId = restarted.VoyageId;
            evt.Payload = StageTimeBudgetService.BuildRestartBudgetPayload(minutes > 0 ? minutes : (int?)null);
            EventOwnerScope.ApplyFromMission(evt, restarted);
            await _Database.Events.CreateAsync(evt, token).ConfigureAwait(false);
        }

        /// <summary>Explicitly consume an issued source-bound administrative permit through the shared restart surfaces.</summary>
        public Task<MissionRestartResult> ConsumeAdministrativeRestartAsync(AuthContext caller, IAdmiralService admiral,
            IGitService? git, Mission mission, string permitId, string? title, string? description, CancellationToken token = default)
        {
            return ConsumeAdministrativeRestartAsync(caller, admiral, git, mission, permitId, title, description, null, token);
        }

        /// <summary>Explicitly consume an issued source-bound administrative permit through the shared restart surfaces with restart options.</summary>
        public async Task<MissionRestartResult> ConsumeAdministrativeRestartAsync(AuthContext caller, IAdmiralService admiral,
            IGitService? git, Mission mission, string permitId, string? title, string? description, MissionRestartOptions? options, CancellationToken token = default)
        {
            if (mission == null) throw new ArgumentNullException(nameof(mission));
            if (git == null) return MissionRestartResult.Refused(mission, "administrative_restart_unavailable", "A source verifier is required.");
            if (options != null && options.RequestedCaptainId != null)
            {
                string? captainRefusal = await ValidateRequestedCaptainAsync(mission, options.RequestedCaptainId, token).ConfigureAwait(false);
                if (captainRefusal != null) return MissionRestartResult.Refused(mission, "requested_captain_invalid", captainRefusal);
            }

            string? previousRequested = mission.RequestedCaptainId;
            bool requestedWritten = false;
            if (options != null && options.RequestedCaptainId != null)
            {
                string? requested = String.IsNullOrWhiteSpace(options.RequestedCaptainId) ? null : options.RequestedCaptainId.Trim();
                if (!String.Equals(requested, mission.RequestedCaptainId, StringComparison.Ordinal))
                {
                    mission.RequestedCaptainId = requested;
                    await _Database.Missions.UpdateAsync(mission, token).ConfigureAwait(false);
                    requestedWritten = true;
                }
            }

            try
            {
                AdministrativeVoyageRecoveryService service = new AdministrativeVoyageRecoveryService(_Database, admiral, git, _Settings, Notifier);
                Mission restarted = await service.ConsumeRestartPermitAsync(caller, mission.Id, permitId, title, description, token).ConfigureAwait(false);
                await ApplyStageTimeRestartAsync(restarted, options, token).ConfigureAwait(false);
                await Notifier.EmitAsync("mission.restarted", "Same mission restarted by one-use administrative permit",
                    "mission", restarted.Id, null, restarted.Id, restarted.VesselId, restarted.VoyageId).ConfigureAwait(false);
                return MissionRestartResult.Restarted(restarted);
            }
            catch (UnauthorizedAccessException)
            {
                if (requestedWritten) await RestoreRequestedCaptainAsync(mission.Id, previousRequested, token).ConfigureAwait(false);
                return MissionRestartResult.Refused(mission, "administrative_restart_forbidden", "Current exact-owner global operator authority is required.");
            }
            catch (InvalidOperationException ex) when (ex is not FleetCapacityAdmissionException)
            {
                if (requestedWritten) await RestoreRequestedCaptainAsync(mission.Id, previousRequested, token).ConfigureAwait(false);
                return MissionRestartResult.Refused(mission, "administrative_restart_refused", ex.Message);
            }
            catch
            {
                if (requestedWritten) await RestoreRequestedCaptainAsync(mission.Id, previousRequested, token).ConfigureAwait(false);
                throw;
            }
        }

        /// <summary>
        /// Update the metadata fields a request named, then broadcast the change. A changed dependency or parent must
        /// name a mission visible to the caller, and the vessel and voyage bindings cannot change; either refusal
        /// leaves the mission unchanged.
        /// </summary>
        /// <param name="existing">Mission, already read under the caller's scope.</param>
        /// <param name="patch">The fields the request named.</param>
        /// <param name="caller">Authenticated caller, whose scope the linked missions are read in.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The stored mission, or the refusal.</returns>
        public async Task<MissionUpdateResult> UpdateMissionMetadataAsync(
            Mission existing,
            MissionMetadataPatch patch,
            AuthContext caller,
            CancellationToken token = default)
        {
            if (existing == null) throw new ArgumentNullException(nameof(existing));
            if (patch == null) throw new ArgumentNullException(nameof(patch));
            if (caller == null) throw new ArgumentNullException(nameof(caller));

            List<string> unsupported = patch.UnsupportedFields();
            if (unsupported.Count > 0)
                return MissionUpdateResult.Refused(existing, "mission_field_not_patchable",
                    "Mission metadata field(s) cannot be updated: " + String.Join(", ", unsupported) + ".");

            // The save is checked against the stored update stamp. A save that finds the mission changed
            // since it was read checks the refreshed copy again and retries once, then refuses by name.
            MissionUpdateResult? refusal = null;
            Mission? stored;
            try
            {
                stored = await MissionCheckedWrite.UpdateAsync(_Database.Missions, existing, async current =>
                {
                    string? bindingError = MissionMetadataUpdate.CheckBindings(current, patch.HasVesselId, patch.VesselId, patch.HasVoyageId, patch.VoyageId);
                    if (bindingError != null)
                    {
                        refusal = MissionUpdateResult.Refused(current, MissionUpdateResult.BindingImmutableCode, bindingError);
                        return false;
                    }

                    Mission links = new Mission
                    {
                        DependsOnMissionId = patch.Has("dependsOnMissionId") ? EmptyAsNull(patch.DependsOnMissionId) : current.DependsOnMissionId,
                        ParentMissionId = patch.Has("parentMissionId") ? EmptyAsNull(patch.ParentMissionId) : current.ParentMissionId
                    };
                    string? unreachable = await MissionReferenceScope.FindUnreachableOnUpdateAsync(_Database, caller, current, links, token).ConfigureAwait(false);
                    if (unreachable != null)
                    {
                        refusal = MissionUpdateResult.Refused(current, MissionUpdateResult.LinkNotFoundCode, unreachable);
                        return false;
                    }

                    MissionMetadataUpdate.Apply(current, patch);
                    return true;
                }, token).ConfigureAwait(false);
            }
            catch (KeyNotFoundException ex)
            {
                return MissionUpdateResult.Refused(existing, MissionUpdateResult.NotFoundCode, ex.Message);
            }
            catch (MissionStaleWriteException ex)
            {
                return MissionUpdateResult.Refused(existing, MissionStaleWriteException.ReasonCode, ex.Message);
            }

            if (stored == null) return refusal ?? MissionUpdateResult.Refused(existing, MissionStaleWriteException.ReasonCode, "Mission " + existing.Id + " was not saved.");
            if (patch.Has("description"))
                stored = await SignalDelivery.AnnotateBriefEditAsync(_Database, stored, token).ConfigureAwait(false);
            Notifier.MissionChanged(stored);
            return MissionUpdateResult.Updated(stored);
        }

        /// <summary>
        /// Create a voyage with no vessel or missions, owned by the caller, keeping the playbooks the request selected.
        /// The selections are resolved in the owner's tenant before anything is stored, so a selection that names no
        /// playbook refuses the create and leaves no voyage behind. The change is broadcast.
        /// </summary>
        /// <param name="title">Voyage title.</param>
        /// <param name="description">Voyage description.</param>
        /// <param name="selectedPlaybooks">Selected playbooks; null or empty selects none.</param>
        /// <param name="tenantId">Owning tenant; a tenantless owner resolves playbooks in the default tenant.</param>
        /// <param name="userId">Owning user.</param>
        /// <param name="token">Cancellation token.</param>
        /// <param name="isEvaluation">When true, the voyage is evaluation work and stays out of production summaries.</param>
        /// <returns>The created voyage, or the refusal.</returns>
        public async Task<BareVoyageResult> CreateBareVoyageAsync(
            string? title,
            string? description,
            List<SelectedPlaybook>? selectedPlaybooks,
            string? tenantId,
            string? userId,
            CancellationToken token = default,
            bool isEvaluation = false)
        {
            List<SelectedPlaybook> selections = selectedPlaybooks ?? new List<SelectedPlaybook>();
            if (selections.Count > 0)
            {
                try
                {
                    await new PlaybookService(_Database, _Logging ?? new LoggingModule()).ResolveSelectionsAsync(String.IsNullOrWhiteSpace(tenantId) ? Armada.Core.Constants.DefaultTenantId : tenantId, selections, token).ConfigureAwait(false);
                }
                catch (InvalidOperationException ex)
                {
                    return BareVoyageResult.Refused(BareVoyageResult.InvalidPlaybookCode, ex.Message);
                }
            }

            Voyage voyage = new Voyage(title ?? "", description ?? "");
            voyage.TenantId = tenantId;
            voyage.UserId = userId;
            voyage.IsEvaluation = isEvaluation;
            voyage = await _Database.Voyages.CreateAsync(voyage, token).ConfigureAwait(false);
            voyage.SelectedPlaybooks = selections;
            if (selections.Count > 0)
                await _Database.Playbooks.SetVoyageSelectionsAsync(voyage.Id, selections, token).ConfigureAwait(false);
            _Logging?.Info(_Header + "created bare voyage " + voyage.Id + ": " + voyage.Title);
            Notifier.VoyageChanged(voyage);
            return BareVoyageResult.Created(voyage);
        }

        /// <summary>
        /// Delete a vessel and everything that runs on it, then write a <c>vessel.deleted</c> event.
        /// <para>
        /// Every live mission of the vessel (Pending, Assigned, InProgress, Testing, Review) is cancelled through the
        /// one mission cancel first, so the captain working it is recalled and its agent process stops. Then every
        /// mission of the vessel is deleted, each dock is purged through the dock service, the vessel's dock directory
        /// under the configured docks root and its bare repository are removed, and the vessel row is deleted.
        /// Cleanup that fails is reported as a warning and does not keep the vessel row.
        /// </para>
        /// </summary>
        /// <param name="vessel">Vessel, already read under the caller's scope.</param>
        /// <param name="deleteVesselRow">The surface's caller-scoped delete of the vessel row.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>Cleanup warnings; empty when every step succeeded.</returns>
        public async Task<List<string>> DeleteVesselAsync(Vessel vessel, Func<string, Task>? deleteVesselRow = null, CancellationToken token = default)
        {
            if (vessel == null) throw new ArgumentNullException(nameof(vessel));
            List<string> warnings = new List<string>();

            List<Mission> missions = await _Database.Missions.EnumerateByVesselAsync(vessel.Id, token).ConfigureAwait(false);
            foreach (Mission mission in missions)
            {
                if (!MissionStateMachine.IsCancelledWithVoyage(mission.Status)) continue;
                MissionCancellationResult cancelled = await MissionCancellation.CancelAsync(
                    _Database, mission, "Vessel deleted", _RecallCaptain, token).ConfigureAwait(false);
                if (!cancelled.Succeeded) warnings.Add("Mission " + mission.Id + ": " + cancelled.Message);
            }

            foreach (Mission mission in missions)
            {
                try
                {
                    DeleteMissionFiles(mission.Id);
                    await _Database.Missions.DeleteAsync(mission.Id, token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    warnings.Add("Mission " + mission.Id + ": " + ex.Message);
                }
            }

            List<Dock> docks = await _Database.Docks.EnumerateByVesselAsync(vessel.Id, token).ConfigureAwait(false);
            foreach (Dock dock in docks)
            {
                try
                {
                    if (_Docks != null)
                    {
                        await _Docks.PurgeAsync(dock.Id, null, token).ConfigureAwait(false);
                    }
                    else
                    {
                        warnings.Add("Dock " + dock.Id + ": no dock service is available, so its worktree was left on disk");
                        await _Database.Docks.DeleteAsync(dock.Id, token).ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    warnings.Add("Dock " + dock.Id + ": " + ex.Message);
                }
            }

            // The vessel's dock directory is built from its name, so a name that is not one safe path segment never
            // reaches a recursive delete.
            string vesselDockDir = Path.Combine(_Settings.DocksDirectory, vessel.Name);
            if (Armada.Core.Authorization.VesselPathPolicy.ValidateName(vessel.Name) == null && Directory.Exists(vesselDockDir))
            {
                try { Directory.Delete(vesselDockDir, true); }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { warnings.Add("Dock directory " + vesselDockDir + ": " + ex.Message); }
            }

            if (!String.IsNullOrEmpty(vessel.LocalPath) && Directory.Exists(vessel.LocalPath))
            {
                try { Directory.Delete(vessel.LocalPath, true); }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { warnings.Add("Bare repository " + vessel.LocalPath + ": " + ex.Message); }
            }

            if (deleteVesselRow != null)
                await deleteVesselRow(vessel.Id).ConfigureAwait(false);
            else
                await _Database.Vessels.DeleteAsync(vessel.Id, token).ConfigureAwait(false);

            foreach (string warning in warnings)
                _Logging?.Warn(_Header + "vessel " + vessel.Id + " deleted with a cleanup warning: " + warning);
            await Notifier.EmitAsync("vessel.deleted", "Vessel " + vessel.Id + " deleted with " + missions.Count + " missions",
                "vessel", vessel.Id, null, null, vessel.Id, null).ConfigureAwait(false);
            return warnings;
        }

        /// <summary>
        /// Cancel a voyage through <see cref="VoyageCancellation"/>, which recalls the captain of every running mission
        /// first, then write one <c>voyage.cancelled</c> event and broadcast the voyage and each mission cancelled with it.
        /// A voyage that is already Cancelled or Complete is returned unchanged and reports nothing.
        /// </summary>
        /// <param name="voyage">Voyage, already read under the caller's scope.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The stored voyage and the missions cancelled with it.</returns>
        public async Task<VoyageCancellationResult> CancelVoyageAsync(Voyage voyage, CancellationToken token = default)
        {
            if (voyage == null) throw new ArgumentNullException(nameof(voyage));
            bool wasLive = voyage.Status != VoyageStatusEnum.Cancelled && voyage.Status != VoyageStatusEnum.Complete;
            VoyageCancellationResult result = await VoyageCancellation.CancelAsync(
                _Database, voyage, VoyageCancellation.OperatorCancelReason, _RecallCaptain, token).ConfigureAwait(false);
            if (!wasLive) return result;

            await Notifier.EmitAsync("voyage.cancelled", "Voyage " + result.Voyage.Id + " cancelled by operator",
                "voyage", result.Voyage.Id, null, null, null, result.Voyage.Id).ConfigureAwait(false);
            Notifier.VoyageChanged(result.Voyage);
            foreach (Mission mission in result.CancelledMissions)
                Notifier.MissionChanged(mission);
            return result;
        }

        #endregion

        #region Private-Methods

        private static string? EmptyAsNull(string? value)
        {
            return String.IsNullOrEmpty(value) ? null : value;
        }

        private async Task<WorkPurgeResult?> FindMissionPurgeRefusalAsync(Mission mission, CancellationToken token)
        {
            if (MissionStateMachine.IsActive(mission.Status))
            {
                return WorkPurgeResult.Refused(mission.Id, WorkPurgeResult.WorkActiveCode,
                    "Mission " + mission.Id + " is " + mission.Status + " and a captain is working it; cancel it before deleting it.");
            }

            if (!String.IsNullOrEmpty(mission.CaptainId))
            {
                Captain? captain = await _Database.Captains.ReadAsync(mission.CaptainId, token).ConfigureAwait(false);
                if (captain != null && String.Equals(captain.CurrentMissionId, mission.Id, StringComparison.Ordinal))
                {
                    return WorkPurgeResult.Refused(mission.Id, WorkPurgeResult.WorkActiveCode,
                        "Mission " + mission.Id + " is still held by captain " + captain.Id + "; stop or recall the captain before deleting it.");
                }
            }

            if (!String.IsNullOrEmpty(mission.DockId) && _Docks == null)
            {
                Dock? dock = await _Database.Docks.ReadAsync(mission.DockId, token).ConfigureAwait(false);
                if (dock != null)
                {
                    return WorkPurgeResult.Refused(mission.Id, WorkPurgeResult.DockUnavailableCode,
                        "Mission " + mission.Id + " has dock " + dock.Id + ", and no dock service is available to remove it.");
                }
            }

            return null;
        }

        private async Task<VoyagePurgePlan> PlanVoyagePurgeAsync(
            Voyage voyage,
            Func<string, Task<List<Mission>>>? enumerateMissions,
            CancellationToken token)
        {
            VoyagePurgePlan plan = new VoyagePurgePlan();
            if (ObjectiveService.IsActiveVoyageStatus(voyage.Status))
            {
                plan.Refusal = WorkPurgeResult.Refused(voyage.Id, WorkPurgeResult.WorkActiveCode,
                    "Cannot delete voyage while status is " + voyage.Status + ". Cancel the voyage first.");
                return plan;
            }

            plan.Missions = enumerateMissions != null
                ? await enumerateMissions(voyage.Id).ConfigureAwait(false)
                : await _Database.Missions.EnumerateByVoyageAsync(voyage.Id, token).ConfigureAwait(false);
            List<string> refusals = new List<string>();
            foreach (Mission mission in plan.Missions)
            {
                WorkPurgeResult? refusal = await FindMissionPurgeRefusalAsync(mission, token).ConfigureAwait(false);
                if (refusal != null) refusals.Add(refusal.Message ?? mission.Id);
            }
            if (refusals.Count > 0)
            {
                plan.Refusal = WorkPurgeResult.Refused(voyage.Id, WorkPurgeResult.WorkActiveCode,
                    "Cannot delete voyage with " + refusals.Count + " mission(s) still at work or held: " + String.Join(" ", refusals));
            }
            return plan;
        }

        private async Task DeleteVoyageAsync(Voyage voyage, List<Mission> missions, CancellationToken token)
        {
            foreach (Mission mission in missions)
            {
                await DeleteMissionAsync(mission, token).ConfigureAwait(false);
            }
            await _Database.Voyages.DeleteAsync(voyage.Id, token).ConfigureAwait(false);
        }

        private async Task DeleteMissionAsync(Mission mission, CancellationToken token)
        {
            if (!String.IsNullOrEmpty(mission.DockId) && _Docks != null)
            {
                Dock? dock = await _Database.Docks.ReadAsync(mission.DockId, token).ConfigureAwait(false);
                if (dock != null)
                {
                    // The guarded delete removes the worktree and applies the vessel's branch policy. A dock still marked
                    // active for a captain that no longer holds this mission has no live writer, so it is purged instead.
                    bool deleted = await _Docks.DeleteAsync(dock.Id, null, token).ConfigureAwait(false);
                    if (!deleted) await _Docks.PurgeAsync(dock.Id, null, token).ConfigureAwait(false);
                }
            }

            DeleteMissionFiles(mission.Id);
            if (_Database.StageSubmissions != null)
                await _Database.StageSubmissions.DeleteByMissionAsync(mission.Id, token).ConfigureAwait(false);
            await _Database.Missions.DeleteAsync(mission.Id, token).ConfigureAwait(false);
        }

        private void DeleteMissionFiles(string missionId)
        {
            List<string> paths = new List<string>();
            string missionLogDir = Path.Combine(_Settings.LogDirectory, "missions");
            paths.Add(Path.Combine(missionLogDir, missionId + ".log"));
            if (Directory.Exists(missionLogDir))
                paths.AddRange(Directory.GetFiles(missionLogDir, missionId + ".*.log"));
            paths.Add(Path.Combine(_Settings.LogDirectory, "diffs", missionId + ".diff"));
            paths.Add(MissionService.FullHandoffStorePath(_Settings.LogDirectory, missionId));

            foreach (string path in paths.Distinct(StringComparer.Ordinal))
            {
                try
                {
                    if (File.Exists(path)) File.Delete(path);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    _Logging?.Warn(_Header + "could not delete " + path + " of deleted mission " + missionId + "; the file remains on disk: " + ex.Message);
                }
            }
        }

        #endregion

        #region Private-Types

        private sealed class VoyagePurgePlan
        {
            public List<Mission> Missions { get; set; } = new List<Mission>();
            public WorkPurgeResult? Refusal { get; set; }
        }

        #endregion
    }
}
