namespace Armada.Core.Services
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Text.RegularExpressions;

    /// <summary>
    /// Reads what a brief says it delivers: a report (a delivery verb with a report object, a qualified report such
    /// as "one complete corrected report", a report-only or read-only task marker, or a report kept to the final
    /// message) and a committed duty (commit the work, write a file, add a committed test). A negated phrase does
    /// not count: "not report-only", "do not commit the results" and "don't commit the results" each drop out of
    /// their clause. The dispatch preview's deliverable-kind question and the context pack's report-only budget
    /// both read a brief through this one rule, so the two cannot disagree about the same text.
    /// </summary>
    internal static class ReportDeliverableReading
    {
        #region Private-Members

        // Report phrases are matched on word boundaries as deliverables, never as a bare "a report" substring.
        // Read-only and report-only count only as task markers (a heading, a task noun after them, or the work
        // said to be read-only), so a read-only property under change does not.
        private static readonly string[] _CommittedDeliveryWords = { "commit a", "commit the", "committed doc", "committed document", "committed test", "census file", "census document", "ledger row", "discoveries.d", "write a file", "record a file" };
        private const string _TaskNouns = @"(?:audit|census|mission|task|review|study|investigation|comparison|source\s+comparison|analysis|research|deliverable|work|pass|survey|inventory)";
        private static readonly Regex _ReportPhrasePattern = new Regex(
            @"\b(?:deliver\s+a\s+report|deliverable\s+is\s+a\s+report|report\s+only,\s+no\s+code|produce\s+a\s+report|findings\s+report|report\s+to\s+the\s+owner)\b",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);
        private static readonly Regex _ReportDeliveryVerbPattern = new Regex(
            @"\b(?:deliver|produce|return|write|submit|send|post|give|provide|prepare)\s+(?:(?:a|an|one|the|your|its|this|that)\s+)?(?:[a-z0-9-]+\s+){0,3}report\b(?![- ](?:file|document|doc|page)\b)",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);
        private static readonly Regex _QualifiedReportPattern = new Regex(
            @"\b(?:one|a|an|the|single)\s+(?:complete|corrected|final|full|single|written)\s+(?:[a-z0-9-]+\s+){0,2}report\b(?![- ](?:file|document|doc|page)\b)",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);
        private static readonly Regex _ReportOnlyTaskPattern = new Regex(
            @"^(?:#+\s*)?report[- ]only\s*(?:[:.\-]|$)|\breport[- ]only\s+" + _TaskNouns + @"\b|\b(?:is|stays|remains)\s+report[- ]only\b",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);
        private static readonly Regex _ReadOnlyTaskPattern = new Regex(
            @"^(?:#+\s*)?read[- ]only\s*(?:[:.\-]|$)|\bread[- ]only\s+" + _TaskNouns + @"\b|\b(?:mission|task|work|audit|census|review|investigation|stage|this)\s+(?:is|stays|remains|must\s+stay|must\s+remain)\s+(?:strictly\s+)?read[- ]only\b",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);
        private static readonly Regex _FinalMessageReportPattern = new Regex(
            @"\bfinal[- ](?:message|response|reply)[- ](?:only|report)\b|\breport\b[^.;!?]{0,60}\b(?:in|as)\s+(?:the|your|its)\s+final\s+(?:message|response|reply)\b",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);
        private static readonly Regex _NegatedReportPattern = new Regex(
            @"\b(?:not|never)\s+(?:a\s+)?report(?:[- ]only)?(?:\s+audit)?\b|\b(?:not|never|no\s+longer)\s+(?:a\s+)?read[- ]only(?:\s+" + _TaskNouns + @")?\b",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);
        private static readonly Regex _ReadContextBeforePattern = new Regex(
            @"\b(?:read|reads|reading|compare|compares|comparing|check|inspect|review|audit|study|examine|diff|verify|consult|cite|against)\s+(?:(?:the|a|an|each|every|its|existing|current|landed)\s+){0,2}$",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        #endregion

        #region Public-Methods

        /// <summary>
        /// Reads whether the text names a report deliverable and whether it names a committed duty it does not
        /// negate. Both can be true, as in a brief that asks for a report and a committed fix.
        /// </summary>
        /// <param name="text">Brief, description or goal text.</param>
        /// <param name="report">True when a statement names a report deliverable.</param>
        /// <param name="committed">True when a clause names a committed duty it does not negate.</param>
        internal static void Read(string? text, out bool report, out bool committed)
        {
            report = false;
            committed = false;
            if (String.IsNullOrWhiteSpace(text)) return;

            string committedPattern = @"\b(?:" + String.Join("|", _CommittedDeliveryWords.Select(Regex.Escape)) + ")";
            string described = Regex.Replace(text.ToLowerInvariant().Replace('\u2019', '\''),
                @"\b(?:no|without)\s+committed\s+tests?\b|\b(?:not|never)\s+(?:(?:add|write|deliver|produce|create|include|require|commit)\s+)?(?:any\s+)?committed\s+tests?\b",
                String.Empty, RegexOptions.CultureInvariant);
            // Separate optional document work after review is not the current delivery contract.
            // A current commit duty before that condition must still participate in classification.
            List<string> statements = Regex.Split(described, @"(?<=[.!?;])\s+|\r?\n")
                .Where(statement => Regex.IsMatch(statement.Split(',', 2)[0], committedPattern, RegexOptions.CultureInvariant)
                    || !Regex.IsMatch(statement.Trim(),
                        @"^[^,;.!?\r\n]+\b(?:writes|updates|changes),\s*if\s+needed,\s+(?:is|are)\s+separate\s+committed\s+document\s+work\s+after\s+review[.!]?$",
                        RegexOptions.CultureInvariant))
                .ToList();
            // A negated report or read-only deliverable does not cancel a later positive report obligation.
            List<string> positiveStatements = statements
                .Select(statement => _NegatedReportPattern.Replace(statement, String.Empty))
                .ToList();
            report = positiveStatements.Any(IsReportDeliveryStatement);
            committed = statements.Any(statement => HasCommittedDuty(statement, committedPattern));
        }

        #endregion

        #region Private-Methods

        // A statement names a report deliverable when it says so as a delivery phrase: a delivery verb with a
        // report object, a qualified report ("one complete corrected report"), a report- or read-only task
        // marker, or a report kept to the final message. A bare "a report" inside another clause ("accepting a
        // report as runtime evidence") is not a deliverable.
        private static bool IsReportDeliveryStatement(string statement)
        {
            string trimmed = statement.Trim();
            return _ReportPhrasePattern.IsMatch(trimmed)
                || _ReportDeliveryVerbPattern.IsMatch(trimmed)
                || _QualifiedReportPattern.IsMatch(trimmed)
                || _ReportOnlyTaskPattern.IsMatch(trimmed)
                || _ReadOnlyTaskPattern.IsMatch(trimmed)
                || _FinalMessageReportPattern.IsMatch(trimmed);
        }

        // A commit phrase is a current duty unless the same clause negates it just before the phrase ("do not
        // commit the results", "never write a file") or names it as the thing read ("compare the census file").
        // A coordinated positive duty after "and" still counts.
        private static bool HasCommittedDuty(string statement, string committedPattern)
        {
            foreach (string clause in Regex.Split(statement, @"[,;:!?]|\.(?=\s|$)", RegexOptions.CultureInvariant))
            {
                foreach (Match match in Regex.Matches(clause, committedPattern, RegexOptions.CultureInvariant))
                {
                    string before = clause.Substring(0, match.Index);
                    if (!IsNegatedJustBefore(before) && !_ReadContextBeforePattern.IsMatch(before)) return true;
                }
            }
            return false;
        }

        // Whether a negator ("not", "never", "no", "without", "nor", "n't") sits within the last five words before
        // a phrase with no "and", "then" or "but" after it, so "do not run builds or commit the" is negated and
        // "do not break the parser and commit the" is not.
        private static bool IsNegatedJustBefore(string before)
        {
            string[] words = before.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            for (int index = words.Length - 1; index >= 0 && index >= words.Length - 5; index--)
            {
                string word = words[index];
                if (word == "and" || word == "then" || word == "but") return false;
                if (word == "not" || word == "never" || word == "no" || word == "without" || word == "nor"
                    || word.EndsWith("n't", StringComparison.Ordinal)) return true;
            }
            return false;
        }

        #endregion
    }
}
