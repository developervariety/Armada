namespace Armada.Core.Models
{
    using System;
    using System.Collections.Generic;

    /// <summary>One independently verified closed-answer label. Contains digests and receipt references, never input text.</summary>
    public sealed class TypedDecisionVerifiedCase
    {
        #region Public-Members

        /// <summary>Stable identity of this verified case.</summary>
        public string CaseId { get; set; } = String.Empty;
        /// <summary>Decision point whose closed question this evidence measures.</summary>
        public string Decision { get; set; } = String.Empty;
        /// <summary>SHA256 of the exact retained redacted input.</summary>
        public string InputSha256 { get; set; } = String.Empty;
        /// <summary>SHA256 of the exact closed question contract.</summary>
        public string QuestionSha256 { get; set; } = String.Empty;
        /// <summary>Privacy-rule version that produced the retained state.</summary>
        public int RedactorVersion { get; set; }
        /// <summary>Independently verified answer, or null for an abstained reading.</summary>
        public string Label { get; set; } = String.Empty;
        /// <summary>Approved independent label source, not model agreement.</summary>
        public string LabelSource { get; set; } = String.Empty;
        /// <summary>Reviewed error category; unclassified keeps an evidence gap explicit.</summary>
        public string ErrorCategory { get; set; } = "unclassified";
        /// <summary>Independent label event linked to this case.</summary>
        public string LabelEventId { get; set; } = String.Empty;
        /// <summary>Reference to the backing outcome receipt that the operator verifies.</summary>
        public string OutcomeEvidence { get; set; } = String.Empty;
        /// <summary>UTC time of independent label verification before membership froze.</summary>
        public DateTime VerifiedUtc { get; set; }
        /// <summary>Related-case group that must not cross development and held-out splits.</summary>
        public string GroupId { get; set; } = String.Empty;
        /// <summary>Frozen development or held-out membership.</summary>
        public string Split { get; set; } = String.Empty;


        #endregion
    }
}
