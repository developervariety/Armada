namespace Armada.Core.Models
{
    using System;
    using Armada.Core.Enums;

    /// <summary>
    /// One captain process attempt joined with the production mission it ran. Reliability reports read these rows;
    /// an attempt of an evaluation mission never becomes a row.
    /// </summary>
    public sealed class ReliabilityAttemptRow
    {
        #region Public-Members

        /// <summary>Attempt record identifier.</summary>
        public string AttemptId { get; set; } = String.Empty;

        /// <summary>Tenant of the attempt, or null for a record written before tenants were stored.</summary>
        public string? TenantId { get; set; } = null;

        /// <summary>Mission the attempt ran.</summary>
        public string MissionId { get; set; } = String.Empty;

        /// <summary>Voyage of the mission, or null.</summary>
        public string? VoyageId { get; set; } = null;

        /// <summary>Vessel of the mission, or null.</summary>
        public string? VesselId { get; set; } = null;

        /// <summary>Captain that ran the attempt, or null.</summary>
        public string? CaptainId { get; set; } = null;

        /// <summary>Persona of the attempt, else the mission's persona, else null.</summary>
        public string? Persona { get; set; } = null;

        /// <summary>Runtime of the attempt, or null.</summary>
        public string? Runtime { get; set; } = null;

        /// <summary>Model string the attempt used, or null when none was recorded.</summary>
        public string? Model { get; set; } = null;

        /// <summary>When the process started.</summary>
        public DateTime StartedUtc { get; set; } = DateTime.UtcNow;

        /// <summary>When the attempt ended, or null while it runs.</summary>
        public DateTime? EndedUtc { get; set; } = null;

        /// <summary>How the attempt ended.</summary>
        public MissionAttemptOutcomeEnum Outcome { get; set; } = MissionAttemptOutcomeEnum.Running;

        /// <summary>Bounded reason code of the attempt end, or null.</summary>
        public string? ReasonCode { get; set; } = null;

        /// <summary>Current status of the mission, or null when the stored value is unknown.</summary>
        public MissionStatusEnum? MissionStatus { get; set; } = null;

        /// <summary>Pipeline stage order of the mission, or null when it did not come from a pipeline stage.</summary>
        public int? StageOrder { get; set; } = null;

        /// <summary>Stage chain of the mission, or null.</summary>
        public string? StageChainId { get; set; } = null;

        /// <summary>
        /// Duration of the attempt in milliseconds, or null while it runs.
        /// </summary>
        public long? DurationMs
        {
            get
            {
                if (!EndedUtc.HasValue) return null;
                long milliseconds = (long)(EndedUtc.Value - StartedUtc).TotalMilliseconds;
                return milliseconds < 0 ? 0 : milliseconds;
            }
        }

        #endregion
    }
}
