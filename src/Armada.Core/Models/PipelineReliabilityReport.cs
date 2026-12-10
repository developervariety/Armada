namespace Armada.Core.Models
{
    using System;
    using System.Collections.Generic;

    /// <summary>
    /// Read-only pipeline reliability metrics built from the same production projection as the model scorecard:
    /// stage attempt durations, repairs, escalations and outcomes by pipeline shape and persona.
    /// </summary>
    public sealed class PipelineReliabilityReport
    {
        #region Public-Members

        /// <summary>Start of the window (inclusive).</summary>
        public DateTime FromUtc { get; set; } = DateTime.UtcNow;

        /// <summary>End of the window (exclusive).</summary>
        public DateTime ToUtc { get; set; } = DateTime.UtcNow;

        /// <summary>Tenant covered, or null for every tenant.</summary>
        public string? TenantId { get; set; } = null;

        /// <summary>When the report was built.</summary>
        public DateTime GeneratedUtc { get; set; } = DateTime.UtcNow;

        /// <summary>Production attempts counted.</summary>
        public int Attempts { get; set; } = 0;

        /// <summary>Attempts of evaluation missions left out.</summary>
        public int ExcludedEvaluationAttempts { get; set; } = 0;

        /// <summary>Attempts whose mission no longer exists, left out.</summary>
        public int ExcludedOrphanAttempts { get; set; } = 0;

        /// <summary>True when the window held more rows than were read; the figures are then a lower bound.</summary>
        public bool Truncated { get; set; } = false;

        /// <summary>One row per pipeline shape, most voyages first.</summary>
        public List<PipelineReliabilityRow> Pipelines { get; set; } = new List<PipelineReliabilityRow>();

        #endregion
    }
}
