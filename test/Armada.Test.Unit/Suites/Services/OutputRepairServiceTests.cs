namespace Armada.Test.Unit.Suites.Services
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics.Metrics;
    using System.Threading.Tasks;
    using Armada.Core;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Test.Common;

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
                AssertNull(OutputRepairService.FindAddedContent("finding about alpha", "finding about alpha frequency 3 severity 7", null), "scores from 1 to 10 are allowed");
                AssertEqual("42", OutputRepairService.FindAddedContent("alpha", "alpha 42", null), "a larger new number is named");
            });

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
