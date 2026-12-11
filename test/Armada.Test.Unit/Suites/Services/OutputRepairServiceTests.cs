namespace Armada.Test.Unit.Suites.Services
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics.Metrics;
    using System.Threading.Tasks;
    using SyslogLogging;
    using Armada.Core;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Core.Services.Interfaces;
    using Armada.Core.Settings;
    using Armada.Test.Common;
    using Armada.Test.Unit.TestHelpers;
    using TestResourcePressure = global::Test.Shared.Infrastructure.TestResourcePressure;

    /// <summary>
    /// The format-only repair rule: a tool-less restatement is accepted only when it passes the refusing check, keeps
    /// the verdict, and adds no word or number the original did not hold; the original stays quoted after it. Also
    /// pins the stage metrics' closed label vocabulary.
    /// </summary>
    public sealed class OutputRepairServiceTests : TestSuite
    {
        /// <inheritdoc />
        public override string Name => "Output Repair Service";

        private const string Original =
            "## Completeness\nAll done.\n" +
            "## Acceptance Criteria\n" +
            "| Gate stays green | MET | src/Gate.cs:40 |\n" +
            "[ARMADA:VERDICT] PASS";

        private const string Restated =
            "## Completeness\nAll done.\n" +
            "## Acceptance Criteria\n" +
            "- Gate stays green -- MET. src/Gate.cs:40\n" +
            "[ARMADA:VERDICT] PASS";

        private static readonly List<string> Criteria = new List<string> { "Gate stays green" };

        /// <inheritdoc />
        protected override async Task RunTestsAsync()
        {
            await RunTest("A restatement that only changes the layout is accepted and keeps the original quoted", () =>
            {
                OutputRepairDecision decision = OutputRepairService.Evaluate(Original, Reply(Restated), "PASS", Criteria, PassesLineForm);
                AssertTrue(decision.Accepted, decision.Reason ?? "accepted");
                string repaired = decision.RepairedOutput!;
                AssertTrue(repaired.StartsWith(Restated, StringComparison.Ordinal), "the restatement comes first");
                AssertContains(OutputRepairService.OriginalOutputHeading, repaired, "the original is headed");
                AssertContains("> | Gate stays green | MET | src/Gate.cs:40 |", repaired, "every original line is kept, quoted");
                int verdicts = 0;
                foreach (ProgressParser.ProgressSignal signal in ProgressParser.ParseAll(repaired))
                    if (signal.Type == "verdict") verdicts++;
                AssertEqual(1, verdicts, "the quoted original's verdict marker no longer parses");
                AssertTrue(OutputRepairService.IsRepaired(repaired), "a repaired output is recognised, so it is never repaired twice");
            });

            await RunTest("A restatement that adds content, changes the verdict, uses tools or still fails is refused", () =>
            {
                AssertFalse(OutputRepairService.Evaluate(Original, Reply(Restated.Replace("src/Gate.cs:40", "src/Gate.cs:40 and src/Other.cs:9")), "PASS", Criteria, PassesLineForm).Accepted,
                    "new evidence is refused");
                AssertFalse(OutputRepairService.Evaluate(Original, Reply(Restated.Replace("[ARMADA:VERDICT] PASS", "[ARMADA:VERDICT] FAIL")), "PASS", Criteria, PassesLineForm).Accepted,
                    "a changed verdict is refused");
                AssertFalse(OutputRepairService.Evaluate(Original, Reply(Restated.Replace("\n[ARMADA:VERDICT] PASS", String.Empty)), "PASS", Criteria, PassesLineForm).Accepted,
                    "a restatement without a verdict line is refused");
                OutputRepairReply tools = Reply(Restated);
                tools.ToolCallCount = 1;
                AssertFalse(OutputRepairService.Evaluate(Original, tools, "PASS", Criteria, PassesLineForm).Accepted, "a reply that used tools is refused");
                AssertFalse(OutputRepairService.Evaluate(Original, Reply(Restated), "PASS", Criteria, text => false).Accepted, "a restatement that still fails is refused");
                AssertFalse(OutputRepairService.Evaluate(Original, new OutputRepairReply { Success = false, Error = "timeout" }, "PASS", Criteria, PassesLineForm).Accepted,
                    "a failed normalizer call is refused");
                AssertFalse(OutputRepairService.Evaluate(Original, Reply("   "), "PASS", Criteria, PassesLineForm).Accepted, "an empty restatement is refused");
            });

            await RunTest("Added words and numbers are measured against the original, the criteria and the format vocabulary", () =>
            {
                AssertNull(OutputRepairService.FindAddedContent("alpha beta 42", "Alpha beta 42 MET evidence", null), "known words, format words and known numbers add nothing");
                AssertEqual("gamma", OutputRepairService.FindAddedContent("alpha beta", "alpha gamma", null), "an unknown word is named");
                AssertNull(OutputRepairService.FindAddedContent("alpha", "alpha criterion text", new[] { "criterion text" }), "criteria words are allowed");
                AssertNull(OutputRepairService.FindAddedContent("finding about alpha 3 7", "finding about alpha frequency 3 severity 7", null), "scores already present in the original are allowed");
                AssertEqual("3", OutputRepairService.FindAddedContent("finding about alpha", "finding about alpha frequency 3 severity 7", null), "invented scores from 1 to 10 are refused");
                AssertEqual("42", OutputRepairService.FindAddedContent("alpha", "alpha 42", null), "a larger new number is named");
            });

            await RunTest("Format repair blocks NOT MET flipping, unchecked criteria fabrication, added markers, and reader quoting leaks", () =>
            {
                string notMetTable =
                    "## Completeness\nDetailed review narrative across files.\n" +
                    "## Acceptance Criteria\n" +
                    "| Gate stays green | NOT MET | src/Gate.cs:40 |\n" +
                    "[ARMADA:VERDICT] PASS";
                string flippedPass =
                    "## Completeness\nDetailed review narrative across files.\n" +
                    "## Acceptance Criteria\n" +
                    "- Gate stays green -- MET. src/Gate.cs:40\n" +
                    "[ARMADA:VERDICT] PASS";
                OutputRepairDecision notMetDecision = OutputRepairService.Evaluate(notMetTable, Reply(flippedPass), "PASS", Criteria, PassesLineForm);
                AssertFalse(notMetDecision.Accepted, "PASS repair is refused when original contains NOT MET");

                string oneMetOriginal =
                    "## Completeness\nDetailed review narrative.\n" +
                    "## Acceptance Criteria\n" +
                    "| Gate stays green | MET | src/Gate.cs:40 |\n" +
                    "[ARMADA:VERDICT] PASS";
                string fabricatedSecondMet =
                    "## Completeness\nDetailed review narrative.\n" +
                    "## Acceptance Criteria\n" +
                    "- Gate stays green -- MET. src/Gate.cs:40\n" +
                    "- Gate stays green -- MET. src/Gate.cs:40\n" +
                    "[ARMADA:VERDICT] PASS";
                OutputRepairDecision extraMetDecision = OutputRepairService.Evaluate(oneMetOriginal, Reply(fabricatedSecondMet), "PASS", Criteria, PassesLineForm);
                AssertFalse(extraMetDecision.Accepted, "PASS repair is refused when it emits more MET criteria than the original Acceptance Criteria lines");

                string missingWalkOriginal = "## Completeness\nAll done Gate stays green src/Gate.cs:40.\n[ARMADA:VERDICT] PASS";
                OutputRepairDecision synthWalkDecision = OutputRepairService.Evaluate(missingWalkOriginal, Reply(flippedPass), "PASS", Criteria, PassesLineForm);
                AssertFalse(synthWalkDecision.Accepted, "PASS repair cannot synthesize an Acceptance Criteria section missing from the original");

                string continuationOriginal =
                    "## Completeness\nDetailed review narrative.\n" +
                    "## Acceptance Criteria\n" +
                    "- Gate stays green -- MET. src/Gate.cs:40\n" +
                    "  Note: CHANGELOG names the behaviour was left for later.\n" +
                    "[ARMADA:VERDICT] PASS";
                string continuationInflated =
                    "## Completeness\nDetailed review narrative.\n" +
                    "## Acceptance Criteria\n" +
                    "- Gate stays green -- MET. src/Gate.cs:40\n" +
                    "- CHANGELOG names the behaviour -- MET. src/Gate.cs:40\n" +
                    "[ARMADA:VERDICT] PASS";
                AssertFalse(OutputRepairService.Evaluate(continuationOriginal, Reply(continuationInflated), "PASS", new[] { "Gate stays green", "CHANGELOG names the behaviour" }, _ => true).Accepted,
                    "R2: continuation line under one MET row cannot inflate MET budget to two criteria");

                string failedRowOriginal =
                    "## Completeness\nDetailed review narrative.\n" +
                    "## Acceptance Criteria\n" +
                    "| Gate stays green | MET | src/Gate.cs:40 |\n" +
                    "| CHANGELOG names the behaviour | FAILED | |\n" +
                    "[ARMADA:VERDICT] PASS";
                AssertFalse(OutputRepairService.Evaluate(failedRowOriginal, Reply(continuationInflated), "PASS", new[] { "Gate stays green", "CHANGELOG names the behaviour" }, _ => true).Accepted,
                    "R2: non-MET FAILED row cannot be converted into an extra MET row");

                string pendingRowOriginal =
                    "## Completeness\nDetailed review narrative.\n" +
                    "## Acceptance Criteria\n" +
                    "| Gate stays green | MET | src/Gate.cs:40 |\n" +
                    "| CHANGELOG names the behaviour | PENDING | |\n" +
                    "[ARMADA:VERDICT] PASS";
                AssertFalse(OutputRepairService.Evaluate(pendingRowOriginal, Reply(continuationInflated), "PASS", new[] { "Gate stays green", "CHANGELOG names the behaviour" }, _ => true).Accepted,
                    "R2: non-MET PENDING row cannot be converted into an extra MET row");

                string qualifiedNegationOriginal =
                    "## Completeness\nDetailed review narrative.\n" +
                    "## Acceptance Criteria\n" +
                    "| Criterion | Met | Evidence |\n" +
                    "| --- | --- | --- |\n" +
                    "| Gate stays green | MET | src/Gate.cs:40 |\n" +
                    "| CHANGELOG names the behaviour | PARTIALLY MET | |\n" +
                    "[ARMADA:VERDICT] PASS";
                AssertFalse(OutputRepairService.Evaluate(qualifiedNegationOriginal, Reply(continuationInflated), "PASS", new[] { "Gate stays green", "CHANGELOG names the behaviour" }, _ => true).Accepted,
                    "NB-R3-1: header row and qualified non-MET rows cannot inflate MET budget");

                string passWithMarkerFinding =
                    Original + "\n## Findings\n" +
                    "[ARMADA:FINDING] {\"id\":\"b1\",\"text\":\"Real issue at Gate.cs:40\",\"frequency\":9,\"severity\":9,\"criterion\":null,\"rule\":null}";
                string erasedToNone = Original + "\n## Findings\n(none)";
                AssertFalse(OutputRepairService.Evaluate(passWithMarkerFinding, Reply(erasedToNone), "PASS", Criteria, _ => true).Accepted,
                    "R1: PASS repair cannot drop an [ARMADA:FINDING] marker or erase findings to (none)");

                string passWithProseFinding = Original + "\n## Findings\n- Real issue at Gate.cs:40";
                AssertFalse(OutputRepairService.Evaluate(passWithProseFinding, Reply(erasedToNone), "PASS", Criteria, _ => true).Accepted,
                    "R1: PASS repair cannot erase substantive prose findings to (none)");

                string failTwoFindings =
                    "## Completeness\nBuild fails.\n## Findings\n" +
                    "[ARMADA:FINDING] {\"id\":\"f1\",\"text\":\"Issue 1 at A.cs:1\",\"frequency\":8,\"severity\":8,\"criterion\":null,\"rule\":null}\n" +
                    "[ARMADA:FINDING] {\"id\":\"f2\",\"text\":\"Issue 2 at B.cs:2\",\"frequency\":7,\"severity\":7,\"criterion\":null,\"rule\":null}\n" +
                    "[ARMADA:VERDICT] FAIL";
                string failDroppedOne =
                    "## Completeness\nBuild fails.\n## Findings\n" +
                    "[ARMADA:FINDING] {\"id\":\"f1\",\"text\":\"Issue 1 at A.cs:1\",\"frequency\":8,\"severity\":8,\"criterion\":null,\"rule\":null}\n" +
                    "[ARMADA:VERDICT] FAIL";
                AssertFalse(OutputRepairService.Evaluate(failTwoFindings, Reply(failDroppedOne), "FAIL", null, _ => true).Accepted,
                    "R1: format repair cannot drop existing [ARMADA:FINDING] markers");

                string failOriginal = "## Completeness\nBuild fails.\n## Findings\nIssue A\n[ARMADA:VERDICT] FAIL";
                string addedFinding = failOriginal.Replace("Issue A", "[ARMADA:FINDING] {\"id\":\"f1\",\"text\":\"Issue A\",\"frequency\":1,\"severity\":1,\"criterion\":null,\"rule\":null}\n[ARMADA:FINDING] {\"id\":\"f2\",\"text\":\"Issue A\",\"frequency\":1,\"severity\":1,\"criterion\":null,\"rule\":null}");
                AssertFalse(OutputRepairService.Evaluate(failOriginal, Reply(addedFinding), "FAIL", null, _ => true).Accepted,
                    "format repair cannot emit more finding markers than original finding lines");

                string addedMission = Original.Replace("All done.", "All done.\n[ARMADA:MISSION] Added slice");
                AssertFalse(OutputRepairService.Evaluate(Original, Reply(addedMission), "PASS", Criteria, _ => true).Accepted,
                    "format repair cannot add an [ARMADA:MISSION] marker");

                string quotedTrap =
                    "## Completeness\nActive short text.\n" +
                    "[ARMADA:VERDICT] PASS\n\n" +
                    OutputRepairService.OriginalOutputHeading + "\n" +
                    "> ## Correctness\n" +
                    "> ## Tests\n" +
                    "> ## Failure Modes\n" +
                    "> Additional long archived narrative that must never satisfy the active section or narrative checks in any completion parser.\n" +
                    "> FAIL";
                AssertFalse(JudgeReviewSections.Contains(quotedTrap, "Correctness"), "JudgeReviewSections ignores headings under archived original heading");
                AssertEqual("PASS", JudgeOutputParser.ParseVerdictLabel(new Mission("J") { AgentOutput = quotedTrap, Status = MissionStatusEnum.InProgress }),
                    "JudgeOutputParser ignores trailing bare verdict lines in quoted original");
                AssertEqual(MissionService.JudgeVerdict.Pass, MissionService.ParseJudgeVerdict(quotedTrap),
                    "MissionService.ParseJudgeVerdict reads active portion only");
                AssertFalse(MissionService.ExtractJudgeNarrative(quotedTrap).Contains("archived", StringComparison.Ordinal),
                    "MissionService.ExtractJudgeNarrative ignores archived original narrative");
            });

            await RunTest("MissionService enforces RequiresReview skip, single repair limit, and blocks FAIL-to-PASS promotion end-to-end", async () =>
            {
                using (TestDatabase testDb = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false))
                {
                    LoggingModule logging = new LoggingModule();
                    logging.Settings.EnableConsole = false;
                    ArmadaSettings settings = new ArmadaSettings { OutputRepairNormalizerCaptainId = "cpt_norm" };
                    StubGitService git = new StubGitService();
                    IDockService dock = new DockService(logging, testDb.Driver, settings, git);
                    ICaptainService captains = new CaptainService(logging, testDb.Driver, settings, git, dock);
                    MissionService missionService = new MissionService(logging, testDb.Driver, settings, dock, captains, resourcePressureAdmission: TestResourcePressure.Unconstrained(settings));

                    Vessel vessel = await testDb.Driver.Vessels.CreateAsync(new Vessel("repair-e2e", "https://github.com/test/repo.git")
                    {
                        TenantId = Constants.DefaultTenantId
                    }).ConfigureAwait(false);
                    Voyage voyage = await testDb.Driver.Voyages.CreateAsync(new Voyage("Repair e2e")
                    {
                        TenantId = Constants.DefaultTenantId,
                        Status = VoyageStatusEnum.InProgress
                    }).ConfigureAwait(false);

                    Captain reviewedCaptain = await testDb.Driver.Captains.CreateAsync(new Captain("cpt-reviewed")
                    {
                        TenantId = Constants.DefaultTenantId,
                        State = CaptainStateEnum.Working
                    }).ConfigureAwait(false);
                    Mission reviewed = await testDb.Driver.Missions.CreateAsync(new Mission("Reviewed judge", "## Acceptance Criteria\n- Gate stays green\n")
                    {
                        TenantId = Constants.DefaultTenantId,
                        UserId = Constants.DefaultUserId,
                        VesselId = vessel.Id,
                        VoyageId = voyage.Id,
                        CaptainId = reviewedCaptain.Id,
                        Persona = "Judge",
                        RequiresReview = true,
                        Status = MissionStatusEnum.InProgress
                    }).ConfigureAwait(false);
                    reviewedCaptain.CurrentMissionId = reviewed.Id;
                    await testDb.Driver.Captains.UpdateAsync(reviewedCaptain).ConfigureAwait(false);

                    int repairCalls = 0;
                    missionService.OnRepairOutput = (req, ct) =>
                    {
                        repairCalls++;
                        return Task.FromResult(new OutputRepairReply { Success = false, Error = "should not run" });
                    };
                    missionService.OnGetMissionOutput = _ =>
                        "## Completeness\nAll checks done carefully across all files.\n## Correctness\nMatches contract cleanly without regression.\n" +
                        "## Tests\nAll unit suites verified and passing.\n## Failure Modes\nNo unresolved failure path exists.\n" +
                        "## Acceptance Criteria\n| Gate stays green | MET | src/Gate.cs:40 |\n[ARMADA:VERDICT] PASS";
                    await missionService.HandleCompletionAsync(reviewedCaptain, reviewed.Id).ConfigureAwait(false);
                    AssertEqual(0, repairCalls, "RequiresReview stages are never repaired");

                    const string commit = "abcdef1234567890abcdef1234567890abcdef12";
                    await testDb.Driver.CheckRuns.CreateAsync(new CheckRun
                    {
                        TenantId = Constants.DefaultTenantId,
                        VoyageId = voyage.Id,
                        Type = CheckRunTypeEnum.Build,
                        Status = CheckRunStatusEnum.Passed,
                        Command = "dotnet build",
                        CommitHash = commit,
                        StartedUtc = DateTime.UtcNow,
                        CompletedUtc = DateTime.UtcNow
                    }).ConfigureAwait(false);
                    await testDb.Driver.CheckRuns.CreateAsync(new CheckRun
                    {
                        TenantId = Constants.DefaultTenantId,
                        VoyageId = voyage.Id,
                        Type = CheckRunTypeEnum.UnitTest,
                        Status = CheckRunStatusEnum.Passed,
                        Command = "dotnet test",
                        CommitHash = commit,
                        StartedUtc = DateTime.UtcNow,
                        CompletedUtc = DateTime.UtcNow
                    }).ConfigureAwait(false);

                    Captain passCaptain = await testDb.Driver.Captains.CreateAsync(new Captain("cpt-pass")
                    {
                        TenantId = Constants.DefaultTenantId,
                        State = CaptainStateEnum.Working
                    }).ConfigureAwait(false);
                    Mission passJudge = await testDb.Driver.Missions.CreateAsync(new Mission("Layout pass", "## Acceptance Criteria\n- Gate stays green\n")
                    {
                        TenantId = Constants.DefaultTenantId,
                        UserId = Constants.DefaultUserId,
                        VesselId = vessel.Id,
                        VoyageId = voyage.Id,
                        CaptainId = passCaptain.Id,
                        Persona = "Judge",
                        CommitHash = commit,
                        Status = MissionStatusEnum.InProgress
                    }).ConfigureAwait(false);
                    passCaptain.CurrentMissionId = passJudge.Id;
                    await testDb.Driver.Captains.UpdateAsync(passCaptain).ConfigureAwait(false);

                    string passOriginal =
                        "## Completeness\nAll checks done carefully across all modified production files.\n" +
                        "## Correctness\nMatches contract cleanly without regression or uncovered branches.\n" +
                        "## Tests\nAll unit suites verified and passing cleanly.\n" +
                        "## Failure Modes\nNo unresolved failure path exists anywhere.\n" +
                        "## Acceptance Criteria\n| Gate stays green | MET | src/Gate.cs:40 |\n[ARMADA:VERDICT] PASS";
                    string passRestated = passOriginal.Replace("| Gate stays green | MET | src/Gate.cs:40 |", "- Gate stays green -- MET. src/Gate.cs:40");
                    missionService.OnGetMissionOutput = _ => passOriginal;
                    missionService.OnRepairOutput = (req, ct) =>
                    {
                        repairCalls++;
                        return Task.FromResult(new OutputRepairReply { Success = true, Text = passRestated });
                    };
                    await missionService.HandleCompletionAsync(passCaptain, passJudge.Id).ConfigureAwait(false);
                    AssertEqual(1, repairCalls, "normalizer runs once for acceptance format miss");
                    Mission? repairedPass = await testDb.Driver.Missions.ReadAsync(passJudge.Id).ConfigureAwait(false);
                    AssertEqual(MissionStatusEnum.WorkProduced, repairedPass!.Status, "repaired PASS enters WorkProduced");
                    AssertTrue(OutputRepairService.IsRepaired(repairedPass.AgentOutput), "repaired output carries archived heading");
                    List<ArmadaEvent> repairEvents = await testDb.Driver.Events.EnumerateByTypeAsync(OutputRepairService.RepairedEventType).ConfigureAwait(false);
                    AssertTrue(repairEvents.Exists(e => e.MissionId == passJudge.Id), "mission.output_repaired event is recorded");

                    Captain failCaptain = await testDb.Driver.Captains.CreateAsync(new Captain("cpt-fail")
                    {
                        TenantId = Constants.DefaultTenantId,
                        State = CaptainStateEnum.Working
                    }).ConfigureAwait(false);
                    Mission failJudge = await testDb.Driver.Missions.CreateAsync(new Mission("Fail judge", "Review work.")
                    {
                        TenantId = Constants.DefaultTenantId,
                        UserId = Constants.DefaultUserId,
                        VesselId = vessel.Id,
                        VoyageId = voyage.Id,
                        CaptainId = failCaptain.Id,
                        Persona = "Judge",
                        CommitHash = commit,
                        Status = MissionStatusEnum.InProgress
                    }).ConfigureAwait(false);
                    failCaptain.CurrentMissionId = failJudge.Id;
                    await testDb.Driver.Captains.UpdateAsync(failCaptain).ConfigureAwait(false);

                    string failOriginal =
                        "## Completeness\nMinor concern rated frequency 1 severity 1 at Foo.cs:9.\n" +
                        "## Findings\nMinor issue at Foo.cs:9 frequency 1 severity 1 id f1.\n" +
                        "[ARMADA:VERDICT] FAIL";
                    string failRestatedLow =
                        "## Completeness\nMinor concern rated frequency 1 severity 1 at Foo.cs:9.\n" +
                        "## Findings\n" +
                        "[ARMADA:FINDING] {\"id\":\"f1\",\"text\":\"Minor issue at Foo.cs:9\",\"frequency\":1,\"severity\":1,\"criterion\":null,\"rule\":null}\n" +
                        "[ARMADA:VERDICT] FAIL";
                    missionService.OnGetMissionOutput = _ => failOriginal;
                    missionService.OnRepairOutput = (req, ct) =>
                    {
                        repairCalls++;
                        return Task.FromResult(new OutputRepairReply { Success = true, Text = failRestatedLow });
                    };
                    await missionService.HandleCompletionAsync(failCaptain, failJudge.Id).ConfigureAwait(false);
                    Mission? afterFail = await testDb.Driver.Missions.ReadAsync(failJudge.Id).ConfigureAwait(false);
                    AssertEqual(MissionStatusEnum.Failed, afterFail!.Status, "finding-format repair on FAIL must never flip FAIL into PASS / WorkProduced");

                    int callsBeforePassFindings = repairCalls;
                    Captain passBadFindingsCaptain = await testDb.Driver.Captains.CreateAsync(new Captain("cpt-pass-bad-findings")
                    {
                        TenantId = Constants.DefaultTenantId,
                        State = CaptainStateEnum.Working
                    }).ConfigureAwait(false);
                    Mission passBadFindingsJudge = await testDb.Driver.Missions.CreateAsync(new Mission("PASS malformed findings", "## Acceptance Criteria\n- Gate stays green\n")
                    {
                        TenantId = Constants.DefaultTenantId,
                        UserId = Constants.DefaultUserId,
                        VesselId = vessel.Id,
                        VoyageId = voyage.Id,
                        CaptainId = passBadFindingsCaptain.Id,
                        Persona = "Judge",
                        CommitHash = commit,
                        Status = MissionStatusEnum.InProgress
                    }).ConfigureAwait(false);
                    passBadFindingsCaptain.CurrentMissionId = passBadFindingsJudge.Id;
                    await testDb.Driver.Captains.UpdateAsync(passBadFindingsCaptain).ConfigureAwait(false);

                    missionService.OnGetMissionOutput = _ =>
                        "## Completeness\nAll checks done carefully across all modified files.\n" +
                        "## Correctness\nMatches contract cleanly.\n" +
                        "## Tests\nAll unit suites verified.\n" +
                        "## Failure Modes\nChecked.\n" +
                        "## Acceptance Criteria\n- Gate stays green -- MET. src/Gate.cs:40\n" +
                        "## Findings\n- Unscored blocking concern at Gate.cs:40.\n" +
                        "[ARMADA:VERDICT] PASS";
                    await missionService.HandleCompletionAsync(passBadFindingsCaptain, passBadFindingsJudge.Id).ConfigureAwait(false);
                    Mission? afterPassBadFindings = await testDb.Driver.Missions.ReadAsync(passBadFindingsJudge.Id).ConfigureAwait(false);
                    AssertEqual(callsBeforePassFindings, repairCalls, "R1: PASS with malformed Findings section skips finding-format repair instead of risking erasure");
                    AssertTrue(afterPassBadFindings!.Status != MissionStatusEnum.WorkProduced, "PASS with malformed Findings cannot reach WorkProduced");
                }
            }).ConfigureAwait(false);

            await RunTest("Stage metric labels are a closed vocabulary with no record ids", () =>
            {
                AssertEqual("judge", ArmadaMetrics.StagePersonaLabel("Judge"), "a built-in persona");
                AssertEqual("test_engineer", ArmadaMetrics.StagePersonaLabel("TestEngineer"), "the legacy name normalizes");
                AssertEqual("worker", ArmadaMetrics.StagePersonaLabel(null), "no persona is a Worker");
                AssertEqual(ArmadaMetrics.PersonaOther, ArmadaMetrics.StagePersonaLabel("Acme Release Captain msn_123"), "a custom persona never becomes a label");

                List<string> seen = new List<string>();
                using (MeterListener listener = new MeterListener())
                {
                    listener.InstrumentPublished = (instrument, l) =>
                    {
                        if (instrument.Meter.Name == ArmadaMetrics.MeterName && instrument.Name.StartsWith("armada.stage", StringComparison.Ordinal))
                            l.EnableMeasurementEvents(instrument);
                    };
                    listener.SetMeasurementEventCallback<long>((instrument, value, tags, state) => Capture(seen, instrument, tags));
                    listener.SetMeasurementEventCallback<double>((instrument, value, tags, state) => Capture(seen, instrument, tags));
                    listener.Start();

                    ArmadaMetrics.RecordStageAttempt("Custom Persona", MissionAttemptProvenanceRecorder.OutcomeLabel(Armada.Core.Enums.MissionAttemptOutcomeEnum.Failed), TimeSpan.FromSeconds(3));
                    ArmadaMetrics.RecordStageRepair(ArmadaMetrics.RepairJudgeAcceptanceFormat, ArmadaMetrics.RepairAccepted);
                    ArmadaMetrics.RecordStageEscalation("Judge", ArmadaMetrics.EscalationFormatReRun);
                }

                AssertTrue(seen.Contains("armada.stage_attempts.duration.seconds persona=other outcome=failed"), "the attempt duration carries persona and outcome: " + String.Join(" | ", seen));
                AssertTrue(seen.Contains("armada.stage_outcomes persona=other outcome=failed"), "the outcome counter carries the same labels");
                AssertTrue(seen.Contains("armada.stage_repairs kind=judge_acceptance_format outcome=accepted"), "the repair counter carries kind and outcome");
                AssertTrue(seen.Contains("armada.stage_escalations persona=judge reason=format_rerun"), "the escalation counter carries persona and reason");
            });
        }

        private static OutputRepairReply Reply(string text)
        {
            return new OutputRepairReply { Success = true, Text = text };
        }

        private static bool PassesLineForm(string output)
        {
            string? section = JudgeAcceptanceWalk.ExtractSection(output, JudgeAcceptanceWalk.SectionName);
            return section != null && section.Contains("-- MET.", StringComparison.Ordinal) && !section.Contains('|');
        }

        private static void Capture(List<string> seen, Instrument instrument, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            List<string> parts = new List<string> { instrument.Name };
            foreach (KeyValuePair<string, object?> tag in tags) parts.Add(tag.Key + "=" + tag.Value);
            lock (seen) seen.Add(String.Join(" ", parts));
        }
    }
}
