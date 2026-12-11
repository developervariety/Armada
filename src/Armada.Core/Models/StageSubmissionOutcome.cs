namespace Armada.Core.Models
{
    using System;
    using System.Collections.Generic;

    /// <summary>
    /// The answer to one submit call. A refused call (wrong caller, wrong persona, unknown mission) stores nothing and
    /// carries a <see cref="RefusalCode"/>. An accepted call always stores a row; the row is valid only when the stage's
    /// parser accepted the payload, and <see cref="Errors"/> lists the parser's reasons when it did not.
    /// </summary>
    public sealed class StageSubmissionOutcome
    {
        #region Public-Members

        /// <summary>
        /// The stored row, or null when the call was refused.
        /// </summary>
        public StageSubmission? Submission { get; set; } = null;

        /// <summary>
        /// Machine code for a refused call: mission_credential_required, mission_mismatch, mission_not_found,
        /// mission_not_running, no_captain, persona_mismatch or payload_too_large. Null when the call was stored.
        /// </summary>
        public string? RefusalCode { get; set; } = null;

        /// <summary>
        /// Readable reason for a refused call, or null when the call was stored.
        /// </summary>
        public string? RefusalMessage { get; set; } = null;

        /// <summary>
        /// Validation errors for a stored row the stage parser rejected; empty when the row is valid.
        /// </summary>
        public List<string> Errors { get; set; } = new List<string>();

        /// <summary>
        /// True when the call stored a row the stage's parser accepted.
        /// </summary>
        public bool Valid => Submission != null && Submission.Valid;

        #endregion

        #region Public-Methods

        /// <summary>
        /// Build a refusal.
        /// </summary>
        /// <param name="code">Machine refusal code.</param>
        /// <param name="message">Readable reason.</param>
        /// <returns>The refused outcome.</returns>
        public static StageSubmissionOutcome Refuse(string code, string message)
        {
            return new StageSubmissionOutcome { RefusalCode = code, RefusalMessage = message };
        }

        #endregion
    }
}
