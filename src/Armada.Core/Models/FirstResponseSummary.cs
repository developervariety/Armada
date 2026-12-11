namespace Armada.Core.Models
{
    using System;

    /// <summary>
    /// First-response figures for one captain or one model endpoint over the recent observation window.
    /// The figures live in memory, so they start empty when the admiral restarts.
    /// </summary>
    public class FirstResponseSummary
    {
        #region Public-Members

        /// <summary>
        /// Whether the figures describe a captain or a model endpoint: <c>captain</c> or <c>endpoint</c>.
        /// </summary>
        public string Scope { get; set; } = "captain";

        /// <summary>
        /// Captain or model endpoint identifier.
        /// </summary>
        public string Id { get; set; } = String.Empty;

        /// <summary>
        /// Number of runs in the window that produced a first response.
        /// </summary>
        public int Count { get; set; } = 0;

        /// <summary>
        /// Number of runs in the window that reached the first-response timeout with no output.
        /// </summary>
        public int Timeouts { get; set; } = 0;

        /// <summary>
        /// Median time to first response in milliseconds, or null with no responses.
        /// </summary>
        public long? P50Ms { get; set; } = null;

        /// <summary>
        /// 95th percentile time to first response in milliseconds, or null with no responses.
        /// </summary>
        public long? P95Ms { get; set; } = null;

        /// <summary>
        /// Most runs the window keeps.
        /// </summary>
        public int WindowSize { get; set; } = 0;

        /// <summary>
        /// First-response timeout this record sets itself, or null when it inherits one.
        /// </summary>
        public int? ConfiguredTimeoutMs { get; set; } = null;

        /// <summary>
        /// First-response timeout the server applies when no stage, persona, captain or endpoint sets one.
        /// </summary>
        public int? ServerTimeoutMs { get; set; } = null;

        #endregion
    }
}
