namespace Armada.Test.Unit.Suites.Services
{
    using System.Diagnostics;
    using System.Text.Json;
    using System.Runtime.InteropServices;
    using Armada.Core;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Runtimes;
    using Armada.Runtimes.Tools;
    using Armada.Server.Mcp;
    using Armada.Server.Mcp.Tools;
    using Armada.Test.Unit.TestHelpers;
    using Microsoft.Data.Sqlite;
    using SyslogLogging;

    public sealed partial class CaptainSuiteLeaseTests
    {
        private async Task RunOperatorRecoveryTestsAsync()
        {
            await RunTest("Suite recovery wire action requires global operator and rejects unknown quarantine", async () =>
            {
                using (TestDatabase db = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    object? schema = null; Func<JsonElement?, Task<object>>? tool = null;
                    McpSuiteLeaseTools.Register((name, _, input, handler) => { schema = input; tool = handler; }, db.Driver);
                    AssertContains("recover", JsonSerializer.Serialize(schema)); AssertContains("quarantineId", JsonSerializer.Serialize(schema));
                    foreach (int actor in new[] { 0, 1, 2 })
                    {
                        AuthContext caller = RecoveryOperator();
                        if (actor == 0) { caller.IsAdmin = false; caller.IsTenantAdmin = true; }
                        if (actor == 1) caller.MissionId = "msn_scoped_captain";
                        if (actor == 2) { caller.AskThreadId = "ask_scoped"; caller.AskTurnId = "ask_turn"; }
                        RecoveryReply denied = await RecoveryCallAsync(tool!, caller, new { action = "recover", quarantineId = new string('a', 32), force = true }).ConfigureAwait(false);
                        AssertEqual("global_operator_required", denied.Code); AssertFalse(denied.MayRunFullSuite);
                    }
                    AssertEqual("quarantine_owner_unavailable", (await RecoveryCallAsync(tool!, RecoveryOperator(),
                        new { action = "recover", quarantineId = new string('a', 32) }).ConfigureAwait(false)).Code);
                    AssertEqual("quarantine_id_required", (await RecoveryCallAsync(tool!, RecoveryOperator(),
                        new { action = "recover", quarantineId = "not-an-identity" }).ConfigureAwait(false)).Code);
                    AssertEqual("mission_required", (await RecoveryCallAsync(tool!, RecoveryOperator(), new { action = "acquire" }).ConfigureAwait(false)).Code);
                }
            });

            await RunTest("Operator proof recovers only its command pin and preserves an active legitimate captain grant", async () =>
            {
                if (!OperatingSystem.IsLinux()) return;
                await using (OperatorRecoveryRig rig = await OperatorRecoveryRig.CreateAsync(false, false).ConfigureAwait(false))
                {
                    AssertTrue(CaptainSuiteLeaseRegistry.IsGranted(rig.Mission.Id));
                    ToolResult blocked = await rig.CommandAsync("printf forbidden > second-child").ConfigureAwait(false);
                    AssertFalse(blocked.Success); AssertFalse(File.Exists(Path.Combine(rig.Root, "second-child")));
                    AuthContext captain = RecoveryOperator(); captain.MissionId = rig.Mission.Id;
                    AssertEqual("global_operator_required", (await rig.RecoverAsync(captain).ConfigureAwait(false)).Code);
                    AssertFalse(rig.Child!.HasExited, "Unauthorized recovery must not even signal a marked child.");
                    using (TestDatabase foreign = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        Func<JsonElement?, Task<object>>? foreignTool = null;
                        McpSuiteLeaseTools.Register((name, _, _, handler) => foreignTool = handler, foreign.Driver);
                        AssertEqual("quarantine_owner_unavailable", (await RecoveryCallAsync(foreignTool!, RecoveryOperator(),
                            new { action = "recover", quarantineId = rig.Scope!.Id }).ConfigureAwait(false)).Code);
                        AssertFalse(rig.Child.HasExited, "Another database owner cannot inspect or release this permit.");
                    }
                    RecoveryReply first = await rig.RecoverAsync(RecoveryOperator()).ConfigureAwait(false);
                    AssertInspectionRefused(first);
                    await rig.WaitAndReapChildAsync().ConfigureAwait(false);
                    RecoveryReply recovered = await rig.RecoverAsync(RecoveryOperator()).ConfigureAwait(false);
                    AssertEqual("recovered", recovered.Status); AssertFalse(recovered.MayRunFullSuite);
                    AssertFalse(recovered.TerminalAuthorityCleared); AssertFalse(recovered.ActiveCaptainGrantRevoked);
                    AssertTrue(CaptainSuiteLeaseRegistry.IsGranted(rig.Mission.Id), "Recovery does not silently revoke an active logical captain lease.");
                    CoordinationLease retained = (await rig.Database.Driver.CoordinationLeases.ReadAsync(CaptainSuiteCommandLease.Resource(rig.Mission.Id)).ConfigureAwait(false))!;
                    AssertEqual(rig.GrantEventId, retained.Holder); AssertEqual(MissionStatusEnum.InProgress,
                        (await rig.Database.Driver.Missions.ReadAsync(rig.Mission.Id).ConfigureAwait(false))!.Status);
                    ToolResult allowed = await rig.CommandAsync("printf allowed > second-child").ConfigureAwait(false);
                    AssertTrue(allowed.Success); AssertEqual("allowed", File.ReadAllText(Path.Combine(rig.Root, "second-child")));
                    ArmadaEvent? completed = await rig.Database.Driver.Events.ReadAsync(recovered.AuditEventId!).ConfigureAwait(false);
                    AssertEqual("captain.suite_command_recovery_completed", completed!.EventType); AssertEqual(rig.Mission.Id, completed.MissionId);
                    AssertContains(rig.GrantEventId!, completed.Payload ?? String.Empty);
                }
            });

            await RunTest("Recovery refuses unknown parent and actual unreadable child without force or caller proof", async () =>
            {
                if (!OperatingSystem.IsLinux()) return;
                foreach (bool unknownParent in new[] { true, false })
                {
                    await using (OperatorRecoveryRig rig = await OperatorRecoveryRig.CreateAsync(unknownParent, !unknownParent).ConfigureAwait(false))
                    {
                        RecoveryReply refused = await rig.RecoverAsync(RecoveryOperator()).ConfigureAwait(false);
                        AssertContains(unknownParent ? "parent_stop_unproven" : "unreadable_processes", refused.Code ?? String.Empty);
                        AssertFalse(refused.MayRunFullSuite); AssertFalse(rig.Child!.HasExited);
                        AssertTrue(CaptainSuiteLeaseRegistry.IsGranted(rig.Mission.Id));
                        ToolResult blocked = await rig.CommandAsync("printf forbidden > second-child").ConfigureAwait(false);
                        AssertFalse(blocked.Success); AssertFalse(File.Exists(Path.Combine(rig.Root, "second-child")));
                    }
                }
            });

            await RunTest("Recovery audit failures keep retry identity and exact terminal cleanup waits for stopped loop and zero pins", async () =>
            {
                if (!OperatingSystem.IsLinux()) return;
                await using (OperatorRecoveryRig rig = await OperatorRecoveryRig.CreateAsync(false, false).ConfigureAwait(false))
                {
                    await rig.SetAuditFailureAsync("requested").ConfigureAwait(false);
                    AssertEqual("recovery_audit_unavailable", (await rig.RecoverAsync(RecoveryOperator()).ConfigureAwait(false)).Code);
                    AssertFalse(rig.Child!.HasExited, "A failed request audit cannot run a signalling proof or release anything.");
                    AssertTrue(CaptainSuiteLeaseRegistry.HasPinnedCommands(rig.Mission.Id));
                    await rig.SetAuditFailureAsync(null).ConfigureAwait(false);
                    AssertInspectionRefused(await rig.RecoverAsync(RecoveryOperator()).ConfigureAwait(false));
                    await rig.WaitAndReapChildAsync().ConfigureAwait(false);
                    await rig.EndLoopAsync().ConfigureAwait(false);
                    AssertFalse(await CaptainSuiteCommandLease.EndMissionAsync(rig.Database.Driver, rig.Mission.Id).ConfigureAwait(false),
                        "Even a stopped terminal loop cannot clear durable authority while the uncertain command pin remains.");
                    AssertNotNull(await rig.Database.Driver.CoordinationLeases.ReadAsync(CaptainSuiteCommandLease.Resource(rig.Mission.Id)).ConfigureAwait(false));
                    await rig.SetAuditFailureAsync("proof").ConfigureAwait(false);
                    AssertEqual("recovery_proof_audit_unavailable", (await rig.RecoverAsync(RecoveryOperator()).ConfigureAwait(false)).Code);
                    AssertTrue(CaptainSuiteLeaseRegistry.HasPinnedCommands(rig.Mission.Id), "Failed proof storage cannot release the actual pin.");
                    AssertNotNull(await rig.Database.Driver.CoordinationLeases.ReadAsync(CaptainSuiteCommandLease.Resource(rig.Mission.Id)).ConfigureAwait(false));
                    await rig.SetAuditFailureAsync("completed").ConfigureAwait(false);
                    RecoveryReply pending = await rig.RecoverAsync(RecoveryOperator()).ConfigureAwait(false);
                    for (int retry = 0; retry < 2 && IsInspectionRefusal(pending); retry++)
                    {
                        Console.WriteLine("Bounded actual recovery refusal before completion storage: " + pending.Code);
                        pending = await rig.RecoverAsync(RecoveryOperator()).ConfigureAwait(false);
                    }
                    AssertEqual("recovery_audit_or_terminal_cleanup_pending", pending.Code);
                    AssertFalse(CaptainSuiteLeaseRegistry.HasPinnedCommands(rig.Mission.Id));
                    AssertTrue(await rig.Database.Driver.CoordinationLeases.ReadAsync(CaptainSuiteCommandLease.Resource(rig.Mission.Id)).ConfigureAwait(false) == null);
                    List<ArmadaEvent> beforeRetry = await rig.Database.Driver.Events.EnumerateByMissionAsync(rig.Mission.Id, 1000).ConfigureAwait(false);
                    int recordedProofs = beforeRetry.Count(e => e.EventType == "captain.suite_command_recovery_proof");
                    AssertTrue(recordedProofs > 0, "The real release must have a supported prior native proof.");
                    AssertEqual(0, beforeRetry.Count(e => e.EventType == "captain.suite_command_recovery_completed"));
                    await rig.SetAuditFailureAsync(null).ConfigureAwait(false);
                    RecoveryReply retried = await rig.RecoverAsync(RecoveryOperator()).ConfigureAwait(false);
                    AssertEqual("recovered", retried.Status); AssertTrue(retried.TerminalAuthorityCleared); AssertFalse(retried.MayRunFullSuite);
                    List<ArmadaEvent> events = await rig.Database.Driver.Events.EnumerateByMissionAsync(rig.Mission.Id, 1000).ConfigureAwait(false);
                    AssertEqual(recordedProofs, events.Count(e => e.EventType == "captain.suite_command_recovery_proof"), "An audit retry cannot release twice or invent another native proof.");
                    AssertEqual(1, events.Count(e => e.EventType == "captain.suite_command_recovery_completed"));
                    AssertContains(retried.ProofEventId!, events.Single(e => e.EventType == "captain.suite_command_recovery_completed").Payload ?? String.Empty);
                    AssertEqual("quarantine_owner_unavailable", (await rig.RecoverAsync(RecoveryOperator()).ConfigureAwait(false)).Code);
                }
            });
        }

        private static bool IsInspectionRefusal(RecoveryReply reply) => reply.Code != null
            && (reply.Code.StartsWith("suite_lease_quarantine_signalled_descendants:", StringComparison.Ordinal)
                || reply.Code.StartsWith("suite_lease_quarantine_unreadable_processes:", StringComparison.Ordinal)
                || reply.Code == "suite_lease_quarantine_sweep_incomplete");

        private void AssertInspectionRefused(RecoveryReply reply)
        {
            AssertTrue(IsInspectionRefusal(reply), "A real native proof must refuse, even if it both signalled a child and found an unreadable process. Actual=" + reply.Code);
            AssertFalse(reply.MayRunFullSuite); AssertTrue(reply.Status != "recovered");
        }

        private static AuthContext RecoveryOperator() => AuthContext.Authenticated(Constants.DefaultTenantId, Constants.DefaultUserId, true, true, "UnitTest");

        private static async Task<RecoveryReply> RecoveryCallAsync(Func<JsonElement?, Task<object>> tool, AuthContext caller, object request)
        {
            using (CancellationTokenSource timeout = new(TimeSpan.FromSeconds(15)))
            using (McpCallerContext.Begin(caller))
            using (McpCallerContext.BeginCall(timeout.Token))
            {
                object reply = await tool(JsonSerializer.SerializeToElement(request)).WaitAsync(timeout.Token).ConfigureAwait(false);
                return JsonSerializer.Deserialize<RecoveryReply>(JsonSerializer.Serialize(reply))!;
            }
        }

        private sealed class RecoveryReply
        {
            public string? Code { get; set; }
            public string? Status { get; set; }
            public string? AuditEventId { get; set; }
            public string? ProofEventId { get; set; }
            public bool TerminalAuthorityCleared { get; set; }
            public bool ActiveCaptainGrantRevoked { get; set; }
            public bool MayRunFullSuite { get; set; }
        }

        private sealed class OperatorRecoveryRig : IAsyncDisposable
        {
            public TestDatabase Database = null!;
            public Mission Mission = null!;
            public Captain Captain = null!;
            public string Root = String.Empty;
            public string? GrantEventId;
            public ManagedCommandAdmission? Scope;
            public Process? Child;
            private ApiAgentRuntime? _Runtime;
            private int? _ProcessId;
            private IDisposable? _Grant;
            private IDisposable? _Permit;
            private Func<JsonElement?, Task<object>> _Tool = null!;
            private readonly TaskCompletionSource<bool> _Finish = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource<bool> _Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource<bool> _Stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private Func<long?> _PreviousReader = null!;
            private int _PreviousFloor;
            private bool _ParentStopped;
            private bool _SubreaperConfigured;
            private int _PreviousSubreaper;
            private bool _ChildReaped;

            public static async Task<OperatorRecoveryRig> CreateAsync(bool unknownParent, bool protectedChild)
            {
                OperatorRecoveryRig rig = new();
                rig.Database = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                rig.Root = Path.Combine(Path.GetTempPath(), "armada-operator-recovery-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(rig.Root);
                rig._PreviousReader = HostWideCommandLock.MemoryReader; rig._PreviousFloor = HostWideCommandLock.MemoryFloorMb;
                try
                {
                    if (RecoveryGetSubreaper(37, out rig._PreviousSubreaper, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero) != 0
                        || RecoverySetSubreaper(36, new IntPtr(1), IntPtr.Zero, IntPtr.Zero, IntPtr.Zero) != 0)
                        throw new InvalidOperationException("owned_fixture_subreaper_unavailable");
                    rig._SubreaperConfigured = true;
                    HostWideCommandLock.SetMemoryReader(() => null); HostWideCommandLock.SetMemoryFloorMb(0); HostWideCommandLock.SetVesselSlotCount(1);
                    await GrantGitAsync(rig.Root, "init").ConfigureAwait(false);
                    await GrantGitAsync(rig.Root, "-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid", "commit", "--allow-empty", "-m", "fixture").ConfigureAwait(false);
                    Vessel vessel = await rig.Database.Driver.Vessels.CreateAsync(new Vessel("operator-recovery", "https://example.invalid/recovery.git")
                    { TenantId = Constants.DefaultTenantId, UserId = Constants.DefaultUserId }).ConfigureAwait(false);
                    rig.Captain = await rig.Database.Driver.Captains.CreateAsync(new Captain("operator-recovery")
                    { TenantId = vessel.TenantId, UserId = vessel.UserId, State = CaptainStateEnum.Working }).ConfigureAwait(false);
                    Dock dock = await rig.Database.Driver.Docks.CreateAsync(new Dock(vessel.Id) { TenantId = vessel.TenantId,
                        UserId = vessel.UserId, CaptainId = rig.Captain.Id, WorktreePath = rig.Root }).ConfigureAwait(false);
                    rig.Mission = await rig.Database.Driver.Missions.CreateAsync(new Mission("operator-recovery")
                    { TenantId = vessel.TenantId, UserId = vessel.UserId, VesselId = vessel.Id, CaptainId = rig.Captain.Id,
                        DockId = dock.Id, Status = MissionStatusEnum.Assigned }).ConfigureAwait(false);
                    rig.Captain.CurrentMissionId = rig.Mission.Id; rig.Captain.CurrentDockId = dock.Id;
                    CaptainSuiteCommandLaunch.PreparedLaunch prepared = CaptainSuiteCommandLaunch.Prepare(rig.Database.Driver, rig.Mission, rig.Captain, dock);
                    rig._Runtime = new(new ModelEndpoint { Name = "fixture", Enabled = true }, new LoggingModule(), clientFactory: (_, _) =>
                    { rig._Entered.TrySetResult(true); rig._Finish.Task.GetAwaiter().GetResult(); throw new InvalidOperationException("fixture ends before network"); });
                    rig._Runtime.BeforeRunAsync = async token => { await prepared.WaitAsync(token).ConfigureAwait(false); };
                    rig._Runtime.AfterRun = prepared.MarkStopped;
                    rig._Runtime.OnProcessExited += (_, _) => rig._Stopped.TrySetResult(true);
                    rig._ProcessId = await rig._Runtime.StartAsync(rig.Root, "fixture: no network").ConfigureAwait(false);
                    rig.Mission.ProcessId = rig._ProcessId; rig.Mission.Status = MissionStatusEnum.InProgress; rig.Mission.StartedUtc = DateTime.UtcNow;
                    await rig.Database.Driver.Missions.UpdateAsync(rig.Mission).ConfigureAwait(false);
                    rig.Captain.ProcessId = rig._ProcessId;
                    await rig.Database.Driver.Captains.UpdateAsync(rig.Captain).ConfigureAwait(false);
                    await CaptainSuiteCommandLaunch.CommitAsync(rig.Database.Driver, rig.Mission.Id, rig._ProcessId.Value).ConfigureAwait(false);
                    await rig._Entered.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                    rig.Mission = (await rig.Database.Driver.Missions.ReadAsync(rig.Mission.Id).ConfigureAwait(false))!;
                    using (CancellationTokenSource acquire = new(TimeSpan.FromSeconds(5)))
                    {
                        rig._Grant = await CaptainSuiteLeaseRegistry.AcquireAsync(rig.Mission.Id, vessel.Id, acquire.Token).ConfigureAwait(false);
                    }
                    GitService git = new(new LoggingModule(), database: rig.Database.Driver);
                    rig.GrantEventId = await CaptainSuiteCommandLease.PersistGrantAsync(rig.Database.Driver, rig.Mission, git).ConfigureAwait(false);
                    rig._Permit = await CaptainSuiteCommandLease.AdmitAsync(rig.Database.Driver, git, rig.Mission.Id, rig.Captain.Id,
                        rig.Mission.StartedUtc, rig.Root, 10).ConfigureAwait(false);
                    rig.Scope = new(rig._Permit);
                    ProcessStartInfo start = new("bash") { WorkingDirectory = rig.Root };
                    start.ArgumentList.Add("-c");
                    start.ArgumentList.Add(protectedChild
                        ? "python3 -c 'import ctypes,os,time; assert ctypes.CDLL(None).prctl(4,0)==0; p=open(\"child.pid\",\"w\"); p.write(str(os.getpid())); p.close(); time.sleep(60)' & while [ ! -s child.pid ]; do if ! kill -0 $! 2>/dev/null; then wait $!; exit $?; fi; done; printf started"
                        : "sleep 60 & echo $! > child.pid; printf started");
                    rig.Scope.Starting(start);
                    BoundedProcessResult run = await BoundedProcessRunner.RunAsync(new BoundedProcessRequest(start, TimeSpan.FromSeconds(10))
                    { OutputDrainTimeout = TimeSpan.FromMilliseconds(100) }).ConfigureAwait(false);
                    rig._ParentStopped = run.ExitCode == 0 && !run.StillRunningAfterKill && run.KillError == null;
                    if (!unknownParent) rig.Scope.Complete(run); // Withholding the receipt cannot create parent-stop authority.
                    rig.Scope.Dispose();
                    rig.Child = Process.GetProcessById(Int32.Parse(File.ReadAllText(Path.Combine(rig.Root, "child.pid")).Trim(), System.Globalization.CultureInfo.InvariantCulture));
                    Console.WriteLine("Owned operator-recovery fixture: root=" + rig.Root + "; child_pid=" + rig.Child.Id);
                    McpSuiteLeaseTools.Register((name, _, _, handler) => rig._Tool = handler, rig.Database.Driver, persistCommandGrant: true);
                    return rig;
                }
                catch { await rig.DisposeAsync().ConfigureAwait(false); throw; }
            }

            public Task<RecoveryReply> RecoverAsync(AuthContext caller) => RecoveryCallAsync(_Tool, caller,
                new { action = "recover", quarantineId = Scope!.Id, force = true, proof = "caller claims cleanup" });

            public async Task<ToolResult> CommandAsync(string command)
            {
                RunCommandTool tool = new() { RequireCommandLease = true, AdmitCommandAsync = (_, directory, seconds, token) =>
                    CaptainSuiteCommandLease.AdmitAsync(Database.Driver, new GitService(new LoggingModule(), database: Database.Driver),
                        Mission.Id, Captain.Id, Mission.StartedUtc, directory, seconds, token) };
                return await tool.ExecuteAsync(Guid.NewGuid().ToString("N"), JsonSerializer.Serialize(new { command, timeout_seconds = 5 }), Root, CancellationToken.None).ConfigureAwait(false);
            }

            public async Task WaitAndReapChildAsync()
            {
                if (Child == null) throw new InvalidOperationException("owned_fixture_child_missing");
                if (_ChildReaped) return;
                Stopwatch bound = Stopwatch.StartNew();
                while (true)
                {
                    int reaped = RecoveryWaitPid(Child.Id, out int status, 1);
                    if (reaped == Child.Id) { _ChildReaped = true; break; }
                    int error = Marshal.GetLastPInvokeError();
                    if (reaped < 0 && error == 10 && !Directory.Exists("/proc/" + Child.Id)) { _ChildReaped = true; break; }
                    if (reaped < 0 && error != 4 || bound.Elapsed >= TimeSpan.FromSeconds(2))
                        throw new InvalidOperationException("owned_fixture_child_reap_unconfirmed: pid=" + Child.Id + "; errno=" + error);
                    await Task.Delay(10).ConfigureAwait(false);
                }
                Child.Refresh();
                Console.WriteLine("Owned fixture child reaped: pid=" + Child.Id);
            }

            public async Task EndLoopAsync()
            {
                _Finish.TrySetResult(true);
                await _Stopped.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                Mission current = (await Database.Driver.Missions.ReadAsync(Mission.Id).ConfigureAwait(false))!;
                current.Status = MissionStatusEnum.Failed;
                await Database.Driver.Missions.UpdateAsync(current).ConfigureAwait(false);
                CaptainSuiteLeaseRegistry.ReleaseForMission(Mission.Id);
            }

            public async Task SetAuditFailureAsync(string? outcome)
            {
                using (SqliteConnection connection = new(Database.ConnectionString))
                {
                    await connection.OpenAsync().ConfigureAwait(false);
                    using (SqliteCommand command = connection.CreateCommand())
                    {
                        command.CommandText = "DROP TRIGGER IF EXISTS fixture_recovery_audit_failure;";
                        await command.ExecuteNonQueryAsync().ConfigureAwait(false);
                        if (outcome == null) return;
                        command.CommandText = "CREATE TRIGGER fixture_recovery_audit_failure BEFORE INSERT ON events WHEN NEW.event_type='captain.suite_command_recovery_"
                            + outcome + "' BEGIN SELECT RAISE(ABORT,'owned fixture audit refusal'); END;";
                        await command.ExecuteNonQueryAsync().ConfigureAwait(false);
                    }
                }
            }

            public async ValueTask DisposeAsync()
            {
                _Finish.TrySetResult(true);
                bool childStopped = false;
                try
                {
                    if (Child == null && File.Exists(Path.Combine(Root, "child.pid")))
                        try { Child = Process.GetProcessById(Int32.Parse(File.ReadAllText(Path.Combine(Root, "child.pid")).Trim(), System.Globalization.CultureInfo.InvariantCulture)); }
                        catch (ArgumentException) { childStopped = true; }
                    if (Child != null)
                    {
                        if (!Child.HasExited) Child.Kill(true);
                        await WaitAndReapChildAsync().ConfigureAwait(false);
                        childStopped = Child.HasExited; Child.Dispose();
                    }
                    if (_Runtime != null && _ProcessId.HasValue)
                    {
                        await _Runtime.StopAsync(_ProcessId.Value).ConfigureAwait(false);
                        await _Stopped.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                    }
                    // Fixture-owned bypass is not an operator result: this one recorded parent and sole child have independently exited.
                    if (_ParentStopped && childStopped) _Permit?.Dispose();
                    _Grant?.Dispose();
                    if (Mission != null)
                    {
                        CaptainSuiteLeaseRegistry.ReleaseForMission(Mission.Id);
                        await CaptainSuiteCommandLease.ReleaseAsync(Database.Driver, Mission.Id).ConfigureAwait(false);
                    }
                }
                finally
                {
                    bool restored = !_SubreaperConfigured || RecoverySetSubreaper(36, new IntPtr(_PreviousSubreaper), IntPtr.Zero, IntPtr.Zero, IntPtr.Zero) == 0;
                    HostWideCommandLock.SetMemoryReader(_PreviousReader); HostWideCommandLock.SetMemoryFloorMb(_PreviousFloor);
                    Database.Dispose();
                    if (Directory.Exists(Root)) Directory.Delete(Root, true);
                    if (!restored) throw new InvalidOperationException("owned_fixture_subreaper_restore_failed");
                }
            }
        }
        [DllImport("libc", EntryPoint = "prctl", SetLastError = true)]
        private static extern int RecoveryGetSubreaper(int option, out int value, IntPtr third, IntPtr fourth, IntPtr fifth);
        [DllImport("libc", EntryPoint = "prctl", SetLastError = true)]
        private static extern int RecoverySetSubreaper(int option, IntPtr value, IntPtr third, IntPtr fourth, IntPtr fifth);
        [DllImport("libc", EntryPoint = "waitpid", SetLastError = true)]
        private static extern int RecoveryWaitPid(int pid, out int status, int options);

    }
}
