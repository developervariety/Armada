namespace Armada.Core.Models
{
    using System;
    using System.Collections.Generic;

    /// <summary>Offline evidence only. Missing real data and elapsed trial time remain explicit, not manufactured.</summary>
    public sealed class TypedDecisionQualificationReport
    {
        #region Public-Members

        /// <summary>Decision point whose closed question this evidence measures.</summary>
        public string Decision { get; set; } = String.Empty;
        /// <summary>Digest of the frozen labelled case membership.</summary>
        public string FrozenManifestSha256 { get; set; } = String.Empty;
        /// <summary>Pinned local model identity in this comparison.</summary>
        public string LocalModelId { get; set; } = String.Empty;
        /// <summary>Pinned teacher model identity in this comparison.</summary>
        public string TeacherModelId { get; set; } = String.Empty;
        /// <summary>Pinned deterministic-rule identity in this comparison.</summary>
        public string RuleModelId { get; set; } = String.Empty;
        /// <summary>True only when all cohort and paired-reading checks passed.</summary>
        public bool Available { get; set; }
        /// <summary>Whether distinct verified labels reach the owner minimum.</summary>
        public bool DataMinimumMet { get; set; }
        /// <summary>Whether measured accuracy, coverage and calibration match the teacher.</summary>
        public bool MatchesTeacher { get; set; }
        /// <summary>Always false; offline evidence never grants rollout authority.</summary>
        public bool RolloutApproved => false;
        /// <summary>Always false; an offline comparison does not establish a live trial readout.</summary>
        public bool TrialReadoutAvailable => false;
        /// <summary>Named reason that independent live trial evidence remains required.</summary>
        public string TrialReadoutReason => "independent_live_trial_readout_required";
        /// <summary>Named qualification result or unresolved evidence requirement.</summary>
        public string Reason { get; set; } = String.Empty;
        /// <summary>Effective verified-label minimum, never below the owner floor.</summary>
        public int MinimumVerifiedLabels { get; set; }
        /// <summary>Distinct verified labelled states passing the cohort checks.</summary>
        public int VerifiedLabels { get; set; }
        /// <summary>Verified labels still needed to meet the owner minimum.</summary>
        public int MissingVerifiedLabels { get; set; }
        /// <summary>Cases reserved for development and excluded from candidate scoring.</summary>
        public int DevelopmentCases { get; set; }
        /// <summary>Frozen held-out cases used in the paired comparison.</summary>
        public int HeldOutCases { get; set; }
        /// <summary>Cases where the local answer is correct and the teacher is not.</summary>
        public int PairedImprovements { get; set; }
        /// <summary>Cases where the teacher answer is correct and the local answer is not.</summary>
        public int PairedRegressions { get; set; }
        /// <summary>Verified-case counts by declared error category, including unclassified.</summary>
        public Dictionary<string, int> ErrorCategoryCounts { get; set; } = new Dictionary<string, int>(StringComparer.Ordinal);
        /// <summary>Verified-case counts by independent answer label.</summary>
        public Dictionary<string, int> LabelCounts { get; set; } = new Dictionary<string, int>(StringComparer.Ordinal);
        /// <summary>Saved local-model reading or score; this does not invoke a model.</summary>
        public TypedDecisionQualificationScore? Local { get; set; }
        /// <summary>Saved teacher reading or score on the identical input.</summary>
        public TypedDecisionQualificationScore? Teacher { get; set; }
        /// <summary>Saved deterministic-rule reading or score on the identical input.</summary>
        public TypedDecisionQualificationScore? Rule { get; set; }


        #endregion
    }
}
