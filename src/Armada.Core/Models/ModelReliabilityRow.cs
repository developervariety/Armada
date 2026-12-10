namespace Armada.Core.Models
{
    using System;
    using System.Collections.Generic;

    /// <summary>
    /// Reliability of one model string across the production attempts of a window.
    /// </summary>
    public sealed class ModelReliabilityRow
    {
        #region Public-Members

        /// <summary>Model string as recorded on the attempts, or <c>(unknown)</c> when none was recorded.</summary>
        public string Model { get; set; } = String.Empty;

        /// <summary>Runtimes the model ran under, in name order.</summary>
        public List<string> Runtimes { get; set; } = new List<string>();

        /// <summary>Distinct captains that ran the model.</summary>
        public int Captains { get; set; } = 0;

        /// <summary>Distinct missions the model attempted.</summary>
        public int Missions { get; set; } = 0;

        /// <summary>Attempt statistics.</summary>
        public ReliabilityAttemptStats Stats { get; set; } = new ReliabilityAttemptStats();

        /// <summary>Where the model's missions ended.</summary>
        public ReliabilityOutcomeCounts Outcomes { get; set; } = new ReliabilityOutcomeCounts();

        /// <summary>Automatic re-runs recorded on the model's missions.</summary>
        public int Repairs { get; set; } = 0;

        /// <summary>Operator restarts recorded on the model's missions.</summary>
        public int Escalations { get; set; } = 0;

        /// <summary>Reviewer denials recorded on the model's missions.</summary>
        public int ReviewDenials { get; set; } = 0;

        /// <summary>Most frequent reason codes of the model's attempts, most frequent first (at most five).</summary>
        public List<ReliabilityReasonCount> TopReasonCodes { get; set; } = new List<ReliabilityReasonCount>();

        /// <summary>The same statistics split by persona, in persona order.</summary>
        public List<ModelReliabilityPersonaRow> Personas { get; set; } = new List<ModelReliabilityPersonaRow>();

        #endregion
    }
}
