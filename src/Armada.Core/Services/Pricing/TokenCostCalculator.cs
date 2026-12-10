namespace Armada.Core.Services.Pricing
{
    using System;

    /// <summary>
    /// Prices token counts with one rate version: uncached input at the input price, cache reads at the cache-read price
    /// (the input price when the card has none), cache writes at the cache-write price (the input price when the card has
    /// none), and output at the output price. Decimal arithmetic, US dollars.
    /// </summary>
    public static class TokenCostCalculator
    {
        #region Public-Members

        /// <summary>
        /// Weathertop dimension of uncached input tokens.
        /// </summary>
        public const string InputDimension = "input_tokens";

        /// <summary>
        /// Weathertop dimension of output tokens.
        /// </summary>
        public const string OutputDimension = "output_tokens";

        /// <summary>
        /// Weathertop dimension of cache-read input tokens.
        /// </summary>
        public const string CacheReadDimension = "cache_read_tokens";

        /// <summary>
        /// Weathertop dimension of cache-write input tokens.
        /// </summary>
        public const string CacheWriteDimension = "cache_write_tokens";

        #endregion

        #region Public-Methods

        /// <summary>
        /// Price token counts. A count with no price for its dimension (and no input-price fallback) leaves the record
        /// unpriced rather than priced low.
        /// </summary>
        /// <param name="uncachedInputTokens">Input tokens not served from or written to the cache.</param>
        /// <param name="cacheReadTokens">Input tokens read from the cache.</param>
        /// <param name="cacheWriteTokens">Input tokens written to the cache.</param>
        /// <param name="outputTokens">Output tokens.</param>
        /// <param name="version">Rate version.</param>
        /// <param name="unpricedReason">MissingInputPrice or MissingOutputPrice when unpriced; otherwise null.</param>
        /// <returns>The cost in US dollars, or null when unpriced.</returns>
        /// <exception cref="ArgumentNullException">The version is null.</exception>
        public static decimal? Calculate(long uncachedInputTokens, long cacheReadTokens, long cacheWriteTokens, long outputTokens, PricingRateVersion version, out string? unpricedReason)
        {
            if (version == null) throw new ArgumentNullException(nameof(version));
            long uncached = Math.Max(0, uncachedInputTokens);
            long read = Math.Max(0, cacheReadTokens);
            long write = Math.Max(0, cacheWriteTokens);
            long output = Math.Max(0, outputTokens);

            version.Prices.TryGetValue(InputDimension, out PricingUnitPrice? inputPrice);
            version.Prices.TryGetValue(OutputDimension, out PricingUnitPrice? outputPrice);
            version.Prices.TryGetValue(CacheReadDimension, out PricingUnitPrice? cacheReadPrice);
            version.Prices.TryGetValue(CacheWriteDimension, out PricingUnitPrice? cacheWritePrice);
            PricingUnitPrice? readPrice = cacheReadPrice ?? inputPrice;
            PricingUnitPrice? writePrice = cacheWritePrice ?? inputPrice;

            if ((uncached > 0 && inputPrice == null) || (read > 0 && readPrice == null) || (write > 0 && writePrice == null))
            {
                unpricedReason = "MissingInputPrice";
                return null;
            }

            if (output > 0 && outputPrice == null)
            {
                unpricedReason = "MissingOutputPrice";
                return null;
            }

            decimal cost = 0m;
            if (inputPrice != null) cost += inputPrice.CostOf(uncached);
            if (readPrice != null) cost += readPrice.CostOf(read);
            if (writePrice != null) cost += writePrice.CostOf(write);
            if (outputPrice != null) cost += outputPrice.CostOf(output);
            unpricedReason = null;
            return cost;
        }

        #endregion
    }
}
