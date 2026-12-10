namespace Armada.Core.Models
{
    using System;
    using Armada.Core.Enums;

    /// <summary>
    /// Event-backed operational incident tied to deployments, releases, environments, and missions.
    /// </summary>
    public class Incident
    {
        /// <summary>
        /// Unique identifier.
        /// </summary>
        public string Id
        {
            get => _Id;
            set
            {
                if (String.IsNullOrWhiteSpace(value)) throw new ArgumentNullException(nameof(Id));
                _Id = value.Trim();
            }
        }

        /// <summary>
        /// Tenant identifier.
        /// </summary>
        public string? TenantId { get; set; } = null;

        /// <summary>
        /// Owning user identifier.
        /// </summary>
        public string? UserId { get; set; } = null;

        /// <summary>
        /// Human-facing incident title.
        /// </summary>
        public string Title
        {
            get => _Title;
            set
            {
                if (String.IsNullOrWhiteSpace(value)) throw new ArgumentNullException(nameof(Title));
                _Title = value.Trim();
            }
        }

        /// <summary>
        /// Optional short summary.
        /// </summary>
        public string? Summary { get; set; } = null;

        /// <summary>
        /// Incident lifecycle state.
        /// </summary>
        public IncidentStatusEnum Status { get; set; } = IncidentStatusEnum.Open;

        /// <summary>
        /// Incident severity.
        /// </summary>
        public IncidentSeverityEnum Severity { get; set; } = IncidentSeverityEnum.High;

        /// <summary>
        /// Related environment identifier.
        /// </summary>
        public string? EnvironmentId { get; set; } = null;

        /// <summary>
        /// Related environment name.
        /// </summary>
        public string? EnvironmentName { get; set; } = null;

        /// <summary>
        /// Related check-run identifier.
        /// </summary>
        public string? CheckRunId { get; set; } = null;

        /// <summary>
        /// Related deployment identifier.
        /// </summary>
        public string? DeploymentId { get; set; } = null;

        /// <summary>
        /// Related release identifier.
        /// </summary>
        public string? ReleaseId { get; set; } = null;

        /// <summary>
        /// Related vessel identifier.
        /// </summary>
        public string? VesselId { get; set; } = null;

        /// <summary>
        /// Related mission identifier.
        /// </summary>
        public string? MissionId { get; set; } = null;

        /// <summary>
        /// Related voyage identifier.
        /// </summary>
        public string? VoyageId { get; set; } = null;

        /// <summary>
        /// Post-land regression class this incident reports, or None.
        /// </summary>
        public RegressionPurposeEnum RegressionPurpose { get; set; } = RegressionPurposeEnum.None;

        /// <summary>
        /// Classified regression cause.
        /// </summary>
        public RegressionCauseEnum RegressionCause { get; set; } = RegressionCauseEnum.Unclassified;

        /// <summary>
        /// Objective whose landed change the regression is attributed to.
        /// </summary>
        public string? RegressionObjectiveId { get; set; } = null;

        /// <summary>
        /// Landed commit the regression is attributed to.
        /// </summary>
        public string? RegressionLandedCommit { get; set; } = null;

        /// <summary>
        /// Rollback deployment identifier when applicable.
        /// </summary>
        public string? RollbackDeploymentId { get; set; } = null;

        /// <summary>
        /// Optional impact summary.
        /// </summary>
        public string? Impact { get; set; } = null;

        /// <summary>
        /// Optional root-cause notes. The cause is person-written only when
        /// <see cref="RootCauseWrittenBy"/> is set; otherwise it is the automatic text the incident
        /// was opened with. A close or rollback by a system path leaves an automatic root cause unset;
        /// <see cref="OpenedReason"/> keeps that text.
        /// </summary>
        public string? RootCause { get; set; } = null;

        /// <summary>
        /// Root-cause text the incident was opened with, kept unchanged. For an incident a system path
        /// opened, this is its automatic reading (for example a mission failure reason). Null when the
        /// incident was opened without a root cause.
        /// </summary>
        public string? OpenedReason { get; set; } = null;

        /// <summary>
        /// Person or operator who wrote the current <see cref="RootCause"/> through a caller-facing
        /// surface. Null means the root cause is automatic and not a verified cause.
        /// </summary>
        public string? RootCauseWrittenBy { get; set; } = null;

        /// <summary>
        /// When <see cref="RootCauseWrittenBy"/> wrote the current root cause.
        /// </summary>
        public DateTime? RootCauseWrittenUtc { get; set; } = null;

        /// <summary>
        /// True when a system path (incident lifecycle or autonomous recovery) closed or rolled back the
        /// incident, rather than a person or operator. Cleared when the incident leaves a terminal status.
        /// </summary>
        public bool ClosedAutomatically { get; set; } = false;

        /// <summary>
        /// True for incidents created by a system path, false for caller-created incidents, or null
        /// for legacy snapshots whose creation origin was not recorded. Callers cannot set this value.
        /// </summary>
        public bool? OpenedAutomatically { get; set; } = null;

        /// <summary>
        /// Last explicit caller update to an active status, including a repeated mitigation.
        /// Recovery evidence must be newer than this operator decision.
        /// </summary>
        public DateTime? LastOperatorStatusUtc { get; set; } = null;

        /// <summary>
        /// True while an operator holds the incident open: the lifecycle sweep keeps recording evidence notes but
        /// does not close it automatically. Clearing the hold restores the quiet-period and recovery-boundary close.
        /// </summary>
        public bool AutoCloseHeld { get; set; } = false;

        /// <summary>
        /// The reason the operator gave for the auto-close hold; null when not held.
        /// </summary>
        public string? AutoCloseHoldReason { get; set; } = null;

        /// <summary>
        /// When the auto-close hold was set; null when not held.
        /// </summary>
        public DateTime? AutoCloseHeldUtc { get; set; } = null;

        /// <summary>
        /// The user who set the auto-close hold; null when not held.
        /// </summary>
        public string? AutoCloseHeldBy { get; set; } = null;

        /// <summary>
        /// Optional recovery notes.
        /// </summary>
        public string? RecoveryNotes { get; set; } = null;

        /// <summary>
        /// Optional postmortem notes.
        /// </summary>
        public string? Postmortem { get; set; } = null;

        /// <summary>
        /// When the incident was first detected.
        /// </summary>
        public DateTime DetectedUtc { get; set; } = DateTime.UtcNow;

        /// <summary>
        /// When the incident impact was mitigated.
        /// </summary>
        public DateTime? MitigatedUtc { get; set; } = null;

        /// <summary>
        /// When the incident was closed.
        /// </summary>
        public DateTime? ClosedUtc { get; set; } = null;

        /// <summary>
        /// Last update timestamp.
        /// </summary>
        public DateTime LastUpdateUtc { get; set; } = DateTime.UtcNow;

        private string _Id = Constants.IdGenerator.GenerateKSortable(Constants.IncidentIdPrefix, 24);
        private string _Title = "Incident";
    }
}
