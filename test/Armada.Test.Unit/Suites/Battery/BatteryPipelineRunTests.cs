namespace Armada.Test.Unit.Suites.Battery
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Reflection;
    using System.Text.Json;
    using System.Threading;
    using System.Threading.Tasks;
    using SyslogLogging;
    using Armada.Core;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Core.Services.Interfaces;
    using Armada.Server;
    using Armada.Test.Common;
    using Armada.Test.Unit.TestHelpers;

    /// <summary>
    /// A battery run under a chosen pipeline: the start validates the pipeline and the captain staffed for each of its
    /// personas, every task carries that staffing to the dispatcher, a stage run by another captain is not graded, and
    /// the dispatcher grades the failed stage or the latest commit.
    /// </summary>
    public sealed class BatteryPipelineRunTests : TestSuite
    {
        #region Public-Members

        /// <inheritdoc />
        public override string Name => "Battery Pipeline Runs";

        #endregion

        #region Private-Members

        private const string PipelineName = "WorkerJudgeExample";

        private const string Manifest = @"{
  ""schemaVersion"": 1, ""id"": ""staffed"", ""name"": ""Staffed"", ""version"": 1,
  ""fixture"": { ""path"": ""fixture"" },
  ""buildCommand"": ""git --version"", ""unitTestCommand"": ""git --version"",
  ""toolchain"": [ { ""name"": ""git"", ""executable"": ""git"", ""arguments"": [ ""--version"" ] } ],
  ""tasks"": [
    { ""id"": ""staffed-right"", ""title"": ""Staffed right"", ""prompt"": ""p1"", ""toolchain"": [ ""git"" ], ""grader"": { ""type"": ""command"", ""commands"": [ { ""executable"": ""git"", ""arguments"": [ ""--version"" ] } ] } },
    { ""id"": ""staffed-wrong"", ""title"": ""Staffed wrong"", ""prompt"": ""p2"", ""toolchain"": [ ""git"" ], ""grader"": { ""type"": ""command"", ""commands"": [ { ""executable"": ""git"", ""arguments"": [ ""--version"" ] } ] } }
  ]
}";

        #endregion

        #region Private-Classes

        /// <summary>
        /// Records each dispatch request and returns the Judge stage as the graded mission. The task titled
        /// "Staffed wrong" comes back run by the Worker captain instead of the staffed Judge captain.
        /// </summary>
        private sealed class StagedDispatcher : IBatteryTaskDispatcher
        {
            public List<BatteryDispatchRequest> Requests { get; } = new List<BatteryDispatchRequest>();

            public List<string> Directories { get; } = new List<string>();

            public string JudgeCaptainId { get; set; } = String.Empty;

            public Task<BatteryDispatchResult> RunAsync(BatteryDispatchRequest request, CancellationToken token = default)
            {
                Requests.Add(request);
                string directory = BatteryPackFixtures.NewDirectory("staged-dock");
                Directories.Add(directory);
                File.WriteAllText(Path.Combine(directory, "result.txt"), "done\n");
                Mission judge = new Mission(request.Title, request.Description)
                {
                    IsEvaluation = true,
                    Persona = "Judge",
                    StageOrder = 2,
                    CaptainId = request.Title == "Staffed wrong" ? request.Captain.Id : JudgeCaptainId,
                    Status = MissionStatusEnum.Complete
                };
                return Task.FromResult(new BatteryDispatchResult { VoyageId = "vyg_staged", Mission = judge, Workspace = new LocalBatteryWorkspace(directory) });
            }
        }

        #endregion

        #region Public-Classes

        /// <summary>Records the pipeline and staffing handed to the native dispatch boundary.</summary>
        public class RecordingAdmiral : DispatchProxy
        {
            /// <summary>Voyage returned by dispatch.</summary>
            public Voyage? Voyage { get; set; }

            /// <summary>Pipeline the dispatch named.</summary>
            public string? Pipeline { get; set; }

            /// <summary>Staffing the dispatch carried.</summary>
            public List<CaptainAssignmentOverride>? Overrides { get; set; }

            /// <inheritdoc />
            protected override object? Invoke(MethodInfo? method, object?[]? args)
            {
                if (method?.Name == nameof(IAdmiralService.DispatchVoyageQueuedAsync) && args != null)
                {
                    Pipeline = args[4] as string;
                    Overrides = args[7] as List<CaptainAssignmentOverride>;
                    return Task.FromResult(Voyage!);
                }

                throw new NotSupportedException(method?.Name);
            }
        }

        #endregion

        #region Protected-Methods

        /// <inheritdoc />
        protected override async Task RunTestsAsync()
        {
            await RunTest("PipelineRun_StartIsRefused_ForAnUnusablePipelineOrStaffing", async () =>
            {
                string battery = BatteryPackFixtures.NewDirectory("battery");
                string root = BatteryPackFixtures.NewDirectory("fixtures");
                StagedDispatcher dispatcher = new StagedDispatcher();
                try
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        BatteryPackFixtures.WritePack(battery, "staffed", Manifest, new BatteryPackFixtures.PackFile("fixture/readme.txt", "fixture"));
                        Captain worker = await testDb.Driver.Captains.CreateAsync(new Captain("pipeline-worker")).ConfigureAwait(false);
                        Captain judge = await testDb.Driver.Captains.CreateAsync(new Captain("pipeline-judge")).ConfigureAwait(false);
                        await CreatePipelineAsync(testDb, PipelineName, true, "Worker", "Judge").ConfigureAwait(false);
                        await CreatePipelineAsync(testDb, "JudgeOnlyExample", true, "Judge").ConfigureAwait(false);
                        await CreatePipelineAsync(testDb, "RetiredExample", false, "Worker").ConfigureAwait(false);
                        BatteryRunService service = NewService(testDb, battery, root, dispatcher);

                        List<CaptainAssignmentOverride> judgeOnly = new List<CaptainAssignmentOverride> { new CaptainAssignmentOverride("Judge", judge.Id, null) };
                        await AssertThrowsAsync<ArgumentException>(() => service.StartAsync(Request(worker, "NoSuchPipelineExample", judgeOnly), null), "unknown pipeline").ConfigureAwait(false);
                        await AssertThrowsAsync<ArgumentException>(() => service.StartAsync(Request(worker, "RetiredExample", null), null), "inactive pipeline").ConfigureAwait(false);
                        await AssertThrowsAsync<ArgumentException>(() => service.StartAsync(Request(worker, "JudgeOnlyExample", judgeOnly), null), "a pipeline with no Worker stage has nothing to grade").ConfigureAwait(false);
                        await AssertThrowsAsync<ArgumentException>(() => service.StartAsync(Request(worker, null, judgeOnly), null), "overrides need a pipeline").ConfigureAwait(false);
                        await AssertThrowsAsync<ArgumentException>(() => service.StartAsync(Request(worker, PipelineName, null), null), "the Judge stage has no staffed captain").ConfigureAwait(false);
                        await AssertThrowsAsync<ArgumentException>(() => service.StartAsync(Request(worker, PipelineName, new List<CaptainAssignmentOverride>
                        {
                            new CaptainAssignmentOverride("Judge", judge.Id, null), new CaptainAssignmentOverride("Worker", judge.Id, null)
                        }), null), "the Worker entry must name the captain under test").ConfigureAwait(false);
                        await AssertThrowsAsync<ArgumentException>(() => service.StartAsync(Request(worker, PipelineName, new List<CaptainAssignmentOverride>
                        {
                            new CaptainAssignmentOverride("Judge", judge.Id, null), new CaptainAssignmentOverride("judge", judge.Id, null)
                        }), null), "a persona is staffed once").ConfigureAwait(false);
                        await AssertThrowsAsync<ArgumentException>(() => service.StartAsync(Request(worker, PipelineName, new List<CaptainAssignmentOverride>
                        {
                            new CaptainAssignmentOverride("Judge", "cpt_missing", null)
                        }), null), "an unknown staffed captain").ConfigureAwait(false);
                        AssertEqual(0, (await testDb.Driver.BatteryRuns.EnumerateAsync(null, null).ConfigureAwait(false)).Count, "a refused start stores nothing");
                        AssertEqual(0, dispatcher.Requests.Count, "a refused start dispatches nothing");
                    }
                }
                finally
                {
                    CleanUp(dispatcher, battery, root);
                }
            }).ConfigureAwait(false);

            await RunTest("PipelineRun_CarriesTheStaffingToEachTask_AndGradesEachStageAgainstItsStaffedCaptain", async () =>
            {
                string battery = BatteryPackFixtures.NewDirectory("battery");
                string root = BatteryPackFixtures.NewDirectory("fixtures");
                StagedDispatcher dispatcher = new StagedDispatcher();
                try
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        BatteryPackFixtures.WritePack(battery, "staffed", Manifest, new BatteryPackFixtures.PackFile("fixture/readme.txt", "fixture"));
                        Captain worker = await testDb.Driver.Captains.CreateAsync(new Captain("pipeline-worker")).ConfigureAwait(false);
                        Captain judge = await testDb.Driver.Captains.CreateAsync(new Captain("pipeline-judge")).ConfigureAwait(false);
                        await CreatePipelineAsync(testDb, PipelineName, true, "Worker", "Judge").ConfigureAwait(false);
                        dispatcher.JudgeCaptainId = judge.Id;
                        BatteryRunService service = NewService(testDb, battery, root, dispatcher);

                        BatteryRunRequest request = Request(worker, PipelineName, new List<CaptainAssignmentOverride> { new CaptainAssignmentOverride("Judge", judge.Id, null) });
                        request.CreateFixtureVessel = true;
                        BatteryRun queued = await service.StartAsync(request, null).ConfigureAwait(false);
                        await service.WaitAsync(queued.Id).ConfigureAwait(false);
                        BatteryRun? stored = await testDb.Driver.BatteryRuns.ReadAsync(queued.Id).ConfigureAwait(false);

                        AssertNotNull(stored, "the run is stored");
                        AssertEqual(BatteryRunStatusEnum.Completed, stored!.Status, stored.Error);
                        AssertEqual(2, dispatcher.Requests.Count);
                        foreach (BatteryDispatchRequest sent in dispatcher.Requests)
                        {
                            AssertEqual(PipelineName, sent.Pipeline, "each task names the pipeline");
                            AssertEqual(worker.Id, BatteryRunService.StaffedCaptainId(sent.CaptainOverrides, "Worker"), "the Worker entry is added for the captain under test");
                            AssertEqual(judge.Id, BatteryRunService.StaffedCaptainId(sent.CaptainOverrides, "Judge"));
                        }
                        AssertFalse(ReferenceEquals(dispatcher.Requests[0].CaptainOverrides, dispatcher.Requests[1].CaptainOverrides), "each task gets its own copy of the staffing");
                        AssertEqual("Passed,CouldNotRun", String.Join(",", stored.Results.Select(r => r.Grade)));
                        AssertContains(judge.Id, stored.Results[1].Reason!, "the wrong-captain reason names the staffed Judge captain");
                        AssertTrue(stored.Results.All(r => r.Pipeline == PipelineName), "each result records the pipeline");
                        AssertEqual(PipelineName, stored.Pipeline, "the stored run reads its pipeline back from its results");
                        AssertEqual(2, stored.CaptainOverrides!.Count, "the stored run reads its staffing back from its results");
                    }
                }
                finally
                {
                    CleanUp(dispatcher, battery, root);
                }
            }).ConfigureAwait(false);

            await RunTest("Dispatcher_PipelineRun_NamesThePipelineAndStaffing_AndStopsAtAFailedStageRunByAnotherCaptain", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    Voyage voyage = await testDb.Driver.Voyages.CreateAsync(new Voyage("battery", "test")).ConfigureAwait(false);
                    Captain worker = await testDb.Driver.Captains.CreateAsync(new Captain("pipeline-worker")).ConfigureAwait(false);
                    Captain judge = await testDb.Driver.Captains.CreateAsync(new Captain("pipeline-judge")).ConfigureAwait(false);
                    Captain stranger = await testDb.Driver.Captains.CreateAsync(new Captain("pipeline-stranger")).ConfigureAwait(false);
                    Mission workerStage = await testDb.Driver.Missions.CreateAsync(new Mission("battery", "test")
                    {
                        VoyageId = voyage.Id, CaptainId = stranger.Id, Persona = "Worker", StageOrder = 1, IsEvaluation = true,
                        Status = MissionStatusEnum.Failed, FailureReason = "build broke"
                    }).ConfigureAwait(false);
                    await testDb.Driver.Missions.CreateAsync(new Mission("battery", "test")
                    {
                        VoyageId = voyage.Id, Persona = "Judge", StageOrder = 2, IsEvaluation = true, Status = MissionStatusEnum.Pending
                    }).ConfigureAwait(false);
                    IAdmiralService admiral = DispatchProxy.Create<IAdmiralService, RecordingAdmiral>();
                    RecordingAdmiral recorder = (RecordingAdmiral)(object)admiral;
                    recorder.Voyage = voyage;
                    BatteryTaskDispatcher dispatcher = new BatteryTaskDispatcher(admiral, testDb.Driver, new LoggingModule(),
                        (_, _) => Task.CompletedTask, TimeSpan.FromMilliseconds(5));
                    BatteryDispatchRequest request = new BatteryDispatchRequest(new Vessel("battery", "/tmp/fixture"), worker, "task", "prompt", 60000)
                    {
                        Pipeline = PipelineName,
                        CaptainOverrides = new List<CaptainAssignmentOverride>
                        {
                            new CaptainAssignmentOverride("Worker", worker.Id, null), new CaptainAssignmentOverride("Judge", judge.Id, null)
                        }
                    };

                    BatteryDispatchResult result = await dispatcher.RunAsync(request).ConfigureAwait(false);

                    AssertEqual(PipelineName, recorder.Pipeline, "the voyage runs under the named pipeline");
                    AssertEqual(2, recorder.Overrides!.Count, "every staffed persona is sent");
                    AssertEqual(judge.Id, BatteryRunService.StaffedCaptainId(recorder.Overrides, "Judge"));
                    AssertFalse(result.TimedOut, "a failed stage with only Pending stages behind it ends the wait");
                    AssertEqual(workerStage.Id, result.Mission!.Id, "the failed stage is the graded mission");
                    AssertNotNull(result.FailureReason, "a stage run by another captain is reported");
                    AssertContains(stranger.Id, result.FailureReason!);
                    AssertContains(worker.Id, result.FailureReason!);
                }
            }).ConfigureAwait(false);

            await RunTest("SelectGradedStage_PrefersTheFirstFailedStage_ThenTheLatestCommit", () =>
            {
                Mission worker = new Mission("w", "d") { StageOrder = 1, Status = MissionStatusEnum.Complete, CommitHash = new string('a', 40) };
                Mission tester = new Mission("t", "d") { StageOrder = 2, Status = MissionStatusEnum.Complete, CommitHash = new string('b', 40) };
                Mission judge = new Mission("j", "d") { StageOrder = 3, Status = MissionStatusEnum.Complete };
                AssertEqual(tester.Id, BatteryTaskDispatcher.SelectGradedStage(new List<Mission> { judge, worker, tester })!.Id, "the latest stage with a commit");

                tester.Status = MissionStatusEnum.Failed;
                judge.Status = MissionStatusEnum.Cancelled;
                AssertEqual(tester.Id, BatteryTaskDispatcher.SelectGradedStage(new List<Mission> { judge, worker, tester })!.Id, "the first failed stage in stage order");

                Mission plain = new Mission("p", "d") { StageOrder = 1, Status = MissionStatusEnum.Complete };
                Mission last = new Mission("l", "d") { StageOrder = 2, Status = MissionStatusEnum.Complete };
                AssertEqual(last.Id, BatteryTaskDispatcher.SelectGradedStage(new List<Mission> { last, plain })!.Id, "no commit falls back to the last stage");
                AssertTrue(BatteryTaskDispatcher.SelectGradedStage(new List<Mission>()) == null, "no stage, no graded mission");
                return Task.CompletedTask;
            }).ConfigureAwait(false);

            await RunTest("StoppedByFailedStage_OnlyWhenEveryUnfinishedStageIsPending", () =>
            {
                Mission failed = new Mission("w", "d") { StageOrder = 1, Status = MissionStatusEnum.Failed };
                Mission pending = new Mission("j", "d") { StageOrder = 2, Status = MissionStatusEnum.Pending };
                Mission running = new Mission("t", "d") { StageOrder = 2, Status = MissionStatusEnum.InProgress };
                Mission done = new Mission("x", "d") { StageOrder = 1, Status = MissionStatusEnum.Complete };
                AssertTrue(BatteryTaskDispatcher.StoppedByFailedStage(new List<Mission> { failed, pending }));
                AssertFalse(BatteryTaskDispatcher.StoppedByFailedStage(new List<Mission> { failed, pending, running }), "a running stage is still awaited");
                AssertFalse(BatteryTaskDispatcher.StoppedByFailedStage(new List<Mission> { done, pending }), "no failed stage");
                return Task.CompletedTask;
            }).ConfigureAwait(false);

            await RunTest("StaffedCaptainId_MatchesThePersonaAndReadsANullPersonaAsWorker", () =>
            {
                List<CaptainAssignmentOverride> staffing = new List<CaptainAssignmentOverride>
                {
                    new CaptainAssignmentOverride("Worker", "cpt_worker", null),
                    new CaptainAssignmentOverride("Judge", "cpt_judge", null)
                };
                AssertEqual("cpt_judge", BatteryRunService.StaffedCaptainId(staffing, "judge"));
                AssertEqual("cpt_worker", BatteryRunService.StaffedCaptainId(staffing, null));
                AssertTrue(BatteryRunService.StaffedCaptainId(staffing, "Architect") == null, "an unstaffed persona has no captain");
                AssertTrue(BatteryRunService.StaffedCaptainId(null, "Worker") == null, "no staffing, no captain");
                return Task.CompletedTask;
            }).ConfigureAwait(false);

            await RunTest("Dispatcher_PipelineRun_CompletesPromptlyWithSkippedNonWorkerStages", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    DateTime startUtc = DateTime.UtcNow.AddSeconds(-30);
                    Voyage voyage = await testDb.Driver.Voyages.CreateAsync(new Voyage("battery", "test")).ConfigureAwait(false);
                    Captain architect = await testDb.Driver.Captains.CreateAsync(new Captain("pipeline-architect")).ConfigureAwait(false);
                    Captain worker = await testDb.Driver.Captains.CreateAsync(new Captain("pipeline-worker")).ConfigureAwait(false);
                    Captain judge = await testDb.Driver.Captains.CreateAsync(new Captain("pipeline-judge")).ConfigureAwait(false);

                    Mission architectStage = await testDb.Driver.Missions.CreateAsync(new Mission("battery", "test")
                    {
                        VoyageId = voyage.Id, CaptainId = architect.Id, Persona = "Architect", StageOrder = 1, IsEvaluation = true,
                        Status = MissionStatusEnum.Complete, CreatedUtc = startUtc, StartedUtc = startUtc
                    }).ConfigureAwait(false);
                    Mission workerStage = await testDb.Driver.Missions.CreateAsync(new Mission("battery", "test")
                    {
                        VoyageId = voyage.Id, CaptainId = worker.Id, Persona = "Worker", StageOrder = 2, IsEvaluation = true,
                        Status = MissionStatusEnum.Complete, CommitHash = new string('c', 40), CreatedUtc = startUtc.AddSeconds(1), StartedUtc = startUtc.AddSeconds(1)
                    }).ConfigureAwait(false);
                    Mission judgeStage = await testDb.Driver.Missions.CreateAsync(new Mission("battery", "test")
                    {
                        VoyageId = voyage.Id, CaptainId = judge.Id, Persona = "Judge", StageOrder = 3, IsEvaluation = true,
                        Status = MissionStatusEnum.Complete, CreatedUtc = startUtc.AddSeconds(2), StartedUtc = startUtc.AddSeconds(2)
                    }).ConfigureAwait(false);

                    await RecordStageCompletionEventsAsync(testDb, architectStage, DefinitionOfDoneEvaluationOutcomeEnum.Skipped, startUtc).ConfigureAwait(false);
                    await RecordStageCompletionEventsAsync(testDb, workerStage, DefinitionOfDoneEvaluationOutcomeEnum.Passed, startUtc.AddSeconds(1)).ConfigureAwait(false);
                    await RecordStageCompletionEventsAsync(testDb, judgeStage, DefinitionOfDoneEvaluationOutcomeEnum.NotVerifiable, startUtc.AddSeconds(2)).ConfigureAwait(false);

                    IAdmiralService admiral = DispatchProxy.Create<IAdmiralService, RecordingAdmiral>();
                    ((RecordingAdmiral)(object)admiral).Voyage = voyage;
                    BatteryTaskDispatcher dispatcher = new BatteryTaskDispatcher(admiral, testDb.Driver, new LoggingModule(),
                        (_, _) => Task.CompletedTask, TimeSpan.FromMilliseconds(5));
                    BatteryDispatchRequest request = new BatteryDispatchRequest(new Vessel("battery", "/tmp/fixture"), worker, "task", "prompt", 5000)
                    {
                        Pipeline = "ArchWorkerJudge",
                        CaptainOverrides = new List<CaptainAssignmentOverride>
                        {
                            new CaptainAssignmentOverride("Architect", architect.Id, null),
                            new CaptainAssignmentOverride("Worker", worker.Id, null),
                            new CaptainAssignmentOverride("Judge", judge.Id, null)
                        }
                    };

                    BatteryDispatchResult result = await dispatcher.RunAsync(request).ConfigureAwait(false);

                    AssertFalse(result.TimedOut, "passing multi-stage pipeline with Skipped/NotVerifiable non-Worker stages must not time out");
                    AssertTrue(result.FailureReason == null, "unexpected failure reason: " + result.FailureReason);
                    AssertEqual(workerStage.Id, result.Mission!.Id, "latest stage with a commit is graded");
                }
            }).ConfigureAwait(false);

            await RunTest("Dispatcher_PipelineRun_StopsPromptlyWhenFailedStageFollowsCompletedNonWorkerStage", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    DateTime startUtc = DateTime.UtcNow.AddSeconds(-30);
                    Voyage voyage = await testDb.Driver.Voyages.CreateAsync(new Voyage("battery", "test")).ConfigureAwait(false);
                    Captain architect = await testDb.Driver.Captains.CreateAsync(new Captain("pipeline-architect-stop")).ConfigureAwait(false);
                    Captain worker = await testDb.Driver.Captains.CreateAsync(new Captain("pipeline-worker-stop")).ConfigureAwait(false);
                    Captain judge = await testDb.Driver.Captains.CreateAsync(new Captain("pipeline-judge-stop")).ConfigureAwait(false);

                    Mission architectStage = await testDb.Driver.Missions.CreateAsync(new Mission("battery", "test")
                    {
                        VoyageId = voyage.Id, CaptainId = architect.Id, Persona = "Architect", StageOrder = 1, IsEvaluation = true,
                        Status = MissionStatusEnum.Complete, CreatedUtc = startUtc, StartedUtc = startUtc
                    }).ConfigureAwait(false);
                    Mission workerStage = await testDb.Driver.Missions.CreateAsync(new Mission("battery", "test")
                    {
                        VoyageId = voyage.Id, CaptainId = worker.Id, Persona = "Worker", StageOrder = 2, IsEvaluation = true,
                        Status = MissionStatusEnum.Failed, FailureReason = "compile failed", CreatedUtc = startUtc.AddSeconds(1), StartedUtc = startUtc.AddSeconds(1)
                    }).ConfigureAwait(false);
                    await testDb.Driver.Missions.CreateAsync(new Mission("battery", "test")
                    {
                        VoyageId = voyage.Id, Persona = "Judge", StageOrder = 3, IsEvaluation = true, Status = MissionStatusEnum.Pending
                    }).ConfigureAwait(false);

                    await RecordStageCompletionEventsAsync(testDb, architectStage, DefinitionOfDoneEvaluationOutcomeEnum.Skipped, startUtc).ConfigureAwait(false);

                    IAdmiralService admiral = DispatchProxy.Create<IAdmiralService, RecordingAdmiral>();
                    ((RecordingAdmiral)(object)admiral).Voyage = voyage;
                    BatteryTaskDispatcher dispatcher = new BatteryTaskDispatcher(admiral, testDb.Driver, new LoggingModule(),
                        (_, _) => Task.CompletedTask, TimeSpan.FromMilliseconds(5));
                    BatteryDispatchRequest request = new BatteryDispatchRequest(new Vessel("battery", "/tmp/fixture"), worker, "task", "prompt", 5000)
                    {
                        Pipeline = "ArchWorkerJudge",
                        CaptainOverrides = new List<CaptainAssignmentOverride>
                        {
                            new CaptainAssignmentOverride("Architect", architect.Id, null),
                            new CaptainAssignmentOverride("Worker", worker.Id, null),
                            new CaptainAssignmentOverride("Judge", judge.Id, null)
                        }
                    };

                    BatteryDispatchResult result = await dispatcher.RunAsync(request).ConfigureAwait(false);

                    AssertFalse(result.TimedOut, "StoppedByFailedStage with earlier Skipped non-Worker stage must not time out");
                    AssertEqual(workerStage.Id, result.Mission!.Id, "failed stage is graded");
                }
            }).ConfigureAwait(false);
        }

        #endregion

        #region Private-Methods

        private static BatteryRunRequest Request(Captain captain, string? pipeline, List<CaptainAssignmentOverride>? overrides)
        {
            return new BatteryRunRequest { CaptainId = captain.Id, PackId = "staffed", Pipeline = pipeline, CaptainOverrides = overrides };
        }

        private static async Task CreatePipelineAsync(TestDatabase testDb, string name, bool active, params string[] personas)
        {
            Pipeline pipeline = new Pipeline(name) { Active = active };
            for (int i = 0; i < personas.Length; i++) pipeline.Stages.Add(new PipelineStage(i + 1, personas[i]));
            await testDb.Driver.Pipelines.CreateAsync(pipeline).ConfigureAwait(false);
        }

        private static BatteryRunService NewService(TestDatabase testDb, string battery, string root, IBatteryTaskDispatcher dispatcher)
        {
            LoggingModule logging = new LoggingModule();
            return new BatteryRunService(testDb.Driver, logging, new BatteryPackCatalog(() => battery), new BatteryFixtureService(testDb.Driver, logging, root), dispatcher);
        }

        private static void CleanUp(StagedDispatcher dispatcher, string battery, string root)
        {
            foreach (string directory in dispatcher.Directories) Directory.Delete(directory, true);
            Directory.Delete(battery, true);
            Directory.Delete(root, true);
        }

        private static async Task RecordStageCompletionEventsAsync(
            TestDatabase testDb,
            Mission mission,
            DefinitionOfDoneEvaluationOutcomeEnum outcome,
            DateTime gateStartUtc)
        {
            DefinitionOfDoneEvaluationRecord gate = new DefinitionOfDoneEvaluationRecord
            {
                Outcome = outcome,
                CaptainId = mission.CaptainId,
                DockId = mission.DockId,
                CommitHash = mission.CommitHash,
                RecoveryAttempts = mission.RecoveryAttempts,
                StartedUtc = gateStartUtc.AddSeconds(1),
                CompletedUtc = gateStartUtc.AddSeconds(2)
            };
            await testDb.Driver.Events.CreateAsync(new ArmadaEvent(DefinitionOfDoneEvaluationRecord.EventType, "Gate finished")
            {
                MissionId = mission.Id,
                TenantId = mission.TenantId,
                UserId = mission.UserId,
                Payload = JsonSerializer.Serialize(gate)
            }).ConfigureAwait(false);
            await testDb.Driver.Events.CreateAsync(new ArmadaEvent("mission.work_produced", "Work produced")
            {
                MissionId = mission.Id,
                TenantId = mission.TenantId,
                UserId = mission.UserId,
                CreatedUtc = gate.CompletedUtc.AddSeconds(1)
            }).ConfigureAwait(false);
        }

        #endregion
    }
}
