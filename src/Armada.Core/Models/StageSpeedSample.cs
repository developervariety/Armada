namespace Armada.Core.Models
{
    using System;

    /// <summary>
    /// One completed production attempt's duration, as stage speed statistics read it.
    /// </summary>
    public sealed class StageSpeedSample
    {
        #region Public-Members

        /// <summary>
        /// Captain identifier.
        /// </summary>
        public string CaptainId { get; set; } = String.Empty;

        /// <summary>
        /// Stage persona.
        /// </summary>
        public string Persona { get; set; } = String.Empty;

        /// <summary>
        /// Attempt duration in milliseconds.
        /// </summary>
        public long DurationMs { get; set; } = 0;

        /// <summary>
        /// When the attempt ended.
        /// </summary>
        public DateTime EndedUtc { get; set; } = DateTime.UtcNow;

        #endregion
    }
}
