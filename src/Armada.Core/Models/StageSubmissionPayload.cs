namespace Armada.Core.Models
{
    using System;
    using System.Text.Json.Serialization;

    /// <summary>
    /// The stored body of a <see cref="StageSubmission"/>: the stage text in the stage's own format, and for a Judge
    /// verdict the verdict word the captain declared beside it.
    /// </summary>
    public sealed class StageSubmissionPayload
    {
        #region Public-Members

        /// <summary>
        /// The submitted text: the plan with its plan fence, the Judge report, or the stage report.
        /// </summary>
        [JsonPropertyName("text")]
        public string Text { get; set; } = String.Empty;

        /// <summary>
        /// The declared verdict (PASS, FAIL or NEEDS_REVISION) for a verdict submission; null otherwise.
        /// </summary>
        [JsonPropertyName("verdict")]
        public string? Verdict { get; set; } = null;

        #endregion
    }
}
