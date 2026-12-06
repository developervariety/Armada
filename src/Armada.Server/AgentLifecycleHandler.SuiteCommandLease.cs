namespace Armada.Server
{
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Runtimes;
    using Armada.Runtimes.Interfaces;
    using Armada.Runtimes.Tools;
    using Armada.Core.Enums;

    public partial class AgentLifecycleHandler
    {
        private void ConfigureSuiteCommandLease(IAgentRuntime runtime, Captain captain, Mission mission, Dock dock, bool harbor)
        {
            if (!_Settings.RequireManagedCaptainCommandLease) return;
            if (harbor || dock.HostCheckout != null || runtime is not ApiAgentRuntime managed)
                throw new InvalidOperationException("suite_lease_runtime_boundary_unsupported: enforcement requires the local managed API command tool; native CLI shells and Harbor are not intercepted");
            CaptainSuiteCommandLaunch.PreparedLaunch prepared = CaptainSuiteCommandLaunch.Prepare(_Database, mission, captain, dock);
            managed.BeforeRunAsync = async token =>
            {
                await prepared.WaitAsync(token).ConfigureAwait(false);
                if (!CaptainSuiteCommandLaunch.IsCurrent(_Database, mission.Id, prepared))
                    throw new InvalidOperationException("suite_lease_launch_replaced");
            };
            managed.AfterRun = prepared.MarkStopped;
            managed.AfterRunAsync = prepared.CompleteStopAsync;
            managed.RequireCommandLease = true;
            managed.AdmitCommandAsync = async (command, directory, seconds, token) =>
            {
                // Exact operator-owned profile builds are the only shell exception. No regex or model
                // assertion can turn an arbitrary script/focused test into an ordinary build.
                Mission committed = await prepared.WaitAsync(token).ConfigureAwait(false);
                if (!CaptainSuiteCommandLaunch.IsCurrent(_Database, mission.Id, prepared))
                    throw new InvalidOperationException("suite_lease_launch_replaced");
                Mission? current = await _Database.Missions.ReadAsync(mission.Id, token).ConfigureAwait(false);
                if (current == null || current.CaptainId != captain.Id || current.StartedUtc != committed.StartedUtc
                    || current.ProcessId != committed.ProcessId || current.ProcessStartedUtc != committed.ProcessStartedUtc
                    || current.DockId != dock.Id || current.Status != MissionStatusEnum.InProgress)
                    throw new InvalidOperationException("suite_lease_wrong_owner_or_launch");
                if (CaptainSuiteLeaseRegistry.IsCommandQuarantined(current.Id))
                    throw new InvalidOperationException("suite_lease_cleanup_quarantined");
                Dock? currentDock = await _Database.Docks.ReadAsync(dock.Id, token).ConfigureAwait(false);
                if (currentDock == null || currentDock.HostCheckout != null || currentDock.TenantId != current.TenantId
                    || currentDock.UserId != current.UserId || currentDock.VesselId != current.VesselId
                    || currentDock.CaptainId != captain.Id || String.IsNullOrEmpty(currentDock.WorktreePath)
                    || Path.GetFullPath(currentDock.WorktreePath) != Path.GetFullPath(dock.WorktreePath!)
                    || !Directory.Exists(currentDock.WorktreePath))
                    throw new InvalidOperationException("suite_lease_wrong_resource");
                Vessel? vessel = String.IsNullOrEmpty(current.VesselId) ? null
                    : await _Database.Vessels.ReadAsync(current.VesselId!, token).ConfigureAwait(false);
                if (vessel != null)
                {
                    WorkflowProfile? profile = await new WorkflowProfileService(_Database, _Logging).ResolveForVesselAsync(
                        AuthContext.Authenticated(current.TenantId!, current.UserId!, false, false, "Mission"), vessel, token: token).ConfigureAwait(false);
                    if (!String.IsNullOrEmpty(profile?.BuildCommand) && command == profile.BuildCommand
                        && Path.GetFullPath(directory) == Path.GetFullPath(dock.WorktreePath!))
                        return new OrdinaryBuildPermit(profile.EnvironmentVariables);
                }
                return await CaptainSuiteCommandLease.AdmitAsync(_Database, new GitService(_Logging, database: _Database),
                    mission.Id, captain.Id, committed.StartedUtc, directory, seconds, token).ConfigureAwait(false);
            };
        }

        private sealed class OrdinaryBuildPermit : ITrustedCommandEnvironment
        {
            public IReadOnlyDictionary<string, string> Environment { get; }
            public OrdinaryBuildPermit(Dictionary<string, string> environment)
            { Environment = new Dictionary<string, string>(environment, StringComparer.Ordinal); }
            public void Dispose() { }
        }
    }
}
