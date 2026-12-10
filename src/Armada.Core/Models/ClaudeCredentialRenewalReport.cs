namespace Armada.Core.Models
{
    using System;
    using Armada.Core.Enums;

    /// <summary>
    /// Result of one Claude Code sign-in renewal attempt. It never carries token material.
    /// </summary>
    public class ClaudeCredentialRenewalReport
    {
        #region Public-Members

        /// <summary>
        /// Usage account identifier.
        /// </summary>
        public string AccountId { get; set; } = String.Empty;

        /// <summary>
        /// Outcome of the attempt.
        /// </summary>
        public ClaudeCredentialRenewalOutcomeEnum Outcome { get; set; } = ClaudeCredentialRenewalOutcomeEnum.Disabled;

        /// <summary>
        /// When the attempt started, in UTC.
        /// </summary>
        public DateTime AttemptedUtc { get; set; } = DateTime.UtcNow;

        /// <summary>
        /// When the saved access token expires after the attempt, in UTC, or null when unknown.
        /// </summary>
        public DateTime? AccessTokenExpiresUtc { get; set; } = null;

        /// <summary>
        /// When the saved sign-in ends for good (the login file's <c>refreshTokenExpiresAt</c>), in UTC, or null when the
        /// login records none. Renewing the access token moves it only when the provider reports a new lifetime.
        /// </summary>
        public DateTime? RefreshTokenExpiresUtc { get; set; } = null;

        /// <summary>
        /// HTTP status of the token endpoint's answer, or null when no request completed.
        /// </summary>
        public int? HttpStatusCode { get; set; } = null;

        #endregion

        #region Constructors-and-Factories

        /// <summary>
        /// Instantiate.
        /// </summary>
        public ClaudeCredentialRenewalReport()
        {
        }

        /// <summary>
        /// Instantiate with an account and an outcome.
        /// </summary>
        /// <param name="accountId">Usage account identifier.</param>
        /// <param name="outcome">Outcome.</param>
        /// <param name="attemptedUtc">When the attempt started, in UTC.</param>
        public ClaudeCredentialRenewalReport(string? accountId, ClaudeCredentialRenewalOutcomeEnum outcome, DateTime attemptedUtc)
        {
            AccountId = accountId ?? String.Empty;
            Outcome = outcome;
            AttemptedUtc = attemptedUtc;
        }

        #endregion
    }
}
