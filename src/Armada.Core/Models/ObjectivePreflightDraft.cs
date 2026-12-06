namespace Armada.Core.Models
{
    using System;
    using System.Collections.Generic;

    /// <summary>A server-managed proposal that is never a recorded dispatch preflight.</summary>
    public class ObjectivePreflightDraft
    {
        /// <summary>Unique proposal identity.</summary>
        public string Id { get; set; } = String.Empty;
        /// <summary>Digest of the exact objective inputs read by this proposal.</summary>
        public string InputSha256 { get; set; } = String.Empty;
        /// <summary>Drafted answers and their evidence or unresolved reasons.</summary>
        public List<ObjectivePreflightAnswer> Questions { get; set; } = new List<ObjectivePreflightAnswer>();
        /// <summary>Pending, Approved, Rejected or Failed audit.</summary>
        public string State { get; set; } = "Pending";
        /// <summary>Authenticated actor who created this proposal.</summary>
        public string CreatedBy { get; set; } = String.Empty;
        /// <summary>Authenticated credential that created the proposal, when the authentication method has one.</summary>
        public string? CreatedCredentialId { get; set; }
        /// <summary>Authenticated principal label that created the proposal.</summary>
        public string? CreatedPrincipalDisplay { get; set; }
        /// <summary>Server creation time.</summary>
        public DateTime CreatedUtc { get; set; }
        /// <summary>Authenticated actor who decided this proposal.</summary>
        public string? DecidedBy { get; set; }
        /// <summary>Authenticated credential that decided the proposal, when the authentication method has one.</summary>
        public string? DecidedCredentialId { get; set; }
        /// <summary>Authenticated principal label that decided the proposal.</summary>
        public string? DecidedPrincipalDisplay { get; set; }
        /// <summary>Server decision time.</summary>
        public DateTime? DecidedUtc { get; set; }
        /// <summary>Operator reason for the decision.</summary>
        public string? DecisionReason { get; set; }
        /// <summary>Persisted number of proposals created for this objective.</summary>
        public int DraftedCount { get; set; }
        /// <summary>Persisted operator approval count, not dispatches.</summary>
        public int ApprovedCount { get; set; }
        /// <summary>Persisted operator rejection count, not dispatches.</summary>
        public int RejectedCount { get; set; }
        /// <summary>Persisted stale-input refusal count.</summary>
        public int StaleCount { get; set; }
        /// <summary>Persisted invalid-input drafting failure count.</summary>
        public int FailedCount { get; set; }
    }
}
