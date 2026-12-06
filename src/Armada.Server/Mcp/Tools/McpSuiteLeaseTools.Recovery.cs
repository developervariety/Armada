namespace Armada.Server.Mcp.Tools
{
    using System.Text.Json;
    using Armada.Core.Database;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Runtimes.Tools;

    public static partial class McpSuiteLeaseTools
    {
        private static readonly KeyedAsyncLock _RecoveryWrites = new(StringComparer.Ordinal);

        private static async Task<object> RecoverManagedCommandAsync(DatabaseDriver database, AuthContext caller,
            SuiteLeaseArgs request, CancellationToken token)
        {
            if (!caller.IsAuthenticated || !caller.IsAdmin || String.IsNullOrWhiteSpace(caller.UserId)
                || !String.IsNullOrWhiteSpace(caller.MissionId) || AskToolPolicy.HasScope(caller))
                return Failure("global_operator_required", "Recovery requires a global operator without mission or Ask scope.");
            string id = request.QuarantineId ?? String.Empty;
            if (id.Length != 32 || id.Any(c => !Uri.IsHexDigit(c)))
                return Failure("quarantine_id_required", "Provide the exact reported quarantine identity.");
            using (IDisposable recovery = await _RecoveryWrites.AcquireAsync(id, token).ConfigureAwait(false))
            {
                if (!ManagedCommandAdmission.TryReadRecoveryOwner(id, database, out IManagedCommandLeasePermit? owner,
                    out bool released, out string? releaseProof))
                    return Failure("quarantine_owner_unavailable", "No local quarantine with a trusted permit from this database is available.");
                try
                {
                    ArmadaEvent? grant = await database.Events.ReadAsync(owner!.GrantEventId, token).ConfigureAwait(false);
                    GrantOwnerWire? binding = grant == null ? null : JsonSerializer.Deserialize<GrantOwnerWire>(grant.Payload ?? "{}");
                    if (grant == null || grant.EventType != "captain.suite_command_grant" || grant.MissionId != owner.MissionId
                        || grant.TenantId != owner.TenantId || grant.UserId != owner.UserId || binding == null
                        || binding.MissionId != owner.MissionId || binding.TenantId != owner.TenantId || binding.UserId != owner.UserId
                        || binding.HostGrantId != owner.HostGrantId || binding.LaunchId != owner.LaunchId
                        || binding.SourceCommit != owner.SourceCommit || binding.VesselId != owner.VesselId
                        || binding.DockId != owner.DockId || binding.CaptainId != owner.CaptainId)
                        return Failure("quarantine_owner_unproven", "Supported grant evidence does not match the actual quarantined permit.");
                }
                catch (Exception) when (!token.IsCancellationRequested)
                { return Failure("quarantine_owner_unavailable", "Supported grant evidence could not be verified."); }

                string requestEvent;
                try { requestEvent = await AuditRecoveryAsync(database, owner!, caller, id, "requested", releaseProof, null, token).ConfigureAwait(false); }
                catch (Exception) when (!token.IsCancellationRequested)
                { return Failure("recovery_audit_unavailable", "No proof or release ran because the bound request could not be audited."); }
                if (!released)
                {
                    token.ThrowIfCancellationRequested();
                    if (!ManagedCommandAdmission.InspectRecovery(id, database, out string refusal))
                        return await RefusedRecoveryAsync(database, owner!, caller, id, requestEvent, refusal).ConfigureAwait(false);
                    string proofEvent;
                    try { proofEvent = await AuditRecoveryAsync(database, owner!, caller, id, "proof", requestEvent,
                        "original_parent_stopped; marked_descendants=0; unreadable_processes=0; sweep_error=false", token).ConfigureAwait(false); }
                    catch (Exception) when (!token.IsCancellationRequested)
                    { return Failure("recovery_proof_audit_unavailable", "Fresh proof did not release the pin because its bound evidence could not be stored."); }
                    token.ThrowIfCancellationRequested();
                    // A second fresh proof closes the audit interval; it can still refuse without releasing anything.
                    if (!ManagedCommandAdmission.RecoverForOperator(id, database, proofEvent, out refusal))
                        return await RefusedRecoveryAsync(database, owner!, caller, id, requestEvent, refusal).ConfigureAwait(false);
                    releaseProof = proofEvent;
                }
                if (releaseProof == null)
                    return Failure("recovery_release_proof_missing", "The released permit has no supported operator proof binding.");
                try
                {
                    ArmadaEvent? proof = await database.Events.ReadAsync(releaseProof, CancellationToken.None).ConfigureAwait(false);
                    RecoveryProofWire? proofOwner = proof == null ? null : JsonSerializer.Deserialize<RecoveryProofWire>(proof.Payload ?? "{}");
                    if (proof == null || proof.EventType != "captain.suite_command_recovery_proof" || proof.MissionId != owner!.MissionId
                        || proof.TenantId != owner.TenantId || proof.UserId != owner.UserId || proofOwner == null
                        || proofOwner.QuarantineId != id || proofOwner.GrantEventId != owner.GrantEventId
                        || proofOwner.HostGrantId != owner.HostGrantId || proofOwner.LaunchId != owner.LaunchId
                        || proofOwner.SourceCommit != owner.SourceCommit)
                        return Failure("recovery_proof_audit_pending", "The recovered permit retains its identity until its exact supported proof is available.");
                }
                catch
                { return Failure("recovery_proof_audit_pending", "The recovered permit retains its identity until its exact supported proof can be read."); }
                bool terminalCleanup;
                try
                {
                    terminalCleanup = ManagedCommandAdmission.TerminalCleanupRecorded(id, database, owner!.GrantEventId);
                    if (!terminalCleanup)
                    {
                        terminalCleanup = await CaptainSuiteCommandLease.EndExactMissionAsync(database, owner.MissionId, CancellationToken.None,
                            owner.GrantEventId, owner.HostGrantId, owner.LaunchId).ConfigureAwait(false);
                        if (terminalCleanup) ManagedCommandAdmission.TerminalCleanupRecorded(id, database, owner.GrantEventId, record: true);
                    }
                    string completed = await AuditRecoveryAsync(database, owner, caller, id, "completed", releaseProof,
                        terminalCleanup ? "exact_terminal_authority_cleared" : "logical_grant_unchanged_terminal_cleanup_deferred", CancellationToken.None).ConfigureAwait(false);
                    ManagedCommandAdmission.AcknowledgeRecovery(id, database, owner.GrantEventId);
                    return new { Status = "recovered", QuarantineId = id, owner.MissionId, PermitRecovered = true,
                        TerminalAuthorityCleared = terminalCleanup, ActiveCaptainGrantRevoked = false, ProofEventId = releaseProof,
                        AuditEventId = completed, MayRunFullSuite = false };
                }
                catch
                {
                    // The local owner retains its actual release/proof identity for an audited retry. Never release twice.
                    return Failure("recovery_audit_or_terminal_cleanup_pending", "The permit was recovered but its completion audit or exact terminal cleanup must be retried; no execution permission is granted.");
                }
            }
        }

        private static async Task<object> RefusedRecoveryAsync(DatabaseDriver database, IManagedCommandLeasePermit owner,
            AuthContext caller, string id, string requestEvent, string refusal)
        {
            try
            {
                await AuditRecoveryAsync(database, owner, caller, id, "refused", requestEvent, refusal, CancellationToken.None).ConfigureAwait(false);
                return Failure(refusal, "Fresh native cleanup proof refused release; the command pin remains and the logical grant is unchanged.");
            }
            catch { return Failure(refusal, "Fresh native proof refused recovery; the pin is retained and the refusal audit is pending."); }
        }

        private static async Task<string> AuditRecoveryAsync(DatabaseDriver database, IManagedCommandLeasePermit owner,
            AuthContext caller, string id, string outcome, string? priorEvent, string? detail, CancellationToken token)
        {
            ArmadaEvent audit = new("captain.suite_command_recovery_" + outcome, "Managed command recovery " + outcome)
            { MissionId = owner.MissionId, TenantId = owner.TenantId, UserId = owner.UserId, CaptainId = owner.CaptainId,
                VesselId = owner.VesselId, EntityType = "mission", EntityId = owner.MissionId,
                Payload = JsonSerializer.Serialize(new { QuarantineId = id, OperatorId = caller.UserId, OperatorTenantId = caller.TenantId, owner.MissionId,
                    owner.GrantEventId, owner.HostGrantId, owner.LaunchId, owner.SourceCommit, owner.DockId,
                    PriorEventId = priorEvent, Detail = detail }) };
            await database.Events.CreateAsync(audit, token).ConfigureAwait(false);
            ArmadaEvent? readback = await database.Events.ReadAsync(audit.Id, token).ConfigureAwait(false);
            if (readback == null || readback.Payload != audit.Payload || readback.EventType != audit.EventType || readback.MissionId != owner.MissionId
                || readback.TenantId != owner.TenantId || readback.UserId != owner.UserId)
                throw new InvalidOperationException("suite_lease_recovery_audit_readback_failed");
            return audit.Id;
        }

        private sealed class RecoveryProofWire
        {
            public string? QuarantineId { get; set; }
            public string? GrantEventId { get; set; }
            public string? HostGrantId { get; set; }
            public string? LaunchId { get; set; }
            public string? SourceCommit { get; set; }
        }

        private sealed class GrantOwnerWire
        {
            public string? MissionId { get; set; }
            public string? TenantId { get; set; }
            public string? UserId { get; set; }
            public string? VesselId { get; set; }
            public string? DockId { get; set; }
            public string? CaptainId { get; set; }
            public string? HostGrantId { get; set; }
            public string? LaunchId { get; set; }
            public string? SourceCommit { get; set; }
        }
    }
}
