namespace Armada.Core.Models
{
    using System;
    using System.Collections.Generic;

    /// <summary>Three saved readings bound to one held-out input. No provider invocation occurs here.</summary>
    public sealed class TypedDecisionPairedPrediction
    {
        #region Public-Members

        /// <summary>Stable identity of this verified case.</summary>
        public string CaseId { get; set; } = String.Empty;
        /// <summary>SHA256 of the exact retained redacted input.</summary>
        public string InputSha256 { get; set; } = String.Empty;
        /// <summary>SHA256 of the exact closed question contract.</summary>
        public string QuestionSha256 { get; set; } = String.Empty;
        /// <summary>UTC time of this recorded comparison after the membership freeze.</summary>
        public DateTime EvaluatedUtc { get; set; }
        /// <summary>Saved local-model reading or score; this does not invoke a model.</summary>
        public TypedDecisionQualificationReading Local { get; set; } = new TypedDecisionQualificationReading();
        /// <summary>Saved teacher reading or score on the identical input.</summary>
        public TypedDecisionQualificationReading Teacher { get; set; } = new TypedDecisionQualificationReading();
        /// <summary>Saved deterministic-rule reading or score on the identical input.</summary>
        public TypedDecisionQualificationReading Rule { get; set; } = new TypedDecisionQualificationReading();


        #endregion
    }
}
