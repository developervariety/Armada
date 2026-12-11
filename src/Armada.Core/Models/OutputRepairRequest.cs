namespace Armada.Core.Models
{
    using System;

    /// <summary>
    /// One format-only repair request: the stage output a format check refused, the check's reason, and the prompt
    /// that asks the normalizer to restate the same output in the accepted form.
    /// </summary>
    public sealed class OutputRepairRequest
    {
        #region Public-Members

        /// <summary>
        /// Captain that performs the restatement (the configured normalizer).
        /// </summary>
        public string NormalizerCaptainId { get; set; } = String.Empty;

        /// <summary>
        /// Mission whose output is repaired.
        /// </summary>
        public string MissionId { get; set; } = String.Empty;

        /// <summary>
        /// Tenant of the mission.
        /// </summary>
        public string? TenantId { get; set; } = null;

        /// <summary>
        /// Repair kind, one of the ArmadaMetrics Repair* kind values.
        /// </summary>
        public string Kind { get; set; } = String.Empty;

        /// <summary>
        /// The format check's refusal reason.
        /// </summary>
        public string FailureReason { get; set; } = String.Empty;

        /// <summary>
        /// The prompt sent to the normalizer. It carries the original output and the accepted form.
        /// </summary>
        public string Prompt { get; set; } = String.Empty;

        #endregion
    }
}
