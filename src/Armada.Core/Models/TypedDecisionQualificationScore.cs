namespace Armada.Core.Models
{
    using System;
    using System.Collections.Generic;

    /// <summary>Accuracy and ten equal-width confidence-bin ECE, conditional on answered cases; coverage is separate.</summary>
    public sealed class TypedDecisionQualificationScore
    {
        #region Public-Members

        /// <summary>Number of answered cases matching the verified label.</summary>
        public int Correct { get; set; }
        /// <summary>Number of answered cases not matching the verified label.</summary>
        public int Incorrect { get; set; }
        /// <summary>Number of cases with no answer.</summary>
        public int Abstained { get; set; }
        /// <summary>Number of cases with a recorded answer.</summary>
        public int Answered => Correct + Incorrect;
        /// <summary>Answered fraction of the complete held-out cohort.</summary>
        public double Coverage { get; set; }
        /// <summary>Correct fraction of answered cases; null when none answered.</summary>
        public double? Accuracy { get; set; }
        /// <summary>Ten equal-width confidence-bin ECE over answered cases; null with no answers.</summary>
        public double? ExpectedCalibrationError { get; set; }
        /// <summary>Mean recorded latency over every held-out case.</summary>
        public double MeanLatencyMilliseconds { get; set; }


        #endregion
    }
}
