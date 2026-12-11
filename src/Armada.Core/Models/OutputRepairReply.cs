namespace Armada.Core.Models
{
    using System;

    /// <summary>
    /// The normalizer's answer to an <see cref="OutputRepairRequest"/>.
    /// </summary>
    public sealed class OutputRepairReply
    {
        #region Public-Members

        /// <summary>
        /// True when the normalizer call completed.
        /// </summary>
        public bool Success { get; set; } = false;

        /// <summary>
        /// The restated output.
        /// </summary>
        public string Text { get; set; } = String.Empty;

        /// <summary>
        /// Number of tool calls the normalizer made. A repair is accepted only when this is zero.
        /// </summary>
        public int ToolCallCount { get; set; } = 0;

        /// <summary>
        /// Failure detail when <see cref="Success"/> is false.
        /// </summary>
        public string? Error { get; set; } = null;

        #endregion
    }
}
