namespace Armada.Core.Models
{
    using System;
    using System.Collections.Generic;

    /// <summary>Opaque input-bound preview or durable independent-review receipt.</summary>
    public sealed class ProducedReviewPlan
    {
        /// <summary>Original produced stage, whose history remains unchanged.</summary>
        public string OriginalMissionId { get; set; } = String.Empty;
        /// <summary>Original terminal voyage.</summary>
        public string OriginalVoyageId { get; set; } = String.Empty;
        /// <summary>Operator request identity.</summary>
        public string RequestId { get; set; } = String.Empty;
        /// <summary>Exact source Git object.</summary>
        public string SourceCommit { get; set; } = String.Empty;
        /// <summary>Separate admitted objective.</summary>
        public string ReviewObjectiveId { get; set; } = String.Empty;
        /// <summary>Existing full-role pipeline.</summary>
        public string PipelineId { get; set; } = String.Empty;
        /// <summary>Exact current input and configuration digest.</summary>
        public string Fingerprint { get; set; } = String.Empty;
        /// <summary>Every role remains required in its original order.</summary>
        public List<string> Roles { get; set; } = new List<string>();
        /// <summary>Original report and instruction digests copied into the new chain's immutable brief.</summary>
        public List<string> InputDigests { get; set; } = new List<string>();
        /// <summary>Authenticated operator identity.</summary>
        public string ActorUserId { get; set; } = String.Empty;
        /// <summary>Server preview or acceptance time.</summary>
        public DateTime CreatedUtc { get; set; }
        /// <summary>True only after standard dispatch returned a new voyage.</summary>
        public bool Applied { get; set; }
        /// <summary>New independent report-only voyage; never the original voyage.</summary>
        public string? NewVoyageId { get; set; }
    }
}
