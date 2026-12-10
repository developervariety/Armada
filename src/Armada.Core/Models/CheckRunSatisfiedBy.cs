namespace Armada.Core.Models
{
    using System;
    using System.Collections.Generic;

    /// <summary>
    /// The earlier run that a check took its result from instead of running its own command. A check that carries
    /// one did no work of its own: its pass is the named run's pass, and it has no run duration.
    /// </summary>
    public class CheckRunSatisfiedBy
    {
        #region Public-Members

        /// <summary>
        /// Kind of run the result came from: <c>definition_of_done_gate</c> for a passing definition-of-done gate that
        /// ran the same command in full on the same commit, or <c>check_run_reuse</c> for an earlier full native Check
        /// pass with the same <see cref="CheckRunReuseKey"/> (same tree, workflow profile and sibling commits).
        /// </summary>
        public string Kind { get; set; } = DefinitionOfDoneGate;

        /// <summary>
        /// Mission whose definition-of-done gate ran the command, or the mission of the reused Check when it had one.
        /// </summary>
        public string MissionId { get; set; } = String.Empty;

        /// <summary>
        /// Check run whose pass was reused, for a <c>check_run_reuse</c> source; null otherwise.
        /// </summary>
        public string? SourceCheckRunId { get; set; } = null;

        /// <summary>
        /// Git tree both runs checked, for a <c>check_run_reuse</c> source; null otherwise.
        /// </summary>
        public string? TreeHash { get; set; } = null;

        /// <summary>
        /// Workflow profile both runs ran under, for a <c>check_run_reuse</c> source; null otherwise.
        /// </summary>
        public string? WorkflowProfileId { get; set; } = null;

        /// <summary>
        /// Pinned sibling commits both runs used, as <c>relative-path@commit</c>, for a <c>check_run_reuse</c> source;
        /// null otherwise.
        /// </summary>
        public List<string>? SiblingShas { get; set; } = null;

        /// <summary>
        /// Gate label of the command, such as <c>build</c> or <c>unit-test</c>.
        /// </summary>
        public string Label { get; set; } = String.Empty;

        /// <summary>
        /// Full commit the gate ran the command on.
        /// </summary>
        public string CommitHash { get; set; } = String.Empty;

        /// <summary>
        /// When the command passed in the gate.
        /// </summary>
        public DateTime PassedUtc { get; set; } = DateTime.UtcNow;

        /// <summary>
        /// The <see cref="Kind"/> of a definition-of-done gate pass.
        /// </summary>
        public const string DefinitionOfDoneGate = "definition_of_done_gate";

        /// <summary>
        /// The <see cref="Kind"/> of a reused full native Check pass with the same reuse key.
        /// </summary>
        public const string CheckRunReuse = "check_run_reuse";

        #endregion
    }
}
