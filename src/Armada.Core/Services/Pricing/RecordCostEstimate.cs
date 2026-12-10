namespace Armada.Core.Services.Pricing
{
    /// <summary>
    /// API-equivalent cost estimate of one token-usage record: what the same tokens would cost at the provider's public
    /// pay-as-you-go API rate in effect on the record's day. It is an estimate for comparison only, never the amount a
    /// subscription account was billed.
    /// </summary>
    public class RecordCostEstimate
    {
        #region Public-Members

        /// <summary>
        /// API-equivalent estimate in US dollars, or null when the record could not be priced.
        /// </summary>
        public decimal? EstimatedCost { get; set; } = null;

        /// <summary>
        /// Weathertop provider the record resolved to, or null.
        /// </summary>
        public string? Provider { get; set; } = null;

        /// <summary>
        /// Weathertop model the record matched, or null.
        /// </summary>
        public string? MatchedModel { get; set; } = null;

        /// <summary>
        /// Rule that matched the model, or null.
        /// </summary>
        public PricingModelMatchRuleEnum? Rule { get; set; } = null;

        /// <summary>
        /// Why no estimate was made (CatalogUnavailable, UnknownProvider, UnknownModel, NoRateForDate, HistoryDisabled,
        /// MissingInputPrice, MissingOutputPrice), or null when estimated.
        /// </summary>
        public string? UnpricedReason { get; set; } = null;

        #endregion
    }
}
