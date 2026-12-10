namespace Armada.Core.Models
{
    using System;
    using System.Text.Json.Serialization;

    /// <summary>
    /// The terminal <c>result</c> payload of the Antigravity CLI stream-json output.
    /// </summary>
    public class AntigravityResult
    {
        #region Public-Members

        /// <summary>
        /// Status of a run that finished.
        /// </summary>
        public const string StatusSuccess = "SUCCESS";

        /// <summary>
        /// Status of a run that failed.
        /// </summary>
        public const string StatusError = "ERROR";

        /// <summary>
        /// Run status: <see cref="StatusSuccess"/> or <see cref="StatusError"/>.
        /// </summary>
        [JsonPropertyName("status")]
        public string? Status { get; set; } = null;

        /// <summary>
        /// The agent's final reply.
        /// </summary>
        [JsonPropertyName("response")]
        public string? Response { get; set; } = null;

        /// <summary>
        /// Error text of a failed run.
        /// </summary>
        [JsonPropertyName("error")]
        public string? Error { get; set; } = null;

        /// <summary>
        /// Number of agent turns.
        /// </summary>
        [JsonPropertyName("num_turns")]
        public int? NumTurns { get; set; } = null;

        /// <summary>
        /// Token counts of the whole run.
        /// </summary>
        [JsonPropertyName("usage")]
        public AntigravityUsage? Usage { get; set; } = null;

        /// <summary>
        /// True when the run finished.
        /// </summary>
        [JsonIgnore]
        public bool IsSuccess => String.Equals(Status, StatusSuccess, StringComparison.Ordinal);

        /// <summary>
        /// True when the run failed.
        /// </summary>
        [JsonIgnore]
        public bool IsError => String.Equals(Status, StatusError, StringComparison.Ordinal);

        #endregion
    }
}
