namespace Armada.Test.Unit.Suites.Services
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Threading.Tasks;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Test.Common;
    using Armada.Test.Unit.TestHelpers;

    /// <summary>
    /// The voyage blocker report: one blocker per unfinished stage, with a typed reason, the time it started, the
    /// owner and the next action, built from holds, Checks, dependencies and mission states.
    /// </summary>
    public sealed class VoyageBlockerTests : TestSuite
    {
        #region Public-Members

        /// <inheritdoc />
        public override string Name => "Voyage Blockers";

        #endregion

        #region Private-Members

        private static readonly DateTime _Now = new DateTime(2026, 6, 15, 12, 0, 0, DateTimeKind.Utc);

        #endregion

        #region Protected-Methods

        /// <inheritdoc />
        protected override async Task RunTestsAsync()
        {
            await RunTest("Explain_ReportsOneBlockerPerUnfinishedStage_InStageOrder", () =>
            {
                Voyage voyage = new Voyage("v", "d") { Status = VoyageStatusEnum.InProgress };
                Mission worker = Stage("Worker", 1, MissionStatusEnum.InProgress);
                worker.CaptainId = "cpt_worker";
                Mission judge = Stage("Judge", 2, MissionStatusEnum.Pending);
                judge.DependsOnMissionId = worker.Id;
                Mission done = Stage("Architect", 0, MissionStatusEnum.Complete);

                VoyageBlockerReport report = Explain(voyage, new List<Mission> { judge, worker, done }, new List<CheckRun>(), null, new List<DispatchHoldSnapshot>());

                AssertEqual(3, report.Stages);
                AssertEqual(1, report.FinishedStages);
                AssertFalse(report.Finished);
                AssertEqual(2, report.Blockers.Count, "a finished stage has no blocker");
                AssertEqual(worker.Id, report.Blockers[0].MissionId, "blockers follow stage order");
                AssertEqual(VoyageBlockerReasonEnum.Running, report.Blockers[0].Reason);
                AssertEqual(VoyageBlockerOwnerEnum.Captain, report.Blockers[0].Owner);
                AssertEqual("cpt_worker", report.Blockers[0].OwnerId);
                AssertEqual(VoyageBlockerReasonEnum.WaitingOnDependency, report.Blockers[1].Reason);
                AssertEqual(worker.Id, report.Blockers[1].OwnerId);
                AssertEqual(VoyageBlockerActionEnum.InspectDependency, report.Blockers[1].NextAction);
                return Task.CompletedTask;
            }).ConfigureAwait(false);

            await RunTest("Explain_AFinishedVoyageHasNoBlockers", () =>
            {
                Voyage voyage = new Voyage("v", "d") { Status = VoyageStatusEnum.Complete };
                VoyageBlockerReport report = Explain(voyage, new List<Mission> { Stage("Worker", 1, MissionStatusEnum.Failed) }, new List<CheckRun>(), null, new List<DispatchHoldSnapshot>());
                AssertTrue(report.Finished);
                AssertEqual(0, report.Blockers.Count);
                return Task.CompletedTask;
            }).ConfigureAwait(false);

            await RunTest("Explain_PendingStage_NamesTheDispatchHoldThenTheVesselHoldThenTheAssignmentState", () =>
            {
                Voyage voyage = new Voyage("v", "d") { Status = VoyageStatusEnum.InProgress };
                Mission pending = Stage("Worker", 1, MissionStatusEnum.Pending);
                pending.VesselId = "vsl_example";
                DispatchHoldSnapshot global = new DispatchHoldSnapshot { Reason = "private reason", SetByUtc = _Now.AddMinutes(-5) };
                DispatchHoldSnapshot vessel = new DispatchHoldSnapshot { Reason = "vessel reason", SetByUtc = _Now.AddMinutes(-3), VesselId = "vsl_example" };
                List<Mission> missions = new List<Mission> { pending };

                VoyageBlocker held = Explain(voyage, missions, new List<CheckRun>(), global, new List<DispatchHoldSnapshot> { vessel }).Blockers.Single();
                AssertEqual(VoyageBlockerReasonEnum.DispatchHeld, held.Reason);
                AssertEqual(VoyageBlockerActionEnum.ReleaseDispatchHold, held.NextAction);
                AssertEqual(_Now.AddMinutes(-5), held.SinceUtc);
                AssertFalse(held.Detail!.Contains("private reason"), "a hold reason is shown to administrators only");
                VoyageBlocker shown = VoyageBlockerService.Explain(voyage, missions, new List<CheckRun>(), global, new List<DispatchHoldSnapshot>(), true, _Now).Blockers.Single();
                AssertContains("private reason", shown.Detail!);

                VoyageBlocker vesselHeld = Explain(voyage, missions, new List<CheckRun>(), null, new List<DispatchHoldSnapshot> { vessel }).Blockers.Single();
                AssertEqual(VoyageBlockerReasonEnum.VesselHeld, vesselHeld.Reason);
                AssertEqual("vsl_example", vesselHeld.OwnerId);

                pending.AssignmentState = MissionAssignmentStateEnum.WaitingForIdleCaptain;
                AssertEqual(VoyageBlockerReasonEnum.WaitingForCapacity, Explain(voyage, missions, new List<CheckRun>(), null, new List<DispatchHoldSnapshot>()).Blockers.Single().Reason);
                pending.AssignmentState = MissionAssignmentStateEnum.Failed;
                VoyageBlocker noCaptain = Explain(voyage, missions, new List<CheckRun>(), null, new List<DispatchHoldSnapshot>()).Blockers.Single();
                AssertEqual(VoyageBlockerReasonEnum.NoEligibleCaptain, noCaptain.Reason);
                AssertEqual(VoyageBlockerActionEnum.ProvideCaptain, noCaptain.NextAction);
                return Task.CompletedTask;
            }).ConfigureAwait(false);

            await RunTest("Explain_WorkProduced_ReadsTheLatestCheckOfEachTypeAtTheCommit", () =>
            {
                Voyage voyage = new Voyage("v", "d") { Status = VoyageStatusEnum.InProgress };
                Mission stage = Stage("Worker", 1, MissionStatusEnum.WorkProduced);
                stage.CommitHash = new string('a', 40);
                CheckRun failed = Check(stage, CheckRunTypeEnum.UnitTest, CheckRunStatusEnum.Failed, _Now.AddMinutes(-10));
                CheckRun running = Check(stage, CheckRunTypeEnum.Build, CheckRunStatusEnum.Running, _Now.AddMinutes(-9));
                CheckRun otherCommit = Check(stage, CheckRunTypeEnum.Lint, CheckRunStatusEnum.Failed, _Now.AddMinutes(-8));
                otherCommit.CommitHash = new string('b', 40);
                List<Mission> missions = new List<Mission> { stage };

                VoyageBlocker blocked = Explain(voyage, missions, new List<CheckRun> { failed, running, otherCommit }, null, new List<DispatchHoldSnapshot>()).Blockers.Single();
                AssertEqual(VoyageBlockerReasonEnum.ChecksFailed, blocked.Reason);
                AssertEqual(failed.Id, blocked.OwnerId);
                AssertEqual(VoyageBlockerActionEnum.ResolveCheck, blocked.NextAction);

                CheckRun passed = Check(stage, CheckRunTypeEnum.UnitTest, CheckRunStatusEnum.Passed, _Now.AddMinutes(-1));
                VoyageBlocker waiting = Explain(voyage, missions, new List<CheckRun> { failed, running, otherCommit, passed }, null, new List<DispatchHoldSnapshot>()).Blockers.Single();
                AssertEqual(VoyageBlockerReasonEnum.WaitingOnChecks, waiting.Reason, "a later pass supersedes the failure");
                AssertEqual(running.Id, waiting.OwnerId);

                running.Status = CheckRunStatusEnum.Passed;
                AssertEqual(VoyageBlockerReasonEnum.AwaitingLanding, Explain(voyage, missions, new List<CheckRun> { failed, running, passed }, null, new List<DispatchHoldSnapshot>()).Blockers.Single().Reason);
                return Task.CompletedTask;
            }).ConfigureAwait(false);

            await RunTest("Explain_HeldAndTerminalStages_NameTheOperatorAction", () =>
            {
                Voyage voyage = new Voyage("v", "d") { Status = VoyageStatusEnum.InProgress };
                Mission judgeWait = Stage("Judge", 1, MissionStatusEnum.WorkProduced);
                judgeWait.HeldForOperatorReview = true;
                judgeWait.HeldForOperatorReviewReason = JudgeCheckWaitHold.ReasonPrefix + ": waiting";
                Mission held = Stage("Worker", 2, MissionStatusEnum.WorkProduced);
                held.HeldForOperatorReview = true;
                held.HeldForOperatorReviewReason = "needs a look";
                Mission review = Stage("Worker", 3, MissionStatusEnum.Review);
                Mission failed = Stage("Worker", 4, MissionStatusEnum.Failed);
                failed.FailureReason = "tests failed";
                Mission landing = Stage("Worker", 5, MissionStatusEnum.LandingFailed);

                List<VoyageBlocker> blockers = Explain(voyage, new List<Mission> { judgeWait, held, review, failed, landing }, new List<CheckRun>(), null, new List<DispatchHoldSnapshot>()).Blockers;
                AssertEqual("WaitingOnChecks,HeldForOperator,HeldForReview,Failed,LandingFailed", String.Join(",", blockers.Select(b => b.Reason)));
                AssertEqual("Wait,ReviewHold,ReviewWork,RestartStage,RetryLanding", String.Join(",", blockers.Select(b => b.NextAction)));
                AssertContains("needs a look", blockers[1].Detail!);
                AssertContains("tests failed", blockers[3].Detail!);
                return Task.CompletedTask;
            }).ConfigureAwait(false);

            await RunTest("GetAsync_ReadsTheVoyageAndItsMissions_AndReturnsNullForAnUnknownVoyage", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    Voyage voyage = await testDb.Driver.Voyages.CreateAsync(new Voyage("v", "d") { Status = VoyageStatusEnum.InProgress }).ConfigureAwait(false);
                    await testDb.Driver.Missions.CreateAsync(new Mission("stage", "d") { VoyageId = voyage.Id, Status = MissionStatusEnum.Pending }).ConfigureAwait(false);
                    VoyageBlockerService service = new VoyageBlockerService(testDb.Driver, () => _Now);
                    AuthContext admin = AuthContext.Authenticated(Armada.Core.Constants.DefaultTenantId, Armada.Core.Constants.DefaultUserId, true, false, "Bearer");

                    VoyageBlockerReport? report = await service.GetAsync(admin, voyage.Id).ConfigureAwait(false);
                    AssertNotNull(report);
                    AssertEqual(1, report!.Blockers.Count);
                    AssertEqual(VoyageBlockerReasonEnum.WaitingForCapacity, report.Blockers[0].Reason);
                    AssertEqual(_Now, report.GeneratedUtc);
                    AssertTrue(await service.GetAsync(admin, "vyg_missing").ConfigureAwait(false) == null, "an unknown voyage has no report");

                    // Cross-voyage completed dependency must not mask the real blocker (dispatch hold / waiting for capacity).
                    Mission externalComplete = await testDb.Driver.Missions.CreateAsync(
                        new Mission("external done", "d") { TenantId = Armada.Core.Constants.DefaultTenantId, Status = MissionStatusEnum.Complete }).ConfigureAwait(false);
                    Voyage dependentVoyage = await testDb.Driver.Voyages.CreateAsync(new Voyage("v2", "d")
                    {
                        TenantId = Armada.Core.Constants.DefaultTenantId,
                        Status = VoyageStatusEnum.Open
                    }).ConfigureAwait(false);
                    await testDb.Driver.Missions.CreateAsync(new Mission("pending child", "d")
                    {
                        TenantId = Armada.Core.Constants.DefaultTenantId,
                        VoyageId = dependentVoyage.Id,
                        DependsOnMissionId = externalComplete.Id,
                        Status = MissionStatusEnum.Pending,
                        AssignmentState = MissionAssignmentStateEnum.WaitingForIdleCaptain
                    }).ConfigureAwait(false);

                    VoyageBlockerReport? unmasked = await service.GetAsync(admin, dependentVoyage.Id).ConfigureAwait(false);
                    AssertNotNull(unmasked);
                    AssertEqual(1, unmasked!.Blockers.Count);
                    AssertEqual(VoyageBlockerReasonEnum.WaitingForCapacity, unmasked.Blockers[0].Reason,
                        "Completed cross-voyage dependency must not hide the real blocker.");
                }
            }).ConfigureAwait(false);

            await RunTest("LaunchFailing pending stage explains provisioning backoff instead of ready default", async () =>
            {
                Voyage voyage = new Voyage("Launch failing voyage") { Status = VoyageStatusEnum.Open };
                Mission stage = Stage("Worker", 1, MissionStatusEnum.Pending);
                stage.AssignmentState = MissionAssignmentStateEnum.LaunchFailing;
                stage.AssignmentHoldReason = "dock creation failed; backoff 60s";

                VoyageBlockerReport report = Explain(voyage, new List<Mission> { stage }, new List<CheckRun>(), null, new List<DispatchHoldSnapshot>());
                AssertEqual(1, report.Blockers.Count);
                AssertEqual(VoyageBlockerReasonEnum.WaitingForCapacity, report.Blockers[0].Reason);
                AssertEqual(VoyageBlockerOwnerEnum.Admiral, report.Blockers[0].Owner);
                AssertEqual(VoyageBlockerActionEnum.Wait, report.Blockers[0].NextAction);
                AssertContains("failing and backing off", report.Blockers[0].Detail);
                AssertContains("dock creation failed; backoff 60s", report.Blockers[0].Detail);

                stage.AssignmentHoldReason = null;
                stage.FailureReason = "git worktree add failed: branch locked";
                VoyageBlockerReport fallbackReport = Explain(voyage, new List<Mission> { stage }, new List<CheckRun>(), null, new List<DispatchHoldSnapshot>());
                AssertContains("git worktree add failed: branch locked", fallbackReport.Blockers[0].Detail);

                Voyage buildingVoyage = new Voyage("Building voyage") { Status = VoyageStatusEnum.Building };
                Mission pendingStage = Stage("Worker", 1, MissionStatusEnum.Pending);
                VoyageBlockerReport buildingReport = Explain(buildingVoyage, new List<Mission> { pendingStage }, new List<CheckRun>(), null, new List<DispatchHoldSnapshot>());
                AssertEqual(VoyageBlockerReasonEnum.WaitingForCapacity, buildingReport.Blockers[0].Reason);
                AssertContains("still being built", buildingReport.Blockers[0].Detail);
                await Task.CompletedTask.ConfigureAwait(false);
            }).ConfigureAwait(false);
        }

        #endregion

        #region Private-Methods

        private static VoyageBlockerReport Explain(Voyage voyage, List<Mission> missions, List<CheckRun> checks, DispatchHoldSnapshot? hold, List<DispatchHoldSnapshot> vesselHolds)
        {
            return VoyageBlockerService.Explain(voyage, missions, checks, hold, vesselHolds, false, _Now);
        }

        private static Mission Stage(string persona, int order, MissionStatusEnum status)
        {
            return new Mission(persona + " stage", "d") { Persona = persona, StageOrder = order, Status = status };
        }

        private static CheckRun Check(Mission mission, CheckRunTypeEnum type, CheckRunStatusEnum status, DateTime created)
        {
            return new CheckRun
            {
                MissionId = mission.Id,
                CommitHash = mission.CommitHash,
                Type = type,
                Status = status,
                CreatedUtc = created
            };
        }

        #endregion
    }
}
