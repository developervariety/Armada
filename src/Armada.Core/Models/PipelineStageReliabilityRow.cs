namespace Armada.Core.Models
{
    using System;

    /// <summary>
    /// Reliability of one stage (persona) of a pipeline shape.
    /// </summary>
    public sealed class PipelineStageReliabilityRow
    {
        #region Public-Members

        /// <summary>Persona of the stage, or <c>(none)</c>.</summary>
        public string Persona { get; set; } = String.Empty;

        /// <summary>Lowest stage order seen for the persona, or null when its missions came from no pipeline stage.</summary>
        public int? StageOrder { get; set; } = null;

        /// <summary>Distinct missions of the stage.</summary>
        public int Missions { get; set; } = 0;

        /// <summary>Attempt statistics, including stage attempt durations.</summary>
        public ReliabilityAttemptStats Stats { get; set; } = new ReliabilityAttemptStats();

        /// <summary>Where the stage's missions ended.</summary>
        public ReliabilityOutcomeCounts Outcomes { get; set; } = new ReliabilityOutcomeCounts();

        /// <summary>Automatic re-runs of the stage's missions.</summary>
        public int Repairs { get; set; } = 0;

        /// <summary>Operator restarts of the stage's missions.</summary>
        public int Escalations { get; set; } = 0;

        /// <summary>Reviewer denials of the stage's missions.</summary>
        public int ReviewDenials { get; set; } = 0;

        #endregion
    }
}
