namespace Armada.Core.Services
{
    using System;

    /// <summary>
    /// Reads whether a context-pack goal describes report-only work: a report-only or read-only task marker, or a
    /// report delivery (a delivery verb with a report object, a qualified report such as "one complete corrected
    /// report", or a report kept to the final message), with no committed duty the goal does not negate. Such a
    /// mission changes nothing, so the files it names are its evidence and the pack gives them its budget instead
    /// of ranked search results. The phrasing is the same rule the dispatch preview uses for its deliverable-kind
    /// question.
    /// </summary>
    public static class ContextPackReportOnlyGoal
    {
        #region Public-Methods

        /// <summary>
        /// Whether the goal reads as report-only work. A negated marker ("not report-only") does not count, and a
        /// goal that also states a commit duty it does not negate ("commit the fix") is not report-only; a negated
        /// duty ("do not commit the results", "don't commit the results") leaves it report-only.
        /// </summary>
        /// <param name="goal">Mission goal text.</param>
        /// <returns>True when the goal is report-only.</returns>
        public static bool IsReportOnly(string? goal)
        {
            if (String.IsNullOrWhiteSpace(goal)) return false;
            ReportDeliverableReading.Read(goal, out bool report, out bool committed);
            return report && !committed;
        }

        #endregion
    }
}
