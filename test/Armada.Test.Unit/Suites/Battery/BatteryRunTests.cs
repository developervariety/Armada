namespace Armada.Test.Unit.Suites.Battery
{
    using System.Collections.Generic;
    using System.IO;
    using System.Reflection;
    using Armada.Server;
    using System.Linq;
    using System.Text.Json;
    using System.Threading;
    using Armada.Core;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Core.Services.Interfaces;
    using Armada.Server.Mcp;
    using Armada.Server.Mcp.Tools;
    using Armada.Test.Common;
    using Armada.Test.Unit.TestHelpers;
    using SyslogLogging;

    /// <summary>
    /// A battery run: it resets the fixture, dispatches each task through the dispatcher, grades what comes back, and
    /// stores one run record. A fake dispatcher stands in for real captains.
    /// </summary>
    public sealed class BatteryRunTests : TestSuite
    {
        /// <inheritdoc />
        public override string Name => "Battery Runs";

        private const string RunManifest = @"{
  ""schemaVersion"": 1, ""id"": ""mini"", ""name"": ""Mini"", ""version"": 3,
  ""fixture"": { ""path"": ""fixture"" },
  ""buildCommand"": ""git --version"", ""unitTestCommand"": ""git --version"",
  ""toolchain"": [
    { ""name"": ""git"", ""executable"": ""git"", ""arguments"": [ ""--version"" ] },
    { ""name"": ""ghost"", ""executable"": ""armada-battery-no-such-tool"", ""hint"": ""install ghost"" }
  ],
  ""tasks"": [
    { ""id"": ""passes"", ""title"": ""Passes"", ""prompt"": ""p1"", ""toolchain"": [ ""git"" ], ""grader"": { ""type"": ""command"", ""commands"": [ { ""executable"": ""git"", ""arguments"": [ ""grep"", ""--no-index"", ""-q"", ""done"", ""--"", ""result.txt"" ] } ] } },
    { ""id"": ""fails"", ""title"": ""Fails"", ""prompt"": ""p2"", ""toolchain"": [ ""git"" ], ""grader"": { ""type"": ""command"", ""commands"": [ { ""executable"": ""git"", ""arguments"": [ ""grep"", ""--no-index"", ""-q"", ""done"", ""--"", ""result.txt"" ] } ] } },
    { ""id"": ""other-captain"", ""title"": ""Other captain"", ""prompt"": ""p3"", ""toolchain"": [ ""git"" ], ""grader"": { ""type"": ""command"", ""commands"": [ { ""executable"": ""git"", ""arguments"": [ ""--version"" ] } ] } },
    { ""id"": ""needs-ghost"", ""title"": ""Needs ghost"", ""prompt"": ""p4"", ""toolchain"": [ ""ghost"" ], ""grader"": { ""type"": ""command"", ""commands"": [ { ""executable"": ""armada-battery-no-such-tool"" } ] } },
    { ""id"": ""also-needs-ghost"", ""title"": ""Also needs ghost"", ""prompt"": ""p5"", ""toolchain"": [ ""ghost"" ], ""grader"": { ""type"": ""command"", ""commands"": [ { ""executable"": ""armada-battery-no-such-tool"" } ] } }
  ]
}";

        /// <summary>
        /// Plays the captain: writes the worktree each task is graded in, and counts the dispatches.
        /// </summary>
        private sealed class FakeDispatcher : IBatteryTaskDispatcher
        {
            public List<string> Titles { get; } = new List<string>();

            public List<string> Directories { get; } = new List<string>();

            public TaskCompletionSource<bool>? Gate { get; set; } = null;

            public async Task<BatteryDispatchResult> RunAsync(BatteryDispatchRequest request, CancellationToken token = default)
            {
                Titles.Add(request.Title);
                if (Gate != null) await Gate.Task.ConfigureAwait(false);
                string directory = BatteryPackFixtures.NewDirectory("dock");
                Directories.Add(directory);
                File.WriteAllText(Path.Combine(directory, "result.txt"), request.Title == "Passes" ? "all done\n" : "not yet\n");
                Mission mission = new Mission(request.Title, request.Description)
                {
                    IsEvaluation = true,
                    CaptainId = request.Title == "Other captain" ? "cpt_someone_else" : request.Captain.Id,
                    Status = MissionStatusEnum.WorkProduced
                };
                return new BatteryDispatchResult { VoyageId = "vyg_fake", Mission = mission, Workspace = new LocalBatteryWorkspace(directory) };
            }
        }

        private const string SingleTaskManifest = @"{
  ""schemaVersion"": 1, ""id"": ""solo"", ""name"": ""Solo"", ""version"": 1,
  ""fixture"": { ""path"": ""fixture"" },
  ""buildCommand"": ""git --version"", ""unitTestCommand"": ""git --version"",
  ""toolchain"": [ { ""name"": ""git"", ""executable"": ""git"", ""arguments"": [ ""--version"" ] } ],
  ""tasks"": [
    { ""id"": ""passes"", ""title"": ""Passes"", ""prompt"": ""p1"", ""toolchain"": [ ""git"" ], ""grader"": { ""type"": ""command"", ""commands"": [ { ""executable"": ""git"", ""arguments"": [ ""grep"", ""--no-index"", ""-q"", ""done"", ""--"", ""result.txt"" ] } ] } },
    { ""id"": ""second"", ""title"": ""Second"", ""prompt"": ""p2"", ""toolchain"": [ ""git"" ], ""grader"": { ""type"": ""command"", ""commands"": [ { ""executable"": ""git"", ""arguments"": [ ""--version"" ] } ] } }
  ]
}";

        /// <summary>
        /// Dispatches each task as a stored evaluation voyage on the fixture vessel, the way real dispatch does. When
        /// <see cref="Block"/> is set it then waits until the run is cancelled; otherwise it returns a mission held
        /// for review with a worktree that passes the grader.
        /// </summary>
        private sealed class VoyageDispatcher : IBatteryTaskDispatcher
        {
            private readonly Armada.Core.Database.DatabaseDriver _Database;

            public VoyageDispatcher(Armada.Core.Database.DatabaseDriver database)
            {
                _Database = database;
            }

            public bool Block { get; set; } = false;

            public TaskCompletionSource<bool> Started { get; } = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            public List<string> Titles { get; } = new List<string>();

            public List<string> VoyageIds { get; } = new List<string>();

            public List<string> Directories { get; } = new List<string>();

            public async Task<BatteryDispatchResult> RunAsync(BatteryDispatchRequest request, CancellationToken token = default)
            {
                Titles.Add(request.Title);
                Voyage voyage = await _Database.Voyages.CreateAsync(new Voyage(BatteryRunService.VoyageTitlePrefix + request.Title, request.Description)
                {
                    IsEvaluation = true,
                    Status = VoyageStatusEnum.InProgress
                }).ConfigureAwait(false);
                VoyageIds.Add(voyage.Id);
                Mission mission = await _Database.Missions.CreateAsync(new Mission(request.Title, request.Description)
                {
                    VoyageId = voyage.Id,
                    VesselId = request.Vessel.Id,
                    IsEvaluation = true,
                    CaptainId = request.Captain.Id,
                    Status = Block ? MissionStatusEnum.InProgress : MissionStatusEnum.Review
                }).ConfigureAwait(false);
                Started.TrySetResult(true);
                if (Block) await Task.Delay(Timeout.Infinite, token).ConfigureAwait(false);

                string directory = BatteryPackFixtures.NewDirectory("dock");
                Directories.Add(directory);
                File.WriteAllText(Path.Combine(directory, "result.txt"), "all done\n");
                return new BatteryDispatchResult { VoyageId = voyage.Id, Mission = mission, Workspace = new LocalBatteryWorkspace(directory) };
            }
        }

        /// <summary>Returns the persisted voyage at the native dispatch boundary.</summary>
        public class BatteryAdmiral : DispatchProxy
        {
            /// <summary>Voyage returned by dispatch.</summary>
            public Voyage? Voyage { get; set; }

            /// <inheritdoc />
            protected override object? Invoke(MethodInfo? method, object?[]? args)
            {
                if (method?.Name == nameof(IAdmiralService.DispatchVoyageQueuedAsync)) return Task.FromResult(Voyage!);
                throw new NotSupportedException(method?.Name);
            }
        }

        /// <inheritdoc />
        protected override async Task RunTestsAsync()
        {
            await RunTest("Dispatcher_ReleasedCaptainWaitsForMatchingGateAndFinalOutcome", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    Voyage voyage = await testDb.Driver.Voyages.CreateAsync(new Voyage("battery", "test")).ConfigureAwait(false);
                    Captain captain = await testDb.Driver.Captains.CreateAsync(new Captain("battery")).ConfigureAwait(false);
                    Mission mission = await testDb.Driver.Missions.CreateAsync(new Mission("battery", "test")
                    {
                        VoyageId = voyage.Id, CaptainId = captain.Id, IsEvaluation = true,
                        Status = MissionStatusEnum.WorkProduced, CommitHash = new string('a', 40)
                    }).ConfigureAwait(false);
                    IAdmiralService admiral = DispatchProxy.Create<IAdmiralService, BatteryAdmiral>();
                    ((BatteryAdmiral)(object)admiral).Voyage = voyage;
                    BatteryTaskDispatcher dispatcher = new BatteryTaskDispatcher(admiral, testDb.Driver, new LoggingModule(),
                        (_, _) => Task.CompletedTask, TimeSpan.FromMilliseconds(5));
                    Task<BatteryDispatchResult> pending = dispatcher.RunAsync(new BatteryDispatchRequest(new Vessel("battery", "/tmp/fixture"), captain, "task", "prompt", 5000));
                    await Task.WhenAny(pending, Task.Delay(100)).ConfigureAwait(false);
                    bool returnedWithoutGate = pending.IsCompleted;
                    DefinitionOfDoneEvaluationRecord gate = new DefinitionOfDoneEvaluationRecord
                    {
                        Outcome = DefinitionOfDoneEvaluationOutcomeEnum.Passed,
                        CaptainId = captain.Id, CommitHash = new string('b', 40)
                    };
                    ArmadaEvent gateEvent = new ArmadaEvent(DefinitionOfDoneEvaluationRecord.EventType, "Gate finished")
                    { MissionId = mission.Id, Payload = JsonSerializer.Serialize(gate) };
                    await testDb.Driver.Events.CreateAsync(gateEvent).ConfigureAwait(false);
                    await Task.WhenAny(pending, Task.Delay(100)).ConfigureAwait(false);
                    bool returnedForOtherCommit = pending.IsCompleted;
                    gate.CommitHash = mission.CommitHash;
                    await testDb.Driver.Events.CreateAsync(new ArmadaEvent(DefinitionOfDoneEvaluationRecord.EventType, "Gate finished")
                    { MissionId = mission.Id, Payload = JsonSerializer.Serialize(gate) }).ConfigureAwait(false);
                    await Task.WhenAny(pending, Task.Delay(100)).ConfigureAwait(false);
                    bool returnedBeforeOutcome = pending.IsCompleted;
                    await testDb.Driver.Events.CreateAsync(new ArmadaEvent("mission.work_produced", "Completion settled")
                    { MissionId = mission.Id }).ConfigureAwait(false);
                    BatteryDispatchResult result = await pending.ConfigureAwait(false);
                    AssertFalse(returnedWithoutGate, "captain release alone must not start grading");
                    AssertFalse(returnedForOtherCommit, "a gate for another commit must not start grading");
                    AssertFalse(returnedBeforeOutcome, "the gate record precedes final completion handling");
                    AssertFalse(result.TimedOut);
                    AssertEqual(MissionStatusEnum.WorkProduced, result.Mission!.Status);
                }
            });

            await RunTest("Dispatcher_WaitsForCompletionAndReadsTheFinalFailure", async () =>
            {
                using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                Voyage voyage = await testDb.Driver.Voyages.CreateAsync(new Voyage("battery", "test")).ConfigureAwait(false);
                Captain captain = await testDb.Driver.Captains.CreateAsync(new Captain("battery")).ConfigureAwait(false);
                Mission mission = await testDb.Driver.Missions.CreateAsync(new Mission("battery", "test")
                {
                    VoyageId = voyage.Id, CaptainId = captain.Id, IsEvaluation = true, Status = MissionStatusEnum.WorkProduced
                }).ConfigureAwait(false);
                captain.CurrentMissionId = mission.Id;
                await testDb.Driver.Captains.UpdateAsync(captain).ConfigureAwait(false);
                IAdmiralService admiral = DispatchProxy.Create<IAdmiralService, BatteryAdmiral>();
                ((BatteryAdmiral)(object)admiral).Voyage = voyage;
                BatteryTaskDispatcher dispatcher = new BatteryTaskDispatcher(admiral, testDb.Driver, new LoggingModule(),
                    (_, _) => Task.CompletedTask, TimeSpan.FromMilliseconds(5));
                Task<BatteryDispatchResult> pending = dispatcher.RunAsync(new BatteryDispatchRequest(new Vessel("battery", "/tmp/fixture"), captain, "task", "prompt", 5000));
                await Task.WhenAny(pending, Task.Delay(100)).ConfigureAwait(false);
                bool returnedBeforeCompletion = pending.IsCompleted;
                mission.Status = MissionStatusEnum.Failed;
                mission.FailureReason = "final checks failed";
                await testDb.Driver.Missions.UpdateAsync(mission).ConfigureAwait(false);
                captain.CurrentMissionId = null;
                await testDb.Driver.Captains.UpdateAsync(captain).ConfigureAwait(false);
                BatteryDispatchResult result = await pending.ConfigureAwait(false);
                AssertFalse(returnedBeforeCompletion, "WorkProduced must not start grading while the captain is still completing the mission");
                AssertEqual(MissionStatusEnum.Failed, result.Mission!.Status);
                AssertEqual("final checks failed", result.Mission.FailureReason);
            });

            await RunTest("GradingSnapshot_PreservesRecordedCommitAndDoesNotChangeSource", async () =>
            {
                string repository = BatteryPackFixtures.NewDirectory("snapshot-source");
                try
                {
                    LocalBatteryWorkspace source = new LocalBatteryWorkspace(repository);
                    foreach (List<string> args in new[]
                    {
                        new List<string> { "init" }, new List<string> { "config", "user.email", "test@example.invalid" },
                        new List<string> { "config", "user.name", "Battery test" }
                    }) AssertTrue((await source.RunAsync("git", args, 10000).ConfigureAwait(false)).Succeeded);
                    await source.WriteTextAsync("result.txt", "accepted result").ConfigureAwait(false);
                    AssertTrue((await source.RunAsync("git", new List<string> { "add", "." }, 10000).ConfigureAwait(false)).Succeeded);
                    AssertTrue((await source.RunAsync("git", new List<string> { "commit", "-m", "result" }, 10000).ConfigureAwait(false)).Succeeded);
                    string commit = (await source.RunAsync("git", new List<string> { "rev-parse", "HEAD" }, 10000).ConfigureAwait(false)).StandardOutput.Trim();
                    await source.WriteTextAsync("result.txt", "later dock change").ConfigureAwait(false);
                    string snapshotRoot;
                    using (LocalBatteryWorkspace snapshot = await LocalBatteryWorkspace.CreateSnapshotAsync(repository, commit).ConfigureAwait(false))
                    {
                        snapshotRoot = snapshot.Root;
                        AssertEqual("accepted result", await snapshot.ReadTextAsync("result.txt").ConfigureAwait(false));
                        await snapshot.WriteTextAsync("result.txt", "hidden grader overlay").ConfigureAwait(false);
                        AssertEqual("later dock change", await source.ReadTextAsync("result.txt").ConfigureAwait(false));
                    }
                    AssertFalse(Directory.Exists(snapshotRoot), "owned grading checkout is removed");
                    AssertTrue(Directory.Exists(repository), "source remains available");
                }
                finally { Directory.Delete(repository, true); }
            });

            await RunTest("Run_GradesEachTaskAndStoresOneRecord_WithCouldNotRunForUnjudgeableTasks", async () =>
            {
                string battery = BatteryPackFixtures.NewDirectory("battery");
                string root = BatteryPackFixtures.NewDirectory("fixtures");
                FakeDispatcher dispatcher = new FakeDispatcher();
                try
                {
                    using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                    BatteryPackFixtures.WritePack(battery, "mini", RunManifest, new BatteryPackFixtures.PackFile("fixture/readme.txt", "fixture"));
                    Captain captain = await testDb.Driver.Captains.CreateAsync(new Captain("battery-captain")).ConfigureAwait(false);
                    BatteryRunService service = NewService(testDb, battery, root, dispatcher);

                    BatteryRun queued = await service.StartAsync(new BatteryRunRequest { CaptainId = captain.Id, PackId = "mini", CreateFixtureVessel = true }, "usr_test").ConfigureAwait(false);
                    AssertEqual(BatteryRunStatusEnum.Running, queued.Status, "StartAsync returns before the tasks finish");
                    await service.WaitAsync(queued.Id).ConfigureAwait(false);

                    BatteryRun? stored = await testDb.Driver.BatteryRuns.ReadAsync(queued.Id).ConfigureAwait(false);
                    AssertNotNull(stored, "the run record is stored");
                    AssertEqual(BatteryRunStatusEnum.Completed, stored!.Status, stored.Error);
                    AssertEqual(captain.Id, stored.CaptainId);
                    AssertEqual("mini", stored.PackId);
                    AssertEqual(3, stored.PackVersion);
                    AssertNotNull(stored.CompletedUtc, "the end time is stored");
                    AssertEqual("passes,fails,other-captain,needs-ghost,also-needs-ghost", String.Join(",", stored.Results.Select(r => r.TaskId)));
                    AssertEqual("Passed,Failed,CouldNotRun,CouldNotRun,CouldNotRun", String.Join(",", stored.Results.Select(r => r.Grade)));
                    AssertEqual(1, stored.Passed);
                    AssertEqual(1, stored.Failed);
                    AssertEqual(3, stored.CouldNotRun);
                    AssertTrue(stored.Results.All(r => r.DurationMs >= 0 && r.StartedUtc <= r.CompletedUtc), "each task has timings");
                    AssertEqual("vyg_fake", stored.Results[0].VoyageId);
                    AssertContains("cpt_someone_else", stored.Results[2].Reason!, "a mission run by another captain is not graded");
                    AssertContains("install ghost", stored.Results[3].Reason!, "the missing tool is named with its hint");

                    AssertEqual("Passes,Fails,Other captain,Needs ghost", String.Join(",", dispatcher.Titles), "a tool found missing is not tried again by a later task");
                    AssertContains("Not dispatched", stored.Results[4].Reason!);

                    BatteryFixtureService fixtures = new BatteryFixtureService(testDb.Driver, new LoggingModule(), root);
                    Vessel? vessel = await fixtures.FindVesselAsync(BatteryPackLoader.LoadAll(battery).Single(), captain.TenantId).ConfigureAwait(false);
                    AssertNotNull(vessel, "the fixture vessel is created on request");
                    AssertEqual(LandingModeEnum.None, vessel!.LandingMode, "battery work is never landed");
                    AssertTrue(Directory.Exists(fixtures.OriginPathFor("mini")), "the fixture repository exists");

                    List<BatteryRun> byCaptain = await testDb.Driver.BatteryRuns.EnumerateAsync(captain.Id, null).ConfigureAwait(false);
                    AssertEqual(1, byCaptain.Count);
                    List<BatteryRun> otherPack = await testDb.Driver.BatteryRuns.EnumerateAsync(null, "elsewhere").ConfigureAwait(false);
                    AssertEqual(0, otherPack.Count, "the pack filter excludes the run");
                }
                finally
                {
                    foreach (string directory in dispatcher.Directories) Directory.Delete(directory, true);
                    Directory.Delete(battery, true);
                    Directory.Delete(root, true);
                }
            }).ConfigureAwait(false);

            await RunTest("Run_StartIsRefused_ForUnknownInputsAndASecondRunOnTheSameCaptain", async () =>
            {
                string battery = BatteryPackFixtures.NewDirectory("battery");
                string root = BatteryPackFixtures.NewDirectory("fixtures");
                FakeDispatcher dispatcher = new FakeDispatcher { Gate = new TaskCompletionSource<bool>() };
                try
                {
                    using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                    BatteryPackFixtures.WritePack(battery, "mini", RunManifest, new BatteryPackFixtures.PackFile("fixture/readme.txt", "fixture"));
                    Captain captain = await testDb.Driver.Captains.CreateAsync(new Captain("battery-captain")).ConfigureAwait(false);
                    BatteryRunService service = NewService(testDb, battery, root, dispatcher);

                    await AssertThrowsAsync<ArgumentException>(() => service.StartAsync(new BatteryRunRequest { CaptainId = "cpt_missing", PackId = "mini" }, null), "unknown captain").ConfigureAwait(false);
                    await AssertThrowsAsync<ArgumentException>(() => service.StartAsync(new BatteryRunRequest { CaptainId = captain.Id, PackId = "nope" }, null), "unknown pack").ConfigureAwait(false);
                    await AssertThrowsAsync<ArgumentException>(() => service.StartAsync(new BatteryRunRequest { CaptainId = captain.Id, PackId = "mini" }, null), "no fixture vessel unless asked to create it").ConfigureAwait(false);
                    AssertEqual(0, (await testDb.Driver.BatteryRuns.EnumerateAsync(null, null).ConfigureAwait(false)).Count, "a refused start stores nothing");

                    BatteryRun first = await service.StartAsync(new BatteryRunRequest { CaptainId = captain.Id, PackId = "mini", CreateFixtureVessel = true }, null).ConfigureAwait(false);
                    await AssertThrowsAsync<InvalidOperationException>(() => service.StartAsync(new BatteryRunRequest { CaptainId = captain.Id, PackId = "mini" }, null), "one run per captain at a time").ConfigureAwait(false);

                    dispatcher.Gate.SetResult(true);
                    await service.WaitAsync(first.Id).ConfigureAwait(false);
                    BatteryRun second = await service.StartAsync(new BatteryRunRequest { CaptainId = captain.Id, PackId = "mini" }, null).ConfigureAwait(false);
                    await service.WaitAsync(second.Id).ConfigureAwait(false);
                    AssertEqual(2, (await testDb.Driver.BatteryRuns.EnumerateAsync(captain.Id, null).ConfigureAwait(false)).Count, "the captain can run again once the first run ends");
                }
                finally
                {
                    foreach (string directory in dispatcher.Directories) Directory.Delete(directory, true);
                    Directory.Delete(battery, true);
                    Directory.Delete(root, true);
                }
            }).ConfigureAwait(false);

            await RunTest("Run_LeftRunningByAStoppedAdmiral_IsMarkedInterruptedAtStartup", async () =>
            {
                string battery = BatteryPackFixtures.NewDirectory("battery");
                string root = BatteryPackFixtures.NewDirectory("fixtures");
                try
                {
                    using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                    BatteryRun orphan = await testDb.Driver.BatteryRuns.CreateAsync(new BatteryRun { CaptainId = "cpt_a", PackId = "mini" }).ConfigureAwait(false);
                    BatteryRun done = new BatteryRun { CaptainId = "cpt_a", PackId = "mini", Status = BatteryRunStatusEnum.Completed };
                    await testDb.Driver.BatteryRuns.CreateAsync(done).ConfigureAwait(false);

                    BatteryRunService service = NewService(testDb, battery, root, new FakeDispatcher());
                    AssertEqual(1, await service.RecoverInterruptedAsync().ConfigureAwait(false), "only the running run changes");

                    BatteryRun? read = await testDb.Driver.BatteryRuns.ReadAsync(orphan.Id).ConfigureAwait(false);
                    AssertEqual(BatteryRunStatusEnum.Interrupted, read!.Status);
                    AssertEqual(BatteryRunService.InterruptedReason, read.Error);
                    AssertNotNull(read.CompletedUtc, "the run has an end time");
                    AssertEqual(BatteryRunStatusEnum.Completed, (await testDb.Driver.BatteryRuns.ReadAsync(done.Id).ConfigureAwait(false))!.Status);
                }
                finally
                {
                    Directory.Delete(battery, true);
                    Directory.Delete(root, true);
                }
            }).ConfigureAwait(false);

            await RunTest("Run_CancelledWhileATaskIsInFlight_EndsInterruptedAndCancelsTheTaskVoyage", async () =>
            {
                string battery = BatteryPackFixtures.NewDirectory("battery");
                string root = BatteryPackFixtures.NewDirectory("fixtures");
                try
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        BatteryPackFixtures.WritePack(battery, "solo", SingleTaskManifest, new BatteryPackFixtures.PackFile("fixture/readme.txt", "fixture"));
                        Captain captain = await testDb.Driver.Captains.CreateAsync(new Captain("battery-cancel-captain")).ConfigureAwait(false);
                        VoyageDispatcher dispatcher = new VoyageDispatcher(testDb.Driver) { Block = true };
                        BatteryRunService service = NewService(testDb, battery, root, dispatcher);
                        List<string> cancelled = new List<string>();
                        service.CancelVoyage = RecordCancellation(testDb, cancelled);

                        BatteryRun queued = await service.StartAsync(new BatteryRunRequest { CaptainId = captain.Id, PackId = "solo", CreateFixtureVessel = true }, null).ConfigureAwait(false);
                        await dispatcher.Started.Task.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);

                        BatteryRun? stopped = await service.CancelAsync(queued.Id).ConfigureAwait(false);

                        AssertNotNull(stopped, "the cancelled run is returned");
                        AssertEqual(BatteryRunStatusEnum.Interrupted, stopped!.Status, "a cancelled run ends Interrupted");
                        AssertEqual(BatteryRunService.CancelledReason, stopped.Error, "the run names the operator cancel");
                        AssertNotNull(stopped.CompletedUtc, "the run has an end time");
                        AssertEqual(1, stopped.Results.Count, "the task in flight is recorded and no later task starts");
                        AssertEqual(BatteryTaskGradeEnum.CouldNotRun, stopped.Results[0].Grade, "the task in flight is not graded");
                        AssertEqual("Passes", String.Join(",", dispatcher.Titles), "no later task is dispatched");
                        AssertEqual(dispatcher.VoyageIds[0], String.Join(",", cancelled), "the voyage of the task in flight is cancelled");

                        await AssertThrowsAsync<InvalidOperationException>(() => service.CancelAsync(queued.Id), "a run that is not running cannot be cancelled").ConfigureAwait(false);
                        AssertNull(await service.CancelAsync("bat_missing").ConfigureAwait(false), "an unknown run is not found");
                    }
                }
                finally
                {
                    Directory.Delete(battery, true);
                    Directory.Delete(root, true);
                }
            }).ConfigureAwait(false);

            await RunTest("Run_TaskHeldForReview_IsGradedAndItsVoyageIsReleased", async () =>
            {
                string battery = BatteryPackFixtures.NewDirectory("battery");
                string root = BatteryPackFixtures.NewDirectory("fixtures");
                VoyageDispatcher? dispatcher = null;
                try
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        BatteryPackFixtures.WritePack(battery, "solo", SingleTaskManifest, new BatteryPackFixtures.PackFile("fixture/readme.txt", "fixture"));
                        Captain captain = await testDb.Driver.Captains.CreateAsync(new Captain("battery-review-captain")).ConfigureAwait(false);
                        dispatcher = new VoyageDispatcher(testDb.Driver);
                        BatteryRunService service = NewService(testDb, battery, root, dispatcher);
                        List<string> cancelled = new List<string>();
                        service.CancelVoyage = RecordCancellation(testDb, cancelled);

                        BatteryRun queued = await service.StartAsync(new BatteryRunRequest { CaptainId = captain.Id, PackId = "solo", CreateFixtureVessel = true }, null).ConfigureAwait(false);
                        await service.WaitAsync(queued.Id).ConfigureAwait(false);

                        BatteryRun stored = (await testDb.Driver.BatteryRuns.ReadAsync(queued.Id).ConfigureAwait(false))!;
                        AssertEqual(BatteryRunStatusEnum.Completed, stored.Status, stored.Error);
                        AssertEqual(BatteryTaskGradeEnum.Passed, stored.Results[0].Grade, "a mission held for review is graded: " + stored.Results[0].Reason);
                        AssertEqual(String.Join(",", dispatcher.VoyageIds), String.Join(",", cancelled), "each graded task's open voyage is released");
                    }
                }
                finally
                {
                    if (dispatcher != null) foreach (string directory in dispatcher.Directories) Directory.Delete(directory, true);
                    Directory.Delete(battery, true);
                    Directory.Delete(root, true);
                }
            }).ConfigureAwait(false);

            await RunTest("Startup_CancelsOnlyTheOpenBatteryVoyagesAStoppedAdmiralLeft", async () =>
            {
                string battery = BatteryPackFixtures.NewDirectory("battery");
                string root = BatteryPackFixtures.NewDirectory("fixtures");
                try
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        Voyage open = await testDb.Driver.Voyages.CreateAsync(new Voyage("Battery: Open task") { IsEvaluation = true, Status = VoyageStatusEnum.InProgress }).ConfigureAwait(false);
                        Voyage queuedOpen = await testDb.Driver.Voyages.CreateAsync(new Voyage("Battery: Queued task") { IsEvaluation = true, Status = VoyageStatusEnum.Open }).ConfigureAwait(false);
                        await testDb.Driver.Voyages.CreateAsync(new Voyage("Battery: Finished task") { IsEvaluation = true, Status = VoyageStatusEnum.Complete }).ConfigureAwait(false);
                        await testDb.Driver.Voyages.CreateAsync(new Voyage("Battery: Production lookalike") { IsEvaluation = false, Status = VoyageStatusEnum.InProgress }).ConfigureAwait(false);
                        await testDb.Driver.Voyages.CreateAsync(new Voyage("Evaluation comparison") { IsEvaluation = true, Status = VoyageStatusEnum.InProgress }).ConfigureAwait(false);

                        BatteryRunService service = NewService(testDb, battery, root, new FakeDispatcher());
                        List<string> cancelled = new List<string>();
                        service.CancelVoyage = RecordCancellation(testDb, cancelled);
                        await service.RecoverInterruptedAsync().ConfigureAwait(false);

                        cancelled.Sort(StringComparer.Ordinal);
                        List<string> expected = new List<string> { open.Id, queuedOpen.Id };
                        expected.Sort(StringComparer.Ordinal);
                        AssertEqual(String.Join(",", expected), String.Join(",", cancelled),
                            "only open evaluation voyages titled as battery work are cancelled");
                    }
                }
                finally
                {
                    Directory.Delete(battery, true);
                    Directory.Delete(root, true);
                }
            }).ConfigureAwait(false);

            await RunTest("CancelRoute_MapsNotFoundConflictAndCancel_AndRefusesANonAdministrator", async () =>
            {
                string battery = BatteryPackFixtures.NewDirectory("battery");
                string root = BatteryPackFixtures.NewDirectory("fixtures");
                try
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        BatteryRunService service = NewService(testDb, battery, root, new FakeDispatcher());
                        BatteryRun finished = await testDb.Driver.BatteryRuns.CreateAsync(new BatteryRun { CaptainId = "captain-a", PackId = "solo", Status = BatteryRunStatusEnum.Completed }).ConfigureAwait(false);
                        BatteryRun stranded = await testDb.Driver.BatteryRuns.CreateAsync(new BatteryRun { CaptainId = "captain-b", PackId = "solo" }).ConfigureAwait(false);

                        using (BatteryRouteHost host = BatteryRouteHost.Start(testDb, service))
                        {
                            AssertEqual(System.Net.HttpStatusCode.NotFound, (await host.PostAsync("/api/v1/battery/runs/bat_missing/cancel", true).ConfigureAwait(false)).StatusCode, "an unknown run is 404");
                            AssertEqual(System.Net.HttpStatusCode.Conflict, (await host.PostAsync("/api/v1/battery/runs/" + finished.Id + "/cancel", true).ConfigureAwait(false)).StatusCode, "a finished run is 409");
                            AssertEqual(System.Net.HttpStatusCode.Forbidden, (await host.PostAsync("/api/v1/battery/runs/" + stranded.Id + "/cancel", false).ConfigureAwait(false)).StatusCode, "a non-administrator is refused");
                            AssertEqual(BatteryRunStatusEnum.Running, (await testDb.Driver.BatteryRuns.ReadAsync(stranded.Id).ConfigureAwait(false))!.Status, "a refused cancel changes nothing");

                            System.Net.Http.HttpResponseMessage ok = await host.PostAsync("/api/v1/battery/runs/" + stranded.Id + "/cancel", true).ConfigureAwait(false);
                            AssertEqual(System.Net.HttpStatusCode.OK, ok.StatusCode, await ok.Content.ReadAsStringAsync().ConfigureAwait(false));
                            BatteryRun after = (await testDb.Driver.BatteryRuns.ReadAsync(stranded.Id).ConfigureAwait(false))!;
                            AssertEqual(BatteryRunStatusEnum.Interrupted, after.Status, "a run no task runs is marked Interrupted at once");
                            AssertEqual(BatteryRunService.CancelledReason, after.Error);
                        }
                    }
                }
                finally
                {
                    Directory.Delete(battery, true);
                    Directory.Delete(root, true);
                }
            }).ConfigureAwait(false);

            await RunTest("McpTools_AnswerGlobalAdministratorsOnly_AndNoToolStartsARun", async () =>
            {
                string battery = BatteryPackFixtures.NewDirectory("battery");
                string root = BatteryPackFixtures.NewDirectory("fixtures");
                try
                {
                    using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                    BatteryPackFixtures.WritePack(battery, "mini", RunManifest, new BatteryPackFixtures.PackFile("fixture/readme.txt", "fixture"));
                    BatteryRun run = await testDb.Driver.BatteryRuns.CreateAsync(new BatteryRun { CaptainId = "cpt_a", PackId = "mini" }).ConfigureAwait(false);
                    Dictionary<string, Func<JsonElement?, Task<object>>> handlers = new Dictionary<string, Func<JsonElement?, Task<object>>>();
                    McpBatteryTools.Register((name, description, schema, handler) => handlers[name] = handler, NewService(testDb, battery, root, new FakeDispatcher()), testDb.Driver);
                    AssertEqual("armada_battery_packs,armada_battery_run,armada_battery_runs", String.Join(",", handlers.Keys.OrderBy(k => k, StringComparer.Ordinal)), "the tools read; none starts a run");

                    AuthContext admin = AuthContext.Authenticated(Constants.DefaultTenantId, Constants.DefaultUserId, true, true, "test");
                    AuthContext tenantAdmin = AuthContext.Authenticated(Constants.DefaultTenantId, Constants.DefaultUserId, false, true, "test");
                    AuthContext mission = AuthContext.Authenticated(Constants.DefaultTenantId, Constants.DefaultUserId, false, false, "test");
                    mission.MissionId = "msn_example";

                    AssertContains(run.Id, JsonSerializer.Serialize(await CallAsync(handlers, McpBatteryTools.RunsToolName, admin, new { }).ConfigureAwait(false)), "an administrator lists runs");
                    AssertContains("Battery run not found", JsonSerializer.Serialize(await CallAsync(handlers, McpBatteryTools.RunToolName, admin, new { runId = "bat_missing" }).ConfigureAwait(false)));
                    foreach (string tool in handlers.Keys)
                    {
                        foreach (AuthContext caller in new[] { tenantAdmin, mission })
                        {
                            string answer = JsonSerializer.Serialize(await CallAsync(handlers, tool, caller, new { runId = run.Id }).ConfigureAwait(false));
                            AssertContains(McpBatteryTools.GlobalAdministratorRequiredReason, answer, tool + " refuses a caller that is not a global administrator");
                        }

                        AssertFalse(McpToolAccessPolicy.IsAllowed(mission, tool), tool + " is not offered to a mission credential");
                    }
                }
                finally
                {
                    Directory.Delete(battery, true);
                    Directory.Delete(root, true);
                }
            }).ConfigureAwait(false);

            await RunTest("FixtureVessel_RefusesAPackWithNoWorkflowCommands_AndCreatesAVesselScopedProfile", async () =>
            {
                string battery = BatteryPackFixtures.NewDirectory("battery");
                string root = BatteryPackFixtures.NewDirectory("fixtures");
                try
                {
                    using TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                    BatteryPackFixtures.WritePack(battery, "mini", RunManifest, new BatteryPackFixtures.PackFile("fixture/readme.txt", "fixture"));
                    BatteryPackFixtures.WritePack(
                        battery,
                        "empty",
                        @"{
  ""schemaVersion"": 1, ""id"": ""empty"", ""name"": ""Empty"", ""version"": 1,
  ""fixture"": { ""path"": ""fixture"" },
  ""toolchain"": [ { ""name"": ""git"", ""executable"": ""git"", ""arguments"": [ ""--version"" ] } ],
  ""tasks"": [ { ""id"": ""t1"", ""title"": ""T"", ""prompt"": ""p"", ""grader"": { ""type"": ""command"", ""commands"": [ { ""executable"": ""git"", ""arguments"": [ ""--version"" ] } ] } } ]
}",
                        new BatteryPackFixtures.PackFile("fixture/readme.txt", "fixture"));
                    BatteryFixtureService fixtures = new BatteryFixtureService(testDb.Driver, new LoggingModule(), root);
                    List<BatteryPack> packs = BatteryPackLoader.LoadAll(battery);
                    BatteryPack mini = packs.Single(pack => pack.Id == "mini");
                    BatteryPack empty = packs.Single(pack => pack.Id == "empty");

                    try
                    {
                        await fixtures.EnsureVesselAsync(empty, null, "usr_test", true).ConfigureAwait(false);
                        AssertTrue(false, "a pack with no buildCommand or unitTestCommand must be refused");
                    }
                    catch (ArgumentException ex)
                    {
                        AssertContains(BatteryFixtureService.MissingWorkflowCommandsReason, ex.Message);
                    }
                    AssertNull(await fixtures.FindVesselAsync(empty, null).ConfigureAwait(false), "a refused pack creates no fixture vessel");

                    Vessel vessel = await testDb.Driver.Vessels.CreateAsync(new Vessel(
                        BatteryFixtureService.VesselNameFor("mini"),
                        "https://example.invalid/mini.git")
                    {
                        TenantId = Constants.DefaultTenantId
                    }).ConfigureAwait(false);

                    Vessel first = await fixtures.EnsureVesselAsync(mini, null, "usr_test", false).ConfigureAwait(false);
                    AssertEqual(vessel.Id, first.Id);
                    List<WorkflowProfile> created = await testDb.Driver.WorkflowProfiles.EnumerateAllAsync(new WorkflowProfileQuery
                    {
                        TenantId = vessel.TenantId,
                        Scope = WorkflowProfileScopeEnum.Vessel,
                        VesselId = vessel.Id
                    }).ConfigureAwait(false);
                    AssertEqual(1, created.Count, "the fixture vessel gets one vessel-scoped workflow profile");
                    AssertEqual(BatteryFixtureService.WorkflowProfileNameFor("mini"), created[0].Name);
                    AssertEqual(WorkflowProfileScopeEnum.Vessel, created[0].Scope);
                    AssertEqual(vessel.Id, created[0].VesselId);
                    AssertTrue(created[0].IsDefault);
                    AssertEqual("git --version", created[0].BuildCommand);
                    AssertEqual("git --version", created[0].UnitTestCommand);

                    Vessel second = await fixtures.EnsureVesselAsync(mini, null, "usr_test", false).ConfigureAwait(false);
                    AssertEqual(vessel.Id, second.Id);
                    List<WorkflowProfile> reused = await testDb.Driver.WorkflowProfiles.EnumerateAllAsync(new WorkflowProfileQuery
                    {
                        TenantId = vessel.TenantId,
                        Scope = WorkflowProfileScopeEnum.Vessel,
                        VesselId = vessel.Id
                    }).ConfigureAwait(false);
                    AssertEqual(1, reused.Count, "reusing the fixture vessel keeps a single workflow profile");
                    AssertEqual(created[0].Id, reused[0].Id);
                }
                finally
                {
                    Directory.Delete(battery, true);
                    Directory.Delete(root, true);
                }
            }).ConfigureAwait(false);
        }

        private static async Task<object> CallAsync(Dictionary<string, Func<JsonElement?, Task<object>>> handlers, string tool, AuthContext caller, object arguments)
        {
            using (McpCallerContext.Begin(caller))
            {
                return await handlers[tool](JsonSerializer.SerializeToElement(arguments)).ConfigureAwait(false);
            }
        }

        private static Func<Voyage, CancellationToken, Task> RecordCancellation(TestDatabase testDb, List<string> cancelled)
        {
            return async (voyage, token) =>
            {
                lock (cancelled) cancelled.Add(voyage.Id);
                voyage.Status = VoyageStatusEnum.Cancelled;
                await testDb.Driver.Voyages.UpdateAsync(voyage, token).ConfigureAwait(false);
            };
        }

        /// <summary>
        /// A loopback webserver with only the battery routes. A request with the administrator header is a global
        /// administrator; any other request is an ordinary user.
        /// </summary>
        private sealed class BatteryRouteHost : IDisposable
        {
            private readonly WatsonWebserver.Webserver _Server;
            private readonly CancellationTokenSource _Cancellation;
            private readonly System.Net.Http.HttpClient _Client;

            private BatteryRouteHost(WatsonWebserver.Webserver server, CancellationTokenSource cancellation, System.Net.Http.HttpClient client)
            {
                _Server = server;
                _Cancellation = cancellation;
                _Client = client;
            }

            public static BatteryRouteHost Start(TestDatabase testDb, BatteryRunService service)
            {
                int port;
                using (System.Net.Sockets.TcpListener listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0))
                {
                    listener.Start();
                    port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
                    listener.Stop();
                }
                WatsonWebserver.Core.WebserverSettings settings = new WatsonWebserver.Core.WebserverSettings();
                settings.Hostname = "127.0.0.1";
                settings.Port = port;
                WatsonWebserver.Webserver server = new WatsonWebserver.Webserver(settings, async (WatsonWebserver.Core.HttpContextBase ctx) =>
                {
                    ctx.Response.StatusCode = 404;
                    await ctx.Response.Send().ConfigureAwait(false);
                });
                Func<WatsonWebserver.Core.HttpContextBase, Task<AuthContext>> authenticate = ctx =>
                {
                    bool admin = String.Equals(ctx.Request.Headers.Get("X-Test-Admin"), "true", StringComparison.Ordinal);
                    return Task.FromResult(AuthContext.Authenticated(Constants.DefaultTenantId, Constants.DefaultUserId, admin, admin, "Test"));
                };
                new Armada.Server.Routes.BatteryRoutes(service, testDb.Driver, new JsonSerializerOptions(JsonSerializerDefaults.Web))
                    .Register(server, authenticate, new AuthorizationService());
                CancellationTokenSource cancellation = new CancellationTokenSource();
                server.Start(cancellation.Token);
                System.Net.Http.HttpClient client = new System.Net.Http.HttpClient { BaseAddress = new Uri("http://127.0.0.1:" + port + "/"), Timeout = TimeSpan.FromSeconds(30) };
                return new BatteryRouteHost(server, cancellation, client);
            }

            public async Task<System.Net.Http.HttpResponseMessage> PostAsync(string path, bool admin)
            {
                using (System.Net.Http.HttpRequestMessage request = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Post, path.TrimStart('/')))
                {
                    if (admin) request.Headers.Add("X-Test-Admin", "true");
                    return await _Client.SendAsync(request).ConfigureAwait(false);
                }
            }

            public void Dispose()
            {
                _Client.Dispose();
                _Cancellation.Cancel();
                try { _Server.Stop(); }
                catch (Exception exception) { Console.WriteLine("Battery route test server stop failed: " + exception.Message); }
                _Server.Dispose();
                _Cancellation.Dispose();
            }
        }

        private static BatteryRunService NewService(TestDatabase testDb, string battery, string root, IBatteryTaskDispatcher dispatcher)
        {
            LoggingModule logging = new LoggingModule();
            return new BatteryRunService(testDb.Driver, logging, new BatteryPackCatalog(() => battery), new BatteryFixtureService(testDb.Driver, logging, root), dispatcher);
        }
    }
}
