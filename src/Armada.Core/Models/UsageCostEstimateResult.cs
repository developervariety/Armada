namespace Armada.Core.Models
{
    using System;
    using System.Collections.Generic;

    /// <summary>
    /// API-equivalent cost estimate of the token usage in a window: what the same tokens would cost at public
    /// pay-as-you-go API rates from Weathertop rate cards. Computed locally; it is never the amount a subscription account
    /// was billed. Every cost is null while pricing is disabled.
    /// </summary>
    public class UsageCostEstimateResult
    {
        #region Public-Members

        /// <summary>
        /// Basis of the costs: always <see cref="UsagePricingStatus.ApiEquivalentBasis"/>.
        /// </summary>
        public string Basis { get; set; } = UsagePricingStatus.ApiEquivalentBasis;

        /// <summary>
        /// What the costs mean: always <see cref="UsagePricingStatus.ApiEquivalentDisclaimer"/>.
        /// </summary>
        public string Disclaimer { get; set; } = UsagePricingStatus.ApiEquivalentDisclaimer;

        /// <summary>
        /// Currency of every cost.
        /// </summary>
        public string Currency { get; set; } = "USD";

        /// <summary>
        /// Status of the rate catalog the costs came from.
        /// </summary>
        public UsagePricingStatus Pricing { get; set; } = new UsagePricingStatus();

        /// <summary>
        /// Window start (UTC), or null.
        /// </summary>
        public DateTime? FromUtc { get; set; } = null;

        /// <summary>
        /// Window end (UTC), or null.
        /// </summary>
        public DateTime? ToUtc { get; set; } = null;

        /// <summary>
        /// Token-usage records in the window.
        /// </summary>
        public int RecordCount { get; set; } = 0;

        /// <summary>
        /// Records that were priced.
        /// </summary>
        public int PricedRecordCount { get; set; } = 0;

        /// <summary>
        /// Records that could not be priced.
        /// </summary>
        public int UnpricedRecordCount { get; set; } = 0;

        /// <summary>
        /// True when some records could not be priced, so <see cref="EstimatedCost"/> covers only part of the usage.
        /// </summary>
        public bool Partial { get; set; } = false;

        /// <summary>
        /// API-equivalent estimate of the priced records, in US dollars, or null when pricing is disabled or nothing was
        /// priced.
        /// </summary>
        public decimal? EstimatedCost { get; set; } = null;

        /// <summary>
        /// Unpriced record counts by reason.
        /// </summary>
        public Dictionary<string, int> UnpricedReasons { get; set; } = new Dictionary<string, int>(StringComparer.Ordinal);

        /// <summary>
        /// Estimates per recorded runtime and model, most expensive first.
        /// </summary>
        public List<UsageCostModelLine> ByModel { get; set; } = new List<UsageCostModelLine>();

        #endregion
    }
}
