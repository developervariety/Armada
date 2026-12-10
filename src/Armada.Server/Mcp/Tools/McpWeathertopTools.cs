namespace Armada.Server.Mcp.Tools
{
    using System;
    using System.Text.Json;
    using System.Threading.Tasks;
    using Armada.Core.Database;
    using Armada.Core.Models;
    using Armada.Core.Services.Pricing;
    using Armada.Server.Mcp;
    using Armada.Server.Routes;

    /// <summary>
    /// Read-only MCP tools for the optional Weathertop API-equivalent usage cost: <c>get_usage_pricing_status</c> and
    /// <c>estimate_usage_cost</c>. Neither tool fetches rate cards or changes settings; while pricing is disabled (the
    /// default) the status reads Disabled and every cost is null. Costs are estimates at public pay-as-you-go API rates,
    /// never subscription billing.
    /// </summary>
    public static class McpWeathertopTools
    {
        #region Public-Members

        /// <summary>
        /// Status tool name.
        /// </summary>
        public const string StatusToolName = "get_usage_pricing_status";

        /// <summary>
        /// Estimate tool name.
        /// </summary>
        public const string EstimateToolName = "estimate_usage_cost";

        #endregion

        #region Private-Members

        private static readonly JsonSerializerOptions _JsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };

        #endregion

        #region Public-Methods

        /// <summary>
        /// Register the tools.
        /// </summary>
        /// <param name="register">Tool registration delegate.</param>
        /// <param name="pricing">Weathertop pricing service.</param>
        /// <param name="database">Database driver for token-usage records.</param>
        /// <exception cref="ArgumentNullException">An argument is null.</exception>
        public static void Register(RegisterToolDelegate register, WeathertopPricingService pricing, DatabaseDriver database)
        {
            if (register == null) throw new ArgumentNullException(nameof(register));
            if (pricing == null) throw new ArgumentNullException(nameof(pricing));
            if (database == null) throw new ArgumentNullException(nameof(database));

            WeathertopRoutes estimator = new WeathertopRoutes(pricing, database);

            register(
                StatusToolName,
                "Status of the optional Weathertop rate catalog used for API-equivalent usage cost estimates: enabled (off by default), state (Disabled, Pending, Ready, Stale, Error), rate date, model count and last error. Read-only.",
                new
                {
                    type = "object",
                    properties = new { },
                    required = new string[] { }
                },
                (args) =>
                {
                    McpCallerContext.Require();
                    return Task.FromResult<object>(pricing.Status());
                });

            register(
                EstimateToolName,
                "API-equivalent cost estimate of token usage in a window, priced locally from Weathertop public rate cards: what the same tokens would cost at public pay-as-you-go API rates. Never the amount a subscription account was billed. All costs are null while Weathertop pricing is disabled (the default). Read-only; no usage is sent to Weathertop.",
                new
                {
                    type = "object",
                    properties = new
                    {
                        fromUtc = new { type = "string", description = "UTC window start (ISO-8601); default toUtc minus 24 hours" },
                        toUtc = new { type = "string", description = "UTC window end (ISO-8601); default now. The window may not exceed 93 days." },
                        model = new { type = "string", description = "Filter to one model" },
                        runtime = new { type = "string", description = "Filter to one runtime" },
                        vesselId = new { type = "string", description = "Filter to one vessel (vsl_ prefix)" },
                        captainId = new { type = "string", description = "Filter to one captain (cpt_ prefix)" }
                    },
                    required = new string[] { }
                },
                async (args) =>
                {
                    AuthContext caller = McpCallerContext.Require();
                    UsageCostEstimateArgs request = args == null
                        ? new UsageCostEstimateArgs()
                        : JsonSerializer.Deserialize<UsageCostEstimateArgs>(args.Value, _JsonOptions) ?? new UsageCostEstimateArgs();
                    TokenUsageQuery query;
                    try
                    {
                        query = WeathertopRoutes.BuildQuery(request.FromUtc, request.ToUtc, request.Model, request.Runtime, request.VesselId, request.CaptainId, DateTime.UtcNow);
                    }
                    catch (ArgumentException ex)
                    {
                        return (object)new { error = ex.Message };
                    }

                    return (object)await estimator.EstimateAsync(caller, query, McpCallerContext.CallToken).ConfigureAwait(false);
                });
        }

        #endregion
    }
}
