namespace Armada.Test.Unit.Suites.Battery
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Text.Json;
    using System.Threading;
    using System.Threading.Tasks;
    using SyslogLogging;
    using Armada.Core;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Core.Services.Interfaces;
    using Armada.Test.Common;
    using Armada.Test.Unit.TestHelpers;

    /// <summary>
    /// Full Evaluate: probes, then one battery run, a verdict and narrative built only from counts, durable history,
    /// and the global-administrator gate.
    /// </summary>
    public sealed class FullEvaluateTests : TestSuite
    {
        #region Public-Members

        /// <inheritdoc />
        public override string Name => "Full Evaluate";

        #endregion

        #region Private-Members

        private const string Manifest = @"{
  ""schemaVersion"": 1, ""id"": ""eval"", ""name"": ""Eval"", ""version"": 2,
  ""fixture"": { ""path"": ""fixture"" },
  ""buildCommand"": ""git --version"", ""unitTestCommand"": ""git --version"",
  ""toolchain"": [ { ""name"": ""git"", ""executable"": ""git"", ""arguments"": [ ""--version"" ] } ],
  ""tasks"": [
    { ""id"": ""passes"", ""title"": ""Passes"", ""prompt"": ""p1"", ""toolchain"": [ ""git"" ], ""grader"": { ""type"": ""command"", ""commands"": [ { ""executable"": ""git"", ""arguments"": [ ""--version"" ] } ] } }
  ]
}";

        #endregion

        #region Private-Classes

        /// <summary>Returns a finished evaluation mission run by the requested captain with a gradable worktree.</summary>
        private sealed class PassingDispatcher : IBatteryTaskDispatcher
        {
            public int Calls { get; private set; } = 0;

            public List<string> Directories { get; } = new List<string>();

            public TaskCompletionSource<bool>? Gate { get; set; } = null;

            public async Task<BatteryDispatchResult> RunAsync(BatteryDispatchRequest request, CancellationToken token = default)
            {
                Calls++;
                if (Gate != null) await Gate.Task.ConfigureAwait(false);
                string directory = BatteryPackFixtures.NewDirectory("eval-dock");
                Directories.Add(directory);
                Mission mission = new Mission(request.Title, request.Description)
                {
                    IsEvaluation = true,
                    CaptainId = request.Captain.Id,
                    Status = MissionStatusEnum.WorkProduced
                };
                return new BatteryDispatchResult { VoyageId = "vyg_eval", Mission = mission, Workspace = new LocalBatteryWorkspace(directory) };
            }
        }

        #endregion

        #region Protected-Methods

        /// <inheritdoc />
        protected override async Task RunTestsAsync()
        {
            await RunTest("Start_ProbesThenRunsTheBattery_AndRecordsAHealthyVerdictFromTheCounts", async () =>
            {
                string battery = BatteryPackFixtures.NewDirectory("battery");
                string root = BatteryPackFixtures.NewDirectory("fixtures");
                PassingDispatcher dispatcher = new PassingDispatcher();
                try
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        BatteryPackFixtures.WritePack(battery, "eval", Manifest, new BatteryPackFixtures.PackFile("fixture/readme.txt", "fixture"));
                        Captain captain = await testDb.Driver.Captains.CreateAsync(new Captain("eval-captain")).ConfigureAwait(false);
                        List<long> latencies = new List<long> { 300, 100 };
                        int probes = 0;
                        FullEvaluateService service = NewService(testDb, battery, root, dispatcher, (auth, id, token) =>
                        {
                            long latency = latencies[probes++];
                            return Task.FromResult(new CaptainModelProbeResult { CaptainId = id, Success = true, LatencyMs = latency });
                        });

                        FullEvaluation started = await service.StartAsync(Admin(), new FullEvaluationRequest
                        {
                            CaptainId = captain.Id, PackId = "eval", ProbeCount = 2, CreateFixtureVessel = true
                        }).ConfigureAwait(false);
                        AssertEqual(FullEvaluationStatusEnum.Running, started.Status, "the start returns before the work ends");
                        await service.WaitAsync(started.Id).ConfigureAwait(false);

                        FullEvaluation? stored = await service.GetAsync(Admin(), started.Id).ConfigureAwait(false);
                        AssertNotNull(stored, "the evaluation is in the history");
                        AssertEqual(FullEvaluationStatusEnum.Completed, stored!.Status, stored.Error);
                        AssertEqual(2, stored.Probes.Count);
                        AssertEqual(1, dispatcher.Calls, "the battery ran its one task");
                        AssertNotNull(stored.BatteryRunId);
                        AssertEqual(BatteryRunStatusEnum.Completed, stored.BatteryStatus);
                        AssertEqual(1, stored.BatteryPassed);
                        AssertEqual(FullEvaluationVerdictEnum.Healthy, stored.Verdict);
                        AssertContains("Probes: 2 of 2 passed (median latency 100 ms)", stored.Narrative!);
                        AssertContains("1 of 1 tasks passed, 0 failed, 0 could not run", stored.Narrative!);
                        AssertContains("Verdict: Healthy", stored.Narrative!);

                        List<FullEvaluation> listed = await service.ListAsync(Admin(), captain.Id, 10).ConfigureAwait(false);
                        AssertEqual(1, listed.Count, "the start and end records are one evaluation");
                        AssertEqual(0, (await service.ListAsync(Admin(), "cpt_other", 10).ConfigureAwait(false)).Count, "the captain filter applies");
                    }
                }
                finally
                {
                    CleanUp(dispatcher, battery, root);
                }
            }).ConfigureAwait(false);

            await RunTest("Start_SkipsTheBatteryWhenEveryProbeFails_AndReportsUnreachable", async () =>
            {
                string battery = BatteryPackFixtures.NewDirectory("battery");
                string root = BatteryPackFixtures.NewDirectory("fixtures");
                PassingDispatcher dispatcher = new PassingDispatcher();
                try
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        BatteryPackFixtures.WritePack(battery, "eval", Manifest, new BatteryPackFixtures.PackFile("fixture/readme.txt", "fixture"));
                        Captain captain = await testDb.Driver.Captains.CreateAsync(new Captain("eval-captain")).ConfigureAwait(false);
                        FullEvaluateService service = NewService(testDb, battery, root, dispatcher,
                            (auth, id, token) => throw new InvalidOperationException("endpoint refused the connection"));

                        FullEvaluation started = await service.StartAsync(Admin(), new FullEvaluationRequest { CaptainId = captain.Id, PackId = "eval" }).ConfigureAwait(false);
                        await service.WaitAsync(started.Id).ConfigureAwait(false);
                        FullEvaluation stored = (await service.GetAsync(Admin(), started.Id).ConfigureAwait(false))!;

                        AssertEqual(FullEvaluationStatusEnum.Completed, stored.Status);
                        AssertEqual(FullEvaluationVerdictEnum.Unreachable, stored.Verdict);
                        AssertEqual(0, dispatcher.Calls, "no battery task is dispatched");
                        AssertTrue(stored.BatteryRunId == null, "no battery run starts");
                        AssertContains("endpoint refused the connection", stored.Probes.Single().Error!, "a probe that throws is recorded as a failed probe");
                        AssertContains("Probes: 0 of 1 passed", stored.Narrative!);
                        AssertContains("not run (every probe failed", stored.Narrative!);
                    }
                }
                finally
                {
                    CleanUp(dispatcher, battery, root);
                }
            }).ConfigureAwait(false);

            await RunTest("Start_IsRefused_ForNonAdministratorsUnknownInputsAndASecondRunOnTheSameCaptain", async () =>
            {
                string battery = BatteryPackFixtures.NewDirectory("battery");
                string root = BatteryPackFixtures.NewDirectory("fixtures");
                PassingDispatcher dispatcher = new PassingDispatcher { Gate = new TaskCompletionSource<bool>() };
                try
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        BatteryPackFixtures.WritePack(battery, "eval", Manifest, new BatteryPackFixtures.PackFile("fixture/readme.txt", "fixture"));
                        Captain captain = await testDb.Driver.Captains.CreateAsync(new Captain("eval-captain")).ConfigureAwait(false);
                        FullEvaluateService service = NewService(testDb, battery, root, dispatcher,
                            (auth, id, token) => Task.FromResult(new CaptainModelProbeResult { CaptainId = id, Success = true, LatencyMs = 5 }));
                        AuthContext tenantAdmin = AuthContext.Authenticated(Constants.DefaultTenantId, Constants.DefaultUserId, false, true, "Bearer");

                        await AssertThrowsAsync<UnauthorizedAccessException>(() => service.StartAsync(tenantAdmin, new FullEvaluationRequest { CaptainId = captain.Id, PackId = "eval" }), "a tenant administrator").ConfigureAwait(false);
                        await AssertThrowsAsync<UnauthorizedAccessException>(() => service.ListAsync(tenantAdmin, null, 10), "the history is for global administrators").ConfigureAwait(false);
                        await AssertThrowsAsync<ArgumentException>(() => service.StartAsync(Admin(), new FullEvaluationRequest { CaptainId = "cpt_missing", PackId = "eval" }), "unknown captain").ConfigureAwait(false);
                        await AssertThrowsAsync<ArgumentException>(() => service.StartAsync(Admin(), new FullEvaluationRequest { CaptainId = captain.Id, PackId = "nope" }), "unknown pack").ConfigureAwait(false);
                        AssertEqual(0, (await service.ListAsync(Admin(), null, 10).ConfigureAwait(false)).Count, "a refused start records nothing");

                        FullEvaluation first = await service.StartAsync(Admin(), new FullEvaluationRequest { CaptainId = captain.Id, PackId = "eval", CreateFixtureVessel = true }).ConfigureAwait(false);
                        await AssertThrowsAsync<InvalidOperationException>(() => service.StartAsync(Admin(), new FullEvaluationRequest { CaptainId = captain.Id, PackId = "eval" }), "one evaluation per captain at a time").ConfigureAwait(false);
                        AssertEqual(FullEvaluationStatusEnum.Running, (await service.GetAsync(Admin(), first.Id).ConfigureAwait(false))!.Status, "a running evaluation reads as Running");
                        dispatcher.Gate.SetResult(true);
                        await service.WaitAsync(first.Id).ConfigureAwait(false);
                        AssertEqual(5, new FullEvaluationRequest { ProbeCount = 10 }.ProbeCount, "the probe count is clamped to 5");
                    }
                }
                finally
                {
                    CleanUp(dispatcher, battery, root);
                }
            }).ConfigureAwait(false);

            await RunTest("History_ReportsAnEvaluationLeftRunningByAStoppedAdmiralAsInterrupted", async () =>
            {
                string battery = BatteryPackFixtures.NewDirectory("battery");
                string root = BatteryPackFixtures.NewDirectory("fixtures");
                PassingDispatcher dispatcher = new PassingDispatcher();
                try
                {
                    using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                    {
                        FullEvaluation orphan = new FullEvaluation { CaptainId = "cpt_gone", PackId = "eval", Status = FullEvaluationStatusEnum.Running };
                        await testDb.Driver.Events.CreateAsync(new ArmadaEvent(FullEvaluateService.EventType, "started")
                        {
                            CaptainId = orphan.CaptainId,
                            Payload = JsonSerializer.Serialize(orphan)
                        }).ConfigureAwait(false);
                        FullEvaluateService service = NewService(testDb, battery, root, dispatcher,
                            (auth, id, token) => Task.FromResult(new CaptainModelProbeResult { CaptainId = id, Success = true }));

                        FullEvaluation? read = await service.GetAsync(Admin(), orphan.Id).ConfigureAwait(false);
                        AssertNotNull(read);
                        AssertEqual(FullEvaluationStatusEnum.Interrupted, read!.Status);
                        AssertEqual(FullEvaluateService.InterruptedReason, read.Error);
                        AssertEqual(FullEvaluationVerdictEnum.Inconclusive, read.Verdict);
                        AssertTrue(await service.GetAsync(Admin(), "fev_missing").ConfigureAwait(false) == null, "an unknown evaluation is not found");
                    }
                }
                finally
                {
                    CleanUp(dispatcher, battery, root);
                }
            }).ConfigureAwait(false);

            await RunTest("Decide_UsesOnlyTheCounts", () =>
            {
                FullEvaluation evaluation = new FullEvaluation
                {
                    PackId = "eval",
                    Status = FullEvaluationStatusEnum.Completed,
                    BatteryStatus = BatteryRunStatusEnum.Completed,
                    BatteryPassed = 2,
                    BatteryFailed = 1,
                    BatteryCouldNotRun = 1
                };
                evaluation.Probes.Add(new CaptainModelProbeResult { Success = true, LatencyMs = 10 });
                AssertEqual(FullEvaluationVerdictEnum.Degraded, FullEvaluateService.Decide(evaluation), "a failed graded task");
                string narrative = FullEvaluateService.BuildNarrative(evaluation, FullEvaluationVerdictEnum.Degraded);
                AssertContains("2 of 4 tasks passed, 1 failed, 1 could not run", narrative);

                evaluation.BatteryFailed = 0;
                AssertEqual(FullEvaluationVerdictEnum.Healthy, FullEvaluateService.Decide(evaluation));
                evaluation.Probes.Add(new CaptainModelProbeResult { Success = false, Error = "timeout" });
                AssertEqual(FullEvaluationVerdictEnum.Degraded, FullEvaluateService.Decide(evaluation), "a failed probe");
                evaluation.BatteryPassed = 0;
                AssertEqual(FullEvaluationVerdictEnum.Inconclusive, FullEvaluateService.Decide(evaluation), "no graded task");
                evaluation.BatteryPassed = 1;
                evaluation.BatteryStatus = BatteryRunStatusEnum.Interrupted;
                AssertEqual(FullEvaluationVerdictEnum.Inconclusive, FullEvaluateService.Decide(evaluation), "an unfinished battery run");
                return Task.CompletedTask;
            }).ConfigureAwait(false);
        }

        #endregion

        #region Private-Methods

        private static AuthContext Admin()
        {
            return AuthContext.Authenticated(Constants.DefaultTenantId, Constants.DefaultUserId, true, false, "Bearer");
        }

        private static FullEvaluateService NewService(
            TestDatabase testDb,
            string battery,
            string root,
            IBatteryTaskDispatcher dispatcher,
            Func<AuthContext, string, CancellationToken, Task<CaptainModelProbeResult>> probe)
        {
            LoggingModule logging = new LoggingModule();
            BatteryRunService runs = new BatteryRunService(testDb.Driver, logging, new BatteryPackCatalog(() => battery), new BatteryFixtureService(testDb.Driver, logging, root), dispatcher);
            return new FullEvaluateService(testDb.Driver, logging, runs, probe, TimeSpan.Zero);
        }

        private static void CleanUp(PassingDispatcher dispatcher, string battery, string root)
        {
            foreach (string directory in dispatcher.Directories) Directory.Delete(directory, true);
            Directory.Delete(battery, true);
            Directory.Delete(root, true);
        }

        #endregion
    }
}
