namespace Armada.Test.Unit.Suites.Services
{
    using System.Diagnostics;
    using System.Text.Json;
    using Armada.Core;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Server.Mcp;
    using Armada.Server.Mcp.Tools;
    using Armada.Test.Unit.TestHelpers;

    public sealed partial class CaptainSuiteLeaseTests
    {
        private async Task RunPersistentManagedGrantTestsAsync()
        {
            await RunTest("Unproven real pipe cleanup quarantines the physical suite pin until an explicit clean sweep",
                () => AssertManagedQuarantineAsync(false));
            await RunTest("Unreadable owned process inspection refuses quarantine recovery and a second command",
                () => AssertManagedQuarantineAsync(true));

            await RunTest("Persisted MCP grant failure returns its physical slot and held acquire renews durable expiry", async () =>
            {
                using (TestDatabase db = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    string root = Path.Combine(Path.GetTempPath(), "armada-mcp-grant-" + Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(root);
                    Func<long?> reader = HostWideCommandLock.MemoryReader;
                    int floor = HostWideCommandLock.MemoryFloorMb;
                    string? missionId = null;
                    try
                    {
                        HostWideCommandLock.SetMemoryReader(() => null); HostWideCommandLock.SetMemoryFloorMb(0); HostWideCommandLock.SetVesselSlotCount(1);
                        Vessel vessel = await db.Driver.Vessels.CreateAsync(new Vessel("persisted-mcp-grant", "https://example.invalid/persisted.git")).ConfigureAwait(false);
                        Dock dock = await db.Driver.Docks.CreateAsync(new Dock(vessel.Id) { WorktreePath = root }).ConfigureAwait(false);
                        Mission mission = await db.Driver.Missions.CreateAsync(new Mission("Persisted MCP grant")
                        { VesselId = vessel.Id, DockId = dock.Id, Status = MissionStatusEnum.InProgress, StartedUtc = DateTime.UtcNow }).ConfigureAwait(false);
                        missionId = mission.Id;
                        Func<JsonElement?, Task<object>>? tool = null;
                        McpSuiteLeaseTools.Register((name, _, _, handler) => { if (name == McpSuiteLeaseTools.ToolName) tool = handler; },
                            db.Driver, persistCommandGrant: true);
                        string failed = JsonSerializer.Serialize(await CallAsync(tool!, mission, new { action = "acquire", waitSeconds = 0 }).ConfigureAwait(false));
                        AssertContains("source_unavailable", failed, "A real non-repository Git owner refuses durable grant persistence.");
                        AssertFalse(CaptainSuiteLeaseRegistry.IsGranted(mission.Id), "Persistence failure must return the actual physical slot.");
                        using (CancellationTokenSource nextWait = new(TimeSpan.FromSeconds(5)))
                        using (IDisposable next = await HostWideCommandLock.AcquireAsync("proof-next-owner", "proof next owner", vessel.Id, nextWait.Token)
                            .WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false)) { }
                        await GrantGitAsync(root, "init").ConfigureAwait(false);
                        await GrantGitAsync(root, "-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid", "commit", "--allow-empty", "-m", "fixture").ConfigureAwait(false);
                        string granted = JsonSerializer.Serialize(await CallAsync(tool!, mission, new { action = "acquire", waitSeconds = 0 }).ConfigureAwait(false));
                        AssertContains("granted", granted); AssertTrue(CaptainSuiteLeaseRegistry.IsGranted(mission.Id));
                        CoordinationLease first = (await db.Driver.CoordinationLeases.ReadAsync(CaptainSuiteCommandLease.Resource(mission.Id)).ConfigureAwait(false))!;
                        // Shorten the same valid holder without sleeping, then exercise the actual held MCP path.
                        AssertTrue(await db.Driver.CoordinationLeases.TryRenewAsync(first.Name, first.Holder, TimeSpan.FromSeconds(5)).ConfigureAwait(false));
                        string held = JsonSerializer.Serialize(await CallAsync(tool!, mission, new { action = "acquire", waitSeconds = 0 }).ConfigureAwait(false));
                        AssertContains("held", held);
                        CoordinationLease renewed = (await db.Driver.CoordinationLeases.ReadAsync(first.Name).ConfigureAwait(false))!;
                        AssertEqual(first.Holder, renewed.Holder); AssertTrue(renewed.ExpiresUtc > DateTime.UtcNow.AddSeconds(3600), "Held acquire must renew enough authority for the bounded command.");
                        string oldGeneration = CaptainSuiteLeaseRegistry.GrantedGeneration(mission.Id)!;
                        CaptainSuiteLeaseRegistry.Release(mission.Id);
                        typeof(CaptainSuiteLeaseRegistry).GetMethod("ForgetReleasedGeneration")?.Invoke(null, new object[] { mission.Id, oldGeneration });
                        // New in-memory generation is NOT evidence that an old process/owner died.
                        string stale = JsonSerializer.Serialize(await CallAsync(tool!, mission, new { action = "acquire", waitSeconds = 0 }).ConfigureAwait(false));
                        AssertContains("prior_owner_unverified_release_required", stale); AssertFalse(CaptainSuiteLeaseRegistry.IsGranted(mission.Id));
                        AssertEqual(first.Holder, (await db.Driver.CoordinationLeases.ReadAsync(first.Name).ConfigureAwait(false))!.Holder, "Unknown prior authority must not be silently replaced.");
                        string refusedRelease = JsonSerializer.Serialize(await CallAsync(tool!, mission, new { action = "release" }).ConfigureAwait(false));
                        AssertContains("prior_owner_unverified_release_required", refusedRelease);
                        AssertNotNull(await db.Driver.CoordinationLeases.ReadAsync(first.Name).ConfigureAwait(false));
                        // Trusted fixture operator knows this fixture launched no captain or command. Captain MCP cannot claim that proof.
                        await CaptainSuiteCommandLease.ReleaseAsync(db.Driver, mission.Id).ConfigureAwait(false);
                        AssertTrue(await db.Driver.CoordinationLeases.ReadAsync(first.Name).ConfigureAwait(false) == null);
                        string reacquired = JsonSerializer.Serialize(await CallAsync(tool!, mission, new { action = "acquire", waitSeconds = 0 }).ConfigureAwait(false));
                        AssertContains("granted", reacquired, "Exact explicit release permits the replacement grant.");
                        mission.Status = MissionStatusEnum.Failed;
                        await db.Driver.Missions.UpdateAsync(mission).ConfigureAwait(false);
                        CaptainSuiteLeaseRegistry.ReleaseForMission(mission.Id);
                        Type? owner = typeof(MissionService).Assembly.GetType("Armada.Core.Services.CaptainSuiteCommandLease");
                        System.Reflection.MethodInfo? end = owner?.GetMethod("EndMissionAsync");
                        AssertNotNull(end, "Terminal authority requires supported durable cleanup.");
                        await ((Task)end!.Invoke(null, new object[] { db.Driver, mission.Id, CancellationToken.None })!).ConfigureAwait(false);
                        AssertNotNull(await db.Driver.CoordinationLeases.ReadAsync(first.Name).ConfigureAwait(false), "A terminal label without exact loop-stop proof must not delete unknown authority.");
                    }
                    finally
                    {
                        if (missionId != null) { CaptainSuiteLeaseRegistry.ReleaseForMission(missionId); await CaptainSuiteCommandLease.ReleaseAsync(db.Driver, missionId).ConfigureAwait(false); }
                        RestoreLock(reader, floor); Directory.Delete(root, true);
                    }
                }
            });
        }

        private async Task AssertManagedQuarantineAsync(bool unreadableFixture)
        {
                if (!OperatingSystem.IsLinux()) return;
                string root = Path.Combine(Path.GetTempPath(), "armada-suite-quarantine-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(root);
                string first = "msn_quarantine_" + Guid.NewGuid().ToString("N"), second = "msn_quarantine_next_" + Guid.NewGuid().ToString("N");
                string vessel = "vsl_quarantine_" + Guid.NewGuid().ToString("N");
                Func<long?> reader = HostWideCommandLock.MemoryReader; int floor = HostWideCommandLock.MemoryFloorMb;
                using (CancellationTokenSource stopWaiter = new())
                {
                    object? owner = null; Type? ownerType = null; string? quarantineId = null; Process? child = null;
                    IDisposable? fixturePin = null; bool parentStopped = false;
                    try
                    {
                        HostWideCommandLock.SetMemoryReader(() => null); HostWideCommandLock.SetMemoryFloorMb(0); HostWideCommandLock.SetVesselSlotCount(1);
                        using (IDisposable grant = await CaptainSuiteLeaseRegistry.AcquireAsync(first, vessel, stopWaiter.Token).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false))
                        {
                            fixturePin = CaptainSuiteLeaseRegistry.PinGranted(first);
                            ownerType = typeof(Armada.Runtimes.Tools.RunCommandTool).Assembly.GetType("Armada.Runtimes.Tools.ManagedCommandAdmission");
                            AssertNotNull(ownerType); owner = Activator.CreateInstance(ownerType!, fixturePin)!;
                            quarantineId = (string)ownerType!.GetProperty("Id")!.GetValue(owner)!;
                            ProcessStartInfo start = new("bash") { WorkingDirectory = root };
                            start.ArgumentList.Add("-c");
                            start.ArgumentList.Add(unreadableFixture
                                ? "python3 -c 'import ctypes,os,time; assert ctypes.CDLL(None).prctl(4,0)==0; p=open(\"child.pid\",\"w\"); p.write(str(os.getpid())); p.close(); time.sleep(60)' & while [ ! -s child.pid ]; do if ! kill -0 $! 2>/dev/null; then wait $!; exit $?; fi; done; printf started"
                                : "sleep 60 & echo $! > child.pid; printf started");
                            ownerType.GetMethod("Starting")!.Invoke(owner, new object[] { start });
                            BoundedProcessResult result = await BoundedProcessRunner.RunAsync(new BoundedProcessRequest(start, TimeSpan.FromSeconds(10))
                            { OutputDrainTimeout = TimeSpan.FromMilliseconds(100) }).ConfigureAwait(false);
                            parentStopped = result.ExitCode == 0 && !result.StillRunningAfterKill && result.KillError == null;
                            AssertTrue(result.OutputDrainTimedOut, "The actual runner observed an owned live child retaining its pipe.");
                            child = Process.GetProcessById(Int32.Parse(File.ReadAllText(Path.Combine(root, "child.pid")).Trim(), System.Globalization.CultureInfo.InvariantCulture));
                            Console.WriteLine("Owned quarantine fixture: root=" + root + "; child_pid=" + child.Id + "; protected=" + unreadableFixture);
                            AssertFalse((bool)ownerType.GetMethod("Complete")!.Invoke(owner, new object[] { result })!);
                            ((IDisposable)owner).Dispose();
                            CaptainSuiteLeaseRegistry.Release(first);
                            Task<IDisposable> waiting = CaptainSuiteLeaseRegistry.AcquireAsync(second, vessel, stopWaiter.Token);
                            AssertFalse(waiting.IsCompleted, "Physical pin remains held after its captain grant is revoked.");
                            Armada.Runtimes.Tools.RunCommandTool command = new() { RequireCommandLease = true,
                                AdmitCommandAsync = (_, _, _, _) => Task.FromResult(CaptainSuiteLeaseRegistry.PinGranted(second)) };
                            Armada.Runtimes.Tools.ToolResult refused = await command.ExecuteAsync("no-second-child", JsonSerializer.Serialize(new
                            { command = "printf forbidden > second-child" }), root, CancellationToken.None).ConfigureAwait(false);
                            AssertFalse(refused.Success); AssertFalse(File.Exists(Path.Combine(root, "second-child")));
                            bool firstProof = ReconcileManagedFixture(ownerType, quarantineId, out string firstReason);
                            Console.WriteLine("First explicit quarantine proof: released=" + firstProof + "; reason=" + firstReason);
                            AssertFalse(firstProof, "Signalling a child or an unreadable process is not cleanup proof.");
                            if (unreadableFixture)
                            {
                                AssertContains("unreadable_processes", firstReason);
                                AssertFalse(waiting.IsCompleted, "Unreadable process authority keeps the physical pin.");
                                AssertFalse(File.Exists(Path.Combine(root, "second-child")));
                                return;
                            }
                            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                            bool finalProof = ReconcileManagedFixture(ownerType, quarantineId, out string finalReason);
                            Console.WriteLine("Final explicit quarantine proof: released=" + finalProof + "; reason=" + finalReason);
                            AssertTrue(finalProof, "Only a subsequent explicit empty/readable sweep can release this exact permit. Refusal=" + finalReason);
                            using (IDisposable next = await waiting.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false))
                            {
                                Armada.Runtimes.Tools.ToolResult admitted = await command.ExecuteAsync("after-proof", JsonSerializer.Serialize(new
                                { command = "printf admitted > second-child" }), root, CancellationToken.None).ConfigureAwait(false);
                                AssertTrue(admitted.Success); AssertEqual("admitted", File.ReadAllText(Path.Combine(root, "second-child")));
                            }
                        }
                    }
                    finally
                    {
                        stopWaiter.Cancel();
                        bool childStopped = false;
                        if (child == null && File.Exists(Path.Combine(root, "child.pid")))
                        {
                            int ownedPid = Int32.Parse(File.ReadAllText(Path.Combine(root, "child.pid")).Trim(), System.Globalization.CultureInfo.InvariantCulture);
                            try { child = Process.GetProcessById(ownedPid); }
                            catch (ArgumentException) { childStopped = true; }
                        }
                        if (child != null)
                        {
                            try
                            {
                                if (!child.HasExited) child.Kill(true);
                                await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                                childStopped = child.HasExited;
                            }
                            catch (InvalidOperationException) { childStopped = true; }
                            finally { child.Dispose(); }
                        }
                        if (owner != null && ownerType != null && quarantineId != null)
                        {
                            ((IDisposable)owner).Dispose();
                            bool reconciled = ReconcileManagedFixture(ownerType, quarantineId, out string reason);
                            Console.WriteLine("Fixture teardown quarantine proof: released=" + reconciled + "; reason=" + reason);
                        }
                        // This test owns one recorded parent and one recorded child. Independent observed exit of
                        // both permits fixture-only disposal, even when unrelated host visibility remains unknown.
                        // Production quarantine guards above are never bypassed or reported as successful.
                        if (parentStopped && childStopped)
                        {
                            fixturePin?.Dispose();
                            Console.WriteLine("Fixture-owned pin teardown: parent and sole child exit independently proved.");
                        }
                        CaptainSuiteLeaseRegistry.ReleaseForMission(first); CaptainSuiteLeaseRegistry.ReleaseForMission(second);
                        RestoreLock(reader, floor); Directory.Delete(root, true);
                    }
                }
        }

        private static bool ReconcileManagedFixture(Type owner, string id, out string reason)
        {
            System.Reflection.MethodInfo? detailed = owner.GetMethod("TryReleaseQuarantinedDetailed");
            if (detailed != null)
            {
                object?[] arguments = new object?[] { id, null };
                bool released = (bool)detailed.Invoke(null, arguments)!;
                reason = (string?)arguments[1] ?? String.Empty;
                return released;
            }
            reason = "quarantine_refused_without_diagnostics";
            return (bool)owner.GetMethod("TryReleaseQuarantined")!.Invoke(null, new object[] { id })!;
        }

        private static async Task GrantGitAsync(string root, params string[] arguments)
        {
            ProcessStartInfo info = new("git") { WorkingDirectory = root };
            foreach (string argument in arguments) info.ArgumentList.Add(argument);
            BoundedProcessResult result = await BoundedProcessRunner.RunAsync(new BoundedProcessRequest(info, TimeSpan.FromSeconds(10))).ConfigureAwait(false);
            if (result.ExitCode != 0) throw new InvalidOperationException("Fixture Git failed: " + result.StandardError);
        }
    }
}
