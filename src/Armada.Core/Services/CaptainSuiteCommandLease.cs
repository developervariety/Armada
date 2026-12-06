namespace Armada.Core.Services
{
    using System.Text.Json;
    using Armada.Core.Database;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services.Interfaces;

    /// <summary>Durable source-bound evidence plus a live granted host slot; neither alone authorizes execution.</summary>
    public static class CaptainSuiteCommandLease
    {
        /// <summary>Durable coordination resource for one mission's command grant.</summary>
        public static string Resource(string missionId) => "captain-suite-command:" + missionId;

        private static readonly KeyedAsyncLock GrantWrites = new(StringComparer.Ordinal);

        private sealed class Binding
        {
            public Binding() { }
            public string MissionId { get; set; } = String.Empty;
            public string HostGrantId { get; set; } = String.Empty;
            public string? TenantId { get; set; }
            public string? UserId { get; set; }
            public string? VesselId { get; set; }
            public string? CaptainId { get; set; }
            public string? DockId { get; set; }
            public DateTime? StartedUtc { get; set; }
            public int? ProcessId { get; set; }
            public DateTime? ProcessStartedUtc { get; set; }
            public string SourceCommit { get; set; } = String.Empty;
            public string? LaunchId { get; set; }
        }

        /// <summary>Record a source-bound grant only after the existing host/profile slot was actually granted.</summary>
        public static async Task<string> PersistGrantAsync(DatabaseDriver database, Mission mission, IGitService git,
            CancellationToken token = default)
        {
            using (IDisposable write = await GrantWrites.AcquireAsync(mission.Id, token).ConfigureAwait(false))
            {
                Mission? persisted = await database.Missions.ReadAsync(mission.Id, token).ConfigureAwait(false);
                if (persisted == null || persisted.Status != MissionStatusEnum.InProgress)
                    throw new InvalidOperationException("suite_lease_wrong_owner_or_launch");
                mission = persisted;
                string? launchId = CaptainSuiteCommandLaunch.GetCommittedId(database, mission);
                if (launchId != null && CaptainSuiteCommandLaunch.IsKnownStopped(database, mission.Id, launchId, mission.ProcessId))
                    throw new InvalidOperationException("suite_lease_wrong_owner_or_launch");
                if (!CaptainSuiteLeaseRegistry.IsGranted(mission.Id))
                    throw new InvalidOperationException(CaptainSuiteLeaseRegistry.IsWaiting(mission.Id) ? "suite_lease_queued" : "suite_lease_not_granted");
                string generation = CaptainSuiteLeaseRegistry.GrantedGeneration(mission.Id)
                    ?? throw new InvalidOperationException("suite_lease_not_granted");
                Dock dock = await ReadDockAsync(database, mission, token).ConfigureAwait(false);
                string? head;
                try { head = await git.GetHeadCommitHashAsync(dock.WorktreePath!, token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception) { throw new InvalidOperationException("suite_lease_source_unavailable"); }
                if (!MissionStageStartCommitResolver.IsFullCommitId(head))
                    throw new InvalidOperationException("suite_lease_source_unavailable");
                CoordinationLease? existing = await database.CoordinationLeases.ReadAsync(Resource(mission.Id), token).ConfigureAwait(false);
                if (existing != null)
                {
                    Binding prior = await ReadBindingAsync(database, existing, token).ConfigureAwait(false);
                    if (prior.HostGrantId != generation || !Matches(prior, mission)
                        || prior.LaunchId != launchId)
                        throw new InvalidOperationException("suite_lease_prior_owner_unverified_release_required");
                    if (prior.SourceCommit != head)
                        throw new InvalidOperationException("suite_lease_source_changed_release_required");
                    if (!await database.CoordinationLeases.TryRenewAsync(Resource(mission.Id), existing.Holder,
                        TimeSpan.FromSeconds(3630), token).ConfigureAwait(false))
                        throw new InvalidOperationException("suite_lease_missing_or_expired");
                    if (CaptainSuiteLeaseRegistry.GrantedGeneration(mission.Id) != generation)
                        throw new InvalidOperationException("suite_lease_released");
                    CaptainSuiteLeaseRegistry.RememberDurableGrant(mission.Id, generation);
                    if (CaptainSuiteCommandLaunch.RecordGrant(database, mission.Id, prior.LaunchId, generation))
                    {
                        CaptainSuiteLeaseRegistry.CaptureRelease(mission.Id, generation)();
                        if (!CaptainSuiteLeaseRegistry.HasPinnedCommands(mission.Id))
                        {
                            await database.CoordinationLeases.ReleaseAsync(Resource(mission.Id), existing.Holder, CancellationToken.None).ConfigureAwait(false);
                            CaptainSuiteLeaseRegistry.ForgetReleasedGeneration(mission.Id, generation);
                        }
                        throw new InvalidOperationException("suite_lease_released");
                    }
                    return existing.Holder;
                }
                Binding binding = new Binding { MissionId = mission.Id, HostGrantId = generation, TenantId = mission.TenantId, UserId = mission.UserId,
                    VesselId = mission.VesselId, CaptainId = mission.CaptainId, DockId = dock.Id,
                    StartedUtc = mission.StartedUtc, LaunchId = launchId, ProcessId = mission.ProcessId, ProcessStartedUtc = mission.ProcessStartedUtc, SourceCommit = head! };
                ArmadaEvent evidence = new ArmadaEvent("captain.suite_command_grant", "Source-bound managed command grant evidence")
                { TenantId = mission.TenantId, UserId = mission.UserId, MissionId = mission.Id, CaptainId = mission.CaptainId,
                    VesselId = mission.VesselId, EntityType = "mission", EntityId = mission.Id, Payload = JsonSerializer.Serialize(binding) };
                await database.Events.CreateAsync(evidence, token).ConfigureAwait(false);
                // Evidence is not authority until the CAS resource exists AND the live host slot is still held.
                if (!await database.CoordinationLeases.TryAcquireAsync(Resource(mission.Id), evidence.Id,
                    TimeSpan.FromSeconds(3630), mission.TenantId, token).ConfigureAwait(false))
                    throw new InvalidOperationException("suite_lease_grant_conflict");
                if (CaptainSuiteLeaseRegistry.GrantedGeneration(mission.Id) != generation)
                {
                    await database.CoordinationLeases.ReleaseAsync(Resource(mission.Id), evidence.Id, CancellationToken.None).ConfigureAwait(false);
                    throw new InvalidOperationException("suite_lease_released");
                }
                CaptainSuiteLeaseRegistry.RememberDurableGrant(mission.Id, generation);
                if (CaptainSuiteCommandLaunch.RecordGrant(database, mission.Id, binding.LaunchId, generation))
                {
                    // The loop stopped while grant storage was in flight. Never report execution permission.
                    CaptainSuiteLeaseRegistry.CaptureRelease(mission.Id, generation)();
                    if (!CaptainSuiteLeaseRegistry.HasPinnedCommands(mission.Id))
                    {
                        await database.CoordinationLeases.ReleaseAsync(Resource(mission.Id), evidence.Id, CancellationToken.None).ConfigureAwait(false);
                        CaptainSuiteLeaseRegistry.ForgetReleasedGeneration(mission.Id, generation);
                    }
                    throw new InvalidOperationException("suite_lease_released");
                }
                return evidence.Id;
            }
        }

        /// <summary>Invalidate durable evidence on explicit release; mission termination also revokes its live slot.</summary>
        public static async Task ReleaseAsync(DatabaseDriver database, string missionId, CancellationToken token = default, string? expectedGeneration = null)
        {
            using (IDisposable write = await GrantWrites.AcquireAsync(missionId, token).ConfigureAwait(false))
            {
                CoordinationLease? lease = await database.CoordinationLeases.ReadAsync(Resource(missionId), token).ConfigureAwait(false);
                if (lease != null)
                {
                    Binding binding = await ReadBindingAsync(database, lease, token).ConfigureAwait(false);
                    if (CaptainSuiteLeaseRegistry.HasPinnedCommands(missionId))
                        throw new InvalidOperationException("suite_lease_command_in_flight_release_deferred");
                    if (expectedGeneration != null && binding.HostGrantId != expectedGeneration)
                        throw new InvalidOperationException("suite_lease_prior_owner_unverified_release_required");
                    await database.CoordinationLeases.ReleaseAsync(lease.Name, lease.Holder, token).ConfigureAwait(false);
                    CaptainSuiteLeaseRegistry.ForgetReleasedGeneration(missionId, binding.HostGrantId);
                }
            }
        }

        /// <summary>Release terminal mission authority only while its stored assignment is no longer running.</summary>
        public static Task<bool> EndMissionAsync(DatabaseDriver database, string missionId, CancellationToken token = default) =>
            EndExactMissionAsync(database, missionId, token, null, null, null);

        /// <summary>Clear only the operator-recovered grant and launch, after actual loop stop and zero remaining command pins.</summary>
        public static async Task<bool> EndExactMissionAsync(DatabaseDriver database, string missionId, CancellationToken token,
            string? expectedGrantEventId, string? expectedGeneration, string? expectedLaunchId)
        {
            using (IDisposable write = await GrantWrites.AcquireAsync(missionId, token).ConfigureAwait(false))
            {
                Mission? current = await database.Missions.ReadAsync(missionId, token).ConfigureAwait(false);
                if (current?.Status == MissionStatusEnum.InProgress || current?.Status == MissionStatusEnum.Assigned) return false;
                if (expectedGrantEventId != null && current != null && !MissionStateMachine.IsTerminal(current.Status)
                    && current.Status != MissionStatusEnum.LandingFailed) return false;
                if (CaptainSuiteLeaseRegistry.HasPinnedCommands(missionId)) return false;
                CoordinationLease? lease = await database.CoordinationLeases.ReadAsync(Resource(missionId), token).ConfigureAwait(false);
                if (lease == null)
                    return CaptainSuiteCommandLaunch.ForgetStopped(database, missionId, expectedLaunchId);
                if (lease != null)
                {
                    Binding binding = await ReadBindingAsync(database, lease, token).ConfigureAwait(false);
                    if (expectedGrantEventId != null && (lease.Holder != expectedGrantEventId || binding.HostGrantId != expectedGeneration
                        || binding.LaunchId != expectedLaunchId)) return false;
                    if (CaptainSuiteLeaseRegistry.HasPinnedCommands(missionId)
                        || !CaptainSuiteCommandLaunch.IsKnownStopped(database, missionId, binding.LaunchId, binding.ProcessId)) return false;
                    await database.CoordinationLeases.ReleaseAsync(lease.Name, lease.Holder, token).ConfigureAwait(false);
                    CoordinationLease? remaining = await database.CoordinationLeases.ReadAsync(lease.Name, token).ConfigureAwait(false);
                    if (remaining?.Holder == lease.Holder) throw new InvalidOperationException("suite_lease_terminal_release_unconfirmed");
                    CaptainSuiteCommandLaunch.ForgetStopped(database, missionId, binding.LaunchId);
                    CaptainSuiteLeaseRegistry.ForgetReleasedGeneration(missionId, binding.HostGrantId);
                }
                return true;
            }
        }

        /// <summary>Clean only the exact in-process proven stopped launch, even before a reroute/cancel status write settles.</summary>
        public static async Task<bool> CleanupStoppedProcessAsync(DatabaseDriver database, string missionId, int? processId, CancellationToken token = default)
        {
            if (!processId.HasValue) return false;
            using (IDisposable write = await GrantWrites.AcquireAsync(missionId, token).ConfigureAwait(false))
            {
                CoordinationLease? lease = await database.CoordinationLeases.ReadAsync(Resource(missionId), token).ConfigureAwait(false);
                if (lease == null) return false;
                Binding binding = await ReadBindingAsync(database, lease, token).ConfigureAwait(false);
                Mission? stopped = CaptainSuiteCommandLaunch.ReadStopped(database, missionId, binding.LaunchId, processId);
                if (binding.ProcessId != processId || stopped == null || !Matches(binding, stopped)) return false;
                CaptainSuiteLeaseRegistry.CaptureRelease(missionId, binding.HostGrantId)();
                if (CaptainSuiteLeaseRegistry.HasPinnedCommands(missionId)) return false;
                await database.CoordinationLeases.ReleaseAsync(lease.Name, lease.Holder, token).ConfigureAwait(false);
                if ((await database.CoordinationLeases.ReadAsync(lease.Name, token).ConfigureAwait(false))?.Holder == lease.Holder)
                    throw new InvalidOperationException("suite_lease_stopped_release_unconfirmed");
                CaptainSuiteLeaseRegistry.ForgetReleasedGeneration(missionId, binding.HostGrantId);
                Mission? current = await database.Missions.ReadAsync(missionId, token).ConfigureAwait(false);
                bool retainCurrent = current?.ProcessId == processId && (current.Status == MissionStatusEnum.InProgress
                    || current.Status == MissionStatusEnum.Assigned || current.Status == MissionStatusEnum.Testing || current.Status == MissionStatusEnum.Review);
                CaptainSuiteCommandLaunch.RetireStoppedGrant(database, missionId, binding.LaunchId!, retainCurrent);
                return true;
            }
        }

        /// <summary>Validate the exact native launch, source, owner, resource and expiry, then pin its physical slot.</summary>
        public static async Task<IDisposable> AdmitAsync(DatabaseDriver database, IGitService git, string missionId,
            string captainId, DateTime? startedUtc, string workingDirectory, int timeoutSeconds, CancellationToken token = default)
        {
            if (!CaptainSuiteLeaseRegistry.IsGranted(missionId))
                throw new InvalidOperationException(CaptainSuiteLeaseRegistry.IsWaiting(missionId) ? "suite_lease_queued" : "suite_lease_not_granted");
            Mission? mission = await database.Missions.ReadAsync(missionId, token).ConfigureAwait(false);
            if (mission == null || mission.CaptainId != captainId || mission.StartedUtc != startedUtc
                || mission.Status != MissionStatusEnum.InProgress)
                throw new InvalidOperationException("suite_lease_wrong_owner_or_launch");
            string? launchId = CaptainSuiteCommandLaunch.GetCommittedId(database, mission);
            if (launchId != null && CaptainSuiteCommandLaunch.IsKnownStopped(database, mission.Id, launchId, mission.ProcessId))
                throw new InvalidOperationException("suite_lease_wrong_owner_or_launch");
            Dock dock = await ReadDockAsync(database, mission, token).ConfigureAwait(false);
            string relative = Path.GetRelativePath(Path.GetFullPath(dock.WorktreePath!), Path.GetFullPath(workingDirectory));
            if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                throw new InvalidOperationException("suite_lease_wrong_resource");
            CoordinationLease? lease = await database.CoordinationLeases.ReadAsync(Resource(missionId), token).ConfigureAwait(false);
            if (lease == null || lease.TenantId != mission.TenantId || lease.ExpiresUtc <= DateTime.UtcNow.AddSeconds(timeoutSeconds))
                throw new InvalidOperationException("suite_lease_missing_or_expired");
            Binding binding = await ReadBindingAsync(database, lease, token).ConfigureAwait(false);
            if (!Matches(binding, mission) || binding.LaunchId != CaptainSuiteCommandLaunch.GetCommittedId(database, mission)) throw new InvalidOperationException("suite_lease_wrong_owner_or_source");
            string? head;
            try { head = await git.GetHeadCommitHashAsync(workingDirectory, token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception) { throw new InvalidOperationException("suite_lease_source_unavailable"); }
            if (head != binding.SourceCommit) throw new InvalidOperationException("suite_lease_source_changed");
            // Release and pin share the grant lock. Once admitted, the physical slot cannot be disposed
            // before the process ends even if a concurrent release revokes every new admission.
            return new CommandPermit(database, binding, lease.Holder, CaptainSuiteLeaseRegistry.PinGranted(missionId, binding.HostGrantId));
        }

        private sealed class CommandPermit : IManagedCommandLeasePermit
        {
            private readonly IDisposable _Pin;
            private readonly object _Sync = new();
            private string? _QuarantineId;
            private bool _Disposed;
            private bool _ReleaseFailed;
            public DatabaseDriver Database { get; }
            public string MissionId { get; }
            public string? TenantId { get; }
            public string? UserId { get; }
            public string? VesselId { get; }
            public string? DockId { get; }
            public string? CaptainId { get; }
            public string HostGrantId { get; }
            public string GrantEventId { get; }
            public string SourceCommit { get; }
            public string? LaunchId { get; }
            internal CommandPermit(DatabaseDriver database, Binding binding, string evidenceId, IDisposable pin)
            {
                Database = database; MissionId = binding.MissionId; TenantId = binding.TenantId; UserId = binding.UserId;
                VesselId = binding.VesselId; DockId = binding.DockId; CaptainId = binding.CaptainId;
                HostGrantId = binding.HostGrantId; GrantEventId = evidenceId; SourceCommit = binding.SourceCommit; LaunchId = binding.LaunchId; _Pin = pin;
            }
            public void Quarantine(string quarantineId)
            {
                lock (_Sync)
                {
                    if (_Disposed) return;
                    _QuarantineId = quarantineId;
                    CaptainSuiteLeaseRegistry.QuarantineCommand(MissionId, HostGrantId, quarantineId);
                }
            }
            public void Dispose()
            {
                lock (_Sync)
                {
                    if (_Disposed) return;
                    if (_ReleaseFailed) throw new InvalidOperationException("suite_lease_command_pin_release_unconfirmed");
                    try { _Pin.Dispose(); }
                    catch { _ReleaseFailed = true; throw new InvalidOperationException("suite_lease_command_pin_release_unconfirmed"); }
                    if (_QuarantineId != null) CaptainSuiteLeaseRegistry.ClearCommandQuarantine(MissionId, HostGrantId, _QuarantineId);
                    _Disposed = true;
                }
            }
        }

        private static bool Matches(Binding binding, Mission mission) => binding.MissionId == mission.Id
            && binding.TenantId == mission.TenantId && binding.UserId == mission.UserId && binding.VesselId == mission.VesselId
            && binding.CaptainId == mission.CaptainId && binding.DockId == mission.DockId && binding.StartedUtc == mission.StartedUtc
            && binding.ProcessId == mission.ProcessId && binding.ProcessStartedUtc == mission.ProcessStartedUtc;

        private static async Task<Binding> ReadBindingAsync(DatabaseDriver database, CoordinationLease lease, CancellationToken token)
        {
            ArmadaEvent? evidence = await database.Events.ReadAsync(lease.Holder, token).ConfigureAwait(false);
            if (evidence?.EventType != "captain.suite_command_grant" || evidence.TenantId != lease.TenantId)
                throw new InvalidOperationException("suite_lease_evidence_unavailable");
            try { return JsonSerializer.Deserialize<Binding>(evidence.Payload ?? "") ?? throw new JsonException(); }
            catch (JsonException) { throw new InvalidOperationException("suite_lease_evidence_invalid"); }
        }

        private static async Task<Dock> ReadDockAsync(DatabaseDriver database, Mission mission, CancellationToken token)
        {
            Dock? dock = String.IsNullOrEmpty(mission.DockId) ? null : await database.Docks.ReadAsync(mission.DockId!, token).ConfigureAwait(false);
            if (dock?.HostCheckout != null) throw new InvalidOperationException("suite_lease_harbor_unsupported");
            if (dock == null || dock.TenantId != mission.TenantId || dock.UserId != mission.UserId || dock.VesselId != mission.VesselId
                || String.IsNullOrEmpty(dock.WorktreePath) || !Directory.Exists(dock.WorktreePath))
                throw new InvalidOperationException("suite_lease_dock_unavailable");
            return dock;
        }
    }
}
