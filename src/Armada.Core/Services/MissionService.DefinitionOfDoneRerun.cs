namespace Armada.Core.Services
{
    using System.Security.Cryptography;
    using System.Text;
    using System.Text.Json;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Authorization;

    public partial class MissionService
    {
        /// <summary>Atomic first-provision source evidence. Ordinary restart never replaces this event.</summary>
        public static string OriginalStageBaseEventId(string missionId) => "evt_dodbase_" +
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(missionId))).ToLowerInvariant().Substring(0, 24);

        private async Task RecordOriginalStageBaseAsync(Mission mission, string commit, CancellationToken token)
        {
            string id = OriginalStageBaseEventId(mission.Id);
            if (await _Database.Events.ReadAsync(id, token).ConfigureAwait(false) != null) return;
            // Existing stage records or attempt history without this immutable event are legacy evidence,
            // not proof of the first base. Fail closed instead of retroactively labelling the newest dock.
            if (MissionStageStartCommitResolver.ReadStageStartRecord(_Settings.LogDirectory, mission.Id, _Logging) != null) return;
            ProductionFactPage<MissionAttemptFact> facts = await _Database.MissionAttemptFacts
            .EnumerateByMissionAsync(mission.TenantId!, mission.Id, 1, token).ConfigureAwait(false);
            ProductionFactPage<MissionAttemptProvenance> attempts = await _Database.MissionAttempts
            .EnumerateByMissionAsync(mission.TenantId, mission.Id, 1, token).ConfigureAwait(false);
            if (facts.Truncated || facts.Items.Count != 0 || attempts.Truncated || attempts.Items.Count != 0) return;
            // A legacy mission that already restarted has no trustworthy first-run anchor here.
            // Never promote its newest dock start to original evidence.
            List<ArmadaEvent> events = await _Database.Events.EnumerateByMissionAsync(mission.Id, 1000, token).ConfigureAwait(false);
            if (events.Count >= 1000 || events.Any(e => e.EventType == "mission.restarted")) return;
            ArmadaEvent evidence = new ArmadaEvent("mission.original_stage_base", "Immutable first provisioned stage base")
            { Id = id, EntityType = "mission", EntityId = mission.Id, MissionId = mission.Id,
                VesselId = mission.VesselId, VoyageId = mission.VoyageId,
                Payload = JsonSerializer.Serialize(new { MissionId = mission.Id, DockId = mission.DockId,
                    mission.StartedUtc, BaseCommit = commit }) };
            EventOwnerScope.ApplyFromMission(evidence, mission);
            try { await _Database.Events.CreateAsync(evidence, token).ConfigureAwait(false); }
            catch (Exception) when (!token.IsCancellationRequested)
            {
                // A duplicate immutable key from another writer is safe; any other storage error is not.
                if (await _Database.Events.ReadAsync(id, token).ConfigureAwait(false) == null) throw;
            }
        }

        /// <summary>
        /// Run real profile commands and declared consumers against an immutable first-run base on a retained dock.
        /// Records verification only. It does not restart a captain, change mission state, release holds or land work.
        /// </summary>
        public async Task<MissionDefinitionOfDoneRerunReceipt> RerunDefinitionOfDoneAsync(AuthContext caller,
        string missionId, MissionDefinitionOfDoneRerunRequest request, CancellationToken token = default)
        {
            if (!caller.IsAuthenticated || !caller.IsAdmin || String.IsNullOrWhiteSpace(caller.UserId)
            || !String.IsNullOrWhiteSpace(caller.MissionId) || !String.IsNullOrWhiteSpace(caller.AskThreadId)
            || !String.IsNullOrWhiteSpace(caller.AskTurnId))
            throw new UnauthorizedAccessException("definition_of_done_rerun_admin_required");
            if (request == null || String.IsNullOrWhiteSpace(request.Reason) || request.Reason.Length > 2000)
            throw new ArgumentException("definition_of_done_rerun_reason_required");
            request = JsonSerializer.Deserialize<MissionDefinitionOfDoneRerunRequest>(JsonSerializer.Serialize(request))!;
            using (await MissionRecoveryGuard.AcquireAsync(_Database, missionId, token).ConfigureAwait(false))
            using (await MissionExecutionBoundary.AcquireOutputAsync(missionId, token).ConfigureAwait(false))
            {
                Mission? mission = await CallerScopedRead.ReadMissionAsync(_Database, caller, missionId, token).ConfigureAwait(false);
                if (mission == null) throw new InvalidOperationException("definition_of_done_rerun_mission_unavailable");
                if (mission.Status != MissionStatusEnum.Failed || mission.ProcessId.HasValue
                || DefinitionOfDoneGateRuns.IsRunning(missionId) || _GateRerunsInFlight.ContainsKey(missionId))
                throw new InvalidOperationException("definition_of_done_rerun_not_idle_failed");
                if (await MissionRecoveryGuard.FindActiveDescendantAsync(_Database, mission, token).ConfigureAwait(false) != null)
                throw new InvalidOperationException("definition_of_done_rerun_active_rescue");
                if (_DefinitionOfDoneGate == null || _Git == null)
                throw new InvalidOperationException("definition_of_done_rerun_gate_or_git_unavailable");
                if (mission.StartedUtc != request.ExpectedStartedUtc || !mission.StartedUtc.HasValue
                || !MissionStageStartCommitResolver.IsFullCommitId(mission.CommitHash)
                || !String.Equals(mission.CommitHash, request.SourceCommit, StringComparison.Ordinal))
                throw new InvalidOperationException("definition_of_done_rerun_source_mismatch");
                ArmadaEvent? anchor = await _Database.Events.ReadAsync(OriginalStageBaseEventId(missionId), token).ConfigureAwait(false);
                if (anchor?.EventType != "mission.original_stage_base" || anchor.MissionId != missionId
                || anchor.TenantId != mission.TenantId || anchor.UserId != mission.UserId)
                throw new InvalidOperationException("definition_of_done_rerun_original_base_unproven");
                string? originalBase;
                try
                {
                    Dictionary<string, string?>? evidence = JsonSerializer.Deserialize<Dictionary<string, string?>>(anchor.Payload ?? "{}");
                    originalBase = evidence != null && evidence.TryGetValue("BaseCommit", out string? capturedBase) ? capturedBase : null;
                }
                catch (Exception ex) when (ex is JsonException || ex is KeyNotFoundException || ex is InvalidOperationException)
                { throw new InvalidOperationException("definition_of_done_rerun_original_base_unproven"); }
                if (!MissionStageStartCommitResolver.IsFullCommitId(originalBase)
                || originalBase == mission.CommitHash || originalBase != request.OriginalStageBaseCommit)
                throw new InvalidOperationException("definition_of_done_rerun_original_base_mismatch");
                Dock? dock = await ReadMissionDockAsync(mission, token).ConfigureAwait(false);
                if (dock?.HostCheckout != null)
                throw new InvalidOperationException("definition_of_done_rerun_harbor_not_supported");
                if (dock == null || dock.VesselId != mission.VesselId || dock.TenantId != mission.TenantId
                || dock.UserId != mission.UserId || String.IsNullOrEmpty(dock.WorktreePath) || !Directory.Exists(dock.WorktreePath))
                throw new InvalidOperationException("definition_of_done_rerun_retained_dock_unavailable");
                if (!String.IsNullOrEmpty(dock.CaptainId))
                {
                    Captain? assigned = await _Database.Captains.ReadAsync(dock.CaptainId!, token).ConfigureAwait(false);
                    if (assigned == null || assigned.ProcessId.HasValue || !String.IsNullOrEmpty(assigned.CurrentMissionId))
                    throw new InvalidOperationException("definition_of_done_rerun_dock_in_use");
                }
                using (IDisposable dockLease = new OperatorRerunDockLease(dock.Id))
                {
                    try
                    {
                        if (await _Git.GetHeadCommitHashAsync(dock.WorktreePath, token).ConfigureAwait(false) != mission.CommitHash
                        || await _Git.HasUncommittedTrackedChangesAsync(dock.WorktreePath, token).ConfigureAwait(false)
                        || await _Git.TryIsAncestorAsync(dock.WorktreePath, originalBase!, mission.CommitHash!, token).ConfigureAwait(false) != true)
                        throw new InvalidOperationException("definition_of_done_rerun_checkout_unproven");
                        HashSet<string> allowed = MissionScopedFiles.Parse(mission.Description ?? String.Empty);
                        IReadOnlyList<string> changed = await _Git.GetChangedFilesSinceAsync(dock.WorktreePath, originalBase!, token).ConfigureAwait(false);
                        if (allowed.Count > 0 && changed.Any(p => !allowed.Contains(MissionScopedFiles.NormalizePath(p))
                        && !_IgnoredMissionArtifactFiles.Contains(MissionScopedFiles.NormalizePath(p))))
                        throw new InvalidOperationException("definition_of_done_rerun_scope_violation");
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                    catch (InvalidOperationException ex) when (ex.Message.StartsWith("definition_of_done_rerun_", StringComparison.Ordinal)) { throw; }
                    catch (Exception ex) { throw new InvalidOperationException("definition_of_done_rerun_git_unavailable", ex); }
                    if ((mission.AutomaticWorkPermission != null || mission.AutomaticWorkPermissionInvalid)
                    && !await CanAdmitAutomaticWorkAsync(mission, MissionAutomaticActionEnum.Verification, token).ConfigureAwait(false))
                    throw new InvalidOperationException("definition_of_done_rerun_permission_held");
                    DefinitionOfDoneConfiguration configuration = await _DefinitionOfDoneGate.DescribeAsync(mission, token).ConfigureAwait(false);
                    if (!configuration.Enabled || !configuration.VerifyDeclaredConsumers || !configuration.RunConsumerTests)
                    throw new InvalidOperationException("definition_of_done_rerun_verification_disabled");
                    DateTime started = DateTime.UtcNow;
                    DefinitionOfDoneEvaluationRecord evaluation;
                    try
                    {
                        DefinitionOfDoneResult result = await _DefinitionOfDoneGate.EvaluateAsync(mission, dock, token, originalBase, explicitOriginalBaseVerification: true).ConfigureAwait(false);
                        string? afterHead = await _Git.GetHeadCommitHashAsync(dock.WorktreePath, token).ConfigureAwait(false);
                        bool afterDirty = await _Git.HasUncommittedTrackedChangesAsync(dock.WorktreePath, token).ConfigureAwait(false);
                        if (afterHead != mission.CommitHash || afterDirty)
                        {
                            result.Passed = false; result.FailureClass = DefinitionOfDoneFailureClassEnum.Infra;
                            result.CommandLabel = "operator-rerun-source-binding"; result.ExitCode = -1;
                            result.UncommittedTrackedChanges |= afterDirty;
                            const string mismatch = "definition_of_done_rerun_source_changed_during_verification";
                            result.OutputTail = (result.OutputTail ?? String.Empty) + Environment.NewLine + mismatch;
                            result.GateCommandOutput = (result.GateCommandOutput ?? String.Empty) + Environment.NewLine + mismatch;
                        }
                        evaluation = DefinitionOfDoneEvaluationRecord.FromResult(result, started);
                        await PersistDefinitionOfDoneOutputCaptureAsync(mission, result, evaluation, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    { evaluation = DefinitionOfDoneEvaluationRecord.Cancelled(started, "operator_rerun_cancelled"); }
                    catch (Exception ex)
                    { evaluation = DefinitionOfDoneEvaluationRecord.EvaluationError(started, ex.GetType().Name); }
                    evaluation.DockId = dock.Id; evaluation.CommitHash = mission.CommitHash;
                    evaluation.RecoveryAttempts = mission.RecoveryAttempts;
                    ArmadaEvent completed = new ArmadaEvent("mission.definition_of_done_operator_rerun", "Operator gate-only evaluation: " + evaluation.Outcome)
                    { EntityType = "mission", EntityId = missionId, MissionId = missionId, VesselId = mission.VesselId, VoyageId = mission.VoyageId };
                    EventOwnerScope.ApplyFromMission(completed, mission);
                    MissionDefinitionOfDoneRerunReceipt receipt = new MissionDefinitionOfDoneRerunReceipt
                    { RequestId = completed.Id, OperatorId = caller.UserId!, Request = request, Evaluation = evaluation };
                    completed.Payload = JsonSerializer.Serialize(receipt);
                    // One supported event insert atomically binds request, identity and completed result. No queued work
                    // or mission write exists to orphan on failure; this path is never scheduled by health-loop retries.
                    await _Database.Events.CreateAsync(completed, CancellationToken.None).ConfigureAwait(false);
                    return receipt;
                }
            }
        }

        private sealed class OperatorRerunDockLease : IDisposable
        {
            private readonly string _DockId;
            public OperatorRerunDockLease(string dockId) { _DockId = dockId; DockLeaseRegistry.Acquire(dockId); }
            public void Dispose() => DockLeaseRegistry.Release(_DockId);
        }
    }
}
