namespace Armada.Core.Models
{
    using System;

    /// <summary>
    /// Completed stage durations of one captain for one persona over the most recent observation window.
    /// </summary>
    public class StageSpeedEntry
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
        /// Completed attempts in the window.
        /// </summary>
        public int Count { get; set; } = 0;

        /// <summary>
        /// Median attempt duration in milliseconds.
        /// </summary>
        public long P50Ms { get; set; } = 0;

        /// <summary>
        /// 95th percentile attempt duration in milliseconds.
        /// </summary>
        public long P95Ms { get; set; } = 0;

        /// <summary>
        /// End of the most recent attempt in the window.
        /// </summary>
        public DateTime? LastEndedUtc { get; set; } = null;

        /// <summary>
        /// Whether the entry has enough samples to take part in routing.
        /// </summary>
        public bool UsedForRouting { get; set; } = false;

        #endregion
    }
}
