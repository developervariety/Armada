namespace Armada.Core.Models
{
    using System;

    /// <summary>Explicit independent read-only review of one retained produced review stage.</summary>
    public sealed class ProducedReviewRequest
    {
        /// <summary>Preview only; never dispatch or change the original work.</summary>
        public bool DryRun { get; set; } = true;
        /// <summary>Operator-selected idempotency identity.</summary>
        public string RequestId { get; set; } = String.Empty;
        /// <summary>Exact source commit retained by the produced review.</summary>
        public string SourceCommit { get; set; } = String.Empty;
        /// <summary>Separate operator-prepared Research objective admitted through normal preflight.</summary>
        public string ReviewObjectiveId { get; set; } = String.Empty;
        /// <summary>Existing active pipeline preserving the full original role sequence.</summary>
        public string PipelineId { get; set; } = String.Empty;
        /// <summary>Exact fingerprint returned by preview; required to apply.</summary>
        public string? ExpectedFingerprint { get; set; }
    }
}
