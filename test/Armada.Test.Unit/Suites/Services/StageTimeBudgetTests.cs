namespace Armada.Test.Unit.Suites.Services
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Threading.Tasks;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Core.Settings;
    using Armada.Test.Common;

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
        }

        #endregion

        #region Private-Methods

        private static VoyageBlocker Explain(Voyage voyage, List<Mission> missions)
        {
            return VoyageBlockerService.Explain(voyage, missions, new List<CheckRun>(), null, new List<DispatchHoldSnapshot>(), false, _Now).Blockers.Single();
        }

        #endregion
    }
}
