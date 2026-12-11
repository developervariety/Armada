namespace Armada.Core.Models
{
    using System;

    /// <summary>
    /// Outcome of reading the context window an endpoint's model server runs a model with.
    /// </summary>
    public sealed class EndpointContextDiscoveryResult
    {
        #region Public-Members

        /// <summary>
        /// Window in tokens, or null when the server reported none in the accepted range.
        /// </summary>
        public int? ContextLength { get; set; } = null;

        /// <summary>
        /// Where the window was read, or null when none was found.
        /// </summary>
        public string? Source { get; set; } = null;

        /// <summary>
        /// Why no window was found, or null when one was.
        /// </summary>
        public string? Reason { get; set; } = null;

        /// <summary>
        /// When the discovery ran (UTC).
        /// </summary>
        public DateTime DiscoveredUtc { get; set; } = DateTime.UtcNow;

        /// <summary>
        /// True when a window was found.
        /// </summary>
        public bool Found => ContextLength.HasValue;

        #endregion
    }
}
