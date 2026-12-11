namespace Armada.Core.Models
{
    using System;

    /// <summary>
    /// Whether a restatement is accepted as a format-only repair, and the output that replaces the parsed output
    /// when it is.
    /// </summary>
    public sealed class OutputRepairDecision
    {
        #region Public-Members

        /// <summary>
        /// True when the restatement parses and adds no verdict, evidence, finding or mission.
        /// </summary>
        public bool Accepted { get; set; } = false;

        /// <summary>
        /// Why the restatement was refused, or null when it was accepted.
        /// </summary>
        public string? Reason { get; set; } = null;

        /// <summary>
        /// The repaired output: the restatement, then the original output kept verbatim as an indented block. Null
        /// when the restatement was refused.
        /// </summary>
        public string? RepairedOutput { get; set; } = null;

        #endregion
    }
}
