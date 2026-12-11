namespace Armada.Test.Unit.Suites.Services
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Data.Sqlite;
    using SyslogLogging;
    using Armada.Core.Database;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Core.Services.Interfaces;
    using Armada.Core.Settings;
    using Armada.Test.Common;
    using Armada.Test.Unit.TestHelpers;
    using StubGitService = global::Test.Shared.Infrastructure.StubGitService;
    using TestResourcePressure = global::Test.Shared.Infrastructure.TestResourcePressure;

    /// <summary>
    /// Stage time budgets and the first-response timeout: value precedence, the overrun verdict, the reroute and
    /// escalation decision, the in-memory first-response figures and the OverBudget voyage blocker.
    /// </summary>
    public sealed class StageTimeBudgetTests : TestSuite
    {
        #region Public-Members

        /// <inheritdoc />
        public override string Name => "Stage Time Budget";

        #endregion

        #region Private-Members

        private static readonly DateTime _Now = new DateTime(2026, 6, 15, 12, 0, 0, DateTimeKind.Utc);

        #endregion

        #region Protected-Methods

        /// <inheritdoc />
        protected override async Task RunTestsAsync()
        {
            await RunTest("Resolve_TakesEachValueFromTheMostSpecificLevelThatSetsIt", () =>
            {
                StageTimeSettings server = new StageTimeSettings { FirstResponseTimeoutMs = 600000, StageBudgetMinutes = 90, OverrunAction = OverrunActionEnum.WarnOnly };
                PipelineStage stage = new PipelineStage(1, "Worker") { StageBudgetMinutes = 30 };
                Persona persona = new Persona("Worker", "persona.worker") { FirstResponseTimeoutMs = 120000 };
                Captain captain = new Captain("c") { FirstResponseTimeoutMs = 60000, OverrunAction = OverrunActionEnum.Fail };
                ModelEndpoint endpoint = new ModelEndpoint { FirstResponseTimeoutMs = 30000 };

                StageTimeResolution all = StageTimeResolver.Resolve(stage, persona, captain, endpoint, server);
                AssertEqual(120000, all.FirstResponseTimeoutMs!.Value, "the persona sets the timeout above the captain and endpoint");
                AssertEqual(StageTimeResolution.SourcePersona, all.FirstResponseTimeoutSource);
                AssertEqual(30, all.StageBudgetMinutes!.Value, "the stage budget wins");
                AssertEqual(StageTimeResolution.SourceStage, all.StageBudgetSource);
                AssertEqual(OverrunActionEnum.Fail, all.OverrunAction, "the captain sets the action when stage and persona do not");
                AssertEqual(StageTimeResolution.SourceCaptain, all.OverrunActionSource);

                StageTimeResolution endpointOnly = StageTimeResolver.Resolve(null, null, new Captain("c"), endpoint, server);
                AssertEqual(30000, endpointOnly.FirstResponseTimeoutMs!.Value);
                AssertEqual(StageTimeResolution.SourceEndpoint, endpointOnly.FirstResponseTimeoutSource);
                AssertEqual(90, endpointOnly.StageBudgetMinutes!.Value, "the server budget applies when no level sets one");
                AssertEqual(OverrunActionEnum.WarnOnly, endpointOnly.OverrunAction);
                AssertEqual(StageTimeResolution.SourceServer, endpointOnly.OverrunActionSource);

                StageTimeResolution restart = StageTimeResolver.Resolve(stage, persona, captain, endpoint, server, 45);
                AssertEqual(45, restart.StageBudgetMinutes!.Value, "a restart budget beats every level");
                AssertEqual(StageTimeResolution.SourceRestart, restart.StageBudgetSource);

                StageTimeResolution none = StageTimeResolver.Resolve(null, null, null, null, new StageTimeSettings());
                AssertNull(none.FirstResponseTimeoutMs, "no level and no server default leaves the timeout off");
                AssertNull(none.StageBudgetMinutes, "no level and no server default leaves the budget off");
                return Task.CompletedTask;
            }).ConfigureAwait(false);

            await RunTest("Evaluate_FirstResponseTimeoutMeasuresOnlyTheCurrentRunWithoutOutput", () =>
            {
                StageTimeResolution resolution = new StageTimeResolution { FirstResponseTimeoutMs = 60000 };
                Mission mission = new Mission("m", "d") { ProcessStartedUtc = _Now.AddMinutes(-2), StageRunMs = 3600000 };

                StageTimeVerdict silent = StageTimeBudget.Evaluate(resolution, mission, null, _Now);
                AssertEqual(StageTimeOverrunKindEnum.FirstResponseTimeout, silent.Kind);
                AssertEqual(120000L, silent.CurrentRunMs);

                StageTimeVerdict answered = StageTimeBudget.Evaluate(resolution, mission, _Now.AddMinutes(-1), _Now);
                AssertEqual(StageTimeOverrunKindEnum.None, answered.Kind, "output after the run start clears the timeout");

                StageTimeVerdict staleOutput = StageTimeBudget.Evaluate(resolution, mission, _Now.AddMinutes(-10), _Now);
                AssertEqual(StageTimeOverrunKindEnum.FirstResponseTimeout, staleOutput.Kind, "output from an earlier run does not count");

                Mission notStarted = new Mission("m", "d");
                AssertEqual(StageTimeOverrunKindEnum.None, StageTimeBudget.Evaluate(resolution, notStarted, null, _Now).Kind);
                return Task.CompletedTask;
            }).ConfigureAwait(false);

            await RunTest("Evaluate_BudgetCountsEndedRunsPlusTheCurrentRun", () =>
            {
                StageTimeResolution resolution = new StageTimeResolution { StageBudgetMinutes = 10 };
                Mission mission = new Mission("m", "d") { ProcessStartedUtc = _Now.AddMinutes(-4), StageRunMs = 5 * 60000L };
                StageTimeVerdict under = StageTimeBudget.Evaluate(resolution, mission, _Now.AddMinutes(-3), _Now);
                AssertEqual(StageTimeOverrunKindEnum.None, under.Kind);
                AssertEqual(9 * 60000L, under.StageElapsedMs, "ended runs plus the current run");

                mission.StageRunMs = 7 * 60000L;
                StageTimeVerdict over = StageTimeBudget.Evaluate(resolution, mission, _Now.AddMinutes(-3), _Now);
                AssertEqual(StageTimeOverrunKindEnum.OverBudget, over.Kind, "a relaunch on the same captain keeps the time already spent");
                AssertEqual(10 * 60000L, over.LimitMs);
                return Task.CompletedTask;
            }).ConfigureAwait(false);

            await RunTest("Decide_ReroutesThenEscalatesAndNeverMovesPinnedOrEvaluationWork", () =>
            {
                Mission plain = new Mission("m", "d");
                AssertEqual(StageOverrunDecisionEnum.WarnOnly, StageTimeBudget.Decide(OverrunActionEnum.WarnOnly, plain, CaptainTierEnum.Standard, 0, 1));
                AssertEqual(StageOverrunDecisionEnum.Fail, StageTimeBudget.Decide(OverrunActionEnum.Fail, plain, CaptainTierEnum.Standard, 0, 1));
                AssertEqual(StageOverrunDecisionEnum.Reroute, StageTimeBudget.Decide(OverrunActionEnum.RerouteThenEscalate, plain, CaptainTierEnum.Standard, 0, 1));
                AssertEqual(StageOverrunDecisionEnum.Escalate, StageTimeBudget.Decide(OverrunActionEnum.RerouteThenEscalate, plain, CaptainTierEnum.Standard, 1, 1),
                    "reroutes used up raises the tier floor");
                AssertEqual(StageOverrunDecisionEnum.ReportOnly, StageTimeBudget.Decide(OverrunActionEnum.RerouteThenEscalate, plain, CaptainTierEnum.Premium, 1, 1),
                    "no tier above Premium");

                Mission evaluation = new Mission("m", "d") { IsEvaluation = true };
                Mission requested = new Mission("m", "d") { RequestedCaptainId = "cpt_example" };
                Mission pinned = new Mission("m", "d") { PreferredModel = "example-model-1" };
                Mission tierFloor = new Mission("m", "d") { PreferredModel = "mid" };
                AssertFalse(StageTimeBudget.CanReroute(evaluation), "evaluation work stays");
                AssertFalse(StageTimeBudget.CanReroute(requested), "a requested captain stays");
                AssertFalse(StageTimeBudget.CanReroute(pinned), "a concrete model pin stays");
                AssertTrue(StageTimeBudget.CanReroute(tierFloor), "a tier selector is not a pin");
                AssertEqual(StageOverrunDecisionEnum.ReportOnly, StageTimeBudget.Decide(OverrunActionEnum.RerouteThenEscalate, requested, CaptainTierEnum.Economy, 0, 1));
                return Task.CompletedTask;
            }).ConfigureAwait(false);

            await RunTest("NextTierSelector_StepsOneTierAboveTheCaptainOnly", () =>
            {
                AssertEqual("mid", StageTimeBudget.NextTierSelector(CaptainTierEnum.Economy, null));
                AssertEqual("high", StageTimeBudget.NextTierSelector(CaptainTierEnum.Standard, null));
                AssertNull(StageTimeBudget.NextTierSelector(CaptainTierEnum.Premium, null));
                AssertNull(StageTimeBudget.NextTierSelector(CaptainTierEnum.Standard, "high"), "the floor is already at the next tier");
                AssertEqual("high", StageTimeBudget.NextTierSelector(CaptainTierEnum.Standard, "mid"));
                return Task.CompletedTask;
            }).ConfigureAwait(false);

            await RunTest("Percentile_UsesTheNearestRank", () =>
            {
                List<long> values = new List<long> { 10, 20, 30, 40, 50, 60, 70, 80, 90, 100 };
                AssertEqual(50L, StageTimeObservations.Percentile(values, 50)!.Value);
                AssertEqual(100L, StageTimeObservations.Percentile(values, 95)!.Value);
                AssertEqual(10L, StageTimeObservations.Percentile(new List<long> { 10 }, 95)!.Value);
                AssertNull(StageTimeObservations.Percentile(new List<long>(), 50));
                return Task.CompletedTask;
            }).ConfigureAwait(false);

            await RunTest("Observations_SummarizeResponsesAndTimeoutsPerCaptainAndEndpoint", () =>
            {
                StageTimeObservations.Reset();
                try
                {
                    StageTimeObservations.RecordFirstResponse("cpt_speed_a", "mep_speed_a", 1000);
                    StageTimeObservations.RecordFirstResponse("cpt_speed_a", "mep_speed_a", 3000);
                    StageTimeObservations.RecordFirstResponse("cpt_speed_a", null, 2000);
                    StageTimeObservations.RecordTimeout("cpt_speed_a", "mep_speed_a");

                    FirstResponseSummary captain = StageTimeObservations.SummarizeCaptain("cpt_speed_a");
                    AssertEqual(3, captain.Count);
                    AssertEqual(1, captain.Timeouts);
                    AssertEqual(2000L, captain.P50Ms!.Value);

                    FirstResponseSummary endpoint = StageTimeObservations.SummarizeEndpoint("mep_speed_a");
                    AssertEqual(2, endpoint.Count);
                    AssertEqual(1, endpoint.Timeouts);

                    FirstResponseSummary unknown = StageTimeObservations.SummarizeCaptain("cpt_speed_unknown");
                    AssertEqual(0, unknown.Count);
                    AssertNull(unknown.P50Ms);
                }
                finally
                {
                    StageTimeObservations.Reset();
                }
                return Task.CompletedTask;
            }).ConfigureAwait(false);

            await RunTest("VoyageBlocker_NamesOverBudgetOnlyForTheCaptainThatOverran", () =>
            {
                StageTimeObservations.Reset();
                try
                {
                    Voyage voyage = new Voyage("v", "d") { Status = VoyageStatusEnum.InProgress };
                    Mission running = new Mission("Worker stage", "d")
                    {
                        Persona = "Worker",
                        StageOrder = 1,
                        Status = MissionStatusEnum.InProgress,
                        CaptainId = "cpt_overran",
                        StartedUtc = _Now.AddHours(-2)
                    };
                    List<Mission> missions = new List<Mission> { running };
                    AssertEqual(VoyageBlockerReasonEnum.Running, Explain(voyage, missions).Reason);

                    StageTimeObservations.MarkOverBudget(new StageOverBudgetEntry
                    {
                        MissionId = running.Id,
                        CaptainId = "cpt_overran",
                        Detail = "ran 2 h against a 90 min budget",
                        DetectedUtc = _Now.AddMinutes(-5)
                    });
                    VoyageBlocker blocker = Explain(voyage, missions);
                    AssertEqual(VoyageBlockerReasonEnum.OverBudget, blocker.Reason);
                    AssertEqual(VoyageBlockerOwnerEnum.Operator, blocker.Owner);
                    AssertEqual(VoyageBlockerActionEnum.RestartStage, blocker.NextAction);
                    AssertEqual(_Now.AddMinutes(-5), blocker.SinceUtc);

                    running.CaptainId = "cpt_next";
                    AssertEqual(VoyageBlockerReasonEnum.Running, Explain(voyage, missions).Reason, "a rerouted stage is running again, not over budget");

                    StageTimeObservations.ClearOverBudget(running.Id);
                    AssertNull(StageTimeObservations.GetOverBudget(running.Id));
                }
                finally
                {
                    StageTimeObservations.Reset();
                }
                return Task.CompletedTask;
            }).ConfigureAwait(false);

            await RunTest("FailForStageTime_SkipsSideEffectsWhenStatusMovedConcurrently", async () =>
            {
                StageTimeObservations.Reset();
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    ArmadaSettings settings = CreateTestSettings();
                    try
                    {
                        AdmiralService admiral = CreateAdmiral(testDb, settings, out ICaptainService captains, out _);
                        Vessel vessel = await testDb.Driver.Vessels.CreateAsync(new Vessel("stage-fail-race", "https://github.com/example/repo.git")).ConfigureAwait(false);
                        Voyage voyage = await testDb.Driver.Voyages.CreateAsync(new Voyage("Fail Race Voyage") { Status = VoyageStatusEnum.InProgress }).ConfigureAwait(false);

                        // 1. Pre-check catches transition before stopping any process.
                        Captain captainPre = await testDb.Driver.Captains.CreateAsync(new Captain("cpt_fail_pre")
                        {
                            State = CaptainStateEnum.Working,
                            ProcessId = 8122
                        }).ConfigureAwait(false);
                        Dock dockPre = await testDb.Driver.Docks.CreateAsync(new Dock
                        {
                            VesselId = vessel.Id,
                            CaptainId = captainPre.Id,
                            BranchName = "armada/cpt/fail-pre",
                            Active = true
                        }).ConfigureAwait(false);
                        Mission missionPre = await testDb.Driver.Missions.CreateAsync(new Mission("Pre fail stage", "d")
                        {
                            Persona = "Worker",
                            VesselId = vessel.Id,
                            VoyageId = voyage.Id,
                            CaptainId = captainPre.Id,
                            DockId = dockPre.Id,
                            BranchName = "armada/cpt/fail-pre",
                            Status = MissionStatusEnum.InProgress,
                            StartedUtc = DateTime.UtcNow.AddHours(-2)
                        }).ConfigureAwait(false);
                        captainPre.CurrentMissionId = missionPre.Id;
                        captainPre.CurrentDockId = dockPre.Id;
                        await testDb.Driver.Captains.UpdateAsync(captainPre).ConfigureAwait(false);

                        int stopCalls = 0;
                        captains.OnStopAgent = _ =>
                        {
                            stopCalls++;
                            return Task.CompletedTask;
                        };

                        Mission stalePre = (await testDb.Driver.Missions.ReadAsync(missionPre.Id).ConfigureAwait(false))!;
                        Mission movedPre = (await testDb.Driver.Missions.ReadAsync(missionPre.Id).ConfigureAwait(false))!;
                        movedPre.Status = MissionStatusEnum.WorkProduced;
                        await testDb.Driver.Missions.UpdateAsync(movedPre).ConfigureAwait(false);

                        bool preFailed = await admiral.FailForStageTimeAsync(stalePre, captainPre, "used 2 h of 10 min", CancellationToken.None).ConfigureAwait(false);
                        AssertFalse(preFailed, "pre-check refuses stage-time failure when already moved to WorkProduced");
                        AssertEqual(0, stopCalls, "pre-check returns before stopping the process");

                        // 2. Mid-stop race: DB moves to WorkProduced while stopping -> TryWriteAsync refuses and skips all side effects.
                        Captain captain = await testDb.Driver.Captains.CreateAsync(new Captain("cpt_fail_race")
                        {
                            State = CaptainStateEnum.Working,
                            ProcessId = 8123
                        }).ConfigureAwait(false);
                        Dock dock = await testDb.Driver.Docks.CreateAsync(new Dock
                        {
                            VesselId = vessel.Id,
                            CaptainId = captain.Id,
                            BranchName = "armada/cpt/fail-race",
                            Active = true
                        }).ConfigureAwait(false);
                        Mission mission = await testDb.Driver.Missions.CreateAsync(new Mission("Running stage", "d")
                        {
                            Persona = "Worker",
                            VesselId = vessel.Id,
                            VoyageId = voyage.Id,
                            CaptainId = captain.Id,
                            DockId = dock.Id,
                            BranchName = "armada/cpt/fail-race",
                            Status = MissionStatusEnum.InProgress,
                            StartedUtc = DateTime.UtcNow.AddHours(-2)
                        }).ConfigureAwait(false);
                        captain.CurrentMissionId = mission.Id;
                        captain.CurrentDockId = dock.Id;
                        await testDb.Driver.Captains.UpdateAsync(captain).ConfigureAwait(false);

                        Mission dependent = await testDb.Driver.Missions.CreateAsync(new Mission("Judge stage", "d")
                        {
                            Persona = "Judge",
                            VesselId = vessel.Id,
                            VoyageId = voyage.Id,
                            DependsOnMissionId = mission.Id,
                            Status = MissionStatusEnum.Pending
                        }).ConfigureAwait(false);

                        captains.OnStopAgent = async _ =>
                        {
                            Mission raced = (await testDb.Driver.Missions.ReadAsync(mission.Id).ConfigureAwait(false))!;
                            raced.Status = MissionStatusEnum.WorkProduced;
                            await testDb.Driver.Missions.UpdateAsync(raced).ConfigureAwait(false);
                        };

                        Mission staleCopy = (await testDb.Driver.Missions.ReadAsync(mission.Id).ConfigureAwait(false))!;
                        bool failed = await admiral.FailForStageTimeAsync(staleCopy, captain, "used 2 h of 10 min", CancellationToken.None).ConfigureAwait(false);
                        AssertFalse(failed, "concurrent transition to WorkProduced refuses stage-time failure");

                        Mission stored = (await testDb.Driver.Missions.ReadAsync(mission.Id).ConfigureAwait(false))!;
                        AssertEqual(MissionStatusEnum.WorkProduced, stored.Status);
                        AssertEqual(MissionStatusEnum.Pending, (await testDb.Driver.Missions.ReadAsync(dependent.Id).ConfigureAwait(false))!.Status, "dependents are not cancelled");
                        AssertTrue((await testDb.Driver.Docks.ReadAsync(dock.Id).ConfigureAwait(false))!.Active, "dock is not reclaimed");
                        AssertEqual(CaptainStateEnum.Working, (await testDb.Driver.Captains.ReadAsync(captain.Id).ConfigureAwait(false))!.State, "captain is not released");
                        List<ArmadaEvent> events = await testDb.Driver.Events.EnumerateByMissionAsync(mission.Id, 20).ConfigureAwait(false);
                        AssertEqual(0, events.Count(e => e.EventType == "mission.failed" || e.EventType == StageTimeBudget.OverBudgetEventType));
                        ProductionFactPage<MissionAttemptFact> facts = await testDb.Driver.MissionAttemptFacts.EnumerateAsync(
                            new ProductionFactQuery()).ConfigureAwait(false);
                        AssertEqual(0, facts.Items.Count(f => f.MissionId == mission.Id));
                    }
                    finally
                    {
                        StageTimeObservations.Reset();
                        CleanupSettingsDirs(settings);
                    }
                }
            }).ConfigureAwait(false);

            await RunTest("RerouteForStageTime_SkipsSideEffectsWhenStatusMovedConcurrently", async () =>
            {
                StageTimeObservations.Reset();
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    ArmadaSettings settings = CreateTestSettings();
                    try
                    {
                        AdmiralService admiral = CreateAdmiral(testDb, settings, out ICaptainService captains, out _);
                        admiral.StageRunStoreOverride = new StageRunStore(() => new SqliteConnection(testDb.ConnectionString), DatabaseTypeEnum.Sqlite);
                        Vessel vessel = await testDb.Driver.Vessels.CreateAsync(new Vessel("stage-reroute-race", "https://github.com/example/repo.git")).ConfigureAwait(false);
                        Voyage voyage = await testDb.Driver.Voyages.CreateAsync(new Voyage("Reroute Race Voyage") { Status = VoyageStatusEnum.InProgress }).ConfigureAwait(false);

                        // 1. Pre-check catches transition before stopping any process.
                        Captain c1 = await testDb.Driver.Captains.CreateAsync(new Captain("cpt_reroute_pre")
                        {
                            State = CaptainStateEnum.Working,
                            ProcessId = 9001
                        }).ConfigureAwait(false);
                        Dock d1 = await testDb.Driver.Docks.CreateAsync(new Dock
                        {
                            VesselId = vessel.Id,
                            CaptainId = c1.Id,
                            BranchName = "armada/cpt/r1",
                            Active = true
                        }).ConfigureAwait(false);
                        Mission m1 = await testDb.Driver.Missions.CreateAsync(new Mission("Pre-check race", "d")
                        {
                            VesselId = vessel.Id,
                            VoyageId = voyage.Id,
                            CaptainId = c1.Id,
                            DockId = d1.Id,
                            BranchName = "armada/cpt/r1",
                            Status = MissionStatusEnum.InProgress
                        }).ConfigureAwait(false);
                        c1.CurrentMissionId = m1.Id;
                        c1.CurrentDockId = d1.Id;
                        await testDb.Driver.Captains.UpdateAsync(c1).ConfigureAwait(false);

                        int stopCalls = 0;
                        captains.OnStopAgent = _ =>
                        {
                            stopCalls++;
                            return Task.CompletedTask;
                        };

                        Mission stale1 = (await testDb.Driver.Missions.ReadAsync(m1.Id).ConfigureAwait(false))!;
                        Mission moved1 = (await testDb.Driver.Missions.ReadAsync(m1.Id).ConfigureAwait(false))!;
                        moved1.Status = MissionStatusEnum.WorkProduced;
                        await testDb.Driver.Missions.UpdateAsync(moved1).ConfigureAwait(false);

                        bool reroutedPre = await admiral.RerouteForStageTimeAsync(stale1, c1, "over", null, CancellationToken.None).ConfigureAwait(false);
                        AssertFalse(reroutedPre);
                        AssertEqual(0, stopCalls, "pre-check returns before stopping the process");

                        // 2. Mid-stop race: DB moves to WorkProduced while stopping the process -> TryWriteAsync refuses.
                        Captain c2 = await testDb.Driver.Captains.CreateAsync(new Captain("cpt_reroute_mid")
                        {
                            State = CaptainStateEnum.Working,
                            ProcessId = 9002
                        }).ConfigureAwait(false);
                        Dock d2 = await testDb.Driver.Docks.CreateAsync(new Dock
                        {
                            VesselId = vessel.Id,
                            CaptainId = c2.Id,
                            BranchName = "armada/cpt/r2",
                            Active = true
                        }).ConfigureAwait(false);
                        Mission m2 = await testDb.Driver.Missions.CreateAsync(new Mission("Mid-stop race", "d")
                        {
                            VesselId = vessel.Id,
                            VoyageId = voyage.Id,
                            CaptainId = c2.Id,
                            DockId = d2.Id,
                            BranchName = "armada/cpt/r2",
                            Status = MissionStatusEnum.InProgress
                        }).ConfigureAwait(false);
                        c2.CurrentMissionId = m2.Id;
                        c2.CurrentDockId = d2.Id;
                        await testDb.Driver.Captains.UpdateAsync(c2).ConfigureAwait(false);
                        await admiral.StageRunStoreOverride.AddAsync(m2.Id, 12345).ConfigureAwait(false);

                        captains.OnStopAgent = async _ =>
                        {
                            Mission raced = (await testDb.Driver.Missions.ReadAsync(m2.Id).ConfigureAwait(false))!;
                            raced.Status = MissionStatusEnum.WorkProduced;
                            await testDb.Driver.Missions.UpdateAsync(raced).ConfigureAwait(false);
                        };

                        Mission stale2 = (await testDb.Driver.Missions.ReadAsync(m2.Id).ConfigureAwait(false))!;
                        bool reroutedMid = await admiral.RerouteForStageTimeAsync(stale2, c2, "over", "mid", CancellationToken.None).ConfigureAwait(false);
                        AssertFalse(reroutedMid, "mid-stop transition refuses reroute on TryWriteAsync");

                        Mission stored2 = (await testDb.Driver.Missions.ReadAsync(m2.Id).ConfigureAwait(false))!;
                        AssertEqual(MissionStatusEnum.WorkProduced, stored2.Status);
                        AssertEqual(12345L, stored2.StageRunMs, "stage run time is preserved when reroute is refused");
                        AssertEqual(c2.Id, (await testDb.Driver.Docks.ReadAsync(d2.Id).ConfigureAwait(false))!.CaptainId, "dock captain binding is untouched");
                        AssertEqual(CaptainStateEnum.Working, (await testDb.Driver.Captains.ReadAsync(c2.Id).ConfigureAwait(false))!.State, "captain is not released");
                        List<ArmadaEvent> events2 = await testDb.Driver.Events.EnumerateByMissionAsync(m2.Id, 20).ConfigureAwait(false);
                        AssertEqual(0, events2.Count(e => e.EventType == StageTimeBudget.ReroutedEventType
                            || e.EventType == StageTimeBudget.EscalatedEventType
                            || e.EventType == StageTimeBudget.OverBudgetEventType));
                    }
                    finally
                    {
                        StageTimeObservations.Reset();
                        CleanupSettingsDirs(settings);
                    }
                }
            }).ConfigureAwait(false);

            await RunTest("CheckStageTime_SilentCaptainUnderWarnOnlyStillTransitionsToOverBudget", async () =>
            {
                StageTimeObservations.Reset();
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    ArmadaSettings settings = CreateTestSettings();
                    settings.StageTime = new StageTimeSettings
                    {
                        FirstResponseTimeoutMs = 1000,
                        StageBudgetMinutes = 1,
                        OverrunAction = OverrunActionEnum.WarnOnly
                    };
                    try
                    {
                        AdmiralService admiral = CreateAdmiral(testDb, settings, out _, out _);
                        StageRunStore runStore = new StageRunStore(() => new SqliteConnection(testDb.ConnectionString), DatabaseTypeEnum.Sqlite);
                        admiral.StageRunStoreOverride = runStore;
                        Vessel vessel = await testDb.Driver.Vessels.CreateAsync(new Vessel("silent-warnonly", "https://github.com/example/repo.git")).ConfigureAwait(false);
                        Voyage voyage = await testDb.Driver.Voyages.CreateAsync(new Voyage("Silent WarnOnly Voyage") { Status = VoyageStatusEnum.InProgress }).ConfigureAwait(false);
                        Captain captain = await testDb.Driver.Captains.CreateAsync(new Captain("cpt_silent_warn")
                        {
                            State = CaptainStateEnum.Working,
                            LastHeartbeatUtc = null
                        }).ConfigureAwait(false);
                        DateTime sameRunStart = DateTime.UtcNow.AddSeconds(-10);
                        Mission mission = await testDb.Driver.Missions.CreateAsync(new Mission("Silent mission", "d")
                        {
                            Persona = "Worker",
                            VesselId = vessel.Id,
                            VoyageId = voyage.Id,
                            CaptainId = captain.Id,
                            Status = MissionStatusEnum.InProgress,
                            StartedUtc = sameRunStart,
                            ProcessStartedUtc = sameRunStart
                        }).ConfigureAwait(false);
                        captain.CurrentMissionId = mission.Id;
                        await testDb.Driver.Captains.UpdateAsync(captain).ConfigureAwait(false);

                        await admiral.CheckStageTimeBudgetsAsync().ConfigureAwait(false);
                        AssertNull(StageTimeObservations.GetOverBudget(mission.Id), "first pass hits only FirstResponseTimeout while under budget");

                        // Keep runStart unchanged so the second sweep sees the same silent run after prior stage run time pushes it over budget.
                        await runStore.AddAsync(mission.Id, 5 * 60000L).ConfigureAwait(false);

                        await admiral.CheckStageTimeBudgetsAsync().ConfigureAwait(false);
                        StageOverBudgetEntry? entry = StageTimeObservations.GetOverBudget(mission.Id);
                        AssertNotNull(entry, "a silent captain that stays past its stage budget under WarnOnly still surfaces OverBudget");
                        AssertEqual(captain.Id, entry!.CaptainId);

                        List<ArmadaEvent> events = await testDb.Driver.Events.EnumerateByMissionAsync(mission.Id, 20).ConfigureAwait(false);
                        AssertEqual(2, events.Count(e => e.EventType == StageTimeBudget.OverBudgetEventType));
                    }
                    finally
                    {
                        StageTimeObservations.Reset();
                        CleanupSettingsDirs(settings);
                    }
                }
            }).ConfigureAwait(false);

            await RunTest("CountReroutesSinceLatestRestart_IgnoresPreRestartReroutes", () =>
            {
                List<ArmadaEvent> events = new List<ArmadaEvent>
                {
                    new ArmadaEvent(StageTimeBudget.ReroutedEventType, "pre-1") { CreatedUtc = _Now },
                    new ArmadaEvent(StageTimeBudget.ReroutedEventType, "pre-2") { CreatedUtc = _Now.AddMinutes(1) },
                    new ArmadaEvent("mission.restarted", "manual restart") { CreatedUtc = _Now.AddMinutes(2) },
                    new ArmadaEvent(StageTimeBudget.ReroutedEventType, "post-1") { CreatedUtc = _Now.AddMinutes(3) }
                };
                AssertEqual(1, StageTimeBudgetService.CountReroutesSinceLatestRestart(events));

                events.RemoveAt(3);
                AssertEqual(0, StageTimeBudgetService.CountReroutesSinceLatestRestart(events));
                return Task.CompletedTask;
            }).ConfigureAwait(false);

            await RunTest("ApplyHotReloadableFrom_CopiesWave3B2StageTimeSpeedAndSliceCapsInPlace", () =>
            {
                ArmadaSettings live = new ArmadaSettings();
                StageTimeSettings capturedStageTime = live.StageTime;
                StageSpeedSettings capturedStageSpeed = live.StageSpeed;

                ArmadaSettings edited = new ArmadaSettings
                {
                    StageTime = new StageTimeSettings
                    {
                        FirstResponseTimeoutMs = 45000,
                        StageBudgetMinutes = 25,
                        OverrunAction = OverrunActionEnum.Fail,
                        MaxReroutesPerStage = 3,
                        FirstResponseObservationWindow = 120
                    },
                    StageSpeed = new StageSpeedSettings
                    {
                        Strategy = StageSpeedStrategyEnum.Fastest,
                        ObservationWindow = 80,
                        MinimumSamples = 5
                    },
                    ArchitectSliceCapSmall = 2,
                    ArchitectSliceCapMedium = 5,
                    ArchitectSliceCapLarge = 9
                };

                live.ApplyHotReloadableFrom(edited);
                AssertTrue(Object.ReferenceEquals(capturedStageTime, live.StageTime), "StageTime reference stays intact for live readers");
                AssertTrue(Object.ReferenceEquals(capturedStageSpeed, live.StageSpeed), "StageSpeed reference stays intact for live readers");
                AssertEqual(45000, live.StageTime.FirstResponseTimeoutMs!.Value);
                AssertEqual(25, live.StageTime.StageBudgetMinutes!.Value);
                AssertEqual(OverrunActionEnum.Fail, live.StageTime.OverrunAction);
                AssertEqual(3, live.StageTime.MaxReroutesPerStage);
                AssertEqual(120, live.StageTime.FirstResponseObservationWindow);
                AssertEqual(StageSpeedStrategyEnum.Fastest, live.StageSpeed.Strategy);
                AssertEqual(80, live.StageSpeed.ObservationWindow);
                AssertEqual(5, live.StageSpeed.MinimumSamples);
                AssertEqual(2, live.ArchitectSliceCapSmall);
                AssertEqual(5, live.ArchitectSliceCapMedium);
                AssertEqual(9, live.ArchitectSliceCapLarge);
                return Task.CompletedTask;
            }).ConfigureAwait(false);
        }

        #endregion

        #region Private-Methods

        private static VoyageBlocker Explain(Voyage voyage, List<Mission> missions)
        {
            return VoyageBlockerService.Explain(voyage, missions, new List<CheckRun>(), null, new List<DispatchHoldSnapshot>(), false, _Now).Blockers.Single();
        }

        private static ArmadaSettings CreateTestSettings()
        {
            string root = Path.Combine(Path.GetTempPath(), "armada_stagetime_test_" + Guid.NewGuid().ToString("N"));
            return new ArmadaSettings
            {
                DataDirectory = root,
                LogDirectory = Path.Combine(root, "logs"),
                DocksDirectory = Path.Combine(root, "docks"),
                ReposDirectory = Path.Combine(root, "repos"),
                MinIdleCaptains = 0
            };
        }

        private static AdmiralService CreateAdmiral(TestDatabase testDb, ArmadaSettings settings, out ICaptainService captains, out IMissionService missions)
        {
            LoggingModule logging = new LoggingModule();
            logging.Settings.EnableConsole = false;
            StubGitService git = new StubGitService();
            IDockService docks = new DockService(logging, testDb.Driver, settings, git);
            captains = new CaptainService(logging, testDb.Driver, settings, git, docks);
            missions = new MissionService(logging, testDb.Driver, settings, docks, captains, git: git, resourcePressureAdmission: TestResourcePressure.Unconstrained(settings));
            IVoyageService voyages = new VoyageService(logging, testDb.Driver);
            return new AdmiralService(logging, testDb.Driver, settings, captains, missions, voyages, docks, git: git);
        }

        private static void CleanupSettingsDirs(ArmadaSettings settings)
        {
            foreach (string path in new[] { settings.DataDirectory, settings.DocksDirectory, settings.ReposDirectory })
            {
                try { if (Directory.Exists(path)) Directory.Delete(path, true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        #endregion
    }
}
