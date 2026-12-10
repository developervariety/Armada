namespace Armada.Core.Services
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Linq;
    using System.Text.RegularExpressions;
    using Armada.Core.Enums;
    using Armada.Core.Models;

    /// <summary>
    /// The built-in Mission actions. Every built-in is prompt-only: it runs as one mission per target vessel and runs no
    /// command of its own. A report-only built-in keeps the report-only marker as its first template line; a run of it
    /// dispatches Audit missions that commit nothing and keeps each report on its target. A report states its count on
    /// a <c>FINDINGS: n</c> or <c>NO FINDINGS</c> line, which a follow-up run uses to pick its targets.
    /// </summary>
    public static class FleetActionBuiltInCatalog
    {
        #region Public-Members

        /// <summary>First template line that marks an action report-only.</summary>
        public const string ReportOnlyMarker = "[report-only]";

        /// <summary>Most report characters kept on a target. The end of the report is kept, since it holds the count line.</summary>
        public const int MaximumReportLength = 16000;

        /// <summary>Instruction appended to every report-only built-in.</summary>
        public const string FindingsInstruction =
            "Do not change any file. End your report with one line that reads exactly \"FINDINGS: <n>\" with the number of findings, or \"NO FINDINGS\" when there are none.";

        /// <summary>The built-in actions, in catalog order.</summary>
        public static IReadOnlyList<FleetActionBuiltIn> All { get; } = new List<FleetActionBuiltIn>
        {
            ReportOnly("dependency-audit", "Dependency audit",
                "Lists outdated, unpinned or vulnerable dependencies of each vessel.",
                "Audit the dependencies of {vesselName} ({vesselId}). List each dependency that is outdated, unpinned, unused, or has a published vulnerability, with the file that declares it and the change you recommend."),
            ReportOnly("test-gap-audit", "Test gap audit",
                "Lists public behaviour of each vessel that no test covers.",
                "Audit the tests of {vesselName} ({vesselId}). List each public behaviour, route, command or branch that no test exercises, with the source file and the test you recommend."),
            ReportOnly("docs-drift-audit", "Documentation drift audit",
                "Lists documentation passages of each vessel that no longer match the code.",
                "Audit the documentation of {vesselName} ({vesselId}). List each passage in the README and docs that no longer matches the code, quoting the passage and naming the code it contradicts."),
            ReportOnly("dead-code-audit", "Dead code audit",
                "Lists unreferenced code of each vessel.",
                "Audit {vesselName} ({vesselId}) for dead code. List each type, member, file or setting that nothing references, with its path and the evidence that it is unused."),
            new FleetActionBuiltIn
            {
                Key = "fix-findings",
                Name = "Fix reported findings",
                Description = "Fixes the findings of a report-only run; run it as a follow-up so each vessel receives its own report.",
                Kind = FleetActionKindEnum.Mission,
                ReportOnly = false,
                PromptTemplate = "Fix the findings reported for {vesselName} ({vesselId}). Change only what a finding names, keep every test passing, and add a test for each behaviour you change."
            }
        };

        #endregion

        #region Private-Members

        private static readonly Regex _FindingsLine = new Regex(@"^\s*\**\s*FINDINGS\s*:\s*(\d{1,6})\s*\**\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex _NoFindingsLine = new Regex(@"^\s*\**\s*NO\s+FINDINGS\s*\.?\s*\**\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        #endregion

        #region Public-Methods

        /// <summary>
        /// Find a built-in by key.
        /// </summary>
        /// <param name="key">Catalog key, case-insensitive.</param>
        /// <returns>The built-in, or null.</returns>
        public static FleetActionBuiltIn? Find(string? key)
        {
            if (String.IsNullOrWhiteSpace(key)) return null;
            return All.FirstOrDefault(item => String.Equals(item.Key, key.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// Whether a template starts with the report-only marker line.
        /// </summary>
        /// <param name="template">Prompt template.</param>
        /// <returns>True for a report-only template.</returns>
        public static bool IsReportOnlyTemplate(string? template)
        {
            if (String.IsNullOrEmpty(template)) return false;
            string first = template.TrimStart().Split('\n')[0].Trim();
            return String.Equals(first, ReportOnlyMarker, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Remove the report-only marker line from a rendered prompt.
        /// </summary>
        /// <param name="prompt">Prompt.</param>
        /// <returns>The prompt without the marker line.</returns>
        public static string StripMarker(string prompt)
        {
            if (!IsReportOnlyTemplate(prompt)) return prompt ?? String.Empty;
            string trimmed = prompt.TrimStart();
            int newline = trimmed.IndexOf('\n');
            return newline < 0 ? String.Empty : trimmed.Substring(newline + 1).TrimStart('\r', '\n');
        }

        /// <summary>
        /// The bounded part of a report kept on a target: its end, up to <see cref="MaximumReportLength"/> characters.
        /// </summary>
        /// <param name="report">Report text.</param>
        /// <returns>Bounded report, or null for an empty report.</returns>
        public static string? Bound(string? report)
        {
            if (String.IsNullOrWhiteSpace(report)) return null;
            string text = report.Trim();
            return text.Length <= MaximumReportLength ? text : text.Substring(text.Length - MaximumReportLength);
        }

        /// <summary>
        /// The findings a report counted on its last count line.
        /// </summary>
        /// <param name="report">Report text.</param>
        /// <returns>The count, zero for <c>NO FINDINGS</c>, or null when no count line exists.</returns>
        public static int? ParseFindings(string? report)
        {
            if (String.IsNullOrWhiteSpace(report)) return null;
            string[] lines = report.Replace("\r\n", "\n").Split('\n');
            for (int i = lines.Length - 1; i >= 0; i--)
            {
                Match count = _FindingsLine.Match(lines[i]);
                if (count.Success) return Int32.Parse(count.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture);
                if (_NoFindingsLine.IsMatch(lines[i])) return 0;
            }

            return null;
        }

        #endregion

        #region Private-Methods

        private static FleetActionBuiltIn ReportOnly(string key, string name, string description, string prompt)
        {
            return new FleetActionBuiltIn
            {
                Key = key,
                Name = name,
                Description = description,
                Kind = FleetActionKindEnum.Mission,
                ReportOnly = true,
                PromptTemplate = ReportOnlyMarker + "\n" + prompt + "\n\n" + FindingsInstruction
            };
        }

        #endregion
    }
}
