namespace Armada.Test.Unit.Suites.Services
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.Threading;
    using System.Threading.Tasks;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Core.Services.Interfaces;
    using Armada.Core.Settings;
    using Armada.Test.Common;
    using Armada.Test.Unit.TestHelpers;
    using SyslogLogging;

    public class TypedDecisionEvalTests : TestSuite
    {
        public override string Name => "Typed Decision Evaluation Set";

        protected override async Task RunTestsAsync()
        {
            await RunTest("Qualification refuses missing or fewer than fifty independently verified labels", () =>
            {
                List<TypedDecisionVerifiedCase> cases = QualificationCases(49);
                TypedDecisionQualificationReport result = QualifyCases(cases);
                AssertFalse(result.Available);
                AssertEqual(50, result.MinimumVerifiedLabels);
                AssertEqual(1, result.MissingVerifiedLabels);
                AssertEqual("verified_label_minimum_not_met", result.Reason);
                result = TypedDecisionEvalRunner.Qualify("fixture", Array.Empty<TypedDecisionVerifiedCase>(), "", QualificationFreeze,
                    Array.Empty<TypedDecisionPairedPrediction>(), 1);
                AssertFalse(result.Available);
                AssertFalse(result.RolloutApproved);
                AssertFalse(result.TrialReadoutAvailable);
                return Task.CompletedTask;
            });

            await RunTest("Qualification counts paired correctness calibration coverage and latency on the frozen held-out inputs", () =>
            {
                List<TypedDecisionVerifiedCase> cases = QualificationCases(52);
                List<TypedDecisionPairedPrediction> predictions = QualificationPredictions(cases);
                predictions[0].Local.Label = "wrong";
                predictions[0].Local.Confidence = 0.9;
                predictions[1].Local.Label = null;
                predictions[1].Local.Confidence = null;
                predictions[2].Teacher.Label = "wrong";
                TypedDecisionQualificationReport report = TypedDecisionEvalRunner.Qualify("fixture", cases, TypedDecisionEvalRunner.QualificationManifestSha256(cases),
                    QualificationFreeze, predictions);
                AssertTrue(report.Available);
                AssertFalse(report.MatchesTeacher, "A lower-coverage regression is not qualified.");
                AssertEqual(48, report.Local!.Correct);
                AssertEqual(1, report.Local.Incorrect);
                AssertEqual(1, report.Local.Abstained);
                AssertEqual(0.98, report.Local.Coverage);
                AssertTrue(Math.Abs(report.Local.ExpectedCalibrationError!.Value - 0.9 / 49) < 0.000001);
                AssertEqual(2.0, report.Local.MeanLatencyMilliseconds);
                AssertEqual(1, report.PairedImprovements);
                AssertEqual(2, report.PairedRegressions);
                AssertEqual(2, report.DevelopmentCases);
                AssertEqual(50, report.HeldOutCases);
                AssertEqual(52, report.LabelCounts["yes"]);
                AssertEqual(52, report.ErrorCategoryCounts["unclassified"], "Unknown error causes stay explicit, not invented.");
                AssertFalse(report.RolloutApproved, "Even a comparison report has no activation authority.");
                return Task.CompletedTask;
            });

            await RunTest("Qualification rejects teacher agreement as labels duplicate states and cross-split groups", () =>
            {
                foreach (string mode in new[] { "teacher", "repeat", "group", "question", "redactor", "receipt", "late-label", "duplicate-label", "error-category" })
                {
                    List<TypedDecisionVerifiedCase> cases = QualificationCases(52);
                    if (mode == "teacher") cases[0].LabelSource = "model_agreement";
                    if (mode == "repeat") cases[1].InputSha256 = cases[0].InputSha256;
                    if (mode == "group") cases[2].GroupId = cases[0].GroupId;
                    if (mode == "question") cases[0].QuestionSha256 = new string('b', 64);
                    if (mode == "redactor") cases[0].RedactorVersion++;
                    if (mode == "receipt") cases[0].OutcomeEvidence = "";
                    if (mode == "duplicate-label") cases[1].LabelEventId = cases[0].LabelEventId;
                    if (mode == "error-category") cases[0].ErrorCategory = "invented";
                    if (mode == "late-label") cases[0].VerifiedUtc = QualificationFreeze.AddMinutes(1);
                    TypedDecisionQualificationReport report = QualifyCases(cases);
                    AssertFalse(report.Available, mode + " cannot become a measured accuracy claim.");
                    AssertFalse(report.MatchesTeacher);
                }
                return Task.CompletedTask;
            });

            await RunTest("Qualification rejects changed membership unpaired inputs and invalid prediction measurements", () =>
            {
                foreach (string mode in new[] { "manifest", "state", "question", "missing", "duplicate", "before-freeze", "confidence", "latency", "model", "mixed-model" })
                {
                    List<TypedDecisionVerifiedCase> cases = QualificationCases(52);
                    string manifest = TypedDecisionEvalRunner.QualificationManifestSha256(cases);
                    List<TypedDecisionPairedPrediction> predictions = QualificationPredictions(cases);
                    if (mode == "manifest") cases[0].Label = "changed-after-freeze";
                    if (mode == "state") predictions[0].InputSha256 = new string('b', 64);
                    if (mode == "question") predictions[0].QuestionSha256 = new string('b', 64);
                    if (mode == "missing") predictions.RemoveAt(0);
                    if (mode == "duplicate") predictions[1].CaseId = predictions[0].CaseId;
                    if (mode == "before-freeze") predictions[0].EvaluatedUtc = QualificationFreeze;
                    if (mode == "confidence") predictions[0].Local.Confidence = Double.NaN;
                    if (mode == "latency") predictions[0].Local.LatencyMilliseconds = -1;
                    if (mode == "model") predictions[0].Local.ModelId = "";
                    if (mode == "mixed-model") predictions[0].Local.ModelId = "other-fixture-model";
                    TypedDecisionQualificationReport report = TypedDecisionEvalRunner.Qualify("fixture", cases, manifest, QualificationFreeze, predictions);
                    AssertFalse(report.Available, mode + " is refused.");
                }
                return Task.CompletedTask;
            });

            await RunTest("Qualification matches teacher only offline and never grants training rollout or trial completion", () =>
            {
                List<TypedDecisionVerifiedCase> cases = QualificationCases(52);
                TypedDecisionQualificationReport report = QualifyCases(cases);
                AssertTrue(report.Available);
                AssertTrue(report.DataMinimumMet);
                AssertTrue(report.MatchesTeacher);
                AssertEqual(1.0, report.Local!.Accuracy!.Value);
                AssertEqual(0.0, report.Local.ExpectedCalibrationError!.Value);
                AssertEqual(50, report.Rule!.Correct);
                AssertFalse(report.RolloutApproved);
                AssertFalse(report.TrialReadoutAvailable);
                cases.Reverse();
                TypedDecisionQualificationReport reversed = QualifyCases(cases);
                AssertEqual(report.FrozenManifestSha256, reversed.FrozenManifestSha256, "Input order does not alter frozen membership.");
                return Task.CompletedTask;
            });

            await RunTest("Catalog_EveryCaseTestsQuestionsItsDecisionActuallyAsks", async () =>
            {
                using TestDatabase db = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                List<TypedDecisionEvalCase> cases = TypedDecisionEvalCatalog.Build(
                    new TypedDecisionRecorder(db.Driver, new LoggingModule()), new TypedDecisionSettings(), new LoggingModule());

                HashSet<string> decisions = new HashSet<string>(StringComparer.Ordinal);
                HashSet<string> ids = new HashSet<string>(StringComparer.Ordinal);
                foreach (TypedDecisionEvalCase evalCase in cases)
                {
                    AssertTrue(ids.Add(evalCase.Id), "case ids are unique: " + evalCase.Id);
                    decisions.Add(evalCase.DecisionPoint);
                    AssertNotNull(evalCase.VariantB, evalCase.Id + " is a pair");
                    AssertTrue(evalCase.VariantA.State.Text.Length > 0, evalCase.Id + " has state");
                    AssertFalse(evalCase.VariantA.State.Text.Contains("msn_eval", StringComparison.Ordinal), evalCase.Id + " state is redacted like production");

                    if (evalCase.Kind == TypedDecisionEvalCaseKindEnum.Consistency)
                    {
                        AssertTrue(evalCase.ConsistentQuestionIds.Count > 0, evalCase.Id + " names answers that must agree");
                        foreach (string questionId in evalCase.ConsistentQuestionIds)
                            AssertTrue(evalCase.VariantA.Questions.ContainsKey(questionId), evalCase.Id + " asks " + questionId);
                    }
                    else
                    {
                        AssertTrue(evalCase.ExpectedA.Count > 0 && evalCase.ExpectedB.Count > 0, evalCase.Id + " has reference answers for both variants");
                        foreach (KeyValuePair<string, TypedDecisionExpectation> entry in evalCase.ExpectedA)
                            AssertExpectationFitsQuestion(evalCase.Id + " A", entry.Key, entry.Value, evalCase.VariantA.Questions);
                        foreach (KeyValuePair<string, TypedDecisionExpectation> entry in evalCase.ExpectedB)
                            AssertExpectationFitsQuestion(evalCase.Id + " B", entry.Key, entry.Value, evalCase.VariantB!.Questions);
                    }
                }

                foreach (string gated in new[] { "premise_check", "failure_cause", "refusal", "runtime_failure", "review_substance", "lint_finding" })
                    AssertTrue(decisions.Contains(gated), "the set covers " + gated);

                TypedDecisionEvalCase premiseCase = cases.Single(item => item.Id == "premise_check.identifies_only_direct_supplied_fact");
                AssertTrue(premiseCase.VariantA.Questions.ContainsKey("fact_identity"), "premise evaluation covers the fact identity question");
                AssertTrue(premiseCase.ExpectedB["fact_identity"].Choice == "unknown", "premise evaluation expects unknown when the absent-symbol reading is negative");
                AssertContains("\"missingFile\":\"Parser.Generated.cs is absent at the target tip\"", premiseCase.VariantA.State.Text, "positive evaluation candidate is present in supplied facts");
                AssertContains("\"key\":\"missingFile\",\"value\":\"Parser.Generated.cs is absent at the target tip\"", premiseCase.VariantA.State.Text, "positive identity candidate maps to that supplied fact");
                AssertContains("\"parserPresent\":true", premiseCase.VariantB!.State.Text, "negative evaluation fact is present");
                AssertContains("\"key\":\"parserPresent\",\"value\":\"true\"", premiseCase.VariantB.State.Text, "negative identity candidate maps to that supplied fact");
            });

            await RunTest("Runner_ReferenceCase_PassesOnlyWhenEveryAnswerHolds", async () =>
            {
                TypedDecisionEvalCase evalCase = ReferenceCase();

                TypedDecisionEvalReport pass = await TypedDecisionEvalRunner.RunAsync(
                    new ScriptedClient(Choice("cause", "environmental"), Choice("cause", "work_defect")),
                    new List<TypedDecisionEvalCase> { evalCase }, "operator", CancellationToken.None).ConfigureAwait(false);
                AssertEqual(1, pass.Passed);
                AssertEqual("jev-test", pass.Model);
                AssertEqual("passed", pass.Cases[0].Outcome);

                TypedDecisionEvalReport fail = await TypedDecisionEvalRunner.RunAsync(
                    new ScriptedClient(Choice("cause", "environmental"), Choice("cause", "environmental")),
                    new List<TypedDecisionEvalCase> { evalCase }, "operator", CancellationToken.None).ConfigureAwait(false);
                AssertEqual(1, fail.Failed);
                AssertContains("B.cause: expected choice work_defect, got environmental", fail.Cases[0].Failures[0]);
            });

            await RunTest("Runner_ScoreLevelsProbability_SumsTheLowLevels", async () =>
            {
                TypedDecisionEvalCase evalCase = new TypedDecisionEvalCase
                {
                    Id = "test.levels",
                    DecisionPoint = "review_substance",
                    VariantA = Item("substantiated"),
                    ExpectedA = new Dictionary<string, TypedDecisionExpectation>
                    {
                        ["substantiated"] = new TypedDecisionExpectation { ScoreLevelsUpTo = 1, ScoreLevelsProbabilityAtLeast = 0.85 }
                    }
                };
                TypedDecisionResult split = new TypedDecisionResult
                {
                    Available = true,
                    Answers = new Dictionary<string, TypedAnswer>
                    {
                        ["substantiated"] = new TypedAnswer { Type = "score", Score = 1.06, Probabilities = new Dictionary<string, double> { ["0"] = 0.52, ["1"] = 0.18, ["2"] = 0.02, ["3"] = 0.28 } }
                    }
                };

                TypedDecisionEvalReport report = await TypedDecisionEvalRunner.RunAsync(
                    new ScriptedClient(split), new List<TypedDecisionEvalCase> { evalCase }, "operator", CancellationToken.None).ConfigureAwait(false);

                AssertEqual(1, report.Failed);
                AssertContains("expected P(level <= 1) >= 0.85, got 0.70", report.Cases[0].Failures[0]);
            });

            await RunTest("Runner_ConsistencyCase_FailsWhenAnIrrelevantChangeFlipsTheAnswer", async () =>
            {
                TypedDecisionEvalCase evalCase = new TypedDecisionEvalCase
                {
                    Id = "test.consistency",
                    DecisionPoint = "runtime_failure",
                    Kind = TypedDecisionEvalCaseKindEnum.Consistency,
                    VariantA = Item("kind"),
                    VariantB = Item("kind"),
                    ConsistentQuestionIds = new List<string> { "kind" }
                };

                TypedDecisionEvalReport agree = await TypedDecisionEvalRunner.RunAsync(
                    new ScriptedClient(Choice("kind", "usage_limit"), Choice("kind", "usage_limit")),
                    new List<TypedDecisionEvalCase> { evalCase }, "operator", CancellationToken.None).ConfigureAwait(false);
                AssertEqual(1, agree.Passed);

                TypedDecisionEvalReport flip = await TypedDecisionEvalRunner.RunAsync(
                    new ScriptedClient(Choice("kind", "usage_limit"), Choice("kind", "crash")),
                    new List<TypedDecisionEvalCase> { evalCase }, "operator", CancellationToken.None).ConfigureAwait(false);
                AssertEqual(1, flip.Failed);
                AssertContains("choice changed from usage_limit to crash", flip.Cases[0].Failures[0]);
            });

            await RunTest("Runner_Unavailable_IsNeitherPassedNorFailed", async () =>
            {
                TypedDecisionEvalReport report = await TypedDecisionEvalRunner.RunAsync(
                    new ScriptedClient(new TypedDecisionResult { Available = false, UnavailableReason = "http_429" }),
                    new List<TypedDecisionEvalCase> { ReferenceCase() }, "operator", CancellationToken.None).ConfigureAwait(false);

                AssertEqual(1, report.Unavailable);
                AssertEqual(0, report.Passed);
                AssertEqual(0, report.Failed);
                AssertEqual("http_429", report.Cases[0].UnavailableReason);
            });

            await RunTest("Service_NewModelVersion_RunsOnceAndRecordsEvent", async () =>
            {
                using TestDatabase db = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                CountingClient client = new CountingClient();
                TypedDecisionEvalService service = new TypedDecisionEvalService(
                    client, new TypedDecisionRecorder(db.Driver, new LoggingModule()), new TypedDecisionSettings(), db.Driver, new LoggingModule());

                service.ObserveModel("jev-2.0.0");
                List<ArmadaEvent> events = await WaitForEvalEventsAsync(db, 1).ConfigureAwait(false);
                AssertEqual(1, events.Count, "a new model version runs the set once");
                AssertContains("model=jev-2.0.0", events[0].Message);
                int callsAfterFirstRun = client.Calls;
                AssertTrue(callsAfterFirstRun > 0, "the run called the provider");

                service.ObserveModel("jev-2.0.0");
                await Task.Delay(300).ConfigureAwait(false);
                AssertEqual(callsAfterFirstRun, client.Calls, "an already evaluated model version does not run again");
                AssertEqual(1, (await db.Driver.Events.EnumerateByTypeAsync(TypedDecisionEvalService.EventType, 10).ConfigureAwait(false)).Count);
            });

            await RunTest("Service_ModelChangeDisabled_DoesNotRun", async () =>
            {
                using TestDatabase db = await TestDatabaseHelper.CreateDatabaseAsync().ConfigureAwait(false);
                CountingClient client = new CountingClient();
                TypedDecisionEvalService service = new TypedDecisionEvalService(
                    client, new TypedDecisionRecorder(db.Driver, new LoggingModule()),
                    new TypedDecisionSettings { EvalOnModelChange = false }, db.Driver, new LoggingModule());

                service.ObserveModel("jev-2.0.0");
                await Task.Delay(300).ConfigureAwait(false);

                AssertEqual(0, client.Calls);
            });
        }

        private void AssertExpectationFitsQuestion(string label, string questionId, TypedDecisionExpectation expectation, IReadOnlyDictionary<string, TypedQuestion> questions)
        {
            AssertTrue(questions.TryGetValue(questionId, out TypedQuestion? question), label + " expects an answer to a question the decision asks: " + questionId);
            if (expectation.Choice != null)
            {
                AssertTrue(question is ChoiceQuestion, label + " " + questionId + " is a choice question");
                AssertTrue(((ChoiceQuestion)question!).Criteria.ContainsKey(expectation.Choice), label + " " + questionId + " offers " + expectation.Choice);
            }
            if (expectation.NoulAtLeast.HasValue || expectation.NoulAtMost.HasValue)
                AssertTrue(question is NoulQuestion, label + " " + questionId + " is a noul question");
            if (expectation.ScoreAtLeast.HasValue || expectation.ScoreAtMost.HasValue || expectation.ScoreLevelsProbabilityAtLeast.HasValue)
                AssertTrue(question is ScoreQuestion, label + " " + questionId + " is a score question");
        }

        private static async Task<List<ArmadaEvent>> WaitForEvalEventsAsync(TestDatabase db, int count)
        {
            Stopwatch stopwatch = Stopwatch.StartNew();
            List<ArmadaEvent> events = new List<ArmadaEvent>();
            while (stopwatch.Elapsed < TimeSpan.FromSeconds(10))
            {
                events = await db.Driver.Events.EnumerateByTypeAsync(TypedDecisionEvalService.EventType, 10).ConfigureAwait(false);
                if (events.Count >= count) break;
                await Task.Delay(50).ConfigureAwait(false);
            }
            return events;
        }

        private static TypedDecisionEvalCase ReferenceCase()
        {
            return new TypedDecisionEvalCase
            {
                Id = "test.reference",
                DecisionPoint = "failure_cause",
                VariantA = Item("cause"),
                VariantB = Item("cause"),
                ExpectedA = new Dictionary<string, TypedDecisionExpectation> { ["cause"] = new TypedDecisionExpectation { Choice = "environmental" } },
                ExpectedB = new Dictionary<string, TypedDecisionExpectation> { ["cause"] = new TypedDecisionExpectation { Choice = "work_defect" } }
            };
        }

        private static TypedDecisionBatchItem Item(string questionId)
        {
            return new TypedDecisionBatchItem(
                RedactedDecisionState.FromText("synthetic"),
                new Dictionary<string, TypedQuestion> { [questionId] = new NoulQuestion("placeholder") });
        }

        private static TypedDecisionResult Choice(string questionId, string choice)
        {
            return new TypedDecisionResult
            {
                Available = true,
                Model = "jev-test",
                Answers = new Dictionary<string, TypedAnswer> { [questionId] = new TypedAnswer { Type = "choice", Choice = choice, Confidence = 0.9 } }
            };
        }

        private sealed class ScriptedClient : ITypedDecisionClient
        {
            private readonly Queue<TypedDecisionResult> _Results;
            private readonly TypedDecisionResult _Last;

            public ScriptedClient(params TypedDecisionResult[] results)
            {
                _Results = new Queue<TypedDecisionResult>(results);
                _Last = results[results.Length - 1];
            }

            public Task<TypedDecisionResult> DecideAsync(TypedDecisionRequest request, CancellationToken token)
            {
                return Task.FromResult(_Results.Count > 0 ? _Results.Dequeue() : _Last);
            }
        }

        private sealed class CountingClient : ITypedDecisionClient
        {
            private int _Calls;

            public int Calls => _Calls;

            public Task<TypedDecisionResult> DecideAsync(TypedDecisionRequest request, CancellationToken token)
            {
                Interlocked.Increment(ref _Calls);
                return Task.FromResult(new TypedDecisionResult
                {
                    Available = true,
                    Model = "jev-2.0.0",
                    Answers = new Dictionary<string, TypedAnswer>()
                });
            }
        }
        // These generated cases test evaluator mechanics only. They are not operator labels or a real training cohort.
        private static readonly DateTime QualificationFreeze = new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc);
        private static List<TypedDecisionVerifiedCase> QualificationCases(int count)
        {
            List<TypedDecisionVerifiedCase> result = new List<TypedDecisionVerifiedCase>();
            for (int i = 0; i < count; i++)
                result.Add(new TypedDecisionVerifiedCase
                {
                    CaseId = "fixture-" + i, Decision = "fixture", InputSha256 = i.ToString("x64"),
                    QuestionSha256 = new string('a', 64), RedactorVersion = 3, Label = "yes",
                    LabelSource = i % 2 == 0 ? "operator_reversal" : "handoff_final_voyage",
                    LabelEventId = "fixture-event-" + i, OutcomeEvidence = "fixture-proof-" + i,
                    VerifiedUtc = QualificationFreeze.AddDays(-1), GroupId = "fixture-group-" + i,
                    Split = i < 2 ? "development" : "held_out"
                });
            return result;
        }
        private static List<TypedDecisionPairedPrediction> QualificationPredictions(List<TypedDecisionVerifiedCase> cases)
        {
            List<TypedDecisionPairedPrediction> result = new List<TypedDecisionPairedPrediction>();
            foreach (TypedDecisionVerifiedCase item in cases)
            {
                if (item.Split != "held_out") continue;
                result.Add(new TypedDecisionPairedPrediction
                {
                    CaseId = item.CaseId, InputSha256 = item.InputSha256, QuestionSha256 = item.QuestionSha256,
                    EvaluatedUtc = QualificationFreeze.AddDays(1),
                    Local = new TypedDecisionQualificationReading { ModelId = "fixture-local", Label = "yes", Confidence = 1, LatencyMilliseconds = 2 },
                    Teacher = new TypedDecisionQualificationReading { ModelId = "fixture-teacher", Label = "yes", Confidence = 1, LatencyMilliseconds = 20 },
                    Rule = new TypedDecisionQualificationReading { ModelId = "fixture-rule", Label = "yes", Confidence = 1, LatencyMilliseconds = 0.1 }
                });
            }
            return result;
        }
        private static TypedDecisionQualificationReport QualifyCases(List<TypedDecisionVerifiedCase> cases) =>
            TypedDecisionEvalRunner.Qualify("fixture", cases, TypedDecisionEvalRunner.QualificationManifestSha256(cases),
                QualificationFreeze, QualificationPredictions(cases), 1);

    }
}
