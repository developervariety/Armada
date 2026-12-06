namespace Armada.Test.Unit.Suites.Services
{
    using System.Reflection;
    using System.Text.Json;
    using Armada.Core;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Server;
    using Armada.Runtimes;
    using Armada.Runtimes.Tools;
    using Armada.Test.Unit.TestHelpers;
    using SyslogLogging;

    public partial class AgentLifecycleHandlerTests
    {
        private async Task RunManagedSuiteLaunchFenceTestsAsync()
        {
            await RunManagedGrantRaceTestsAsync().ConfigureAwait(false);
            foreach (string stopOwner in new[] { "handler", "recall", "cancel", "exit-retry", "recovery-failure", "approval-park", "approval-pinned" })
            {
            await RunTest("Real assignment and managed stop owner preserve exact grant lifetime: " + stopOwner, async () =>
            {
                using (TestDatabase db = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    List<string> stopEvents = new();
                    AgentLifecycleHandler handler = CreateHandler(db.Driver, out Armada.Core.Settings.ArmadaSettings settings, emittedEventTypes: stopEvents);
                    settings.RequireManagedCaptainCommandLease = true; settings.MinIdleCaptains = 0;
                    StubGitService git = new();
                    Armada.Core.Services.Interfaces.IDockService docks = new DockService(new LoggingModule(), db.Driver, settings, git);
                    CaptainService captains = new(new LoggingModule(), db.Driver, settings, git, docks);
                    MissionService missions = new(new LoggingModule(), db.Driver, settings, docks, captains,
                        resourcePressureAdmission: global::Test.Shared.Infrastructure.TestResourcePressure.Unconstrained(settings));
                    Vessel vessel = await db.Driver.Vessels.CreateAsync(new Vessel("real-managed-assignment", "https://example.invalid/assignment.git")
                    { DefaultBranch = "main", AllowConcurrentMissions = true }).ConfigureAwait(false);
                    await db.Driver.Captains.CreateAsync(new Captain("real-managed-assignment") { State = CaptainStateEnum.Idle }).ConfigureAwait(false);
                    Mission mission = await db.Driver.Missions.CreateAsync(new Mission("Managed assignment", "Implement the bounded fixture.")
                    { VesselId = vessel.Id, Status = MissionStatusEnum.Pending }).ConfigureAwait(false);
                    TaskCompletionSource<bool> modelReached = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    TaskCompletionSource<bool> finishModel = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    TaskCompletionSource<bool> loopStopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    TaskCompletionSource<bool> barrierReached = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    ApiAgentRuntime runtime = new(new ModelEndpoint { Name = "fixture", Enabled = true }, new LoggingModule(),
                        clientFactory: (_, _) => { modelReached.TrySetResult(true); finishModel.Task.GetAwaiter().GetResult(); throw new InvalidOperationException("fixture stops before network"); });
                    runtime.OnProcessExited += (_, _) => loopStopped.TrySetResult(true);
                    int? process = null;
                    Func<long?> previousMemory = HostWideCommandLock.MemoryReader; int previousFloor = HostWideCommandLock.MemoryFloorMb;
                    string? grantMission = null;
                    IDisposable? withheldPin = null;
                    captains.OnLaunchAgent = async (captain, launch, dock) =>
                    {
                        typeof(AgentLifecycleHandler).GetMethod("ConfigureSuiteCommandLease", BindingFlags.Instance | BindingFlags.NonPublic)!
                            .Invoke(handler, new object[] { runtime, captain, launch, dock, false });
                        PropertyInfo? property = typeof(ApiAgentRuntime).GetProperty("BeforeRunAsync");
                        AssertNotNull(property, "The API loop must have a trusted assignment barrier.");
                        Func<CancellationToken, Task> prepared = (Func<CancellationToken, Task>)property!.GetValue(runtime)!;
                        Func<CancellationToken, Task> observed = async token => { barrierReached.TrySetResult(true); await prepared(token).ConfigureAwait(false); };
                        property.SetValue(runtime, observed);
                        process = await runtime.StartAsync(dock.WorktreePath!, "fixture: no network").ConfigureAwait(false);
                        await barrierReached.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                        AssertFalse(modelReached.Task.IsCompleted, "The actual runtime is waiting while OnLaunchAgent has not yet returned to assignment CAS.");
                        return process.Value;
                    };
                    try
                    {
                        AssertTrue(await missions.TryAssignAsync(mission, vessel).ConfigureAwait(false));
                        await modelReached.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                        Mission stored = (await db.Driver.Missions.ReadAsync(mission.Id).ConfigureAwait(false))!;
                        AssertEqual(MissionStatusEnum.InProgress, stored.Status); AssertEqual(process, stored.ProcessId);
                        Captain captain = (await db.Driver.Captains.ReadAsync(stored.CaptainId!).ConfigureAwait(false))!;
                        captain.Runtime = AgentRuntimeEnum.ApiEndpoint;
                        await db.Driver.Captains.UpdateAsync(captain).ConfigureAwait(false);
                        AssertEqual(stored.ProcessId, captain.ProcessId); AssertEqual(stored.DockId, captain.CurrentDockId);
                        Type owner = typeof(MissionService).Assembly.GetType("Armada.Core.Services.CaptainSuiteCommandLaunch")!;
                        AssertNotNull(owner.GetMethod("GetCommittedId")!.Invoke(null, new object[] { db.Driver, stored }));
                        HostWideCommandLock.SetMemoryReader(() => null); HostWideCommandLock.SetMemoryFloorMb(0);
                        git.HeadCommitHashResult = new string('a', 40); grantMission = stored.Id;
                        using (IDisposable physical = await CaptainSuiteLeaseRegistry.AcquireAsync(stored.Id, stored.VesselId, CancellationToken.None).ConfigureAwait(false))
                        {
                            await CaptainSuiteCommandLease.PersistGrantAsync(db.Driver, stored, git).ConfigureAwait(false);
                            AssertNotNull(await db.Driver.CoordinationLeases.ReadAsync(CaptainSuiteCommandLease.Resource(stored.Id)).ConfigureAwait(false));
                            if (stopOwner == "handler")
                            {
                            bool stopRefused = false;
                            try { await handler.HandleStopAgentAsync(captain).ConfigureAwait(false); }
                            catch (InvalidOperationException ex) { stopRefused = ex.Message.Contains("captain_stop_refused", StringComparison.Ordinal)
                                && ex.Message.Contains("managed_loop_stop_unconfirmed", StringComparison.Ordinal); }
                            AssertTrue(stopRefused, "The production stop owner refuses when the actual managed loop stays blocked past the bound.");
                            AssertTrue(CaptainSuiteLeaseRegistry.IsGranted(stored.Id), "An unconfirmed stop cannot return the physical grant.");
                            AssertNotNull(await db.Driver.CoordinationLeases.ReadAsync(CaptainSuiteCommandLease.Resource(stored.Id)).ConfigureAwait(false));
                            Mission beforeStop = (await db.Driver.Missions.ReadAsync(stored.Id).ConfigureAwait(false))!;
                            Captain beforeCaptain = (await db.Driver.Captains.ReadAsync(captain.Id).ConfigureAwait(false))!;
                            AssertEqual(MissionStatusEnum.InProgress, beforeStop.Status); AssertEqual(stored.ProcessId, beforeStop.ProcessId);
                            AssertEqual(CaptainStateEnum.Working, beforeCaptain.State); AssertEqual(stored.DockId, beforeCaptain.CurrentDockId);
                            lock (stopEvents) AssertTrue(stopEvents.Contains("captain.stop_refused"));
                            }
                            captains.OnStopAgent = handler.HandleStopAgentAsync;
                            if (stopOwner == "approval-pinned") withheldPin = CaptainSuiteLeaseRegistry.PinGranted(stored.Id);
                            if (stopOwner == "exit-retry" || stopOwner == "approval-park") await SetLeaseDeleteFailureAsync(db, true).ConfigureAwait(false);
                            Task stopping = stopOwner == "exit-retry" || stopOwner.StartsWith("approval", StringComparison.Ordinal) ? Task.CompletedTask : stopOwner == "recall" ? captains.RecallAsync(captain.Id)
                                : stopOwner == "cancel" ? MissionCancellation.CancelAsync(db.Driver, stored, "fixture cancel",
                                    (id, token) => captains.RecallAsync(id, token: token))
                                : handler.HandleStopAgentAsync(captain);
                            if (stopOwner != "exit-retry" && !stopOwner.StartsWith("approval", StringComparison.Ordinal)) AssertFalse(stopping.IsCompleted, "The production handler still waits for the actual loop, not merely cancellation.");
                            finishModel.TrySetResult(true);
                            await stopping.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                            await loopStopped.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                            AssertFalse(CaptainSuiteLeaseRegistry.IsGranted(stored.Id), "The stopped loop returns its exact physical grant before any terminal status write.");
                            if (stopOwner == "exit-retry")
                            {
                                AssertNotNull(await db.Driver.CoordinationLeases.ReadAsync(CaptainSuiteCommandLease.Resource(stored.Id)).ConfigureAwait(false),
                                    "A real database delete refusal retains exact stopped ownership for the exit retry.");
                                await SetLeaseDeleteFailureAsync(db, false).ConfigureAwait(false);
                                AdmiralService admiral = new(new LoggingModule(), db.Driver, settings, captains, missions,
                                    new VoyageService(new LoggingModule(), db.Driver), docks, git: git);
                                await admiral.HandleProcessExitAsync(process.Value, 1, captain.Id, stored.Id).ConfigureAwait(false);
                                AssertNull(await db.Driver.CoordinationLeases.ReadAsync(CaptainSuiteCommandLease.Resource(stored.Id)).ConfigureAwait(false),
                                    "The actual nonzero exit owner retries the failed post-loop cleanup.");
                                using (IDisposable replacementSlot = await CaptainSuiteLeaseRegistry.AcquireAsync(stored.Id, stored.VesselId, CancellationToken.None)
                                    .WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false))
                                    AssertTrue(CaptainSuiteLeaseRegistry.IsGranted(stored.Id), "The same mission can reacquire a physical slot after exact old grant cleanup.");
                            }
                            if (stopOwner.StartsWith("approval", StringComparison.Ordinal))
                            {
                                AssertNotNull(await db.Driver.CoordinationLeases.ReadAsync(CaptainSuiteCommandLease.Resource(stored.Id)).ConfigureAwait(false));
                                await SetLeaseDeleteFailureAsync(db, false).ConfigureAwait(false);
                                missions.OnGetMissionOutput = _ => new string('x', 1500) + "\n[ARMADA:RESULT] COMPLETE";
                                missions.OnCaptureDiff = async (completed, _) =>
                                {
                                    completed.DiffSnapshot = "diff --git a/sample.txt b/sample.txt\n--- a/sample.txt\n+++ b/sample.txt\n@@ -1 +1 @@\n-old\n+new\n";
                                    await db.Driver.Missions.UpdateAsync(completed).ConfigureAwait(false);
                                };
                                bool parked = false;
                                missions.OnMissionComplete = async (completed, _) =>
                                {
                                    // The landing callback models candidate preparation on its completed Judge snapshot.
                                    // General mission updates cannot install a generated review binding.
                                    completed.Persona = "Judge";
                                    completed.CommitHash = new string('c', 40);
                                    await db.Driver.Missions.UpdateAsync(completed).ConfigureAwait(false);
                                    Mission expected = (await db.Driver.Missions.ReadAsync(completed.Id).ConfigureAwait(false))!;
                                    GeneratedArtifactReviewBinding candidate = new() { TargetBaseCommit = new string('b', 40),
                                        SourceCommit = expected.CommitHash!, CandidateCommit = new string('d', 40), PreparationAttempt = 1, RequestedUtc = DateTime.UtcNow };
                                    AssertTrue(await db.Driver.Missions.TryWriteGeneratedArtifactReviewAsync(expected, candidate, true).ConfigureAwait(false),
                                        "The actual candidate preparation CAS must install this fixture's approval wait.");
                                    parked = true;
                                };
                                await missions.HandleCompletionAsync(captain, stored.Id).ConfigureAwait(false);
                                AssertTrue(parked, "The actual completion handoff must reach generated-candidate approval parking.");
                                Mission pending = (await db.Driver.Missions.ReadAsync(stored.Id).ConfigureAwait(false))!;
                                AssertEqual(MissionStatusEnum.Pending, pending.Status); AssertTrue(GeneratedArtifactReviewRule.IsAwaitingApproval(pending));
                                if (withheldPin != null)
                                {
                                    AssertTrue(CaptainSuiteLeaseRegistry.HasPinnedCommands(stored.Id));
                                    AssertNotNull(await db.Driver.CoordinationLeases.ReadAsync(CaptainSuiteCommandLease.Resource(stored.Id)).ConfigureAwait(false),
                                        "Approval parking cannot erase authority while a command pin lacks cleanup proof.");
                                    withheldPin.Dispose(); withheldPin = null;
                                    await CaptainSuiteCommandLease.EndMissionAsync(db.Driver, stored.Id).ConfigureAwait(false);
                                }
                            }
                            if (stopOwner == "recovery-failure")
                            {
                                captains.OnLaunchAgent = (_, _, _) => throw new InvalidOperationException("fixture replacement launch failed");
                                await captains.TryRecoverAsync(captain).ConfigureAwait(false);
                                AssertEqual(MissionStatusEnum.Failed, (await db.Driver.Missions.ReadAsync(stored.Id).ConfigureAwait(false))!.Status);
                                AssertFalse(CaptainSuiteLeaseRegistry.IsGranted(stored.Id));
                            }
                            AssertNull(await db.Driver.CoordinationLeases.ReadAsync(CaptainSuiteCommandLease.Resource(stored.Id)).ConfigureAwait(false),
                                "Post-loop cleanup clears the exact durable grant even while the stored mission remains InProgress.");
                            Mission settled = (await db.Driver.Missions.ReadAsync(stored.Id).ConfigureAwait(false))!;
                            AssertEqual(stopOwner.StartsWith("approval", StringComparison.Ordinal) ? MissionStatusEnum.Pending : stopOwner == "cancel" ? MissionStatusEnum.Cancelled : stopOwner == "recall" || stopOwner == "recovery-failure" || stopOwner == "exit-retry" ? MissionStatusEnum.Failed : MissionStatusEnum.InProgress,
                                settled.Status, "The actual stop requester owns the outcome; loop cleanup changes only its exact lease.");
                            if (stopOwner == "handler")
                            {
                                stored.Status = MissionStatusEnum.Failed;
                                await db.Driver.Missions.UpdateAsync(stored).ConfigureAwait(false);
                            }
                            CaptainSuiteLeaseRegistry.ReleaseForMission(stored.Id);
                            System.Reflection.MethodInfo? end = typeof(CaptainSuiteCommandLease).GetMethod("EndMissionAsync");
                            AssertNotNull(end);
                            await ((Task)end!.Invoke(null, new object[] { db.Driver, stored.Id, CancellationToken.None })!).ConfigureAwait(false);
                            AssertTrue(await db.Driver.CoordinationLeases.ReadAsync(CaptainSuiteCommandLease.Resource(stored.Id)).ConfigureAwait(false) == null,
                                "The exact locally completed managed loop with no command pin clears its durable grant.");
                        }
                    }
                    finally
                    {
                        finishModel.TrySetResult(true);
                        await SetLeaseDeleteFailureAsync(db, false).ConfigureAwait(false);
                        withheldPin?.Dispose();
                        if (process.HasValue) await runtime.StopAsync(process.Value).ConfigureAwait(false);
                        if (grantMission != null) { CaptainSuiteLeaseRegistry.ReleaseForMission(grantMission); await CaptainSuiteCommandLease.ReleaseAsync(db.Driver, grantMission).ConfigureAwait(false); }
                        HostWideCommandLock.SetMemoryReader(previousMemory); HostWideCommandLock.SetMemoryFloorMb(previousFloor);
                    }
                }
            });

            }

            await RunTest("A different API runtime instance awaits the same tracked run and concurrent completion is not a refusal", async () =>
            {
                TaskCompletionSource<bool> entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
                ApiAgentRuntime owner = new(new ModelEndpoint { Name = "fixture", Enabled = true }, new LoggingModule(),
                    clientFactory: (_, _) => throw new InvalidOperationException("No model request is allowed"));
                owner.BeforeRunAsync = async token => { entered.TrySetResult(true); await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false); };
                int pid = await owner.StartAsync(Path.GetTempPath(), "fixture").ConfigureAwait(false);
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                ApiAgentRuntime other = new(new ModelEndpoint { Name = "other", Enabled = true }, new LoggingModule());
                AgentStopResult stopped = await other.StopAsync(pid).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                AssertFalse(stopped.IsRefused, "Cross-instance stop uses the same CTS and completion identity.");
                AgentStopResult concurrent = await ApiAgentRuntime.StopTrackedAsync(pid).ConfigureAwait(false);
                AssertFalse(concurrent.IsRefused, "A loop completing between lookup and cancellation is stopped or already absent, not unknown.");
            });

            await RunTest("Managed launch uses the committed provider timestamp and exact ordinary build permit", async () =>
            {
                using (TestDatabase db = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    string root = Path.Combine(Path.GetTempPath(), "armada-managed-commit-" + Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(root);
                    int? processId = null;
                    TaskCompletionSource<bool> releaseClient = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    try
                    {
                        AgentLifecycleHandler handler = CreateHandler(db.Driver, out Armada.Core.Settings.ArmadaSettings settings);
                        settings.RequireManagedCaptainCommandLease = true;
                        Vessel vessel = await db.Driver.Vessels.CreateAsync(new Vessel("managed-build", "https://example.invalid/managed.git")).ConfigureAwait(false);
                        Captain captain = await db.Driver.Captains.CreateAsync(new Captain("managed-build", AgentRuntimeEnum.ClaudeCode)
                        { State = CaptainStateEnum.Working }).ConfigureAwait(false);
                        Dock dock = await db.Driver.Docks.CreateAsync(new Dock(vessel.Id) { CaptainId = captain.Id, WorktreePath = root }).ConfigureAwait(false);
                        Mission launch = await db.Driver.Missions.CreateAsync(new Mission("managed build")
                        { VesselId = vessel.Id, CaptainId = captain.Id, DockId = dock.Id, Status = MissionStatusEnum.Assigned }).ConfigureAwait(false);
                        captain.CurrentMissionId = launch.Id; captain.CurrentDockId = dock.Id;
                        await db.Driver.Captains.UpdateAsync(captain).ConfigureAwait(false);
                        const string build = "printf '%s' \"$TRUSTED_BUILD\"";
                        await db.Driver.WorkflowProfiles.CreateAsync(new WorkflowProfile { Name = "managed-build-profile", VesselId = vessel.Id,
                            Scope = WorkflowProfileScopeEnum.Vessel, Active = true, IsDefault = true, BuildCommand = build,
                            EnvironmentVariables = new Dictionary<string, string> { ["TRUSTED_BUILD"] = "server-value" } }).ConfigureAwait(false);
                        TaskCompletionSource<bool> clientCreated = new(TaskCreationOptions.RunContinuationsAsynchronously);
                        ApiAgentRuntime runtime = new(new ModelEndpoint { Name = "fixture", Enabled = true }, new LoggingModule(),
                            clientFactory: (_, _) => { clientCreated.TrySetResult(true); releaseClient.Task.GetAwaiter().GetResult(); throw new InvalidOperationException("fixture stops before network"); });
                        MethodInfo configure = typeof(Armada.Server.AgentLifecycleHandler).GetMethod("ConfigureSuiteCommandLease", BindingFlags.Instance | BindingFlags.NonPublic)!;
                        configure.Invoke(handler, new object[] { runtime, captain, launch, dock, false });
                        processId = await runtime.StartAsync(root, "fixture: no network").ConfigureAwait(false);
                        Task<IDisposable>? pendingBuild = null;
                        if (typeof(ApiAgentRuntime).GetProperty("BeforeRunAsync") != null)
                        {
                            pendingBuild = runtime.AdmitCommandAsync!(build, root, 10, CancellationToken.None);
                            AssertFalse(pendingBuild.IsCompleted, "No ordinary build may run before its assignment is committed.");
                            AssertFalse(clientCreated.Task.IsCompleted, "The actual managed API startup cannot make a model call before assignment commit.");
                        }
                        // Simulate the real PostgreSQL microsecond round-trip while the launch object retains sub-microsecond ticks.
                        launch.StartedUtc = new DateTime(638000000000000007, DateTimeKind.Utc);
                        Mission stored = (await db.Driver.Missions.ReadAsync(launch.Id).ConfigureAwait(false))!;
                        stored.StartedUtc = new DateTime(638000000000000000, DateTimeKind.Utc);
                        stored.Status = MissionStatusEnum.InProgress; stored.ProcessId = processId;
                        stored.ProcessStartedUtc = ProcessSupervisor.GetRecordedLaunchStartUtc(processId.Value);
                        await db.Driver.Missions.UpdateAsync(stored).ConfigureAwait(false);
                        captain.ProcessId = processId; captain.ProcessStartedUtc = stored.ProcessStartedUtc;
                        await db.Driver.Captains.UpdateAsync(captain).ConfigureAwait(false);
                        await CommitManagedFixtureAsync(db, launch.Id, processId.Value).ConfigureAwait(false);
                        using (IDisposable permit = await (pendingBuild ?? runtime.AdmitCommandAsync!(build, root, 10, CancellationToken.None)).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false))
                        {
                            AssertTrue(permit is ITrustedCommandEnvironment, "The actual exact-build branch returns its trusted environment permit.");
                            AssertEqual("server-value", ((ITrustedCommandEnvironment)permit).Environment["TRUSTED_BUILD"]);
                        }
                        await clientCreated.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                        RunCommandTool tool = new() { RequireCommandLease = true, AdmitCommandAsync = runtime.AdmitCommandAsync };
                        ToolResult actual = await tool.ExecuteAsync("ordinary-build", JsonSerializer.Serialize(new
                        { command = build, environment = new { TRUSTED_BUILD = "caller-value" } }), root, CancellationToken.None).ConfigureAwait(false);
                        AssertTrue(actual.Success); AssertContains("server-value", actual.Content); AssertFalse(actual.Content.Contains("caller-value", StringComparison.Ordinal));
                        ToolResult appended = await tool.ExecuteAsync("not-build", JsonSerializer.Serialize(new
                        { command = build + "; printf unsafe > unsafe" }), root, CancellationToken.None).ConfigureAwait(false);
                        AssertFalse(appended.Success); AssertFalse(File.Exists(Path.Combine(root, "unsafe")));
                        string child = Path.Combine(root, "child"); Directory.CreateDirectory(child);
                        bool cwdRefused = false;
                        try { using (IDisposable unexpected = await runtime.AdmitCommandAsync!(build, child, 10, CancellationToken.None).ConfigureAwait(false)) { } }
                        catch (InvalidOperationException ex) { cwdRefused = ex.Message.StartsWith("suite_lease_", StringComparison.Ordinal); }
                        AssertTrue(cwdRefused, "The build exception cannot use a caller-selected child working directory.");
                        stored = (await db.Driver.Missions.ReadAsync(launch.Id).ConfigureAwait(false))!;
                        stored.ProcessId = processId.Value - 1;
                        await db.Driver.Missions.UpdateAsync(stored).ConfigureAwait(false);
                        ToolResult replaced = await tool.ExecuteAsync("replaced", JsonSerializer.Serialize(new { command = build }), root, CancellationToken.None).ConfigureAwait(false);
                        AssertFalse(replaced.Success); AssertContains("wrong_owner_or_launch", replaced.Content);
                    }
                    finally
                    {
                        releaseClient.TrySetResult(true);
                        if (processId.HasValue) await ProcessSupervisor.TryStopSyntheticProcessAsync(processId.Value).ConfigureAwait(false);
                        Directory.Delete(root, true);
                    }
                }
            });

            await RunTest("Managed suite enforcement refuses native and Harbor runtime boundaries by name", async () =>
            {
                using (TestDatabase db = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    AgentLifecycleHandler handler = CreateHandler(db.Driver, out Armada.Core.Settings.ArmadaSettings settings);
                    settings.RequireManagedCaptainCommandLease = true;
                    MethodInfo configure = typeof(Armada.Server.AgentLifecycleHandler).GetMethod("ConfigureSuiteCommandLease", BindingFlags.Instance | BindingFlags.NonPublic)!;
                    Captain captain = new("unsupported", AgentRuntimeEnum.ClaudeCode);
                    Mission mission = new("unsupported"); Dock dock = new("vessel");
                    foreach (bool harbor in new[] { false, true })
                    {
                        Armada.Runtimes.Interfaces.IAgentRuntime runtime = harbor
                            ? new ApiAgentRuntime(new ModelEndpoint { Name = "fixture", Enabled = true }, new LoggingModule())
                            : new AgentRuntimeFactory(new LoggingModule()).Create(AgentRuntimeEnum.ClaudeCode);
                        bool refused = false;
                        try { configure.Invoke(handler, new object[] { runtime, captain, mission, dock, harbor }); }
                        catch (TargetInvocationException ex) { refused = ex.InnerException?.Message.StartsWith("suite_lease_runtime_boundary_unsupported", StringComparison.Ordinal) == true; }
                        AssertTrue(refused, "Unsupported paths cannot claim shell interception.");
                    }
                }
            });

            await RunTest("Failed managed assignment unblocks its startup waiter without a model call", async () =>
            {
                using (TestDatabase db = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    AgentLifecycleHandler handler = CreateHandler(db.Driver, out Armada.Core.Settings.ArmadaSettings settings);
                    settings.RequireManagedCaptainCommandLease = true;
                    Mission mission = new("failed assignment"); Captain captain = new("failed", AgentRuntimeEnum.ClaudeCode); Dock dock = new("vessel");
                    ApiAgentRuntime runtime = new(new ModelEndpoint { Name = "fixture", Enabled = true }, new LoggingModule());
                    typeof(Armada.Server.AgentLifecycleHandler).GetMethod("ConfigureSuiteCommandLease", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .Invoke(handler, new object[] { runtime, captain, mission, dock, false });
                    Func<CancellationToken, Task>? beforeRun = (Func<CancellationToken, Task>?)typeof(ApiAgentRuntime).GetProperty("BeforeRunAsync")?.GetValue(runtime);
                    AssertNotNull(beforeRun, "The trusted startup barrier must exist.");
                    Task pending = beforeRun!(CancellationToken.None);
                    AssertFalse(pending.IsCompleted);
                    Type owner = typeof(MissionService).Assembly.GetType("Armada.Core.Services.CaptainSuiteCommandLaunch")!;
                    owner.GetMethod("Fail")!.Invoke(null, new object[] { db.Driver, mission.Id });
                    bool refused = false;
                    try { await pending.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
                    catch (InvalidOperationException ex) { refused = ex.Message == "suite_lease_assignment_not_committed"; }
                    AssertTrue(refused);
                }
            });
        }

        private static async Task CommitManagedFixtureAsync(TestDatabase database, string missionId, int processId)
        {
            Type? owner = typeof(MissionService).Assembly.GetType("Armada.Core.Services.CaptainSuiteCommandLaunch");
            if (owner == null) return; // Historical owner reaches the precision failure through the existing callback.
            await ((Task)owner.GetMethod("CommitAsync")!.Invoke(null, new object[] { database.Driver, missionId, processId, CancellationToken.None })!).ConfigureAwait(false);
        }
    }
}
