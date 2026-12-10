namespace Armada.Core.Models
{
    using System;
    using System.Collections.Generic;

    /// <summary>
    /// Read-only reliability scorecard keyed by model string, built from production attempt provenance and mission
    /// attempt facts. Evaluation missions are excluded and only counted.
    /// </summary>
    public sealed class ModelReliabilityScorecard
    {
        #region Public-Members

        /// <summary>Start of the window (inclusive).</summary>
        public DateTime FromUtc { get; set; } = DateTime.UtcNow;

        /// <summary>End of the window (exclusive).</summary>
        public DateTime ToUtc { get; set; } = DateTime.UtcNow;

        /// <summary>Tenant covered, or null for every tenant.</summary>
        public string? TenantId { get; set; } = null;

        /// <summary>When the scorecard was built.</summary>
        public DateTime GeneratedUtc { get; set; } = DateTime.UtcNow;

        /// <summary>Production attempts counted.</summary>
        public int Attempts { get; set; } = 0;

        /// <summary>Attempts of evaluation missions left out.</summary>
        public int ExcludedEvaluationAttempts { get; set; } = 0;

        /// <summary>Attempts whose mission no longer exists, left out.</summary>
        public int ExcludedOrphanAttempts { get; set; } = 0;

        /// <summary>True when the window held more rows than were read; the figures are then a lower bound.</summary>
        public bool Truncated { get; set; } = false;

        /// <summary>One row per model, most attempts first.</summary>
        public List<ModelReliabilityRow> Models { get; set; } = new List<ModelReliabilityRow>();

        #endregion
    }
}
