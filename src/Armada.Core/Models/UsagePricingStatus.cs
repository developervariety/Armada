namespace Armada.Core.Models
{
    using System;

    /// <summary>
    /// Status of the Weathertop rate catalog behind API-equivalent usage cost estimates.
    /// </summary>
    public class UsagePricingStatus
    {
        #region Public-Members

        /// <summary>
        /// Basis of every cost this server computes from Weathertop rates.
        /// </summary>
        public const string ApiEquivalentBasis = "ApiEquivalentEstimate";

        /// <summary>
        /// The disclaimer every cost estimate carries.
        /// </summary>
        public const string ApiEquivalentDisclaimer = "API-equivalent estimate at public pay-as-you-go rates. It is not what a subscription account was billed.";

        /// <summary>
        /// Whether pricing is enabled (Weathertop.Enabled). False by default.
        /// </summary>
        public bool Enabled { get; set; } = false;

        /// <summary>
        /// Whether per-model rate history may be fetched (Weathertop.HistoryEnabled). False by default.
        /// </summary>
        public bool HistoryEnabled { get; set; } = false;

        /// <summary>
        /// Weathertop base URL in use.
        /// </summary>
        public string BaseUrl { get; set; } = String.Empty;

        /// <summary>
        /// Disabled, Pending (enabled, first fetch not finished), Ready, Stale (the last refresh failed but earlier rates
        /// are kept and used), or Error (no rates could be fetched yet).
        /// </summary>
        public string State { get; set; } = "Disabled";

        /// <summary>
        /// Basis of the costs: always <see cref="ApiEquivalentBasis"/>.
        /// </summary>
        public string Basis { get; set; } = ApiEquivalentBasis;

        /// <summary>
        /// What the costs mean: always <see cref="ApiEquivalentDisclaimer"/>.
        /// </summary>
        public string Disclaimer { get; set; } = ApiEquivalentDisclaimer;

        /// <summary>
        /// Minutes between refreshes.
        /// </summary>
        public int RefreshIntervalMinutes { get; set; } = 60;

        /// <summary>
        /// When the last refresh was attempted (UTC), or null.
        /// </summary>
        public DateTime? LastAttemptUtc { get; set; } = null;

        /// <summary>
        /// When the rates in use were fetched (UTC), or null.
        /// </summary>
        public DateTime? LastSuccessUtc { get; set; } = null;

        /// <summary>
        /// The last refresh error, or null when the last refresh succeeded.
        /// </summary>
        public string? LastError { get; set; } = null;

        /// <summary>
        /// Day the current rates are in effect on (yyyy-MM-dd), as Weathertop reported it.
        /// </summary>
        public string? AsOf { get; set; } = null;

        /// <summary>
        /// Providers in the catalog.
        /// </summary>
        public int ProviderCount { get; set; } = 0;

        /// <summary>
        /// Priced models in the catalog.
        /// </summary>
        public int ModelCount { get; set; } = 0;

        /// <summary>
        /// Models whose rate history has been fetched.
        /// </summary>
        public int HistoryModelCount { get; set; } = 0;

        #endregion
    }
}
