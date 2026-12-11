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
            "## Completeness\nThe diff delivers both criteria cleanly across the modified files.\n" +
            "## Correctness\nLogic is sound and the walk cites exact source evidence for both items.\n" +
            "## Tests\nUnit tests cover the walk and the truncation pin without skipped assertions.\n" +
            "## Failure Modes\nA missing walk refuses PASS rather than silently shipping.\n" +
            "## Acceptance Criteria\n" +
            "- Gate stays green: MET (JudgeAcceptanceWalk.cs:40)\n" +
            "- CHANGELOG names the behaviour: MET (CHANGELOG.md:12)\n";

        private const string FailReview =
            "## Completeness\nTests failed on the build check.\n" +
            "## Findings\n" +
            "[ARMADA:FINDING] {\"id\":\"f1\",\"text\":\"Build test fails at SampleTest.cs:14\",\"frequency\":8,\"severity\":8,\"criterion\":null,\"rule\":null}\n";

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
                AssertEqual(0, StageSubmissionService.Validate(judge, StageSubmissionKindEnum.Verdict, FailReview, "FAIL").Count, "a FAIL with scored findings needs no walk");
                AssertTrue(StageSubmissionService.Validate(judge, StageSubmissionKindEnum.Verdict, "The tests fail.", "FAIL").Count > 0,
                    "a FAIL without a scored Findings section is refused");
                AssertTrue(StageSubmissionService.Validate(judge, StageSubmissionKindEnum.Verdict, PassReview.Replace("## Tests\n", String.Empty), "PASS").Count > 0,
                    "a PASS missing a required section is refused");
                Mission shortJudge = new Mission("Short", "Review the diff.") { Persona = "Judge" };
                string shortPass = "## Completeness\nOk.\n## Correctness\nOk.\n## Tests\nOk.\n## Failure Modes\nOk.\n";
                AssertTrue(StageSubmissionService.Validate(shortJudge, StageSubmissionKindEnum.Verdict, shortPass, "PASS").Count > 0,
                    "a PASS with narrative shorter than 120 characters is refused");
                AssertTrue(StageSubmissionService.Validate(judge, StageSubmissionKindEnum.Verdict,
                    PassReview + "\n## Findings\n[ARMADA:FINDING] {\"id\":\"b1\",\"text\":\"Broken check in File.cs:4\",\"frequency\":8,\"severity\":8,\"criterion\":null,\"rule\":null}\n", "PASS").Count > 0,
                    "a PASS containing blocking findings is refused");
                AssertTrue(StageSubmissionService.Validate(judge, StageSubmissionKindEnum.Verdict,
                    PassReview + "\n" + StageSubmissionService.OriginalOutputHeading + "\n", "PASS").Count > 0,
                    "a payload containing the archived submission heading is refused");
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
                    AssertTrue(combined!.StartsWith("Review body NEEDS_REVISION", StringComparison.Ordinal), "the valid submission stays first");
                    AssertContains(StageSubmissionService.OriginalOutputHeading, combined, "the archived heading separates the printed output");
                    AssertContains("> [ARMADA:VERDICT] PASS", combined, "printed verdict lines are quoted");
                    Mission parsed = new Mission("Review") { Persona = "Judge", Status = MissionStatusEnum.InProgress, AgentOutput = combined };
                    AssertEqual("NEEDS_REVISION", JudgeOutputParser.ParseVerdictLabel(parsed), "the follow-up parser ignores the quoted original");
                    AssertEqual(MissionService.JudgeVerdict.NeedsRevision, MissionService.ParseJudgeVerdict(combined), "completion parses the submitted verdict first");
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

            await RunTest("CombineOutput keeps submission first so Judge findings, walk, Architect plan and blocked parsers ignore printed text", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                {
                    Mission judgeFail = await CreateRunningMissionAsync(testDb, "Judge").ConfigureAwait(false);
                    StageSubmission failSub = await StorePayloadAsync(testDb, judgeFail, true, FailReview, "FAIL").ConfigureAwait(false);
                    string? combinedFail = StageSubmissionService.CombineOutput(FailReview + "\n[ARMADA:VERDICT] FAIL", failSub);
                    JudgeFindingTriageResult triage = JudgeFindingTriage.Evaluate(combinedFail, 5, false);
                    AssertTrue(triage.IsValid, "printed plus submitted identical Findings do not fail duplicate heading or duplicate id: " + (triage.Error ?? String.Empty));

                    Mission judgePass = await CreateRunningMissionAsync(testDb, "Judge").ConfigureAwait(false);
                    judgePass.Description = BriefTwo;
                    await testDb.Driver.Missions.UpdateAsync(judgePass).ConfigureAwait(false);
                    string passSubText = PassReview + "\n## Suggested Follow-ups\nSubmitted follow-up\n";
                    StageSubmission passSub = await StorePayloadAsync(testDb, judgePass, true, passSubText, "PASS").ConfigureAwait(false);
                    string? combinedPass = StageSubmissionService.CombineOutput(
                        "## Acceptance Criteria\n- Gate stays green: NOT MET\n## Suggested Follow-ups\nStale follow-up\n[ARMADA:VERDICT] PASS", passSub);
                    AssertNull(JudgeAcceptanceWalk.ValidatePass(combinedPass, BriefTwo), "printed broken walk does not mask valid submission");
                    JudgeOutputParser.FollowUpSection followUps = JudgeOutputParser.ParseSuggestedFollowUps(combinedPass);
                    AssertEqual("Submitted follow-up", followUps.Body, "follow-up parser reads submission instead of printed text");

                    Mission architect = await CreateRunningMissionAsync(testDb, "Architect").ConfigureAwait(false);
                    VersionedArchitectPlan plan = new VersionedArchitectPlan
                    {
                        ContractVersion = 2,
                        Requirements = new List<string> { "REQ-1" },
                        Decisions = new List<string> { "Single change" },
                        Missions = new List<VersionedArchitectPlanMission>
                        {
                            new VersionedArchitectPlanMission
                            {
                                Title = "Apply change",
                                Kind = "implementation",
                                Description = "Implement single change.",
                                ValidationCommands = new List<string> { "dotnet test" },
                                AcceptanceCriteria = new List<VersionedArchitectAcceptanceCriterion>
                                {
                                    new VersionedArchitectAcceptanceCriterion
                                    {
                                        Id = "AC-1",
                                        RequirementIds = new List<string> { "REQ-1" },
                                        Scenario = "Verify change.",
                                        Expected = "Test passes.",
                                        Verification = "dotnet test passes.",
                                        NegativeCases = new List<string> { "Invalid input fails." }
                                    }
                                }
                            }
                        }
                    };
                    string planText = "```armada-plan\n" + System.Text.Json.JsonSerializer.Serialize(plan) + "\n```";
                    StageSubmission planSub = await StorePayloadAsync(testDb, architect, true, planText, null).ConfigureAwait(false);
                    string? combinedPlan = StageSubmissionService.CombineOutput("Draft\n```armada-plan\n{\"incomplete\":\n", planSub);
                    ArchitectParseResult parsedPlan = new ArchitectOutputParser().Parse(combinedPlan, Int32.MaxValue);
                    AssertEqual(ArchitectParseVerdict.Valid, parsedPlan.Verdict, "unclosed printed fence never breaks valid submitted plan");

                    Mission worker = await CreateRunningMissionAsync(testDb, "Worker").ConfigureAwait(false);
                    StageSubmission resultSub = await StorePayloadAsync(testDb, worker, true, "## Summary\nDone cleanly.\n[ARMADA:RESULT] COMPLETE", null).ConfigureAwait(false);
                    string? combinedResult = StageSubmissionService.CombineOutput(
                        MissionOutputArtifact.StreamTruncationMarker + "\n- Acceptance criterion 1 is not met.\n[ARMADA:RESULT] BLOCKED\nOld question?",
                        resultSub);
                    AssertFalse(CaptainBlockedResult.TryFindMarker(combinedResult, out ProgressParser.MarkerLine _),
                        "superseded printed BLOCKED marker is ignored once quoted");
                    AssertFalse(ReportIncompleteResult.TryRead(combinedResult, null, out string _),
                        "NB-R1: ReportIncompleteResult ignores unmet statements in quoted archived draft");
                    AssertFalse(ReportIncompleteResult.TryReadTruncation(combinedResult, out string _),
                        "NB-R3-2: ReportIncompleteResult ignores stream truncation marker in quoted archived draft");
                }
            });

            await RunTest("Verdict submission validates against live narrowed objective criteria and vessel threshold", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync())
                {
                    StageSubmissionService service = new StageSubmissionService(testDb.Driver);
                    Vessel vessel = new Vessel("threshold-vessel", "https://github.com/test/repo.git")
                    {
                        TenantId = Constants.DefaultTenantId,
                        JudgeFindingThreshold = 20
                    };
                    vessel = await testDb.Driver.Vessels.CreateAsync(vessel).ConfigureAwait(false);

                    Voyage voyage = new Voyage("Narrowed criteria voyage") { TenantId = Constants.DefaultTenantId, Status = VoyageStatusEnum.InProgress };
                    voyage = await testDb.Driver.Voyages.CreateAsync(voyage).ConfigureAwait(false);

                    Objective objective = new Objective
                    {
                        Title = "Narrowed objective",
                        TenantId = Constants.DefaultTenantId,
                        AcceptanceCriteria = new List<string> { "Narrowed gate passes" },
                        VoyageIds = new List<string> { voyage.Id }
                    };
                    await testDb.Driver.Objectives.CreateAsync(objective).ConfigureAwait(false);

                    Captain captain = new Captain("threshold-judge") { TenantId = Constants.DefaultTenantId, State = CaptainStateEnum.Working };
                    captain = await testDb.Driver.Captains.CreateAsync(captain).ConfigureAwait(false);

                    Mission judge = new Mission("Review narrowed", BriefTwo)
                    {
                        TenantId = Constants.DefaultTenantId,
                        UserId = Constants.DefaultUserId,
                        VesselId = vessel.Id,
                        VoyageId = voyage.Id,
                        CaptainId = captain.Id,
                        Persona = "Judge",
                        Status = MissionStatusEnum.InProgress
                    };
                    judge = await testDb.Driver.Missions.CreateAsync(judge).ConfigureAwait(false);

                    AuthContext caller = MissionCaller(judge);
                    StageSubmissionOutcome wrongCriteria = await service.SubmitAsync(caller, null, StageSubmissionKindEnum.Verdict, PassReview, "PASS").ConfigureAwait(false);
                    AssertFalse(wrongCriteria.Valid, "PASS covering only stale mission description criteria is rejected against live narrowed objective criteria");

                    string narrowedPass =
                        "## Completeness\nAll narrowed work is implemented across the codebase cleanly.\n" +
                        "## Correctness\nThe live narrowed acceptance criterion is satisfied cleanly.\n" +
                        "## Tests\nFocused unit tests cover the narrowed behaviour cleanly.\n" +
                        "## Failure Modes\nNo uncovered regression path remains in the code.\n" +
                        "## Acceptance Criteria\n- Narrowed gate passes: MET (Gate.cs:42)\n";
                    StageSubmissionOutcome rightCriteria = await service.SubmitAsync(caller, null, StageSubmissionKindEnum.Verdict, narrowedPass, "PASS").ConfigureAwait(false);
                    AssertTrue(rightCriteria.Valid, "PASS covering live narrowed objective criteria is accepted: " + String.Join("; ", rightCriteria.Errors));

                    string nonBlockingWithCustomThreshold = narrowedPass
                        + "## Findings\n[ARMADA:FINDING] {\"id\":\"f1\",\"text\":\"Minor style note at Gate.cs:42\",\"frequency\":4,\"severity\":4,\"criterion\":null,\"rule\":null}\n";
                    StageSubmissionOutcome customThresholdPass = await service.SubmitAsync(caller, null, StageSubmissionKindEnum.Verdict, nonBlockingWithCustomThreshold, "PASS").ConfigureAwait(false);
                    AssertTrue(customThresholdPass.Valid, "NB-R2: score 16 is non-blocking under vessel threshold 20: " + String.Join("; ", customThresholdPass.Errors));

                    string blockingWithCustomThreshold = narrowedPass
                        + "## Findings\n[ARMADA:FINDING] {\"id\":\"f1\",\"text\":\"Blocking concern at Gate.cs:42\",\"frequency\":5,\"severity\":4,\"criterion\":null,\"rule\":null}\n";
                    StageSubmissionOutcome blockedByThreshold = await service.SubmitAsync(caller, null, StageSubmissionKindEnum.Verdict, blockingWithCustomThreshold, "PASS").ConfigureAwait(false);
                    AssertFalse(blockedByThreshold.Valid, "NB-R2: score 20 equals vessel threshold 20 and blocks PASS submission");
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
            Captain captain = new Captain("submit-captain-" + Guid.NewGuid().ToString("N").Substring(0, 8)) { State = CaptainStateEnum.Working };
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

        private static async Task<StageSubmission> StorePayloadAsync(TestDatabase testDb, Mission mission, bool valid, string text, string? verdict)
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
                PayloadJson = System.Text.Json.JsonSerializer.Serialize(new StageSubmissionPayload { Text = text, Verdict = verdict }),
                Valid = valid,
                Errors = valid ? new List<string>() : new List<string> { "refused" },
                CreatedUtc = DateTime.UtcNow
            };
            return await testDb.Driver.StageSubmissions!.CreateAsync(row).ConfigureAwait(false);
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
