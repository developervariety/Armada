namespace Armada.Core.Models
{
    using System.Text.Json.Serialization;

    /// <summary>
    /// Token counts an Antigravity CLI (<c>agy</c>) stream-json step or result reports.
    /// </summary>
    public class AntigravityUsage
    {
        #region Public-Members

        /// <summary>
        /// Prompt tokens, cache reads included.
        /// </summary>
        [JsonPropertyName("input_tokens")]
        public long? InputTokens { get; set; } = null;

        /// <summary>
        /// Reply tokens.
        /// </summary>
        [JsonPropertyName("output_tokens")]
        public long? OutputTokens { get; set; } = null;

        /// <summary>
        /// Reasoning tokens, reported apart from the reply.
        /// </summary>
        [JsonPropertyName("thinking_tokens")]
        public long? ThinkingTokens { get; set; } = null;

        /// <summary>
        /// Prompt tokens served from the provider cache.
        /// </summary>
        [JsonPropertyName("cache_read_tokens")]
        public long? CacheReadTokens { get; set; } = null;

        /// <summary>
        /// Provider total.
        /// </summary>
        [JsonPropertyName("total_tokens")]
        public long? TotalTokens { get; set; } = null;

        #endregion
    }
}
