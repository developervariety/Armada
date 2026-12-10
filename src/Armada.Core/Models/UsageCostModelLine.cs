namespace Armada.Core.Models
{
    using System;

    /// <summary>
    /// API-equivalent cost estimate of one recorded runtime and model over a window.
    /// </summary>
    public class UsageCostModelLine
    {
        #region Public-Members

        /// <summary>
        /// Recorded runtime, or empty.
        /// </summary>
        public string Runtime { get; set; } = String.Empty;

        /// <summary>
        /// Recorded model id.
        /// </summary>
        public string Model { get; set; } = String.Empty;

        /// <summary>
        /// Weathertop provider the model resolved to, or null.
        /// </summary>
        public string? Provider { get; set; } = null;

        /// <summary>
        /// Weathertop model the recorded id matched, or null.
        /// </summary>
        public string? MatchedModel { get; set; } = null;

        /// <summary>
        /// Rule that matched the model (Exact, Normalized, Alias, Prefix), or null.
        /// </summary>
        public string? MatchRule { get; set; } = null;

        /// <summary>
        /// Records of this runtime and model.
        /// </summary>
        public int RecordCount { get; set; } = 0;

        /// <summary>
        /// Records that could not be priced.
        /// </summary>
        public int UnpricedRecordCount { get; set; } = 0;

        /// <summary>
        /// Why the first unpriced record could not be priced, or null.
        /// </summary>
        public string? UnpricedReason { get; set; } = null;

        /// <summary>
        /// Uncached input tokens.
        /// </summary>
        public long UncachedInputTokens { get; set; } = 0;

        /// <summary>
        /// Input tokens read from the cache.
        /// </summary>
        public long CacheReadInputTokens { get; set; } = 0;

        /// <summary>
        /// Input tokens written to the cache.
        /// </summary>
        public long CacheWriteInputTokens { get; set; } = 0;

        /// <summary>
        /// Output tokens.
        /// </summary>
        public long OutputTokens { get; set; } = 0;

        /// <summary>
        /// API-equivalent estimate of the priced records, in US dollars, or null when none was priced.
        /// </summary>
        public decimal? EstimatedCost { get; set; } = null;

        #endregion
    }
}
