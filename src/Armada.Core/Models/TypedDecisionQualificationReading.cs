namespace Armada.Core.Models
{
    using System;
    using System.Collections.Generic;

    /// <summary>A recorded reading; a null label is an explicit abstention, not an incorrect label.</summary>
    public sealed class TypedDecisionQualificationReading
    {
        #region Public-Members

        /// <summary>Pinned model or deterministic-rule identity for this reading.</summary>
        public string ModelId { get; set; } = String.Empty;
        /// <summary>Independently verified answer, or null for an abstained reading.</summary>
        public string? Label { get; set; }
        /// <summary>Confidence in the selected answer in the closed unit interval.</summary>
        public double? Confidence { get; set; }
        /// <summary>Measured latency in milliseconds, including abstained calls.</summary>
        public double LatencyMilliseconds { get; set; }


        #endregion
    }
}
