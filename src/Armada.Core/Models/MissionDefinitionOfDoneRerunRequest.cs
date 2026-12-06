namespace Armada.Core.Models
{
    /// <summary>Operator concurrency expectations for a gate-only evaluation. These are not source authority.</summary>
    public sealed class MissionDefinitionOfDoneRerunRequest
    {
        /// <summary>Expected current launch timestamp.</summary>
        public DateTime? ExpectedStartedUtc { get; set; }
        /// <summary>Expected retained full source commit.</summary>
        public string SourceCommit { get; set; } = String.Empty;
        /// <summary>Expected immutable first provisioned stage base.</summary>
        public string OriginalStageBaseCommit { get; set; } = String.Empty;
        /// <summary>Operator reason for running the verification again.</summary>
        public string Reason { get; set; } = String.Empty;
    }

}
