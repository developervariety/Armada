namespace Armada.Core.Models
{
    using System;
    using System.Collections.Generic;
    using Armada.Core.Enums;

    /// <summary>
    /// One Full Evaluate run of a captain: its probe results, the battery run it started, a count-based verdict and a
    /// narrative that quotes only those counts.
    /// </summary>
    public class FullEvaluation
    {
        #region Public-Members

        /// <summary>
        /// Identifier (fev_ prefix).
        /// </summary>
        public string Id { get; set; } = Constants.IdGenerator.GenerateKSortable("fev_", 24);

        /// <summary>
        /// Tenant of the captain.
        /// </summary>
        public string? TenantId { get; set; } = null;

        /// <summary>
        /// User who started the evaluation.
        /// </summary>
        public string? UserId { get; set; } = null;

        /// <summary>
        /// Captain under evaluation.
        /// </summary>
        public string CaptainId { get; set; } = String.Empty;

        /// <summary>
        /// Captain name when the evaluation started.
        /// </summary>
        public string? CaptainName { get; set; } = null;

        /// <summary>
        /// Model string of the captain when the evaluation started.
        /// </summary>
        public string? Model { get; set; } = null;

        /// <summary>
        /// Battery pack.
        /// </summary>
        public string PackId { get; set; } = String.Empty;

        /// <summary>
        /// Pipeline of the battery run, or null for the fixture's Worker-only pipeline.
        /// </summary>
        public string? Pipeline { get; set; } = null;

        /// <summary>
        /// Status.
        /// </summary>
        public FullEvaluationStatusEnum Status { get; set; } = FullEvaluationStatusEnum.Running;

        /// <summary>
        /// Verdict, or null while the evaluation runs.
        /// </summary>
        public FullEvaluationVerdictEnum? Verdict { get; set; } = null;

        /// <summary>
        /// Narrative built from the counts, or null while the evaluation runs.
        /// </summary>
        public string? Narrative { get; set; } = null;

        /// <summary>
        /// Probes requested.
        /// </summary>
        public int ProbesRequested { get; set; } = 1;

        /// <summary>
        /// Probe results in the order they ran.
        /// </summary>
        public List<CaptainModelProbeResult> Probes
        {
            get => _Probes;
            set => _Probes = value ?? new List<CaptainModelProbeResult>();
        }

        /// <summary>
        /// Battery run identifier, or null when the battery run was skipped or did not start.
        /// </summary>
        public string? BatteryRunId { get; set; } = null;

        /// <summary>
        /// Status of the battery run, or null when it did not start.
        /// </summary>
        public BatteryRunStatusEnum? BatteryStatus { get; set; } = null;

        /// <summary>
        /// Battery tasks graded Passed.
        /// </summary>
        public int BatteryPassed { get; set; } = 0;

        /// <summary>
        /// Battery tasks graded Failed.
        /// </summary>
        public int BatteryFailed { get; set; } = 0;

        /// <summary>
        /// Battery tasks graded CouldNotRun.
        /// </summary>
        public int BatteryCouldNotRun { get; set; } = 0;

        /// <summary>
        /// Why the battery run was skipped or did not start, or null.
        /// </summary>
        public string? BatterySkippedReason { get; set; } = null;

        /// <summary>
        /// Error that stopped the evaluation, or null.
        /// </summary>
        public string? Error { get; set; } = null;

        /// <summary>
        /// Start time.
        /// </summary>
        public DateTime StartedUtc { get; set; } = DateTime.UtcNow;

        /// <summary>
        /// End time, or null while the evaluation runs.
        /// </summary>
        public DateTime? CompletedUtc { get; set; } = null;

        #endregion

        #region Private-Members

        private List<CaptainModelProbeResult> _Probes = new List<CaptainModelProbeResult>();

        #endregion
    }
}
