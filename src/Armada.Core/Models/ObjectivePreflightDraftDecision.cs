namespace Armada.Core.Models
{
    using System;
    using System.Collections.Generic;

    /// <summary>Operator review of one exact proposal. Identity and time are server-derived.</summary>
    public class ObjectivePreflightDraftDecision
    {
        /// <summary>Exact proposal being reviewed.</summary>
        public string DraftId { get; set; } = String.Empty;
        /// <summary>Approve the reviewed answers; false rejects without recording answers.</summary>
        public bool Approve { get; set; }
        /// <summary>Required reason for approval or rejection.</summary>
        public string Reason { get; set; } = String.Empty;
        /// <summary>Operator-reviewed answers, required only for approval.</summary>
        public List<ObjectivePreflightAnswer> Questions { get; set; } = new List<ObjectivePreflightAnswer>();
    }
}
