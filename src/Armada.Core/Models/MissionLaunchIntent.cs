namespace Armada.Core.Models
{
    using System;
    using Armada.Core.Enums;

    /// <summary>
    /// Durable record written before an agent process is spawned for a mission. It stays open until the started
    /// process is recorded on the mission or the launch fails, so an intent still open after an admiral restart
    /// names a process that no other record knows.
    /// </summary>
    public class MissionLaunchIntent
    {
        #region Public-Members

        /// <summary>Intent identifier; also the value of the launch marker in the agent process environment.</summary>
        public string Id
        {
            get => _Id;
            set => _Id = String.IsNullOrWhiteSpace(value) ? throw new ArgumentNullException(nameof(Id)) : value;
        }

        /// <summary>Mission being launched.</summary>
        public string MissionId { get; set; } = String.Empty;

        /// <summary>Captain the process runs for.</summary>
        public string? CaptainId { get; set; } = null;

        /// <summary>Working directory of the launch.</summary>
        public string? WorkingDirectory { get; set; } = null;

        /// <summary>Intent state.</summary>
        public MissionLaunchIntentStateEnum State { get; set; } = MissionLaunchIntentStateEnum.Recorded;

        /// <summary>Started process identifier, when known.</summary>
        public int? ProcessId { get; set; } = null;

        /// <summary>Started process start time, when known.</summary>
        public DateTime? ProcessStartedUtc { get; set; } = null;

        /// <summary>How the intent was closed.</summary>
        public string? Outcome { get; set; } = null;

        /// <summary>Creation time, UTC.</summary>
        public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;

        /// <summary>Close time, UTC; null while open.</summary>
        public DateTime? CompletedUtc { get; set; } = null;

        #endregion

        #region Private-Members

        private string _Id = Constants.IdGenerator.GenerateKSortable(Constants.MissionLaunchIntentIdPrefix, 24);

        #endregion
    }
}
