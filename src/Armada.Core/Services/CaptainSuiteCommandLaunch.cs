namespace Armada.Core.Services
{
    using System.Runtime.CompilerServices;
    using System.Text.Json;
    using Armada.Core.Database;
    using Armada.Core.Enums;
    using Armada.Core.Models;

    /// <summary>Commit fence for opt-in local managed launches. Preparation is never execution authority.</summary>
    public static class CaptainSuiteCommandLaunch
    {
        private static readonly ConditionalWeakTable<DatabaseDriver, Dictionary<string, PreparedLaunch>> Launches = new();
        private static readonly ConditionalWeakTable<DatabaseDriver, Dictionary<string, PreparedLaunch>> StoppedLaunches = new();

        /// <summary>One immutable prepared identity and its provider-persisted assignment completion.</summary>
        public sealed class PreparedLaunch
        {
            internal readonly TaskCompletionSource<Mission> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal string CaptainId = String.Empty;
            internal string DockId = String.Empty;
            internal string? TenantId;
            internal string? UserId;
            internal string Generation = String.Empty;
            internal bool Stopped;
            internal DatabaseDriver Database = null!;
            internal string MissionId = String.Empty;
            internal string? GrantGeneration;
            /// <summary>Called only by the actual managed loop after process registration and tool execution have ended.</summary>
            public void MarkStopped()
            {
                Volatile.Write(ref Stopped, true);
                if (!Completion.Task.IsCompletedSuccessfully) return;
                Dictionary<string, PreparedLaunch> stopped = StoppedLaunches.GetOrCreateValue(Database);
                lock (stopped) stopped[Id] = this;
            }
            /// <summary>Await exact post-loop cleanup; a stopped old launch never grants authority over a replacement.</summary>
            public async Task CompleteStopAsync()
            {
                MarkStopped();
                if (!Completion.Task.IsCompletedSuccessfully) return;
                if (GrantGeneration != null) CaptainSuiteLeaseRegistry.CaptureRelease(MissionId, GrantGeneration)();
                await CaptainSuiteCommandLease.CleanupStoppedProcessAsync(Database, MissionId,
                    Completion.Task.Result.ProcessId, CancellationToken.None).ConfigureAwait(false);
            }
            /// <summary>Dedicated supported event identity, not a timestamp or credential.</summary>
            public string Id { get; } = "evt_managed_" + Guid.NewGuid().ToString("N");
            /// <summary>Wait before any model, MCP connection or managed tool can execute.</summary>
            public Task<Mission> WaitAsync(CancellationToken token) => Completion.Task.WaitAsync(TimeSpan.FromSeconds(30), token);
        }

        /// <summary>Prepare a new local launch and revoke the preceding local launch token.</summary>
        public static PreparedLaunch Prepare(DatabaseDriver database, Mission mission, Captain captain, Dock dock)
        {
            Dictionary<string, PreparedLaunch> launches = Launches.GetOrCreateValue(database);
            lock (launches)
            {
                if (launches.TryGetValue(mission.Id, out PreparedLaunch? previous))
                    previous.Completion.TrySetException(new InvalidOperationException("suite_lease_launch_replaced"));
                PreparedLaunch prepared = new() { Database = database, MissionId = mission.Id, CaptainId = captain.Id, DockId = dock.Id, TenantId = mission.TenantId,
                    UserId = mission.UserId, Generation = MissionExecutionBoundary.GenerationOf(mission) };
                launches[mission.Id] = prepared;
                return prepared;
            }
        }

        /// <summary>Confirm the actual assignment only after its write succeeds, using exact provider-read values.</summary>
        public static async Task CommitAsync(DatabaseDriver database, string missionId, int processId, CancellationToken token = default)
        {
            Dictionary<string, PreparedLaunch> launches = Launches.GetOrCreateValue(database);
            PreparedLaunch? prepared;
            lock (launches) { if (!launches.TryGetValue(missionId, out prepared)) return; }
            try
            {
                Mission? stored = await database.Missions.ReadAsync(missionId, token).ConfigureAwait(false);
                if (stored == null || stored.Status != MissionStatusEnum.InProgress || stored.ProcessId != processId
                    || stored.CaptainId != prepared.CaptainId || stored.DockId != prepared.DockId || !stored.StartedUtc.HasValue
                    || stored.TenantId != prepared.TenantId || stored.UserId != prepared.UserId
                    || MissionExecutionBoundary.GenerationOf(stored) != prepared.Generation)
                    throw new InvalidOperationException("suite_lease_assignment_commit_mismatch");
                Captain? captain = await database.Captains.ReadAsync(prepared.CaptainId, token).ConfigureAwait(false);
                if (captain == null || captain.CurrentMissionId != stored.Id || captain.CurrentDockId != stored.DockId
                    || captain.ProcessId != processId || captain.State != CaptainStateEnum.Working)
                    throw new InvalidOperationException("suite_lease_assignment_commit_mismatch");
                ArmadaEvent receipt = new("captain.managed_launch_committed", "Managed launch assignment committed")
                { Id = prepared.Id, MissionId = stored.Id, CaptainId = stored.CaptainId, TenantId = stored.TenantId,
                    UserId = stored.UserId, VesselId = stored.VesselId, EntityType = "mission", EntityId = stored.Id,
                    Payload = JsonSerializer.Serialize(new { LaunchId = prepared.Id, stored.DockId, stored.ProcessId,
                        stored.ProcessStartedUtc, stored.StartedUtc, Generation = prepared.Generation }) };
                await database.Events.CreateAsync(receipt, token).ConfigureAwait(false);
                lock (launches)
                {
                    if (!launches.TryGetValue(missionId, out PreparedLaunch? current) || !ReferenceEquals(current, prepared))
                        throw new InvalidOperationException("suite_lease_launch_replaced");
                    prepared.Completion.TrySetResult(stored);
                }
            }
            catch (Exception ex)
            {
                prepared.Completion.TrySetException(ex);
                lock (launches)
                    if (launches.TryGetValue(missionId, out PreparedLaunch? current) && ReferenceEquals(current, prepared)) launches.Remove(missionId);
                throw;
            }
        }

        /// <summary>Reject a superseded launch even if captain, dock or timestamp happens to match.</summary>
        public static bool IsCurrent(DatabaseDriver database, string missionId, PreparedLaunch prepared)
        {
            Dictionary<string, PreparedLaunch> launches = Launches.GetOrCreateValue(database);
            lock (launches) return launches.TryGetValue(missionId, out PreparedLaunch? current) && ReferenceEquals(current, prepared)
                && !Volatile.Read(ref prepared.Stopped);
        }

        /// <summary>Read the local committed identity only when the exact stored launch still matches. No credential authority is granted.</summary>
        public static string? GetCommittedId(DatabaseDriver database, Mission mission)
        {
            Dictionary<string, PreparedLaunch> launches = Launches.GetOrCreateValue(database);
            lock (launches)
            {
                if (!launches.TryGetValue(mission.Id, out PreparedLaunch? prepared) || !prepared.Completion.Task.IsCompletedSuccessfully) return null;
                Mission committed = prepared.Completion.Task.Result;
                return mission.CaptainId == committed.CaptainId && mission.DockId == committed.DockId
                    && mission.TenantId == committed.TenantId && mission.UserId == committed.UserId
                    && mission.ProcessId == committed.ProcessId && mission.ProcessStartedUtc == committed.ProcessStartedUtc
                    && mission.StartedUtc == committed.StartedUtc && MissionExecutionBoundary.GenerationOf(mission) == prepared.Generation
                    ? prepared.Id : null;
            }
        }

        /// <summary>Prove this exact locally committed loop completed; missing local state never proves a prior process died.</summary>
        public static bool IsKnownStopped(DatabaseDriver database, string missionId, string? launchId, int? processId) =>
            ReadStopped(database, missionId, launchId, processId) != null;

        internal static Mission? ReadStopped(DatabaseDriver database, string missionId, string? launchId, int? processId)
        {
            if (launchId == null) return null;
            Dictionary<string, PreparedLaunch> current = Launches.GetOrCreateValue(database);
            lock (current)
                if (current.TryGetValue(missionId, out PreparedLaunch? live) && live.Id == launchId
                    && live.Completion.Task.IsCompletedSuccessfully && live.Completion.Task.Result.ProcessId == processId
                    && Volatile.Read(ref live.Stopped)) return live.Completion.Task.Result;
            Dictionary<string, PreparedLaunch> stopped = StoppedLaunches.GetOrCreateValue(database);
            lock (stopped)
                return stopped.TryGetValue(launchId, out PreparedLaunch? prepared) && prepared.MissionId == missionId
                    && prepared.Completion.Task.IsCompletedSuccessfully && prepared.Completion.Task.Result.ProcessId == processId
                    && Volatile.Read(ref prepared.Stopped) ? prepared.Completion.Task.Result : null;
        }

        internal static bool RecordGrant(DatabaseDriver database, string missionId, string? launchId, string generation)
        {
            Dictionary<string, PreparedLaunch> launches = Launches.GetOrCreateValue(database);
            lock (launches)
            {
                if (launchId == null) return false;
                if (!launches.TryGetValue(missionId, out PreparedLaunch? prepared) || prepared.Id != launchId) return true;
                prepared.GrantGeneration = generation;
                return Volatile.Read(ref prepared.Stopped);
            }
        }

        internal static void RetireStoppedGrant(DatabaseDriver database, string missionId, string launchId, bool retainCurrent)
        {
            if (!retainCurrent) { ForgetStopped(database, missionId, launchId); return; }
            // Keep the current stopped tombstone until the mission outcome settles; it denies late old MCP calls.
            Dictionary<string, PreparedLaunch> stopped = StoppedLaunches.GetOrCreateValue(database);
            lock (stopped) stopped.Remove(launchId);
        }

        /// <summary>Remove only a locally proven stopped launch; a late cleanup cannot remove its replacement.</summary>
        public static bool ForgetStopped(DatabaseDriver database, string missionId, string? expectedLaunchId = null)
        {
            bool removed = false;
            Dictionary<string, PreparedLaunch> launches = Launches.GetOrCreateValue(database);
            Dictionary<string, PreparedLaunch> stopped = StoppedLaunches.GetOrCreateValue(database);
            lock (launches)
            {
                if (launches.TryGetValue(missionId, out PreparedLaunch? prepared) && Volatile.Read(ref prepared.Stopped)
                    && (expectedLaunchId == null || prepared.Id == expectedLaunchId))
                { launches.Remove(missionId); expectedLaunchId = prepared.Id; removed = true; }
            }
            if (expectedLaunchId != null)
                lock (stopped)
                    if (stopped.TryGetValue(expectedLaunchId, out PreparedLaunch? old) && old.MissionId == missionId)
                    { stopped.Remove(expectedLaunchId); removed = true; }
            return removed;
        }

        /// <summary>End an unsuccessful assignment wait; no model or command is admitted.</summary>
        public static void Fail(DatabaseDriver database, string missionId)
        {
            Dictionary<string, PreparedLaunch> launches = Launches.GetOrCreateValue(database);
            lock (launches)
            {
                if (!launches.Remove(missionId, out PreparedLaunch? current)) return;
                current.Completion.TrySetException(new InvalidOperationException("suite_lease_assignment_not_committed"));
            }
        }
    }
}
