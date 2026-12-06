namespace Armada.Core.Services
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Security.Cryptography;
    using System.Text;
    using System.Text.Json;
    using Armada.Core.Models;

    /// <summary>
    /// Host-local, offline qualification over supplied independently verified outcomes. This evaluator has no
    /// client, network, training, activation or persistence capability. A report is evidence, never a rollout grant.
    /// The caller must verify the cited receipts: a checksum cannot attest that a human label is true.
    /// </summary>
    public static partial class TypedDecisionEvalRunner
    {
        #region Public-Members

        /// <summary>The owner minimum of distinct independently verified states per decision.</summary>
        public const int MinimumVerifiedLabels = 50;

        #endregion

        #region Public-Methods

        /// <summary>Digest the frozen labelled membership, not predictions, in stable case-id order.</summary>
        /// <param name="cases">The frozen independent-label membership, with no input text.</param>
        /// <returns>The SHA256 of the canonical case-id-ordered JSON membership.</returns>
        public static string QualificationManifestSha256(IReadOnlyList<TypedDecisionVerifiedCase> cases)
        {
            if (cases == null) throw new ArgumentNullException(nameof(cases));
            string json = JsonSerializer.Serialize(cases.OrderBy(c => c.CaseId, StringComparer.Ordinal).ToArray());
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json))).ToLowerInvariant();
        }

        /// <summary>
        /// Compare local, teacher and rule on identical held-out inputs. Development labels never score a candidate.
        /// Missing labels, provenance, frozen membership, matching inputs or predictions produce an unavailable
        /// report rather than an accuracy claim. No input text is required or copied into the report.
        /// </summary>
        /// <param name="decision">One closed decision point to measure.</param>
        /// <param name="cases">Independently verified cases in frozen development and held-out groups.</param>
        /// <param name="frozenManifestSha256">Digest recorded before evaluating any candidate.</param>
        /// <param name="frozenUtc">UTC time the independent membership froze.</param>
        /// <param name="predictions">Saved local, teacher and rule readings on identical held-out inputs.</param>
        /// <param name="minimumVerifiedLabels">Operator minimum, clamped to the owner floor of fifty.</param>
        /// <returns>Offline measurements or an explicit unavailable result; never rollout approval.</returns>
        public static TypedDecisionQualificationReport Qualify(
            string decision, IReadOnlyList<TypedDecisionVerifiedCase> cases, string frozenManifestSha256,
            DateTime frozenUtc, IReadOnlyList<TypedDecisionPairedPrediction> predictions, int minimumVerifiedLabels = MinimumVerifiedLabels)
        {
            TypedDecisionQualificationReport report = new TypedDecisionQualificationReport
            {
                Decision = decision ?? String.Empty,
                MinimumVerifiedLabels = Math.Max(MinimumVerifiedLabels, minimumVerifiedLabels),
                FrozenManifestSha256 = frozenManifestSha256 ?? String.Empty
            };
            if (cases == null || predictions == null || cases.Count == 0) return Refuse(report, "verified_cohort_unavailable");
            if (cases.Any(c => c == null) || predictions.Any(p => p == null)) return Refuse(report, "cohort_record_invalid");
            if (String.IsNullOrWhiteSpace(decision) || frozenUtc.Kind != DateTimeKind.Utc || frozenUtc == default)
                return Refuse(report, "frozen_provenance_missing");
            if (!String.Equals(QualificationManifestSha256(cases), frozenManifestSha256, StringComparison.Ordinal))
                return Refuse(report, "frozen_membership_changed");
            HashSet<string> ids = new HashSet<string>(StringComparer.Ordinal);
            HashSet<string> states = new HashSet<string>(StringComparer.Ordinal);
            HashSet<string> labelEvents = new HashSet<string>(StringComparer.Ordinal);
            Dictionary<string, string> groups = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (TypedDecisionVerifiedCase item in cases)
            {
                if (item.Decision != decision || String.IsNullOrWhiteSpace(item.CaseId) || !ids.Add(item.CaseId)
                    || !IsDigest(item.InputSha256) || !states.Add(item.InputSha256) || !IsDigest(item.QuestionSha256)
                    || item.RedactorVersion <= 0 || String.IsNullOrWhiteSpace(item.Label)
                    || String.IsNullOrWhiteSpace(item.LabelEventId) || !labelEvents.Add(item.LabelEventId) || String.IsNullOrWhiteSpace(item.OutcomeEvidence)
                    || String.IsNullOrWhiteSpace(item.GroupId) || item.VerifiedUtc.Kind != DateTimeKind.Utc
                    || item.VerifiedUtc == default || item.VerifiedUtc > frozenUtc)
                    return Refuse(report, "independent_label_provenance_invalid");
                if (item.LabelSource != "operator_reversal" && item.LabelSource != "handoff_final_voyage")
                    return Refuse(report, "independent_label_source_required");
                if (!new[] { "unclassified", "none", "incorrect_rule_label", "missing_evidence", "ambiguous", "model_error" }.Contains(item.ErrorCategory, StringComparer.Ordinal))
                    return Refuse(report, "error_category_invalid");
                report.ErrorCategoryCounts[item.ErrorCategory] = report.ErrorCategoryCounts.TryGetValue(item.ErrorCategory, out int categoryCount) ? categoryCount + 1 : 1;
                if (item.Split != "development" && item.Split != "held_out") return Refuse(report, "split_missing");
                if (groups.TryGetValue(item.GroupId, out string? split) && split != item.Split)
                    return Refuse(report, "group_leakage");
                groups[item.GroupId] = item.Split;
                report.VerifiedLabels++;
                report.LabelCounts[item.Label] = report.LabelCounts.TryGetValue(item.Label, out int count) ? count + 1 : 1;
            }
            // Different question or privacy cohorts cannot silently become one calibration result.
            if (cases.Select(c => c.QuestionSha256).Distinct(StringComparer.Ordinal).Count() != 1
                || cases.Select(c => c.RedactorVersion).Distinct().Count() != 1)
                return Refuse(report, "mixed_question_or_redactor_cohort");
            report.MissingVerifiedLabels = Math.Max(0, report.MinimumVerifiedLabels - report.VerifiedLabels);
            report.DataMinimumMet = report.MissingVerifiedLabels == 0;
            if (!report.DataMinimumMet) return Refuse(report, "verified_label_minimum_not_met");
            List<TypedDecisionVerifiedCase> held = cases.Where(c => c.Split == "held_out").ToList();
            report.HeldOutCases = held.Count;
            report.DevelopmentCases = cases.Count - held.Count;
            if (held.Count == 0 || report.DevelopmentCases == 0) return Refuse(report, "frozen_development_and_held_out_required");
            if (predictions.Count != held.Count || predictions.Select(p => p.CaseId).Distinct(StringComparer.Ordinal).Count() != predictions.Count)
                return Refuse(report, "paired_predictions_incomplete");
            if (predictions.Any(p => String.IsNullOrWhiteSpace(p.CaseId))) return Refuse(report, "paired_predictions_incomplete");
            Dictionary<string, TypedDecisionPairedPrediction> paired = predictions.ToDictionary(p => p.CaseId, StringComparer.Ordinal);
            List<QualificationPair> scored = new List<QualificationPair>();
            foreach (TypedDecisionVerifiedCase item in held)
            {
                if (!paired.TryGetValue(item.CaseId, out TypedDecisionPairedPrediction? prediction)
                    || prediction.InputSha256 != item.InputSha256 || prediction.QuestionSha256 != item.QuestionSha256
                    || prediction.EvaluatedUtc.Kind != DateTimeKind.Utc || prediction.EvaluatedUtc <= frozenUtc
                    || !ValidReading(prediction.Local) || !ValidReading(prediction.Teacher) || !ValidReading(prediction.Rule))
                    return Refuse(report, "paired_input_or_reading_invalid");
                scored.Add(new QualificationPair { Case = item, Prediction = prediction });
            }
            if (scored.Select(p => p.Prediction.Local.ModelId).Distinct(StringComparer.Ordinal).Count() != 1
                || scored.Select(p => p.Prediction.Teacher.ModelId).Distinct(StringComparer.Ordinal).Count() != 1
                || scored.Select(p => p.Prediction.Rule.ModelId).Distinct(StringComparer.Ordinal).Count() != 1)
                return Refuse(report, "mixed_prediction_model_cohort");
            report.LocalModelId = scored[0].Prediction.Local.ModelId;
            report.TeacherModelId = scored[0].Prediction.Teacher.ModelId;
            report.RuleModelId = scored[0].Prediction.Rule.ModelId;
            report.Local = Score(scored.Select(p => new QualificationScoringRow { Label = p.Case.Label, Reading = p.Prediction.Local }).ToList());
            report.Teacher = Score(scored.Select(p => new QualificationScoringRow { Label = p.Case.Label, Reading = p.Prediction.Teacher }).ToList());
            report.Rule = Score(scored.Select(p => new QualificationScoringRow { Label = p.Case.Label, Reading = p.Prediction.Rule }).ToList());
            foreach (QualificationPair item in scored)
            {
                bool local = item.Prediction.Local.Label == item.Case.Label;
                bool teacher = item.Prediction.Teacher.Label == item.Case.Label;
                if (local && !teacher) report.PairedImprovements++;
                if (!local && teacher) report.PairedRegressions++;
            }
            report.Available = true;
            report.MatchesTeacher = report.Local.Correct >= report.Teacher.Correct
                && report.Local.Accuracy >= report.Teacher.Accuracy
                && report.Local.Abstained <= report.Teacher.Abstained && report.Local.Answered > 0
                && report.Local.ExpectedCalibrationError <= report.Teacher.ExpectedCalibrationError;
            report.Reason = report.MatchesTeacher ? "offline_comparison_matches_teacher_not_rollout_approval" : "candidate_does_not_match_teacher";
            return report;
        }

        #endregion

        #region Private-Methods

        private static bool IsDigest(string value) => value != null && value.Length == 64 && value.All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'));
        private static bool ValidReading(TypedDecisionQualificationReading reading) => reading != null
            && Double.IsFinite(reading.LatencyMilliseconds) && reading.LatencyMilliseconds >= 0
            && !String.IsNullOrWhiteSpace(reading.ModelId)
            && (reading.Label == null ? !reading.Confidence.HasValue : reading.Confidence.HasValue
                && Double.IsFinite(reading.Confidence.Value) && reading.Confidence >= 0 && reading.Confidence <= 1);
        private static TypedDecisionQualificationReport Refuse(TypedDecisionQualificationReport report, string reason)
        {
            report.Reason = reason;
            report.MissingVerifiedLabels = Math.Max(0, report.MinimumVerifiedLabels - report.VerifiedLabels);
            return report;
        }
        private static TypedDecisionQualificationScore Score(List<QualificationScoringRow> rows)
        {
            TypedDecisionQualificationScore score = new TypedDecisionQualificationScore();
            foreach (QualificationScoringRow row in rows)
            {
                if (row.Reading.Label == null) score.Abstained++;
                else if (row.Reading.Label == row.Label) score.Correct++;
                else score.Incorrect++;
            }
            score.Coverage = (double)score.Answered / rows.Count;
            score.Accuracy = score.Answered == 0 ? null : (double)score.Correct / score.Answered;
            score.MeanLatencyMilliseconds = rows.Average(r => r.Reading.LatencyMilliseconds);
            if (score.Answered > 0)
            {
                double ece = 0;
                foreach (IGrouping<int, QualificationScoringRow> bin in rows.Where(r => r.Reading.Label != null).GroupBy(r => Math.Min(9, (int)(r.Reading.Confidence!.Value * 10))))
                    ece += (double)bin.Count() / score.Answered * Math.Abs(bin.Average(r => r.Reading.Confidence!.Value)
                        - bin.Average(r => r.Reading.Label == r.Label ? 1.0 : 0.0));
                score.ExpectedCalibrationError = ece;
            }
            return score;
        }

        #endregion

        #region Private-Types

        private sealed class QualificationPair
        {
            /// <summary>The independently verified held-out case.</summary>
            public TypedDecisionVerifiedCase Case { get; set; } = new TypedDecisionVerifiedCase();
            /// <summary>The three saved readings bound to that case.</summary>
            public TypedDecisionPairedPrediction Prediction { get; set; } = new TypedDecisionPairedPrediction();
        }

        private sealed class QualificationScoringRow
        {
            /// <summary>The independently verified expected answer.</summary>
            public string Label { get; set; } = String.Empty;
            /// <summary>One saved arm's answer, confidence and latency.</summary>
            public TypedDecisionQualificationReading Reading { get; set; } = new TypedDecisionQualificationReading();
        }
        #endregion
    }
}
