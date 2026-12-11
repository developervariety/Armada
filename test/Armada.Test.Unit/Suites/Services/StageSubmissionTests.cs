namespace Armada.Test.Unit.Suites.Services
{
    using System;
    using System.Collections.Generic;
    using System.Threading.Tasks;
    using Armada.Core;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Test.Common;
    using Armada.Test.Unit.TestHelpers;

    /// <summary>
    /// Typed stage submissions: the store, the per-kind validation with the stage's own parsers, the caller and
    /// persona rules, the current-attempt preference completion reads, and the caller-scoped read.
    /// </summary>
    public sealed class StageSubmissionTests : TestSuite
    {
        /// <inheritdoc />
        public override string Name => "Stage Submission";

        private const string BriefTwo =
            "# Objective Brief\n" +
            "## Acceptance Criteria\n" +
            "- Gate stays green\n" +
            "- CHANGELOG names the behaviour\n" +
            "## Scope\nHuge scope that truncation would otherwise keep instead of the criteria.\n";

        private const string PassReview =
            "## Completeness\nThe diff delivers both criteria.\n" +
            "## Correctness\nLogic is sound and the walk cites evidence.\n" +
            "## Tests\nUnit tests cover the walk and the truncation pin.\n" +
            "## Failure Modes\nA missing walk refuses PASS rather than silently shipping.\n" +
            "## Acceptance Criteria\n" +
            "- Gate stays green: MET (JudgeAcceptanceWalk.cs:40)\n" +
            "- CHANGELOG names the behaviour: MET (CHANGELOG.md:12)\n";

        /// <inheritdoc />
        protected override async Task RunTestsAsync()
        {
            await RunTest("Each persona submits exactly one kind", () =>
            {
                AssertEqual(StageSubmissionKindEnum.Plan, StageSubmissionService.KindForPersona("Architect"), "an Architect submits a plan");
                AssertEqual(StageSubmissionKindEnum.Verdict, StageSubmissionService.KindForPersona("Judge"), "a Judge submits a verdict");
                AssertEqual(StageSubmissionKindEnum.Result, StageSubmissionService.KindForPersona("Worker"), "a Worker submits a result");
                AssertEqual(StageSubmissionKindEnum.Result, StageSubmissionService.KindForPersona(null), "no persona is a Worker");
                AssertEqual(StageSubmissionKindEnum.Result, StageSubmissionService.KindForPersona("TestEngineer"), "the legacy Test Engineer name submits a result");
            });

            await RunTest("Validation uses the stage's own parsers", () =>
            {
                Mission judge = new Mission("Review", BriefTwo) { Persona = "Judge" };
                AssertEqual(0, StageSubmissionService.Validate(judge, StageSubmissionKindEnum.Verdict, PassReview, "PASS").Count, "a PASS with the walk is valid");
                AssertTrue(StageSubmissionService.Validate(judge, StageSubmissionKindEnum.Verdict, "## Completeness\nok\n", "PASS").Count > 0, "a PASS without the walk is refused");
                AssertTrue(StageSubmissionService.Validate(judge, StageSubmissionKindEnum.Verdict, PassReview + "\n[ARMADA:VERDICT] FAIL\n", "PASS").Count > 0,
                    "a verdict that disagrees with the report's marker is refused");
                AssertEqual(0, StageSubmissionService.Validate(judge, StageSubmissionKindEnum.Verdict, "The tests fail.", "FAIL").Count, "a FAIL needs no walk");
                AssertTrue(StageSubmissionService.Validate(judge, StageSubmissionKindEnum.Verdict, "Looks fine.", "MAYBE").Count > 0, "an unknown verdict is refused");

                Mission tester = new Mission("Tests", "Add tests.") { Persona = "Test Engineer" };
                List<string> missing = StageSubmissionService.Validate(tester, StageSubmissionKindEnum.Result, "## Coverage Added\nx\n", null);
                AssertTrue(missing.Count == 2, "a Test Engineer report missing two sections lists both");
                AssertEqual(0, StageSubmissionService.Validate(tester, StageSubmissionKindEnum.Result,
                    "## Coverage Added\nx\n## Negative Paths\ny\n## Residual Risks\nz\n", null).Count, "a complete Test Engineer report is valid");

                Mission architect = new Mission("Plan", "Plan it.") { Persona = "Architect" };
                List<string> planErrors = StageSubmissionService.Validate(architect, StageSubmissionKindEnum.Plan, "Here is my plan in prose.", null);
                AssertContains("armada-plan fence", String.Join(";", planErrors), "a plan without a fence is refused");
                AssertTrue(StageSubmissionService.Validate(architect, StageSubmissionKindEnum.Plan, "```armada-plan\nnot a plan\n```", null).Count > 0,
                    "a fenced plan the parser refuses is refused");
                AssertTrue(StageSubmissionService.Validate(architect, StageSubmissionKindEnum.Plan, "   ", null).Count > 0, "an empty plan is refused");
            });

            await RunTest("Only the mission's own captain credential submits, for its running mission, in its persona", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                {
                    StageSubmissionService service = new StageSubmissionService(testDb.Driver);
                    Mission mission = await CreateRunningMissionAsync(testDb, "Worker").ConfigureAwait(false);

                    AuthContext operatorCaller = AuthContext.Authenticated(Constants.DefaultTenantId, Constants.DefaultUserId, true, true, "test");
                    StageSubmissionOutcome refusedOperator = await service.SubmitAsync(operatorCaller, mission.Id, StageSubmissionKindEnum.Result, "report", null).ConfigureAwait(false);
                    AssertEqual(StageSubmissionService.RefusalMissionCredentialRequired, refusedOperator.RefusalCode, "an operator credential may not submit");

                    AuthContext captain = MissionCaller(mission);
                    StageSubmissionOutcome mismatch = await service.SubmitAsync(captain, "msn_other", StageSubmissionKindEnum.Result, "report", null).ConfigureAwait(false);
                    AssertEqual(StageSubmissionService.RefusalMissionMismatch, mismatch.RefusalCode, "another mission id is refused");

                    StageSubmissionOutcome wrongKind = await service.SubmitAsync(captain, null, StageSubmissionKindEnum.Verdict, "report", "PASS").ConfigureAwait(false);
                    AssertEqual(StageSubmissionService.RefusalPersonaMismatch, wrongKind.RefusalCode, "a Worker may not submit a verdict");

                    StageSubmissionOutcome stored = await service.SubmitAsync(captain, null, StageSubmissionKindEnum.Result, "Work done.", null).ConfigureAwait(false);
                    AssertTrue(stored.Valid, "a Worker report is stored valid");
                    AssertEqual(mission.CaptainId, stored.Submission!.CaptainId, "the row names the captain");

                    StageSubmissionOutcome empty = await service.SubmitAsync(captain, null, StageSubmissionKindEnum.Result, " ", null).ConfigureAwait(false);
                    AssertNotNull(empty.Submission, "a payload the parser refuses is still stored");
                    AssertFalse(empty.Valid, "and marked invalid");
                    AssertTrue(empty.Errors.Count > 0, "with the parser's reasons");

                    List<StageSubmission> rows = await testDb.Driver.StageSubmissions!.EnumerateByMissionAsync(mission.Id).ConfigureAwait(false);
                    AssertEqual(2, rows.Count, "refused calls store nothing");
                    AssertEqual(empty.Submission!.Id, rows[0].Id, "rows read newest first");
                    AssertEqual(stored.Submission.Id, (await testDb.Driver.StageSubmissions.ReadLatestValidAsync(mission.Id).ConfigureAwait(false))!.Id,
                        "the latest valid row skips the invalid one");

                    mission.Status = MissionStatusEnum.Complete;
                    await testDb.Driver.Missions.UpdateAsync(mission).ConfigureAwait(false);
                    StageSubmissionOutcome late = await service.SubmitAsync(captain, null, StageSubmissionKindEnum.Result, "late", null).ConfigureAwait(false);
                    AssertEqual(StageSubmissionService.RefusalMissionNotRunning, late.RefusalCode, "a finished mission takes no submission");

                    AssertEqual(2, await testDb.Driver.StageSubmissions.DeleteByMissionAsync(mission.Id).ConfigureAwait(false), "rows delete with the mission");
                }
            });

            await RunTest("Completion prefers the latest valid submission of the current attempt and keeps the printed output", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                {
                    Mission mission = await CreateRunningMissionAsync(testDb, "Judge").ConfigureAwait(false);
                    mission.StartedUtc = DateTime.UtcNow.AddMinutes(-5);
                    await testDb.Driver.Missions.UpdateAsync(mission).ConfigureAwait(false);

                    await StoreAsync(testDb, mission, true, "FAIL", DateTime.UtcNow.AddMinutes(-10)).ConfigureAwait(false);
                    StageSubmission current = await StoreAsync(testDb, mission, true, "NEEDS_REVISION", DateTime.UtcNow.AddMinutes(-1)).ConfigureAwait(false);
                    await StoreAsync(testDb, mission, false, "PASS", DateTime.UtcNow).ConfigureAwait(false);

                    StageSubmission? preferred = await StageSubmissionService.ReadPreferredAsync(testDb.Driver, mission).ConfigureAwait(false);
                    AssertNotNull(preferred, "a valid submission of the attempt is found");
                    AssertEqual(current.Id, preferred!.Id, "an earlier attempt's row and an invalid row are skipped");

                    string printed = "Review text.\n[ARMADA:VERDICT] PASS";
                    string? combined = StageSubmissionService.CombineOutput(printed, preferred);
                    AssertTrue(combined!.StartsWith(printed, StringComparison.Ordinal), "the printed output stays first and whole");
                    Mission parsed = new Mission("Review") { Persona = "Judge", Status = MissionStatusEnum.InProgress, AgentOutput = combined };
                    AssertEqual("NEEDS_REVISION", JudgeOutputParser.ParseVerdictLabel(parsed), "the verdict parser reads the submission");
                    AssertEqual(printed, StageSubmissionService.CombineOutput(printed, null), "no submission leaves the output unchanged");
                }
            });

            await RunTest("The submission read is caller-scoped and a mission credential reads only its own mission", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                {
                    Mission mission = await CreateRunningMissionAsync(testDb, "Worker").ConfigureAwait(false);
                    await StoreAsync(testDb, mission, true, null, DateTime.UtcNow).ConfigureAwait(false);

                    StageSubmissionReport? own = await StageSubmissionReader.ReadAsync(testDb.Driver, MissionCaller(mission), mission.Id).ConfigureAwait(false);
                    AssertNotNull(own, "a captain reads its own mission");
                    AssertEqual(1, own!.Submissions.Count, "with its rows");

                    AuthContext other = MissionCaller(mission);
                    other.MissionId = "msn_someone_else";
                    AssertNull(await StageSubmissionReader.ReadAsync(testDb.Driver, other, mission.Id).ConfigureAwait(false), "another mission's credential reads nothing");

                    AuthContext otherTenant = AuthContext.Authenticated("ten_other", "usr_other", false, false, "test");
                    AssertNull(await StageSubmissionReader.ReadAsync(testDb.Driver, otherTenant, mission.Id).ConfigureAwait(false), "another tenant reads nothing");
                }
            });
        }

        private static async Task<Mission> CreateRunningMissionAsync(TestDatabase testDb, string persona)
        {
            Mission mission = new Mission("Submit work", "Do the work.");
            mission.TenantId = Constants.DefaultTenantId;
            mission.UserId = Constants.DefaultUserId;
            mission.Persona = persona;
            mission.Status = MissionStatusEnum.InProgress;
            Captain captain = new Captain("submit-captain") { State = CaptainStateEnum.Working };
            captain.TenantId = Constants.DefaultTenantId;
            captain.UserId = Constants.DefaultUserId;
            captain = await testDb.Driver.Captains.CreateAsync(captain).ConfigureAwait(false);
            mission.CaptainId = captain.Id;
            return await testDb.Driver.Missions.CreateAsync(mission).ConfigureAwait(false);
        }

        private static AuthContext MissionCaller(Mission mission)
        {
            AuthContext caller = AuthContext.Authenticated(mission.TenantId!, mission.UserId!, false, false, "mission");
            caller.MissionId = mission.Id;
            return caller;
        }

        private static async Task<StageSubmission> StoreAsync(TestDatabase testDb, Mission mission, bool valid, string? verdict, DateTime createdUtc)
        {
            StageSubmissionKindEnum kind = StageSubmissionService.KindForPersona(mission.Persona);
            StageSubmission row = new StageSubmission
            {
                TenantId = mission.TenantId,
                UserId = mission.UserId,
                MissionId = mission.Id,
                CaptainId = mission.CaptainId,
                Persona = mission.Persona,
                Kind = kind,
                PayloadJson = System.Text.Json.JsonSerializer.Serialize(new StageSubmissionPayload { Text = "Review body " + verdict, Verdict = verdict }),
                Valid = valid,
                Errors = valid ? new List<string>() : new List<string> { "refused" },
                CreatedUtc = createdUtc
            };
            return await testDb.Driver.StageSubmissions!.CreateAsync(row).ConfigureAwait(false);
        }
    }
}
