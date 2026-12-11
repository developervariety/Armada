namespace Armada.Core.Models
{
    using System;
    using System.Collections.Generic;
    using Armada.Core.Enums;

    /// <summary>
    /// One typed plan, verdict or result a captain submitted for its own mission through a submit tool. The payload is
    /// stored as submitted; <see cref="Valid"/> says whether the stage's own parser accepted it, and
    /// <see cref="Errors"/> holds the parser's reasons when it did not. Rows are append-only. Completion reads the
    /// latest valid row of a mission before it falls back to the marker text in the captain's output.
    /// </summary>
    public sealed class StageSubmission
    {
        #region Public-Members

        /// <summary>
        /// Unique identifier (ssb_ prefix).
        /// </summary>
        public string Id { get; set; } = Constants.IdGenerator.GenerateKSortable(Constants.StageSubmissionIdPrefix, 24);

        /// <summary>
        /// Tenant of the mission.
        /// </summary>
        public string? TenantId { get; set; } = null;

        /// <summary>
        /// Owner of the mission.
        /// </summary>
        public string? UserId { get; set; } = null;

        /// <summary>
        /// Mission the submission belongs to.
        /// </summary>
        public string MissionId { get; set; } = String.Empty;

        /// <summary>
        /// Attempt provenance row of the launch that submitted, or null when none was recorded.
        /// </summary>
        public string? AttemptId { get; set; } = null;

        /// <summary>
        /// Captain assigned to the mission when it submitted.
        /// </summary>
        public string? CaptainId { get; set; } = null;

        /// <summary>
        /// Mission persona when it submitted.
        /// </summary>
        public string? Persona { get; set; } = null;

        /// <summary>
        /// Submission kind.
        /// </summary>
        public StageSubmissionKindEnum Kind { get; set; } = StageSubmissionKindEnum.Result;

        /// <summary>
        /// The typed arguments as submitted, as JSON.
        /// </summary>
        public string PayloadJson { get; set; } = "{}";

        /// <summary>
        /// Whether the stage's own parser accepted the submission.
        /// </summary>
        public bool Valid { get; set; } = false;

        /// <summary>
        /// Parser errors when the submission was not accepted; empty when it was.
        /// </summary>
        public List<string> Errors
        {
            get => _Errors;
            set => _Errors = value ?? new List<string>();
        }

        /// <summary>
        /// When the submission was stored (UTC).
        /// </summary>
        public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;

        #endregion

        #region Private-Members

        private List<string> _Errors = new List<string>();

        #endregion
    }
}
