namespace Armada.Server.Routes
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using WatsonWebserver;
    using WatsonWebserver.Core;
    using WatsonWebserver.Core.OpenApi;
    using Armada.Core.Database;
    using Armada.Core.Models;
    using Armada.Core.Services.Interfaces;
    using Armada.Core.Services.Pricing;

    /// <summary>
    /// REST routes for the optional Weathertop API-equivalent usage cost. Pricing is off by default
    /// (<c>Weathertop.Enabled</c> false): the status route then reports Disabled and the estimate route returns null costs.
    /// While on, costs are computed locally from Weathertop's public rate cards; no usage is ever sent out. Every cost is
    /// labelled as an API-equivalent estimate, never as subscription billing.
    /// <list type="bullet">
    /// <item><c>GET /api/v1/usage/pricing</c>: catalog status. Same permission as reading token usage.</item>
    /// <item><c>GET /api/v1/usage/pricing/estimate</c>: API-equivalent cost of the caller's token usage in a window.
    /// Same permission and the same tenant and user scope as reading token usage.</item>
    /// <item><c>POST /api/v1/usage/pricing/refresh</c>: refresh the rate cards now. Settings write permission
    /// (administrator).</item>
    /// </list>
    /// </summary>
    public class WeathertopRoutes
    {
        #region Public-Members

        /// <summary>
        /// Status route.
        /// </summary>
        public const string StatusPath = "/api/v1/usage/pricing";

        /// <summary>
        /// Estimate route.
        /// </summary>
        public const string EstimatePath = "/api/v1/usage/pricing/estimate";

        /// <summary>
        /// Refresh route.
        /// </summary>
        public const string RefreshPath = "/api/v1/usage/pricing/refresh";

        /// <summary>
        /// Longest estimate window, in days.
        /// </summary>
        public const int MaximumWindowDays = 93;

        /// <summary>
        /// Default estimate window, in hours.
        /// </summary>
        public const int DefaultWindowHours = 24;

        #endregion

        #region Private-Members

        private readonly WeathertopPricingService _Pricing;
        private readonly DatabaseDriver _Database;

        #endregion

        #region Constructors-and-Factories

        /// <summary>
        /// Instantiate.
        /// </summary>
        /// <param name="pricing">Weathertop pricing service.</param>
        /// <param name="database">Database driver for token-usage records.</param>
        /// <exception cref="ArgumentNullException">An argument is null.</exception>
        public WeathertopRoutes(WeathertopPricingService pricing, DatabaseDriver database)
        {
            _Pricing = pricing ?? throw new ArgumentNullException(nameof(pricing));
            _Database = database ?? throw new ArgumentNullException(nameof(database));
        }

        #endregion

        #region Public-Methods

        /// <summary>
        /// True when the caller may read pricing status and estimates: the same permission as the token-usage summary.
        /// </summary>
        /// <param name="ctx">Caller.</param>
        /// <param name="authz">Authorization service.</param>
        /// <returns>True when permitted.</returns>
        public static bool IsPermittedToRead(AuthContext? ctx, IAuthorizationService? authz)
        {
            if (ctx == null || authz == null || !ctx.IsAuthenticated) return false;
            return authz.IsAuthorized(ctx, "GET", "/api/v1/token-usage/summary");
        }

        /// <summary>
        /// True when the caller may refresh the rate cards: the same permission as writing settings.
        /// </summary>
        /// <param name="ctx">Caller.</param>
        /// <param name="authz">Authorization service.</param>
        /// <returns>True when permitted.</returns>
        public static bool IsPermittedToRefresh(AuthContext? ctx, IAuthorizationService? authz)
        {
            if (ctx == null || authz == null || !ctx.IsAuthenticated) return false;
            return authz.IsAuthorized(ctx, "PUT", "/api/v1/settings");
        }

        /// <summary>
        /// Limit a token-usage query to the caller: a tenant administrator sees the tenant, any other non-administrator
        /// sees only their own usage.
        /// </summary>
        /// <param name="ctx">Caller.</param>
        /// <param name="query">Query to scope.</param>
        /// <exception cref="ArgumentNullException">An argument is null.</exception>
        public static void ApplyScope(AuthContext ctx, TokenUsageQuery query)
        {
            if (ctx == null) throw new ArgumentNullException(nameof(ctx));
            if (query == null) throw new ArgumentNullException(nameof(query));
            if (ctx.IsAdmin) return;
            query.TenantId = ctx.TenantId;
            if (!ctx.IsTenantAdmin) query.UserId = ctx.UserId;
        }

        /// <summary>
        /// Build an estimate query from request values. The window defaults to the last <see cref="DefaultWindowHours"/>
        /// hours and may not exceed <see cref="MaximumWindowDays"/> days.
        /// </summary>
        /// <param name="fromUtc">Window start text, or null.</param>
        /// <param name="toUtc">Window end text, or null.</param>
        /// <param name="model">Model filter, or null.</param>
        /// <param name="runtime">Runtime filter, or null.</param>
        /// <param name="vesselId">Vessel filter, or null.</param>
        /// <param name="captainId">Captain filter, or null.</param>
        /// <param name="nowUtc">Current time.</param>
        /// <returns>The query.</returns>
        /// <exception cref="ArgumentException">The window is invalid or too long.</exception>
        public static TokenUsageQuery BuildQuery(string? fromUtc, string? toUtc, string? model, string? runtime, string? vesselId, string? captainId, DateTime nowUtc)
        {
            DateTime to = ParseUtc(toUtc, "toUtc") ?? nowUtc;
            DateTime from = ParseUtc(fromUtc, "fromUtc") ?? to.AddHours(-DefaultWindowHours);
            if (from > to) throw new ArgumentException("fromUtc must not be after toUtc.");
            if (to - from > TimeSpan.FromDays(MaximumWindowDays)) throw new ArgumentException("The estimate window may not exceed " + MaximumWindowDays + " days.");

            TokenUsageQuery query = new TokenUsageQuery();
            query.FromUtc = from;
            query.ToUtc = to;
            query.Model = Blank(model);
            query.Runtime = Blank(runtime);
            query.VesselId = Blank(vesselId);
            query.CaptainId = Blank(captainId);
            return query;
        }

        /// <summary>
        /// Estimate the API-equivalent cost of the caller's token usage for a query. The query is scoped to the caller first.
        /// </summary>
        /// <param name="ctx">Caller.</param>
        /// <param name="query">Window and filters.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The estimate; every cost is null while pricing is disabled.</returns>
        /// <exception cref="ArgumentNullException">An argument is null.</exception>
        public async Task<UsageCostEstimateResult> EstimateAsync(AuthContext ctx, TokenUsageQuery query, CancellationToken token = default)
        {
            if (ctx == null) throw new ArgumentNullException(nameof(ctx));
            if (query == null) throw new ArgumentNullException(nameof(query));
            ApplyScope(ctx, query);
            return await EstimateQueryAsync(query, token).ConfigureAwait(false);
        }

        /// <summary>
        /// Estimate the API-equivalent cost of the token usage a query selects, without caller scoping. Callers outside
        /// this class must admit only callers allowed to read all usage (the token_usage_summary caller class). While
        /// pricing is disabled no record is read and every cost is null.
        /// </summary>
        /// <param name="query">Window and filters.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The estimate.</returns>
        /// <exception cref="ArgumentNullException">The query is null.</exception>
        public async Task<UsageCostEstimateResult> EstimateQueryAsync(TokenUsageQuery query, CancellationToken token = default)
        {
            if (query == null) throw new ArgumentNullException(nameof(query));
            if (!_Pricing.Enabled) return _Pricing.BuildEstimate(new List<TokenUsageRecord>(), query.FromUtc, query.ToUtc);

            List<TokenUsageRecord> records = await _Database.TokenUsage.EnumerateForSummaryAsync(query, token).ConfigureAwait(false);
            await _Pricing.PrepareAsync(records, token).ConfigureAwait(false);
            return _Pricing.BuildEstimate(records, query.FromUtc, query.ToUtc);
        }

        /// <summary>
        /// Register the routes.
        /// </summary>
        /// <param name="app">Web server.</param>
        /// <param name="authenticate">Authentication delegate.</param>
        /// <param name="authz">Authorization service.</param>
        public void Register(
            Webserver app,
            Func<HttpContextBase, Task<AuthContext>> authenticate,
            IAuthorizationService authz)
        {
            if (app == null) throw new ArgumentNullException(nameof(app));
            if (authenticate == null) throw new ArgumentNullException(nameof(authenticate));
            if (authz == null) throw new ArgumentNullException(nameof(authz));

            app.Get(StatusPath, async (ApiRequest req) =>
            {
                AuthContext ctx = await authenticate(req.Http).ConfigureAwait(false);
                if (!IsPermittedToRead(ctx, authz)) return RouteAuthRefusal.Refuse(req, ctx);
                return _Pricing.Status();
            },
            api => api
                .WithTag("TokenUsage")
                .WithSummary("Weathertop pricing status")
                .WithDescription("Status of the optional Weathertop rate catalog behind API-equivalent usage cost estimates. Off by default (State Disabled). Costs are estimates at public pay-as-you-go API rates, never subscription billing.")
                .WithResponse(200, OpenApiJson.For<UsagePricingStatus>("Pricing status"))
                .WithSecurity("ApiKey"));

            app.Get(EstimatePath, async (ApiRequest req) =>
            {
                AuthContext ctx = await authenticate(req.Http).ConfigureAwait(false);
                if (!IsPermittedToRead(ctx, authz)) return RouteAuthRefusal.Refuse(req, ctx);
                TokenUsageQuery query;
                try
                {
                    query = BuildQuery(
                        QueryValueReader.Read(req, "fromUtc"),
                        QueryValueReader.Read(req, "toUtc"),
                        QueryValueReader.Read(req, "model"),
                        QueryValueReader.Read(req, "runtime"),
                        QueryValueReader.Read(req, "vesselId"),
                        QueryValueReader.Read(req, "captainId"),
                        DateTime.UtcNow);
                }
                catch (ArgumentException ex)
                {
                    return RequestErrorResponse.BadRequest(req, ex);
                }

                return await EstimateAsync(ctx, query).ConfigureAwait(false);
            },
            api => api
                .WithTag("TokenUsage")
                .WithSummary("API-equivalent cost estimate of token usage")
                .WithDescription("Prices the caller's token usage in a window locally from Weathertop public rate cards: what the same tokens would cost at public pay-as-you-go API rates. It is never the amount a subscription account was billed. All costs are null while Weathertop pricing is disabled (the default). No usage is sent to Weathertop.")
                .WithParameter(OpenApiParameterMetadata.Query("fromUtc", "UTC window start (default toUtc minus 24 hours)", false))
                .WithParameter(OpenApiParameterMetadata.Query("toUtc", "UTC window end (default now); the window may not exceed 93 days", false))
                .WithParameter(OpenApiParameterMetadata.Query("model", "Optional model filter", false))
                .WithParameter(OpenApiParameterMetadata.Query("runtime", "Optional runtime filter", false))
                .WithParameter(OpenApiParameterMetadata.Query("vesselId", "Optional vessel filter", false))
                .WithParameter(OpenApiParameterMetadata.Query("captainId", "Optional captain filter", false))
                .WithResponse(200, OpenApiJson.For<UsageCostEstimateResult>("API-equivalent cost estimate"))
                .WithSecurity("ApiKey"));

            app.Post(RefreshPath, async (ApiRequest req) =>
            {
                AuthContext ctx = await authenticate(req.Http).ConfigureAwait(false);
                if (!IsPermittedToRefresh(ctx, authz)) return RouteAuthRefusal.Refuse(req, ctx);
                return await _Pricing.RefreshNowAsync().ConfigureAwait(false);
            },
            api => api
                .WithTag("TokenUsage")
                .WithSummary("Refresh Weathertop rate cards now")
                .WithDescription("Fetches the public Weathertop rate list now (GET only) and returns the pricing status. Does nothing while Weathertop pricing is disabled. Requires settings write permission.")
                .WithResponse(200, OpenApiJson.For<UsagePricingStatus>("Pricing status"))
                .WithSecurity("ApiKey"));
        }

        #endregion

        #region Private-Methods

        private static DateTime? ParseUtc(string? text, string field)
        {
            if (String.IsNullOrWhiteSpace(text)) return null;
            if (!DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out DateTime parsed))
                throw new ArgumentException(field + " is not a valid UTC timestamp.");
            return DateTime.SpecifyKind(parsed, DateTimeKind.Utc);
        }

        private static string? Blank(string? value)
        {
            return String.IsNullOrWhiteSpace(value) ? null : value.Trim();
        }

        #endregion
    }
}
