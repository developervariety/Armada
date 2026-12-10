namespace Armada.Server.Routes
{
    using System;
    using System.Globalization;
    using System.Threading.Tasks;
    using WatsonWebserver;
    using WatsonWebserver.Core;
    using WatsonWebserver.Core.OpenApi;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Core.Services.Interfaces;

    /// <summary>
    /// Read-only reliability reports: the model scorecard and the pipeline metrics. Both read the production
    /// projection (attempt provenance joined with missions, evaluation missions excluded) and change nothing.
    /// </summary>
    public sealed class ReliabilityRoutes
    {
        #region Public-Members

        /// <summary>Route of the model reliability scorecard.</summary>
        public const string ModelsPath = "/api/v1/reliability/models";

        /// <summary>Route of the pipeline reliability metrics.</summary>
        public const string PipelinesPath = "/api/v1/reliability/pipelines";

        #endregion

        #region Private-Members

        private readonly ModelReliabilityScorecardService _Scorecard;
        private readonly PipelineReliabilityService _Pipelines;

        #endregion

        #region Constructors-and-Factories

        /// <summary>
        /// Instantiate.
        /// </summary>
        /// <param name="scorecard">Model scorecard service.</param>
        /// <param name="pipelines">Pipeline reliability service.</param>
        /// <exception cref="ArgumentNullException">Thrown when an argument is null.</exception>
        public ReliabilityRoutes(ModelReliabilityScorecardService scorecard, PipelineReliabilityService pipelines)
        {
            _Scorecard = scorecard ?? throw new ArgumentNullException(nameof(scorecard));
            _Pipelines = pipelines ?? throw new ArgumentNullException(nameof(pipelines));
        }

        #endregion

        #region Public-Methods

        /// <summary>
        /// Register the routes.
        /// </summary>
        /// <param name="app">Web server.</param>
        /// <param name="authenticate">Authentication delegate.</param>
        /// <param name="authz">Authorization service.</param>
        public void Register(Webserver app, Func<HttpContextBase, Task<AuthContext>> authenticate, IAuthorizationService authz)
        {
            if (app == null) throw new ArgumentNullException(nameof(app));
            if (authenticate == null) throw new ArgumentNullException(nameof(authenticate));
            if (authz == null) throw new ArgumentNullException(nameof(authz));

            app.Get(ModelsPath, async (ApiRequest req) =>
            {
                AuthContext ctx = await authenticate(req.Http).ConfigureAwait(false);
                if (!authz.IsAuthorized(ctx, "GET", ModelsPath)) return (object)RouteAuthRefusal.Refuse(req, ctx);
                return await ExecuteAsync(req, async query => (object)await _Scorecard.BuildAsync(ctx, query, req.Http.Token).ConfigureAwait(false)).ConfigureAwait(false);
            },
            api => Describe(api, "Model reliability scorecard",
                "Read-only reliability of each model string over production attempts: attempt outcomes with a 95% Wilson lower bound, durations, mission outcomes, repairs, escalations, review denials, top reason codes and a per-persona split. Evaluation missions (battery and probe work) are excluded and only counted.")
                .WithResponse(200, OpenApiJson.For<ModelReliabilityScorecard>("Scorecard")));

            app.Get(PipelinesPath, async (ApiRequest req) =>
            {
                AuthContext ctx = await authenticate(req.Http).ConfigureAwait(false);
                if (!authz.IsAuthorized(ctx, "GET", PipelinesPath)) return (object)RouteAuthRefusal.Refuse(req, ctx);
                return await ExecuteAsync(req, async query => (object)await _Pipelines.BuildAsync(ctx, query, req.Http.Token).ConfigureAwait(false)).ConfigureAwait(false);
            },
            api => Describe(api, "Pipeline reliability metrics",
                "Read-only metrics by pipeline shape (the personas of a voyage's missions in stage order) and by stage persona: attempt durations, repairs, escalations, review denials and mission outcomes. Evaluation missions are excluded and only counted.")
                .WithResponse(200, OpenApiJson.For<PipelineReliabilityReport>("Report")));
        }

        /// <summary>
        /// Read the report query from a request's query string.
        /// </summary>
        /// <param name="req">Request.</param>
        /// <returns>The query.</returns>
        /// <exception cref="ArgumentException">Thrown for a malformed time or limit.</exception>
        public static ReliabilityQuery ReadQuery(ApiRequest req)
        {
            if (req == null) throw new ArgumentNullException(nameof(req));
            ReliabilityQuery query = new ReliabilityQuery
            {
                FromUtc = ParseTime(QueryValueReader.Read(req, "fromUtc"), "fromUtc"),
                ToUtc = ParseTime(QueryValueReader.Read(req, "toUtc"), "toUtc"),
                TenantId = QueryValueReader.Read(req, "tenantId"),
                Model = QueryValueReader.Read(req, "model"),
                Persona = QueryValueReader.Read(req, "persona")
            };
            string? limit = QueryValueReader.Read(req, "limit");
            if (!String.IsNullOrWhiteSpace(limit))
            {
                if (!Int32.TryParse(limit, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
                    throw new ArgumentException("limit must be a whole number.");
                query.Limit = parsed;
            }

            return query;
        }

        /// <summary>
        /// Parse an optional UTC time.
        /// </summary>
        /// <param name="value">Text, or null.</param>
        /// <param name="name">Parameter name for the error.</param>
        /// <returns>The time, or null when absent.</returns>
        /// <exception cref="ArgumentException">Thrown when the text is not a time.</exception>
        public static DateTime? ParseTime(string? value, string name)
        {
            if (String.IsNullOrWhiteSpace(value)) return null;
            if (!DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out DateTime parsed))
                throw new ArgumentException(name + " must be an ISO 8601 time.");
            return DateTime.SpecifyKind(parsed, DateTimeKind.Utc);
        }

        #endregion

        #region Private-Methods

        private static async Task<object> ExecuteAsync(ApiRequest req, Func<ReliabilityQuery, Task<object>> build)
        {
            try
            {
                return await build(ReadQuery(req)).ConfigureAwait(false);
            }
            catch (UnauthorizedAccessException ex)
            {
                req.Http.Response.StatusCode = 403;
                return new ApiErrorResponse { Error = ApiResultEnum.Forbidden, Message = ex.Message };
            }
            catch (ArgumentException ex)
            {
                req.Http.Response.StatusCode = 400;
                return new ApiErrorResponse { Error = ApiResultEnum.BadRequest, Message = ex.Message };
            }
        }

        private static OpenApiRouteMetadata Describe(OpenApiRouteMetadata api, string summary, string description)
        {
            return api
                .WithTag("Reliability")
                .WithSummary(summary)
                .WithDescription(description)
                .WithParameter(OpenApiParameterMetadata.Query("fromUtc", "Window start, ISO 8601 (default 30 days before toUtc)", false))
                .WithParameter(OpenApiParameterMetadata.Query("toUtc", "Window end, ISO 8601 (default now); at most 180 days after fromUtc", false))
                .WithParameter(OpenApiParameterMetadata.Query("tenantId", "Tenant to report (global administrator only; a tenant administrator always reports their own tenant)", false))
                .WithParameter(OpenApiParameterMetadata.Query("model", "Only attempts whose model contains this text", false))
                .WithParameter(OpenApiParameterMetadata.Query("persona", "Only attempts of this persona", false))
                .WithParameter(OpenApiParameterMetadata.Query("limit", "Most attempt rows to read (1 to 50000)", false))
                .WithResponse(400, OpenApiJson.For<ApiErrorResponse>("Invalid window or parameter"))
                .WithResponse(403, OpenApiJson.For<ApiErrorResponse>("Caller may not read the report"))
                .WithSecurity("ApiKey");
        }

        #endregion
    }
}
