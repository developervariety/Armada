namespace Armada.Core.Models
{
    using System;
    using System.Collections.Generic;

    /// <summary>
    /// Production attempts and their mission facts for one window, with what was left out. Evaluation work is never
    /// part of a projection; it is only counted in <see cref="ExcludedEvaluationAttempts"/>.
    /// </summary>
    public sealed class ReliabilityProjection
    {
        #region Public-Members

        /// <summary>Start of the window (inclusive).</summary>
        public DateTime FromUtc { get; set; } = DateTime.UtcNow;

        /// <summary>End of the window (exclusive).</summary>
        public DateTime ToUtc { get; set; } = DateTime.UtcNow;

        /// <summary>Tenant the projection covers, or null for every tenant.</summary>
        public string? TenantId { get; set; } = null;

        /// <summary>Production attempts in start order.</summary>
        public List<ReliabilityAttemptRow> Attempts { get; set; } = new List<ReliabilityAttemptRow>();

        /// <summary>Fact counts of the missions in <see cref="Attempts"/>, by mission identifier.</summary>
        public Dictionary<string, ReliabilityMissionFacts> FactsByMission { get; set; } = new Dictionary<string, ReliabilityMissionFacts>(StringComparer.Ordinal);

        /// <summary>Attempts in the window that belong to evaluation missions (battery and probe work).</summary>
        public int ExcludedEvaluationAttempts { get; set; } = 0;

        /// <summary>Attempts in the window whose mission no longer exists, so they cannot be proved production work.</summary>
        public int ExcludedOrphanAttempts { get; set; } = 0;

        /// <summary>True when more attempts or facts matched than the row limit read.</summary>
        public bool Truncated { get; set; } = false;

        #endregion
    }
}
