namespace Armada.Core.Models
{
    using System;
    using System.Collections.Generic;

    /// <summary>
    /// Reliability of one pipeline shape: the personas of a voyage's missions in stage order, such as
    /// <c>Architect &gt; Worker &gt; Judge</c>.
    /// </summary>
    public sealed class PipelineReliabilityRow
    {
        #region Public-Members

        /// <summary>Pipeline shape, the voyage personas joined with <c> &gt; </c> in stage order.</summary>
        public string Pipeline { get; set; } = String.Empty;

        /// <summary>Voyages of this shape with an attempt in the window.</summary>
        public int Voyages { get; set; } = 0;

        /// <summary>Distinct missions.</summary>
        public int Missions { get; set; } = 0;

        /// <summary>Attempt statistics over every stage.</summary>
        public ReliabilityAttemptStats Stats { get; set; } = new ReliabilityAttemptStats();

        /// <summary>Where the missions ended.</summary>
        public ReliabilityOutcomeCounts Outcomes { get; set; } = new ReliabilityOutcomeCounts();

        /// <summary>Automatic re-runs.</summary>
        public int Repairs { get; set; } = 0;

        /// <summary>Operator restarts.</summary>
        public int Escalations { get; set; } = 0;

        /// <summary>Reviewer denials.</summary>
        public int ReviewDenials { get; set; } = 0;

        /// <summary>One row per stage persona, in stage order.</summary>
        public List<PipelineStageReliabilityRow> Stages { get; set; } = new List<PipelineStageReliabilityRow>();

        #endregion
    }
}
