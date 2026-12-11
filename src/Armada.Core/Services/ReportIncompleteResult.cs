namespace Armada.Core.Services
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Text.Json.Serialization;
    using System.Text.RegularExpressions;

    /// <summary>
    /// The one rule for a report-only Worker that ends <c>[ARMADA:RESULT] COMPLETE</c> while its own report
    /// states that its current-stage acceptance criteria are not met. Defined acceptance-review verdicts
    /// concern the reviewed work; unmet own-stage duties still block. A criterion that explicitly awaits an
    /// actual pending downstream Judge retains that review obligation without cancelling the Judge.
    /// </summary>
    /// <remarks>
    /// The completion path fails such a stage with a <see cref="FailureReasonPrefix"/> reason that quotes the
    /// captain's statement, so the reviewer stages are cancelled instead of run. Only the final outcome
    /// <c>[ARMADA:RESULT] COMPLETE</c> counts: a stage that ends BLOCKED, refused, or with no result marker is
    /// read by its own rule. A line holding a criterion reference followed by a NOT MET phrase is a statement; only a
    /// prose line that defers the criterion to later review stages and carries nothing else hands off.
    /// </remarks>
    public static class ReportIncompleteResult
    {
        #region Public-Members

        /// <summary>The failure reason prefix of a report-only Worker whose report states its criteria are not met.</summary>
        public const string FailureReasonPrefix = "report_incomplete:";

        /// <summary>The line that introduces the captain's statement inside the failure reason.</summary>
        public const string StatementHeading = "Statement:";

        /// <summary>
        /// The line that names which part of a downstream-review deferral failed: a review count that differs from
        /// the pending review roles, or a role name that is not a pending persona.
        /// </summary>
        public const string DeferralCheckHeading = "Deferral check:";

        /// <summary>The largest statement text kept, in characters.</summary>
        public const int MaxStatementLength = 600;

        /// <summary>The truncation reason of an output whose captured head was dropped at the stream capture limit.</summary>
        public const string StreamCaptureLimitReason = "stream_capture_limit";

        /// <summary>The truncation reason of an output that holds no closing result marker.</summary>
        public const string ClosingMarkerMissingReason = "closing_marker_missing";

        /// <summary>The largest output tail quoted in a truncation failure reason, in characters.</summary>
        public const int MaxTruncationTailLength = 200;

        #endregion

        #region Private-Members

        private const string _CompleteWord = "COMPLETE";

        /// <summary>The defined negative-review form carried by read-only producing personas.</summary>
        internal const string ReviewedWorkInstruction =
            "For a negative review of existing work, use a 'read-only final acceptance review' report heading and numbered criteria under 'Verdicts'. "
            + "Put your own unmet reads, evidence or report duties under 'Own-stage completion'; they still block. The Judge reviews the verdict independently. ";

        private static readonly Regex _OwnStageClaim = new Regex(
            @"\b(?:own|current[- ]stage|required (?:reads?|evidence|report sections?)|I (?:did not|have not|could not) (?:read|finish|complete))\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(1));

        private const string _NumberWord = @"(?:\d+|one|two|three|four|five|six|seven|eight|nine|ten|eleven|twelve|thirteen|fourteen|fifteen|sixteen|seventeen|eighteen|nineteen|twenty)";

        private const string _ReferencePattern = @"(?:(?:acceptance\s+)?criteri(?:on|a)\s*#?\s*(?<number>" + _NumberWord + @"(?:\s*(?:-|\u2013|to|,|and|&)\s*#?" + _NumberWord + @")*)\b"
            + @"|\bAC[-\s]?(?<number>\d+(?:\s*(?:-|\u2013|,|and|&)\s*\d+)*)\b"
            + @"|acceptance\s+criteri(?:a|on)\b)";

        private static readonly Regex _CriterionReference = new Regex(
            @"\b" + _ReferencePattern,
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(1));

        private const string _StatusModifiers = @"(?:\(?(?:yet|fully|currently|been)\)?[\s-]+)*";

        private const string _StatusWords = @"(?:met|satisfied|complete|completed|done|achieved|fulfilled)";

        private const string _NotMetPattern = @"(?<ok>(?:(?:has|have)\s+)?[*_]?not[*_]?[\s-]+" + _StatusModifiers + _StatusWords
            + @"|unmet|unsatisfied|unfulfilled|incomplete"
            + @"|(?:isn|aren|wasn|weren|hasn|haven)['\u2019]t\s+" + _StatusModifiers + _StatusWords
            + @"|(?<=:\s{0,2})(?:FAIL(?:ED)?|\u2717|\u2718|\u274C))"
            + @"|(?<bad>(?:only\s+)?(?:partially|partly)\s+met|(?:does|do|did)\s+not\s+(?:yet\s+)?meet|(?:doesn|don|didn)['\u2019]t\s+(?:yet\s+)?meet"
            + @"|cannot\s+be\s+met|can['\u2019]t\s+be\s+met)";

        private static readonly Regex _NotMetPhrase = new Regex(
            @"(?<![A-Za-z0-9])(?:" + _NotMetPattern + @")(?![A-Za-z0-9])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(1));

        private static readonly Regex _StatusSuffix = new Regex(
            @"(?:\s(?:--|\u2014|\u2013|-)\s+|:\s*)\z",
            RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(1));

        private static readonly Regex _ListItemMarker = new Regex(
            @"\A\s*(?:(?:[-*+>]|\d+[.)]|\[[ xX]\])\s+)+",
            RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(1));

        private static readonly Regex _ParentheticalReference = new Regex(
            @"\A\s*(?:see|per|cf|evidence|ref)\b|\b[\w-]+\.[A-Za-z]{1,5}\b|[\\/]|\b\d+(?:\.\d+)+\b|(?:\bsection|\bsec|\u00A7|\btable|\brow|\bstep|\bline)\s*\d",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(1));

        private static readonly HashSet<string> _ParentheticalRoleWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "final", "later", "independent", "review", "reviews", "reviewer", "reviewers", "stage", "stages", "judge", "testengineer",
            "linter", "worker", "portingreferenceanalyst", "research", "audit", "architect", "current", "precursor", "additional",
            "revising", "downstream", "future", "role", "roles", "and", "the", "of", "this", "a"
        };

        private static readonly Regex _GitStatusClause = new Regex(
            @"`git status --porcelain=v1` returned no output in (?:\.{0,2}/)?[A-Z][\w.-]*(?:/[\w.-]+)*(?:(?:,\s*(?:and\s+)?|\s+and\s+)(?:\.{0,2}/)?[A-Z][\w.-]*(?:/[\w.-]+)*)*",
            RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(1));

        private const int _MaxReferenceGap = 120;

        private static readonly Regex _DefectWord = new Regex(
            @"\b(?:unfinished|incomplete|partial(?:ly)?|half|missing|not\s+written|unimplemented|todo|broken|fails?|failing|stub|placeholder|wip)\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(1));

        private static readonly Regex _AllowedLabel = new Regex(
            @"\A(?:\[ARMADA:[A-Za-z_]+\]|(?:note|result|status|summary|acceptance\s+criteria|criteria|current\s+stage|at\s+this\s+stage)\s*:)\s*",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(1));

        private static readonly Regex _MetClause = new Regex(
            @"\A(?:(?:the|all|current-stage|current)\s+)*" + _ReferencePattern + @"\s+(?:is|are)\s+met\b(?:\s*\([^)\n]*\))?",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(1));

        private static readonly Regex _PrefixConnective = new Regex(
            @"\A(?:and|but|the|this|that|current-stage|current|stage|worker|report|our|honestly|therefore|thus|however|so|also|here|overall|finally)\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(1));

        private static readonly HashSet<string> _StatusConnectiveWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "are", "is", "were", "was", "be", "been", "being", "remain", "remains", "has", "have", "isn't", "aren't", "wasn't", "weren't",
            "hasn't", "haven't", "not", "yet", "fully", "currently", "met", "satisfied", "unmet", "unsatisfied", "honestly", "still",
            "also", "now", "therefore", "thus"
        };

        private static readonly Regex _PendingJudgeOnly = new Regex(
            @"\A\s*(?:only\s+)?(?:because|until)\s+(?:(?:the|final|independent)\s+)*Judge(?:\s+(?:review|acceptance|verdict))?\s+(?:(?:(?:is|remains)\s+)?(?:still\s+)?(?:pending|not\s+(?:yet\s+)?(?:complete|finished|done))|has\s+not\s+(?:yet\s+)?run)\s*[.!]?\s*\z",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(1));

        private static readonly Regex _ProcessAssertionSeparator = new Regex(
            @"\s*,?\s*\b(?:although|while|and)\b\s+",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(1));

        private const string _WithheldContent = @"(?:(?:copied|vendor|restricted)[\s-]+)+(?:body[\s-]+)?(?:bod(?:y|ies)|values?|cop(?:y|ies)|text)";

        private static readonly Regex _ProcessAssertion = new Regex(
            @"\A(?:only\s+this\s+(?:Worker|Research|Audit)\s+(?:artifact|report)\s+exists"
            + @"|(?:the\s+)?(?:(?:all|both|two|three|four|five|six|\d+)\s+)?(?:checkouts?|worktrees?)\s+shows?\s+no\s+(?:tracked\s+)?changes?"
            + @"|this\s+report\s+contains\s+no\s+" + _WithheldContent + @"(?:\s+or\s+" + _WithheldContent + @")*)\z",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(1));

        private static readonly Regex _ClosingMarkerLine = new Regex(
            @"\A[>*_`\-\s]*\[ARMADA:(?:RESULT|VERDICT)\]",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(1));

        private static readonly Regex _PendingRevisingStage = new Regex(
            @"\A(?<first>.+?\s+(?:have\s+not\s+(?:yet\s+)?run|(?:are|remain)\s+(?:still\s+)?pending)),\s+and\s+(?:the\s+)?(?:additional\s+)?Revising\s*Worker\s+stage\s+(?:has|have)\s+not\s+(?:yet\s+)?run[.!]?\s*\z",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(1));

        // A review role named as the source of the claim: "The linter's line", "The Judge says".
        private static readonly Regex _RoleAttribution = new Regex(
            @"\b(?:linter|judge|test\s*engineer|reviewer|architect)(?:['\u2019]s\b|\s+(?:says|said|states|stated|marks|marked|treats|treated|reports|reported|flags|flagged|finds|found|claims|claimed|rates|rated|calls|called|lists|listed)\b)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(1));

        private static readonly Regex _RejectionWord = new Regex(
            @"\b(?:rejects?|rejected|disagrees?|disagreed|overrules?|overruled|(?:does|did)\s+not\s+accept)\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(1));

        #endregion

        internal sealed class PendingReviewObligations
        {
            internal string CurrentPersona { get; }
            internal IReadOnlyDictionary<string, string> Duties { get; }
            internal int ReviewCount => Duties.Values.Where(IsReviewRole).Distinct(StringComparer.OrdinalIgnoreCase).Count();

            internal PendingReviewObligations(string? currentPersona, IDictionary<string, string> duties)
            {
                CurrentPersona = PersonaCatalog.NormalizeName(currentPersona);
                Duties = new Dictionary<string, string>(duties, StringComparer.Ordinal);
            }

            internal bool Contains(string persona) => Duties.Values.Any(value => PersonaCatalog.Matches(value, persona));

            // The distinct pending review roles in pipeline order, for a refusal that names them.
            internal IReadOnlyList<string> ReviewRoles => _ReviewRoleOrder.Where(Contains).Select(PersonaCatalog.NormalizeName).ToList();

            // The distinct pending persona names, review roles first, for a refusal that names a role.
            internal IReadOnlyList<string> PendingPersonas => ReviewRoles.Concat(Duties.Values.Select(PersonaCatalog.NormalizeName)
                .Where(value => !IsReviewRole(value))).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

            private static readonly string[] _ReviewRoleOrder = new[] { "PortingReferenceAnalyst", PersonaCatalog.TestEngineer, PersonaCatalog.Linter, PersonaCatalog.Judge };

            private static bool IsReviewRole(string persona) => PersonaCatalog.Matches(persona, "PortingReferenceAnalyst")
                || PersonaCatalog.Matches(persona, PersonaCatalog.TestEngineer)
                || PersonaCatalog.Matches(persona, PersonaCatalog.Linter)
                || PersonaCatalog.Matches(persona, PersonaCatalog.Judge);
        }

        [JsonConverter(typeof(JsonStringEnumConverter))]
        private enum ObligationKindEnum { Blocking, FutureOnly, BareStage }

        private sealed class CriterionAssertion
        {
            internal string Number { get; }
            internal string Text { get; }
            internal ObligationKindEnum Kind { get; }
            internal string? Diagnosis { get; }

            internal CriterionAssertion(string number, string text, ObligationKindEnum kind, string? diagnosis)
            {
                Number = number;
                Text = text;
                Kind = kind;
                Diagnosis = diagnosis;
            }
        }

        // Which part of a deferral that otherwise parses failed: its review count or a role name.
        private sealed class DeferralDiagnosis
        {
            internal string? Reason { get; set; }
        }

        private sealed class CriterionCandidate
        {
            internal int ReferenceIndex { get; }
            internal int ReferenceEnd { get; }
            internal int PhraseIndex { get; }
            internal int PhraseEnd { get; }
            internal string Number { get; }
            internal bool Acceptable { get; }
            internal bool ReviewedWork { get; set; }

            internal CriterionCandidate(int referenceIndex, int referenceEnd, int phraseIndex, int phraseEnd, string number, bool acceptable)
            {
                ReferenceIndex = referenceIndex;
                ReferenceEnd = referenceEnd;
                PhraseIndex = phraseIndex;
                PhraseEnd = phraseEnd;
                Number = number;
                Acceptable = acceptable;
            }
        }

        #region Public-Methods

        /// <summary>
        /// Read the captain's statement when the output's final outcome is <c>[ARMADA:RESULT] COMPLETE</c> and the
        /// report states that its acceptance criteria are not met.
        /// </summary>
        /// <param name="agentOutput">Captain output.</param>
        /// <param name="statement">The sentence that states the criteria are not met, bounded to <see cref="MaxStatementLength"/>.</param>
        /// <returns>True when the stage claims COMPLETE for a report it states is unfinished.</returns>
        public static bool TryRead(string? agentOutput, out string statement)
        {
            return TryRead(agentOutput, null, out statement);
        }

        /// <summary>Read unmet work while retaining only the verified pending review obligations of the mission's owned chain.</summary>
        /// <param name="agentOutput">Captain output.</param>
        /// <param name="obligations">Pending review obligations of the owned chain, or null when the mission has none.</param>
        /// <param name="statement">The bounded statement of unfinished work.</param>
        /// <returns>True when an unmet criterion is not solely awaiting the verified pending reviews.</returns>
        internal static bool TryRead(string? agentOutput, PendingReviewObligations? obligations, out string statement)
        {
            statement = String.Empty;
            string active = OutputRepairService.StripArchivedOriginal(agentOutput);
            if (String.IsNullOrEmpty(active)) return false;
            string output = active.Replace("\r\n", "\n").Replace('\r', '\n');
            if (!ProgressParser.TryFindFinalOutcome(output, out ProgressParser.ProgressSignal signal, out ProgressParser.MarkerLine finalOutcome))
                return false;
            if (!String.Equals(signal.Type, "result", StringComparison.Ordinal)) return false;
            if (!ProgressParser.ValueStartsWithWord(signal.Value, _CompleteWord)) return false;

            string text = output.Replace("**", String.Empty).Replace("__", String.Empty);
            int markerStart = finalOutcome.LineStart;
            while (markerStart < output.Length && Char.IsWhiteSpace(output[markerStart])) markerStart++;
            int resultIndex = output.Substring(0, markerStart).Replace("**", String.Empty).Replace("__", String.Empty).Length;
            List<CriterionCandidate> candidates;
            try
            {
                candidates = FindCandidates(text);
            }
            catch (RegexMatchTimeoutException)
            {
                statement = "Criterion detection timed out.";
                return true;
            }
            List<CriterionAssertion> assertions = new List<CriterionAssertion>();
            for (int matchIndex = 0; matchIndex < candidates.Count; matchIndex++)
            {
                CriterionCandidate match = candidates[matchIndex];
                if (match.ReviewedWork) continue;
                int start = SentenceStart(text, match.ReferenceIndex);
                int nextCriterion = matchIndex + 1 < candidates.Count ? candidates[matchIndex + 1].ReferenceIndex : text.Length;
                int end = SentenceEnd(text, match.PhraseEnd, nextCriterion, resultIndex);
                try
                {
                    if (IsRejectedRestatement(text, match, start, end)) continue;
                }
                catch (RegexMatchTimeoutException)
                {
                    statement = "Criterion detection timed out.";
                    return true;
                }
                ObligationKindEnum kind = ObligationKindEnum.Blocking;
                DeferralDiagnosis diagnosis = new DeferralDiagnosis();
                if (obligations != null && obligations.Contains(PersonaCatalog.Judge))
                {
                    string reason = text.Substring(match.PhraseEnd, end - match.PhraseEnd);
                    try
                    {
                        if (match.Acceptable && IsSubjectOnlyStatement(text, match))
                        {
                            kind = ClassifyObligation(reason, obligations, diagnosis);
                            if (kind == ObligationKindEnum.BareStage)
                            {
                                int tailEnd = ItemTailEnd(text, match, end, nextCriterion, resultIndex);
                                string tail = NormalizeTail(text.Substring(end, tailEnd - end));
                                if (tail.Length > 0)
                                {
                                    bool future = false;
                                    foreach (string clause in Regex.Split(tail, @"(?<=[.!?])\s+", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)))
                                    {
                                        DeferralDiagnosis clauseDiagnosis = new DeferralDiagnosis();
                                        if (IsFutureClause(clause, obligations, clauseDiagnosis)) future = true;
                                        else if (!IsParentObjectiveOpen(clause))
                                        {
                                            kind = ObligationKindEnum.Blocking;
                                            diagnosis.Reason = clauseDiagnosis.Reason;
                                            break;
                                        }
                                    }
                                    if (kind != ObligationKindEnum.Blocking && future) kind = ObligationKindEnum.FutureOnly;
                                    end = tailEnd;
                                }
                            }
                            else if (kind == ObligationKindEnum.FutureOnly)
                            {
                                int tailEnd = ItemTailEnd(text, match, end, nextCriterion, resultIndex);
                                if (!IsFutureOnlyTail(NormalizeTail(text.Substring(end, tailEnd - end)), obligations)) kind = ObligationKindEnum.Blocking;
                                end = tailEnd;
                            }
                        }
                    }
                    catch (RegexMatchTimeoutException)
                    {
                        statement = "Downstream review classification timed out: "
                            + text.Substring(start, Math.Min(end - start, MaxStatementLength)).Trim();
                        return true;
                    }
                }
                string sentence = text.Substring(start, end - start).Trim();
                assertions.Add(new CriterionAssertion(match.Number, sentence, kind, kind == ObligationKindEnum.Blocking ? diagnosis.Reason : null));
            }
            HashSet<string> explained = assertions.Where(item => item.Kind == ObligationKindEnum.FutureOnly && item.Number.Length > 0)
                .Select(item => item.Number).ToHashSet(StringComparer.Ordinal);
            foreach (CriterionAssertion assertion in assertions)
            {
                if (assertion.Kind == ObligationKindEnum.FutureOnly) continue;
                if (assertion.Kind == ObligationKindEnum.BareStage && assertion.Number.Length > 0 && explained.Contains(assertion.Number)) continue;
                statement = assertion.Text.Length <= MaxStatementLength ? assertion.Text : assertion.Text.Substring(0, MaxStatementLength) + "...";
                if (!String.IsNullOrEmpty(assertion.Diagnosis)) statement += "\n" + DeferralCheckHeading + " " + assertion.Diagnosis;
                return true;
            }
            return false;
        }

        /// <summary>
        /// Read whether a finished report-only Worker's output was cut off: the stream capture kept only a tail,
        /// or no closing <c>[ARMADA:RESULT]</c> or <c>[ARMADA:VERDICT]</c> marker ends the report.
        /// </summary>
        /// <param name="agentOutput">Captain output. Empty output is read by the no-op completion rule, not here.</param>
        /// <param name="reason">The named truncation reason: <see cref="StreamCaptureLimitReason"/> or <see cref="ClosingMarkerMissingReason"/>.</param>
        /// <returns>True when the output is truncated.</returns>
        public static bool TryReadTruncation(string? agentOutput, out string reason)
        {
            reason = String.Empty;
            string active = OutputRepairService.StripArchivedOriginal(agentOutput);
            if (String.IsNullOrWhiteSpace(active)) return false;
            if (active.StartsWith(MissionOutputArtifact.StreamTruncationMarker, StringComparison.Ordinal))
            {
                reason = StreamCaptureLimitReason;
                return true;
            }
            if (HasClosingMarker(active)) return false;
            reason = ClosingMarkerMissingReason;
            return true;
        }

        // A closing marker may carry Markdown decoration; a marker quoted inside a code fence is an example, not the close.
        private static bool HasClosingMarker(string output)
        {
            bool fenced = false;
            foreach (string raw in output.Split('\n'))
            {
                string line = raw.Trim();
                if (line.StartsWith("```", StringComparison.Ordinal) || line.StartsWith("~~~", StringComparison.Ordinal))
                {
                    fenced = !fenced;
                    continue;
                }
                if (!fenced && _ClosingMarkerLine.IsMatch(line)) return true;
            }
            return false;
        }

        /// <summary>
        /// Build the failure reason for a report-only Worker whose output is truncated.
        /// </summary>
        /// <param name="persona">Stage persona.</param>
        /// <param name="truncationReason">The named reason from <see cref="TryReadTruncation"/>.</param>
        /// <param name="agentOutput">Captain output; its last <see cref="MaxTruncationTailLength"/> characters are quoted.</param>
        /// <returns>The failure reason.</returns>
        public static string BuildTruncatedFailureReason(string? persona, string truncationReason, string? agentOutput)
        {
            string stage = String.IsNullOrWhiteSpace(persona) ? "Worker" : persona!.Trim();
            string output = (agentOutput ?? String.Empty).TrimEnd();
            string tail = output.Length <= MaxTruncationTailLength ? output : "..." + output.Substring(output.Length - MaxTruncationTailLength);
            return FailureReasonPrefix + " the " + stage + " stage ended, but its report output is truncated (" + truncationReason + ")."
                + " The reviewer stages were not run, because they could only confirm a cut report.\n"
                + StatementHeading + "\n" + tail;
        }

        /// <summary>
        /// Build the failure reason for a report-only Worker whose report states its criteria are not met.
        /// </summary>
        /// <param name="persona">Stage persona.</param>
        /// <param name="statement">The captain's statement.</param>
        /// <returns>The failure reason.</returns>
        public static string BuildFailureReason(string? persona, string statement)
        {
            string stage = String.IsNullOrWhiteSpace(persona) ? "Worker" : persona!.Trim();
            return FailureReasonPrefix + " the " + stage + " stage ended with [ARMADA:RESULT] COMPLETE, but its report states that its acceptance criteria are not met."
                + " The reviewer stages were not run, because they could only confirm an unfinished report.\n"
                + StatementHeading + "\n" + (statement ?? String.Empty);
        }

        /// <summary>
        /// True when a mission failure reason records a report the captain stated is unfinished.
        /// </summary>
        /// <param name="failureReason">Mission failure reason.</param>
        /// <returns>True for an unfinished report.</returns>
        public static bool IsIncompleteReportFailure(string? failureReason)
        {
            return !String.IsNullOrEmpty(failureReason)
                && failureReason!.StartsWith(FailureReasonPrefix, StringComparison.Ordinal);
        }

        #endregion

        #region Private-Methods

        private static ObligationKindEnum ClassifyObligation(string reason, PendingReviewObligations obligations, DeferralDiagnosis? diagnosis = null)
        {
            string value = reason.Trim();
            Match stage = Regex.Match(value, @"\Aat\s+(?:this|the)\s+(?<role>(?:[A-Za-z]+\s+){0,3})stage\b\s*",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
            if (stage.Success)
            {
                string role = Regex.Replace(stage.Groups["role"].Value, @"\b(?:current|precursor)\b", String.Empty,
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)).Trim();
                if (role.Length > 0 && !PersonaCatalog.Matches(role, obligations.CurrentPersona)) return ObligationKindEnum.Blocking;
                value = value.Substring(stage.Length).Trim();
            }
            if (value.Trim('.', '!', '?', ' ', '\r', '\n').Length == 0) return ObligationKindEnum.BareStage;
            if (_PendingJudgeOnly.IsMatch(value)) return ObligationKindEnum.FutureOnly;
            value = Regex.Replace(value, @"\A(?:only\s+)?because\s+", String.Empty,
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
            return IsFutureClause(value, obligations, diagnosis) ? ObligationKindEnum.FutureOnly : ObligationKindEnum.Blocking;
        }

        // A diagnosis, when given, records which part of an otherwise parsed deferral failed. It never changes what is accepted.
        private static bool IsFutureClause(string clause, PendingReviewObligations obligations, DeferralDiagnosis? diagnosis = null)
        {
            int semicolon = clause.IndexOf(';');
            if (semicolon >= 0)
            {
                if (!IsProcessStatement(clause.Substring(semicolon + 1))) return false;
                clause = clause.Substring(0, semicolon);
            }
            Match revising = _PendingRevisingStage.Match(clause.Trim());
            if (revising.Success)
            {
                if (!obligations.Contains(PersonaCatalog.Worker))
                {
                    RecordDiagnosis(diagnosis, "'Revising Worker' is not a pending persona name; pending: " + DescribePersonas(obligations) + ".");
                    return false;
                }
                return IsFutureClause(revising.Groups["first"].Value + ".", obligations, diagnosis);
            }
            Match details = Regex.Match(clause.Trim(), @"\A(?<summary>[^:]+):\s*(?<roles>[A-Za-z ,]+?)\s+have\s+not\s+(?:yet\s+)?reviewed\s+(?:this|the)\s+report,\s+and\s+(?:the\s+)?Revising\s*Worker\s+is\s+a\s+separate\s+later\s+stage\s+and\s+has\s+not\s+(?:yet\s+)?run[.!]?\s*\z",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
            if (details.Success)
            {
                string roles = Regex.Replace(details.Groups["roles"].Value, @",\s+and\s+", ", ",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
                return IsFutureClause(details.Groups["summary"].Value, obligations, diagnosis)
                    && IsFutureClause(roles + " and RevisingWorker reviews remain pending.", obligations, diagnosis);
            }
            Match pending = Regex.Match(clause.Trim(), @"\A(?<subject>.+?)\s+(?:do\s+not\s+(?:yet\s+)?exist|have\s+not\s+(?:yet\s+)?run|(?:are|remain)\s+(?:still\s+)?pending)[.!]?\s*\z",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
            if (!pending.Success) return false;
            string subject = pending.Groups["subject"].Value;
            Match revision = Regex.Match(subject, @"\s+and\s+(?:the\s+)?(?:additional\s+)?Revising\s*Worker\s+stage\z",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
            if (revision.Success)
            {
                if (!obligations.Contains(PersonaCatalog.Worker))
                {
                    RecordDiagnosis(diagnosis, "'Revising Worker' is not a pending persona name; pending: " + DescribePersonas(obligations) + ".");
                    return false;
                }
                subject = subject.Substring(0, revision.Index);
            }
            Match generic = Regex.Match(subject, @"\A(?:the\s+)?(?:(?<count>[1-9][0-9]?|one|two|three|four|five|six|seven|eight|nine|ten)\s+)?(?:later|downstream|future|other)\s+(?:(?:role\s+)?reviews|roles)\z",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
            if (generic.Success)
            {
                if (obligations.ReviewCount == 0)
                {
                    RecordDiagnosis(diagnosis, "the deferral names later reviews but no review role is pending.");
                    return false;
                }
                if (!generic.Groups["count"].Success) return true;
                int named = ReadReviewCount(generic.Groups["count"].Value);
                if (named == obligations.ReviewCount) return true;
                RecordDiagnosis(diagnosis, "the deferral names " + named + " later review" + (named == 1 ? String.Empty : "s") + " but " + obligations.ReviewCount + " review role"
                    + (obligations.ReviewCount == 1 ? " is" : "s are") + " pending (" + String.Join(", ", obligations.ReviewRoles) + ").");
                return false;
            }
            Match list = Regex.Match(subject, @"\A(?:the\s+)?(?:current\s+)?(?<roles>[A-Za-z ,]+?)\s+reviews\z",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
            if (!list.Success) return false;
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string item in Regex.Split(list.Groups["roles"].Value, @"\s*,\s*(?:and\s+)?|\s+and\s+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)))
            {
                string role = item.Trim();
                string written = role;
                if (_RevisionRole.IsMatch(role)) role = PersonaCatalog.Worker;
                else if (!PersonaCatalog.Matches(role, "PortingReferenceAnalyst") && !PersonaCatalog.Matches(role, PersonaCatalog.TestEngineer)
                    && !PersonaCatalog.Matches(role, PersonaCatalog.Linter) && !PersonaCatalog.Matches(role, PersonaCatalog.Judge))
                {
                    RecordDiagnosis(diagnosis, "'" + written + "' is not a pending persona name; pending: " + DescribePersonas(obligations) + ".");
                    return false;
                }
                role = PersonaCatalog.NormalizeName(role);
                if (!seen.Add(role)) return false;
                if (!obligations.Contains(role))
                {
                    RecordDiagnosis(diagnosis, "'" + written + "' is not a pending persona name; pending: " + DescribePersonas(obligations) + ".");
                    return false;
                }
            }
            return seen.Count > 0;
        }

        // The first failing part wins: a nested clause records the specific cause before its caller gives up.
        private static void RecordDiagnosis(DeferralDiagnosis? diagnosis, string reason)
        {
            if (diagnosis != null && diagnosis.Reason == null) diagnosis.Reason = reason;
        }

        private static string DescribePersonas(PendingReviewObligations obligations)
        {
            IReadOnlyList<string> personas = obligations.PendingPersonas;
            return personas.Count == 0 ? "none" : String.Join(", ", personas);
        }

        // A named review list may call the pending revising Worker "revision", "revision Worker" or "revising Worker";
        // each still counts only when the owned chain holds a pending Worker.
        private static readonly Regex _RevisionRole = new Regex(@"\A(?:the\s+)?(?:revising\s*worker|revision(?:\s+worker)?)\z",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

        private static bool IsProcessStatement(string tail)
        {
            string value = tail.Trim().TrimEnd('.', '!').Trim();
            value = _GitStatusClause.Replace(value, "the checkouts show no tracked change");
            if (value.Length == 0 || value.Contains(';')) return false;
            foreach (string assertion in _ProcessAssertionSeparator.Split(value))
                if (!_ProcessAssertion.IsMatch(assertion.Trim())) return false;
            return true;
        }

        // Every line holding a criterion reference and a NOT MET phrase is a candidate, however the phrase is
        // worded; only a prose line that fully parses as a future-review deferral can hand off.
        private static List<CriterionCandidate> FindCandidates(string text)
        {
            List<CriterionCandidate> candidates = new List<CriterionCandidate>();
            int lineStart = 0;
            int proposedStateDepth = 0;
            int reviewDepth = 0;
            int ownStageDepth = 0;
            int verdictDepth = 0;
            bool fenced = false;
            while (lineStart <= text.Length)
            {
                int lineEnd = text.IndexOf('\n', lineStart);
                if (lineEnd < 0) lineEnd = text.Length;
                string line = text.Substring(lineStart, lineEnd - lineStart).Trim();
                if (line.StartsWith("```", StringComparison.Ordinal) || line.StartsWith("~~~", StringComparison.Ordinal)) fenced = !fenced;
                if (!fenced && line.StartsWith("#", StringComparison.Ordinal))
                {
                    int depth = 0;
                    while (depth < line.Length && line[depth] == '#') depth++;
                    if (depth <= proposedStateDepth) proposedStateDepth = 0;
                    if (depth <= reviewDepth) reviewDepth = 0;
                    if (depth <= ownStageDepth) ownStageDepth = 0;
                    if (depth <= verdictDepth) verdictDepth = 0;
                    if (depth <= 2 && Regex.IsMatch(line, @"\bread-only (?:final )?acceptance review\b",
                        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1))) reviewDepth = depth;
                    if (reviewDepth > 0 && Regex.IsMatch(line, @"\A#{1,6}\s+Own[- ]stage\b",
                        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1))) ownStageDepth = depth;
                    if (reviewDepth > 0 && Regex.IsMatch(line, @"\A#{1,6}\s+Verdicts?\s*#*\z",
                        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1))) verdictDepth = depth;
                    if (Regex.IsMatch(line, @"\A#{1,6}\s+(?:\d+[.)]\s*)?(?:State (?:contract|definitions?) \(PROPOSED\)|Proposed state (?:contract|definitions?))\s*#*\z",
                        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1))) proposedStateDepth = depth;
                }
                int firstCandidate = candidates.Count;
                if (lineEnd > lineStart) ScanLine(text, lineStart, lineEnd, candidates, proposedStateDepth > 0 && !fenced);
                // In the declared review form, numbered criteria concern the reviewed work. Own-stage
                // statements retain their ordinary blocking rule, even inside the verdict section.
                if (reviewDepth > 0 && ownStageDepth == 0 && !fenced && !_OwnStageClaim.IsMatch(line))
                    for (int i = firstCandidate; i < candidates.Count; i++)
                        candidates[i].ReviewedWork = candidates[i].Number.Length > 0 || verdictDepth > 0;
                if (lineEnd >= text.Length) break;
                lineStart = lineEnd + 1;
            }
            return candidates;
        }

        private static void ScanLine(string text, int lineStart, int lineEnd, List<CriterionCandidate> candidates, bool proposedState)
        {
            string line = text.Substring(lineStart, lineEnd - lineStart);
            int firstOnLine = candidates.Count;
            MatchCollection phrases = _NotMetPhrase.Matches(line);
            if (phrases.Count == 0) return;
            MatchCollection references = _CriterionReference.Matches(line);
            Match marker = _ListItemMarker.Match(line);
            bool table = line.TrimStart().StartsWith("|", StringComparison.Ordinal);
            HashSet<int> used = new HashSet<int>();
            foreach (Match phrase in phrases)
            {
                bool ok = phrase.Groups["ok"].Success;
                int phraseEnd = phrase.Index + phrase.Length;
                if (phraseEnd < line.Length && line[phraseEnd] == ':') phraseEnd++;
                Match? subject = null;
                bool inParentheses = ParenthesisDepth(line, phrase.Index) > 0;
                foreach (Match reference in references)
                    if (reference.Index + reference.Length <= phrase.Index && (inParentheses || ParenthesisDepth(line, reference.Index) == 0)) subject = reference;
                if (subject == null)
                    foreach (Match reference in references)
                        if (reference.Index + reference.Length <= phrase.Index) subject = reference;
                if (subject != null)
                {
                    string gap = line.Substring(subject.Index + subject.Length, phrase.Index - subject.Index - subject.Length);
                    if (gap.Length <= _MaxReferenceGap && !HasSentenceBreak(gap))
                    {
                        if (used.Add(subject.Index))
                            candidates.Add(new CriterionCandidate(lineStart + subject.Index, lineStart + subject.Index + subject.Length,
                                lineStart + phrase.Index, lineStart + phraseEnd, subject.Groups["number"].Value, ok && !table));
                        continue;
                    }
                }
                // A proposed state's comma-separated failure conditions define that state, not a verdict.
                // Explicit criterion references above remain authoritative even inside the definition.
                bool stateConditions = proposedState && String.Equals(phrase.Value, "failed", StringComparison.OrdinalIgnoreCase)
                    && phraseEnd < line.Length && line[phraseEnd] == ',';
                if (ok && marker.Success && !table && !stateConditions)
                {
                    Match suffix = _StatusSuffix.Match(line.Substring(0, phrase.Index));
                    if (suffix.Success && suffix.Index > marker.Length)
                    {
                        if (used.Add(marker.Length))
                            candidates.Add(new CriterionCandidate(lineStart + marker.Length, lineStart + suffix.Index,
                                lineStart + phrase.Index, lineStart + phraseEnd, String.Empty, true));
                        continue;
                    }
                }
                if (!ok) continue;
                foreach (Match reference in references)
                {
                    if (reference.Index < phrase.Index + phrase.Length || ParenthesisDepth(line, reference.Index) != 0) continue;
                    string gap = line.Substring(phrase.Index + phrase.Length, reference.Index - phrase.Index - phrase.Length);
                    if (gap.Length <= _MaxReferenceGap && !HasSentenceBreak(gap))
                        candidates.Add(new CriterionCandidate(lineStart + reference.Index, lineStart + reference.Index + reference.Length,
                            lineStart + phrase.Index, lineStart + phraseEnd, reference.Groups["number"].Value, false));
                    break;
                }
            }
            candidates.Sort(firstOnLine, candidates.Count - firstOnLine, Comparer<CriterionCandidate>.Create((left, right) => left.ReferenceIndex.CompareTo(right.ReferenceIndex)));
        }

        private static int ParenthesisDepth(string line, int index)
        {
            int depth = 0;
            for (int i = 0; i < index; i++)
            {
                if (line[i] == '(') depth++;
                else if (line[i] == ')' && depth > 0) depth--;
            }
            return depth;
        }

        // A sentence end outside a parenthetical, or a semicolon, separates a reference from a phrase; a period
        // followed by a non-space character (a file name or version) does not.
        private static bool HasSentenceBreak(string gap)
        {
            int depth = 0;
            for (int i = 0; i < gap.Length; i++)
            {
                char c = gap[i];
                if (c == '(') depth++;
                else if (c == ')' && depth > 0) depth--;
                else if (depth == 0 && c == ';') return true;
                else if (depth == 0 && (c == '.' || c == '!' || c == '?') && (i + 1 == gap.Length || Char.IsWhiteSpace(gap[i + 1]))) return true;
            }
            return false;
        }

        // A deferral passes only when its line holds the criterion subject and status words alone: text before the
        // subject is a label, complete MET clauses, or connective words; text between the subject and the phrase
        // is status words or one parenthetical without a defect word.
        private static bool IsSubjectOnlyStatement(string text, CriterionCandidate candidate)
        {
            int lineStart = candidate.ReferenceIndex == 0 ? 0 : text.LastIndexOf('\n', candidate.ReferenceIndex - 1) + 1;
            string prefix = text.Substring(lineStart, candidate.ReferenceIndex - lineStart);
            if (!IsAllowedPrefix(prefix)) return false;
            string between = text.Substring(candidate.ReferenceEnd, candidate.PhraseIndex - candidate.ReferenceEnd).Replace('’', '\'');
            foreach (Match parenthetical in Regex.Matches(between, @"\([^)\n]*\)", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)))
                if (!IsAllowedParenthetical(parenthetical.Value)) return false;
            between = Regex.Replace(between, @"\([^)\n]*\)", " ", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
            foreach (Match word in Regex.Matches(between, @"[A-Za-z0-9]+(?:'[A-Za-z0-9]+)*", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)))
                if (!_StatusConnectiveWords.Contains(word.Value)) return false;
            return true;
        }

        // Text before the subject that ends a complete sentence is a prior sentence, out of this detector's scope.
        private static int LastSentenceBoundary(string prefix)
        {
            int depth = 0;
            int boundary = 0;
            for (int i = 0; i < prefix.Length; i++)
            {
                char c = prefix[i];
                if (c == '(') depth++;
                else if (c == ')' && depth > 0) depth--;
                else if (depth == 0 && (c == '.' || c == '!' || c == '?') && i + 1 < prefix.Length && Char.IsWhiteSpace(prefix[i + 1])) boundary = i + 1;
            }
            return boundary;
        }

        // A parenthetical is a pointer (a file name, path, section number or "see ..." reference) or review-stage
        // words alone; any other content is a statement of its own.
        private static bool IsAllowedParenthetical(string parenthetical)
        {
            string inner = parenthetical.Trim().TrimStart('(').TrimEnd(')').Trim();
            if (inner.Length == 0) return true;
            if (_ParentheticalReference.IsMatch(inner)) return !_DefectWord.IsMatch(inner);
            foreach (Match word in Regex.Matches(inner, @"[A-Za-z]+", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)))
                if (!_ParentheticalRoleWords.Contains(word.Value)) return false;
            return !Regex.IsMatch(inner, @"[0-9%]", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        }

        private static bool IsAllowedPrefix(string prefix)
        {
            string rest = Regex.Replace(prefix, @"\A(?:\s|>|[-*+_`#](?=\s|[A-Za-z])|\d+[.)](?=\s)|\[[ xX]\](?=\s))*", String.Empty,
                RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
            rest = rest.Substring(LastSentenceBoundary(rest)).TrimStart();
            while (rest.Length > 0)
            {
                Match step = _AllowedLabel.Match(rest);
                if (!step.Success) step = _MetClause.Match(rest);
                if (step.Success && step.Length > 0)
                {
                    Match evidence = Regex.Match(step.Value, @"\([^)\n]*\)", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
                    if (evidence.Success && !IsAllowedParenthetical(evidence.Value)) return false;
                }
                if (!step.Success) step = _PrefixConnective.Match(rest);
                if (!step.Success) step = Regex.Match(rest, @"\A[\s,;.—–*_`-]+", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
                if (!step.Success || step.Length == 0) return false;
                rest = rest.Substring(step.Length).TrimStart();
            }
            return true;
        }

        // The tail of a deferral is the rest of its line plus the following lines indented deeper than it; the next
        // criterion and the result marker end it first.
        private static int ItemTailEnd(string text, CriterionCandidate candidate, int end, int nextCriterion, int resultIndex)
        {
            int deferLineStart = candidate.PhraseIndex == 0 ? 0 : text.LastIndexOf('\n', candidate.PhraseIndex - 1) + 1;
            int indent = LeadingWhitespace(text, deferLineStart);
            int current = end >= text.Length ? text.Length : text.IndexOf('\n', end);
            if (current < 0) current = text.Length;
            while (current < text.Length)
            {
                int next = current + 1;
                int lineEnd = text.IndexOf('\n', next);
                if (lineEnd < 0) lineEnd = text.Length;
                string line = text.Substring(next, lineEnd - next);
                if (line.Trim().Length == 0 || LeadingWhitespace(text, next) <= indent) break;
                current = lineEnd;
            }
            foreach (int boundary in new[] { nextCriterion, resultIndex })
            {
                if (boundary < end || boundary >= current) continue;
                int boundaryLine = boundary == 0 ? 0 : text.LastIndexOf('\n', boundary - 1) + 1;
                if (boundaryLine > end) current = boundaryLine - 1;
            }
            return Math.Max(current, end);
        }

        private static int LeadingWhitespace(string text, int lineStart)
        {
            int count = 0;
            while (lineStart + count < text.Length && (text[lineStart + count] == ' ' || text[lineStart + count] == '\t')) count++;
            return count;
        }

        private static string NormalizeTail(string tail)
        {
            List<string> lines = new List<string>();
            foreach (string raw in tail.Split('\n'))
            {
                string line = Regex.Replace(raw, @"\A\s*(?:(?:[-*+>]|\d+[.)]|\[[ xX]\])\s+)*", String.Empty, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)).Trim();
                if (line.Length > 0) lines.Add(line);
            }
            return String.Join(" ", lines);
        }

        private static bool IsParentObjectiveOpen(string clause)
        {
            return Regex.IsMatch(clause, @"\A(?:The\s+)?parent\s+objective\s+(?:is|remains)\s+open[.!]?\s*\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        }

        // Every sentence after the statement's own must be a future-only clause the grammar accepts, the open
        // parent objective, or a fixed process statement.
        private static bool IsFutureOnlyTail(string tail, PendingReviewObligations obligations)
        {
            if (tail.Length == 0) return true;
            foreach (string clause in Regex.Split(tail, @"(?<=[.!?])\s+", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)))
            {
                // Operator closeout is not a Worker duty. This tail is considered only after the
                // preceding clause has proved its named reviews are owned and still pending.
                if (IsFutureClause(clause, obligations) || IsParentObjectiveOpen(clause) || IsProcessStatement(clause)
                    || Regex.IsMatch(clause, @"\AOperator\s+closeout\s+has\s+also\s+not\s+run[.!]?\s*\z",
                        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1))) continue;
                return false;
            }
            return true;
        }

        private static int ReadReviewCount(string value)
        {
            if (Int32.TryParse(value, out int count)) return count;
            return value.ToLowerInvariant() switch
            {
                "one" => 1, "two" => 2, "three" => 3, "four" => 4, "five" => 5,
                "six" => 6, "seven" => 7, "eight" => 8, "nine" => 9, "ten" => 10,
                _ => 0
            };
        }

        // A sentence that names another review role as the source of its not-met claim, answered by the next sentence
        // of the same paragraph rejecting it without a not-met claim of its own, quotes a finding; it is not the report's
        // own statement. An own claim, an accepted claim, or a rejection in a later paragraph still counts.
        private static bool IsRejectedRestatement(string text, CriterionCandidate match, int start, int end)
        {
            if (!_RoleAttribution.IsMatch(text.Substring(start, match.ReferenceIndex - start))) return false;
            int next = end;
            int newlines = 0;
            while (next < text.Length && Char.IsWhiteSpace(text[next]))
            {
                if (text[next] == '\n') newlines++;
                next++;
            }
            if (newlines > 1 || next >= text.Length) return false;
            int stop = next;
            while (stop < text.Length && text[stop] != '\n'
                && !((text[stop] == '.' || text[stop] == '!' || text[stop] == '?') && (stop + 1 == text.Length || Char.IsWhiteSpace(text[stop + 1]))))
                stop++;
            string reply = text.Substring(next, stop - next);
            return _RejectionWord.IsMatch(reply) && !_NotMetPhrase.IsMatch(reply);
        }

        private static int SentenceStart(string text, int index)
        {
            for (int i = index - 1; i >= 0; i--)
            {
                char c = text[i];
                if (c == '\n' || c == ';') return i + 1;
                if ((c == '.' || c == '!' || c == '?') && i + 1 < text.Length && Char.IsWhiteSpace(text[i + 1])) return i + 1;
            }
            return 0;
        }

        private static int SentenceEnd(string text, int index, int nextCriterion, int resultIndex)
        {
            for (int i = index; i < text.Length; i++)
            {
                char c = text[i];
                if (c == '\n')
                {
                    int next = i + 1;
                    while (next < text.Length && Char.IsWhiteSpace(text[next])) next++;
                    if (StartsNextStatement(text, next, nextCriterion, resultIndex)) return i;
                    i = next - 1;
                    continue;
                }
                if (c == '.' || c == '!' || c == '?') return i + 1;
            }
            return text.Length;
        }

        private static bool StartsNextStatement(string text, int index, int nextCriterion, int resultIndex)
        {
            if (index == text.Length) return true;
            if ((text[index] == '-' || text[index] == '*' || text[index] == '+')
                && index + 1 < text.Length && Char.IsWhiteSpace(text[index + 1]))
            {
                index++;
                while (index < text.Length && Char.IsWhiteSpace(text[index])) index++;
            }
            return index == nextCriterion || index == resultIndex;
        }

        #endregion
    }
}
