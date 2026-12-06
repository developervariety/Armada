namespace Armada.Test.Unit.Suites.Services
{
    using Microsoft.Data.Sqlite;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Core.Services.Interfaces;
    using Armada.Test.Unit.TestHelpers;

    public partial class AgentLifecycleHandlerTests
    {
        private async Task RunManagedGrantRaceTestsAsync()
        {
            foreach (string mode in new[] { "forgotten-new", "replaced-new", "forgotten-renew", "replaced-renew", "live" })
            {
                await RunTest("Grant storage rechecks the launch after real Git wait: " + mode, async () =>
                {
                    using (TestDatabase db = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        string directory = Path.Combine(Path.GetTempPath(), "armada-grant-race-" + Guid.NewGuid().ToString("N"));
                        Directory.CreateDirectory(directory);
                        Func<long?> reader = HostWideCommandLock.MemoryReader;
                        int floor = HostWideCommandLock.MemoryFloorMb;
                        string? missionId = null;
                        try
                        {
                            HostWideCommandLock.SetMemoryReader(() => null); HostWideCommandLock.SetMemoryFloorMb(0);
                            Vessel vessel = await db.Driver.Vessels.CreateAsync(new Vessel("grant-race", "https://example.invalid/grant-race.git")).ConfigureAwait(false);
                            Captain captain = await db.Driver.Captains.CreateAsync(new Captain("grant-race") { State = CaptainStateEnum.Working }).ConfigureAwait(false);
                            Dock dock = await db.Driver.Docks.CreateAsync(new Dock(vessel.Id) { CaptainId = captain.Id, WorktreePath = directory }).ConfigureAwait(false);
                            Mission mission = await db.Driver.Missions.CreateAsync(new Mission("grant race") { VesselId = vessel.Id, CaptainId = captain.Id,
                                DockId = dock.Id, Status = MissionStatusEnum.InProgress, StartedUtc = DateTime.UtcNow, ProcessId = 88110129 }).ConfigureAwait(false);
                            missionId = mission.Id;
                            captain.ProcessId = mission.ProcessId; captain.CurrentMissionId = mission.Id; captain.CurrentDockId = dock.Id;
                            await db.Driver.Captains.UpdateAsync(captain).ConfigureAwait(false);
                            CaptainSuiteCommandLaunch.PreparedLaunch prepared = CaptainSuiteCommandLaunch.Prepare(db.Driver, mission, captain, dock);
                            await CaptainSuiteCommandLaunch.CommitAsync(db.Driver, mission.Id, mission.ProcessId.Value).ConfigureAwait(false);
                            using (IDisposable physical = await CaptainSuiteLeaseRegistry.AcquireAsync(mission.Id, vessel.Id, CancellationToken.None)
                                .WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false))
                            {
                                if (mode.EndsWith("renew", StringComparison.Ordinal))
                                    await CaptainSuiteCommandLease.PersistGrantAsync(db.Driver, mission, new StubGitService { HeadCommitHashResult = new string('a', 40) }).ConfigureAwait(false);
                                BlockingGrantGit git = new();
                                Task<string> storage = CaptainSuiteCommandLease.PersistGrantAsync(db.Driver, mission, git);
                                await git.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                                if (mode != "live")
                                {
                                    prepared.MarkStopped();
                                    if (mode.StartsWith("forgotten", StringComparison.Ordinal)) CaptainSuiteCommandLaunch.ForgetStopped(db.Driver, mission.Id, prepared.Id);
                                    else CaptainSuiteCommandLaunch.Prepare(db.Driver, mission, captain, dock);
                                }
                                git.Release.TrySetResult(new string('a', 40));
                                bool refused = false;
                                try { await storage.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
                                catch (InvalidOperationException ex) { refused = ex.Message == "suite_lease_released"; }
                                if (mode == "live")
                                {
                                    AssertFalse(refused); AssertTrue(CaptainSuiteLeaseRegistry.IsGranted(mission.Id));
                                    AssertNotNull(await db.Driver.CoordinationLeases.ReadAsync(CaptainSuiteCommandLease.Resource(mission.Id)).ConfigureAwait(false));
                                }
                                else
                                {
                                    AssertTrue(refused, "A grant written for a missing or replaced committed launch cannot report permission.");
                                    AssertFalse(CaptainSuiteLeaseRegistry.IsGranted(mission.Id));
                                    AssertNull(await db.Driver.CoordinationLeases.ReadAsync(CaptainSuiteCommandLease.Resource(mission.Id)).ConfigureAwait(false),
                                        "The just-written exact durable grant must not strand the next attempt.");
                                }
                            }
                        }
                        finally
                        {
                            if (missionId != null)
                            {
                                CaptainSuiteLeaseRegistry.ReleaseForMission(missionId);
                                await CaptainSuiteCommandLease.ReleaseAsync(db.Driver, missionId).ConfigureAwait(false);
                                CaptainSuiteCommandLaunch.Fail(db.Driver, missionId);
                            }
                            HostWideCommandLock.SetMemoryReader(reader); HostWideCommandLock.SetMemoryFloorMb(floor);
                            Directory.Delete(directory, true);
                        }
                    }
                });
            }
        }

        private static async Task SetLeaseDeleteFailureAsync(TestDatabase db, bool fail)
        {
            using (SqliteConnection connection = new(db.ConnectionString))
            {
                await connection.OpenAsync().ConfigureAwait(false);
                using (SqliteCommand command = connection.CreateCommand())
                {
                    command.CommandText = "DROP TRIGGER IF EXISTS fixture_lease_delete_failure;";
                    await command.ExecuteNonQueryAsync().ConfigureAwait(false);
                    if (!fail) return;
                    command.CommandText = "CREATE TRIGGER fixture_lease_delete_failure BEFORE DELETE ON coordination_leases WHEN OLD.name LIKE 'captain-suite-command:%' BEGIN SELECT RAISE(ABORT,'owned fixture lease delete refusal'); END;";
                    await command.ExecuteNonQueryAsync().ConfigureAwait(false);
                }
            }
        }

        private sealed class BlockingGrantGit : StubGitService, IGitService
        {
            internal readonly TaskCompletionSource<bool> Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal readonly TaskCompletionSource<string?> Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            /// <inheritdoc />
            public new Task<string?> GetHeadCommitHashAsync(string worktreePath, CancellationToken token = default)
            {
                Entered.TrySetResult(true);
                return Release.Task.WaitAsync(token);
            }
        }
    }
}
