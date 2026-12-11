namespace Armada.Core.Services
{
    using System;
    using System.Collections.Generic;
    using System.Text;
    using System.Text.RegularExpressions;
    using Armada.Core.Models;

    /// <summary>
    /// The acceptance rule for a format-only repair. When a Judge review fails a format check (the acceptance-criteria
    /// line form or the scored findings section), a configured normalizer captain restates the same review once, with
    /// no tools, in the accepted form. The restatement is accepted only when all of these hold: the normalizer made no
    /// tool call; the restatement passes the same check that refused the original; every verdict marker in it names
    /// the original verdict; it adds no content (every word and number already appears in the original output, allowed
    /// criteria text, or the fixed format vocabulary — no invented scores or line numbers); and it introduces no added
    /// mission/finding markers, no additional MET criteria, no missing Acceptance Criteria section, and no conversion
    /// from NOT MET to PASS. An accepted repair puts the restatement first and keeps the original output verbatim
    /// after it as a quoted block, while every reader ignores text beneath the archive heading. The mission diff is
    /// never touched.
    /// </summary>
    public static class OutputRepairService
    {
        #region Public-Members

        /// <summary>Heading written between the restatement and the quoted original output.</summary>
        public const string OriginalOutputHeading = "## Original Captain Output (format repair)";

        /// <summary>Event type recorded when a repair is accepted.</summary>
        public const string RepairedEventType = "mission.output_repaired";

        /// <summary>Largest restatement accepted, in characters.</summary>
        public const int MaximumRestatementLength = 262144;

        #endregion

        #region Private-Members

        private static readonly Regex _Word = new Regex(@"[A-Za-z][A-Za-z0-9_]*", RegexOptions.Compiled | RegexOptions.CultureInvariant);
        private static readonly Regex _Number = new Regex(@"(?<![A-Za-z0-9_])[0-9]+(?![A-Za-z0-9_])", RegexOptions.Compiled | RegexOptions.CultureInvariant);
        private static readonly Regex _NotMetWord = new Regex(@"\bNOT\s+MET\b", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex _QualifiedNonMetWord = new Regex(@"\b(?:NOT(?:\s+(?:YET|FULLY))?|PARTIALLY|PARTLY)\s+MET\b", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex _MetWord = new Regex(@"\bMET\b", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex _TableSeparatorLine = new Regex(@"^\|\s*:?-{2,}", RegexOptions.Compiled | RegexOptions.CultureInvariant);
        private static readonly Regex _FileLineEvidence = new Regex(@"[\w./\-]+:[1-9]\d*\b", RegexOptions.Compiled | RegexOptions.CultureInvariant);
        private static readonly Regex _CommandEvidence = new Regex(@"\bcommand\s*:\s*(`[^`\r\n]+`)", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private static readonly string[] _FormatVocabulary = new string[]
        {
            "armada", "verdict", "pass", "fail", "needs", "revision", "needs_revision", "finding", "findings",
            "met", "not", "none", "acceptance", "criteria", "criterion", "evidence", "command", "id", "text",
            "frequency", "severity", "rule", "null", "true", "false", "completeness", "correctness", "tests",
            "failure", "modes", "residual", "risks", "summary", "review", "the", "and", "or", "of", "for", "line", "lines"
        };

        #endregion

        #region Public-Methods

        /// <summary>
        /// Build the normalizer prompt.
        /// </summary>
        /// <param name="failureReason">The format check's refusal reason.</param>
        /// <param name="acceptedForm">The exact accepted form the check expects.</param>
        /// <param name="originalOutput">The refused stage output.</param>
        /// <returns>The prompt text.</returns>
        public static string BuildPrompt(string? failureReason, string? acceptedForm, string? originalOutput)
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("You are a format normalizer. Do not use any tool.");
            sb.AppendLine("Restate the review below so it passes Armada's format check. Change only the layout.");
            sb.AppendLine("Keep the same verdict, the same findings and the same evidence. Do not add, remove or change any finding, evidence, criterion result, file reference or mission.");
            sb.AppendLine("Reply with the complete restated review only, ending with its [ARMADA:VERDICT] line.");
            sb.AppendLine();
            sb.AppendLine("The format check refused it for this reason:");
            sb.AppendLine((failureReason ?? String.Empty).Trim());
            if (!String.IsNullOrWhiteSpace(acceptedForm))
            {
                sb.AppendLine();
                sb.AppendLine("The accepted form:");
                sb.AppendLine(acceptedForm!.Trim());
            }

            sb.AppendLine();
            sb.AppendLine("The review to restate:");
            sb.AppendLine("<<<REVIEW");
            sb.AppendLine((originalOutput ?? String.Empty).TrimEnd());
            sb.AppendLine("REVIEW>>>");
            return sb.ToString();
        }

        /// <summary>
        /// Decide whether a normalizer reply is an acceptable format-only repair.
        /// </summary>
        /// <param name="originalOutput">The refused stage output.</param>
        /// <param name="reply">The normalizer's reply.</param>
        /// <param name="expectedVerdict">The original verdict (PASS, FAIL or NEEDS_REVISION).</param>
        /// <param name="allowedSources">Further text whose words a restatement may use, such as the acceptance criteria.</param>
        /// <param name="passesCheck">The format check that refused the original, applied to the repaired output.</param>
        /// <returns>The decision.</returns>
        public static OutputRepairDecision Evaluate(
            string? originalOutput,
            OutputRepairReply? reply,
            string expectedVerdict,
            IEnumerable<string>? allowedSources,
            Func<string, bool> passesCheck)
        {
            if (passesCheck == null) throw new ArgumentNullException(nameof(passesCheck));
            if (String.IsNullOrWhiteSpace(originalOutput)) return Refuse("the original output is empty");
            if (reply == null || !reply.Success) return Refuse("the normalizer call failed: " + (reply?.Error ?? "no reply"));
            if (reply.ToolCallCount > 0) return Refuse("the normalizer used tools");
            string restatement = (reply.Text ?? String.Empty).Trim();
            if (restatement.Length == 0) return Refuse("the restatement is empty");
            if (restatement.Length > MaximumRestatementLength) return Refuse("the restatement is too long");
            if (restatement.Contains(OriginalOutputHeading, StringComparison.Ordinal)
                || restatement.Contains(StageSubmissionService.OriginalOutputHeading, StringComparison.Ordinal))
                return Refuse("the restatement contains the repair heading");

            string? expected = StageSubmissionService.NormalizeVerdict(expectedVerdict);
            string? verdictProblem = CheckVerdict(restatement, expected);
            if (verdictProblem != null) return Refuse(verdictProblem);

            if (expected == "PASS" && _NotMetWord.IsMatch(originalOutput!))
                return Refuse("the original output reports a NOT MET criterion");

            string? structureProblem = CheckStructurePreservation(originalOutput!, restatement, expected!);
            if (structureProblem != null) return Refuse(structureProblem);

            string? addition = FindAddedContent(originalOutput!, restatement, allowedSources);
            if (addition != null) return Refuse("the restatement adds content not in the original: " + addition);

            string repaired = Combine(restatement, originalOutput!);
            if (!passesCheck(repaired)) return Refuse("the restatement still fails the format check");
            return new OutputRepairDecision { Accepted = true, RepairedOutput = repaired };
        }

        /// <summary>
        /// The repaired output: the restatement, the repair heading, then every original line as a quoted line.
        /// </summary>
        /// <param name="restatement">The accepted restatement.</param>
        /// <param name="originalOutput">The original output.</param>
        /// <returns>The repaired output.</returns>
        public static string Combine(string restatement, string originalOutput)
        {
            return (restatement ?? String.Empty).TrimEnd() + QuoteOriginalBlock(OriginalOutputHeading, originalOutput ?? String.Empty);
        }

        /// <summary>
        /// Return the active portion of stage output before any archived original output heading written by
        /// format repair or typed submission combination.
        /// </summary>
        /// <param name="text">Stage output.</param>
        /// <returns>The active output preceding the archived original heading.</returns>
        public static string StripArchivedOriginal(string? text)
        {
            if (String.IsNullOrEmpty(text)) return String.Empty;
            if (text.IndexOf(OriginalOutputHeading, StringComparison.Ordinal) < 0
                && text.IndexOf(StageSubmissionService.OriginalOutputHeading, StringComparison.Ordinal) < 0)
            {
                return text;
            }

            string normalized = text.Replace("\r\n", "\n");
            string[] lines = normalized.Split('\n');
            List<string> active = new List<string>(lines.Length);
            foreach (string line in lines)
            {
                string trimmed = line.Trim();
                if (String.Equals(trimmed, OriginalOutputHeading, StringComparison.Ordinal)
                    || String.Equals(trimmed, StageSubmissionService.OriginalOutputHeading, StringComparison.Ordinal))
                {
                    break;
                }

                active.Add(line);
            }

            return String.Join("\n", active).TrimEnd('\n');
        }

        internal static string QuoteOriginalBlock(string heading, string original)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("\n\n").Append(heading).Append('\n');
            foreach (string line in (original ?? String.Empty).Replace("\r\n", "\n").Split('\n'))
                sb.Append("> ").Append(line).Append('\n');
            return sb.ToString().TrimEnd('\n');
        }

        /// <summary>
        /// Whether an output already carries an accepted repair, so a second repair is never attempted on it.
        /// </summary>
        /// <param name="output">Stage output.</param>
        /// <returns>True when the output holds the repair heading.</returns>
        public static bool IsRepaired(string? output)
        {
            return !String.IsNullOrEmpty(output) && output.Contains(OriginalOutputHeading, StringComparison.Ordinal);
        }

        /// <summary>
        /// The first word or number of a restatement that does not appear in the original output, the allowed
        /// sources, or the format vocabulary.
        /// </summary>
        /// <param name="originalOutput">The original output.</param>
        /// <param name="restatement">The restatement.</param>
        /// <param name="allowedSources">Further allowed text, or null.</param>
        /// <returns>The first added token, or null when nothing was added.</returns>
        public static string? FindAddedContent(string originalOutput, string restatement, IEnumerable<string>? allowedSources)
        {
            HashSet<string> words = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            HashSet<string> numbers = new HashSet<string>(StringComparer.Ordinal);
            AddTokens(originalOutput, words, numbers);
            if (allowedSources != null)
            {
                foreach (string source in allowedSources) AddTokens(source, words, numbers);
            }
            foreach (string word in _FormatVocabulary) words.Add(word);

            foreach (Match match in _Word.Matches(restatement))
            {
                if (match.Value.Length < 2) continue;
                if (!words.Contains(match.Value)) return match.Value;
            }

            foreach (Match match in _Number.Matches(restatement))
            {
                string normalized = match.Value.TrimStart('0');
                if (normalized.Length == 0) normalized = "0";
                if (numbers.Contains(normalized)) continue;
                return match.Value;
            }

            return null;
        }

        #endregion

        #region Private-Methods

        private static OutputRepairDecision Refuse(string reason)
        {
            return new OutputRepairDecision { Accepted = false, Reason = reason };
        }

        private static string? CheckVerdict(string restatement, string? expected)
        {
            if (expected == null) return "the original verdict is unknown";
            int markers = 0;
            foreach (ProgressParser.ProgressSignal signal in ProgressParser.ParseAll(restatement))
            {
                if (!String.Equals(signal.Type, "verdict", StringComparison.Ordinal)) continue;
                markers++;
                string? named = StageSubmissionService.NormalizeVerdict(signal.Value);
                if (!String.Equals(named, expected, StringComparison.Ordinal))
                    return "the restatement changes the verdict to " + signal.Value.Trim();
            }

            return markers == 0 ? "the restatement has no [ARMADA:VERDICT] line" : null;
        }

        private static string? CheckStructurePreservation(string originalOutput, string restatement, string expected)
        {
            int originalMissions = CountMarkerLines(originalOutput, "mission", "[ARMADA:MISSION]");
            int restatedMissions = CountMarkerLines(restatement, "mission", "[ARMADA:MISSION]");
            if (restatedMissions > originalMissions)
                return "the restatement adds an [ARMADA:MISSION] marker";

            int originalFindings = CountPrefixLines(originalOutput, "[ARMADA:FINDING]");
            int restatedFindings = CountPrefixLines(restatement, "[ARMADA:FINDING]");
            if (originalFindings > 0)
            {
                if (restatedFindings < originalFindings)
                    return "the restatement removes an [ARMADA:FINDING] marker";
                if (restatedFindings > originalFindings)
                    return "the restatement adds an [ARMADA:FINDING] marker";
            }
            else
            {
                string? originalFindingsSection = JudgeAcceptanceWalk.ExtractSection(originalOutput, "Findings");
                int substantiveFindingLines = originalFindingsSection != null
                    ? CountNonEmptyContentLines(originalFindingsSection)
                    : 0;
                if (substantiveFindingLines > 0 && restatedFindings == 0)
                    return "the restatement drops findings from the Findings section";
                if (expected == "PASS" && substantiveFindingLines == 0 && restatedFindings > 0)
                    return "the restatement adds an [ARMADA:FINDING] marker";
                if (restatedFindings > 0)
                {
                    int maxOriginalLines = originalFindingsSection != null
                        ? substantiveFindingLines
                        : CountNonEmptyContentLines(originalOutput);
                    if (restatedFindings > maxOriginalLines)
                        return "the restatement adds more findings than the original output";
                }
            }

            if (expected == "PASS")
            {
                string? restatedWalk = JudgeAcceptanceWalk.ExtractSection(restatement, JudgeAcceptanceWalk.SectionName);
                if (!String.IsNullOrWhiteSpace(restatedWalk))
                {
                    string? originalWalk = JudgeAcceptanceWalk.ExtractSection(originalOutput, JudgeAcceptanceWalk.SectionName);
                    if (String.IsNullOrWhiteSpace(originalWalk))
                        return "the restatement adds an Acceptance Criteria section missing from the original";

                    int originalMetLines = CountMetLines(originalWalk!);
                    int restatedMetLines = CountMetLines(restatedWalk!);
                    if (restatedMetLines > originalMetLines)
                        return "the restatement adds more MET criteria than the original Acceptance Criteria section";

                    foreach (Match evidence in _FileLineEvidence.Matches(restatedWalk!))
                    {
                        if (!originalOutput.Contains(evidence.Value, StringComparison.OrdinalIgnoreCase))
                            return "the restatement adds evidence not in the original: " + evidence.Value;
                    }

                    foreach (Match evidence in _CommandEvidence.Matches(restatedWalk!))
                    {
                        string commandText = evidence.Groups[1].Value;
                        if (!originalOutput.Contains(commandText, StringComparison.OrdinalIgnoreCase))
                            return "the restatement adds evidence not in the original: " + commandText;
                    }
                }
            }

            return null;
        }

        private static int CountMarkerLines(string text, string type, string prefix)
        {
            int count = 0;
            foreach (string rawLine in text.Replace("\r\n", "\n").Split('\n'))
            {
                ProgressParser.ProgressSignal? signal = ProgressParser.TryParse(rawLine);
                if ((signal != null && String.Equals(signal.Type, type, StringComparison.Ordinal))
                    || rawLine.Trim().StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    count++;
                }
            }

            return count;
        }

        private static int CountPrefixLines(string text, string prefix)
        {
            int count = 0;
            foreach (string rawLine in text.Replace("\r\n", "\n").Split('\n'))
            {
                if (rawLine.Trim().StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) count++;
            }

            return count;
        }

        private static int CountNonEmptyContentLines(string text)
        {
            int count = 0;
            foreach (string rawLine in text.Replace("\r\n", "\n").Split('\n'))
            {
                string trimmed = rawLine.Trim();
                if (trimmed.Length == 0 || trimmed.StartsWith("#", StringComparison.Ordinal)
                    || trimmed.StartsWith("[ARMADA:VERDICT]", StringComparison.OrdinalIgnoreCase)
                    || trimmed == "---"
                    || String.Equals(trimmed, "none", StringComparison.OrdinalIgnoreCase)
                    || String.Equals(trimmed, "(none)", StringComparison.OrdinalIgnoreCase)
                    || String.Equals(trimmed, "no findings", StringComparison.OrdinalIgnoreCase)
                    || String.Equals(trimmed, "(no findings)", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                count++;
            }

            return count;
        }

        private static int CountMetLines(string walkSection)
        {
            int count = 0;
            foreach (string rawLine in walkSection.Replace("\r\n", "\n").Split('\n'))
            {
                string trimmed = rawLine.Trim();
                if (trimmed.StartsWith("[ARMADA:", StringComparison.OrdinalIgnoreCase)
                    || trimmed.StartsWith("[verdict]", StringComparison.OrdinalIgnoreCase)
                    || _TableSeparatorLine.IsMatch(trimmed)
                    || IsMarkdownTableHeaderRow(trimmed))
                {
                    continue;
                }

                string scrubbed = _QualifiedNonMetWord.Replace(rawLine, " ");
                if (_MetWord.IsMatch(scrubbed)) count++;
            }

            return count;
        }

        private static bool IsMarkdownTableHeaderRow(string trimmedLine)
        {
            if (!trimmedLine.StartsWith("|", StringComparison.Ordinal) || !trimmedLine.EndsWith("|", StringComparison.Ordinal))
                return false;

            string[] cells = trimmedLine.Trim('|').Split('|');
            if (cells.Length < 2) return false;

            bool hasMetHeader = false;
            foreach (string rawCell in cells)
            {
                string cell = rawCell.Trim();
                if (String.Equals(cell, "Met", StringComparison.OrdinalIgnoreCase)
                    || String.Equals(cell, "Status", StringComparison.OrdinalIgnoreCase))
                {
                    hasMetHeader = true;
                }
            }

            if (!hasMetHeader) return false;
            foreach (string rawCell in cells)
            {
                string cell = rawCell.Trim();
                if (String.Equals(cell, "Criterion", StringComparison.OrdinalIgnoreCase)
                    || String.Equals(cell, "Acceptance Criterion", StringComparison.OrdinalIgnoreCase)
                    || String.Equals(cell, "Evidence", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        private static void AddTokens(string? text, HashSet<string> words, HashSet<string> numbers)
        {
            if (String.IsNullOrEmpty(text)) return;
            foreach (Match match in _Word.Matches(text)) words.Add(match.Value);
            foreach (Match match in _Number.Matches(text))
            {
                string normalized = match.Value.TrimStart('0');
                numbers.Add(normalized.Length == 0 ? "0" : normalized);
            }
        }

        #endregion
    }
}
