namespace Armada.Core.Models
{
    using System;

    /// <summary>
    /// A running mission that has used its stage time and was not rerouted, so the voyage blocker report can name it.
    /// </summary>
    public class StageOverBudgetEntry
    {
        #region Public-Members

        /// <summary>
        /// Mission identifier.
        /// </summary>
        public string MissionId { get; set; } = String.Empty;

        /// <summary>
        /// Captain running the mission when the overrun was found.
        /// </summary>
        public string? CaptainId { get; set; } = null;

        /// <summary>
        /// Plain description of the overrun and why the mission stayed on its captain.
        /// </summary>
        public string Detail { get; set; } = String.Empty;

        /// <summary>
        /// When the overrun was found.
        /// </summary>
        public DateTime DetectedUtc { get; set; } = DateTime.UtcNow;

        #endregion
    }
}
