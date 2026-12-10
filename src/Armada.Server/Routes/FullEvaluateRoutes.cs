namespace Armada.Server.Routes
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Text.Json;
    using System.Threading.Tasks;
    using WatsonWebserver;
    using WatsonWebserver.Core;
    using WatsonWebserver.Core.OpenApi;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Core.Services.Interfaces;

    /// <summary>
    /// Global-administrator routes of Full Evaluate: start an evaluation (quick probes, then a battery run) and read
    /// the evaluation history. Starting one spends the captain's tokens, so it exists only here and not as an MCP tool.
    /// </summary>
    public sealed class FullEvaluateRoutes
    {
        #region Public-Members

        /// <summary>Route of the evaluation collection.</summary>
        public const string CollectionPath = "/api/v1/evaluations/full";

        /// <summary>Route template of one evaluation.</summary>
        public const string ItemPath = "/api/v1/evaluations/full/{id}";

        /// <summary>Default list size.</summary>
        public const int DefaultLimit = 25;

        #endregion

        #region Private-Members

        private readonly FullEvaluateService _Service;
        private readonly JsonSerializerOptions _JsonOptions;

        #endregion

        #region Constructors-and-Factories

        /// <summary>
        /// Instantiate.
        /// </summary>
        /// <param name="service">Full Evaluate service.</param>
        /// <param name="jsonOptions">Application JSON options.</param>
        /// <exception cref="ArgumentNullException">Thrown when an argument is null.</exception>
        public FullEvaluateRoutes(FullEvaluateService service, JsonSerializerOptions jsonOptions)
        {
            _Service = service ?? throw new ArgumentNullException(nameof(service));
            _JsonOptions = jsonOptions ?? throw new ArgumentNullException(nameof(jsonOptions));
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

            app.Post(CollectionPath, async (ApiRequest req) =>
            {
                AuthContext ctx = await authenticate(req.Http).ConfigureAwait(false);
                if (!authz.IsAuthorized(ctx, "POST", CollectionPath)) return (object)RouteAuthRefusal.Refuse(req, ctx);
                FullEvaluationRequest? request;
                try
                {
                    request = JsonSerializer.Deserialize<FullEvaluationRequest>(req.Http.Request.DataAsString ?? String.Empty, _JsonOptions);
                }
                catch (JsonException ex)
                {
                    req.Http.Response.StatusCode = 400;
                    return (object)new ApiErrorResponse { Error = ApiResultEnum.BadRequest, Message = "Invalid Full Evaluate request: " + ex.Message };
                }

                if (request == null)
                {
                    req.Http.Response.StatusCode = 400;
                    return (object)new ApiErrorResponse { Error = ApiResultEnum.BadRequest, Message = "A request body is required." };
                }

                try
                {
                    FullEvaluation evaluation = await _Service.StartAsync(ctx, request, req.Http.Token).ConfigureAwait(false);
                    req.Http.Response.StatusCode = 202;
                    return (object)evaluation;
                }
                catch (UnauthorizedAccessException ex)
                {
                    return (object)Forbidden(req, ex);
                }
                catch (ArgumentException ex)
                {
                    req.Http.Response.StatusCode = 400;
                    return (object)new ApiErrorResponse { Error = ApiResultEnum.BadRequest, Message = ex.Message };
                }
                catch (InvalidOperationException ex)
                {
                    req.Http.Response.StatusCode = 409;
                    return (object)new ApiErrorResponse { Error = ApiResultEnum.Conflict, Message = ex.Message };
                }
            },
            api => api
                .WithTag("Evaluations")
                .WithSummary("Start a Full Evaluate run")
                .WithDescription("Global administrators only. Probes the captain's model probeCount times (1 to 5, default 1), then starts one battery run of packId against the captain (optionally under pipeline with captainOverrides, as for POST /api/v1/battery/runs) and waits for it. When every probe fails the battery run is skipped. The verdict (Healthy, Degraded, Unreachable, Inconclusive) and the narrative are built only from the probe and grade counts. Returns the running evaluation (202). The battery run spends the captain's tokens; there is no MCP tool for this.")
                .WithRequestBody(OpenApiJson.BodyFor<FullEvaluationRequest>("Full Evaluate request", true))
                .WithResponse(202, OpenApiJson.For<FullEvaluation>("Running evaluation"))
                .WithResponse(400, OpenApiJson.For<ApiErrorResponse>("Invalid request"))
                .WithResponse(403, OpenApiJson.For<ApiErrorResponse>("Caller is not a global administrator"))
                .WithResponse(409, OpenApiJson.For<ApiErrorResponse>("The captain already has an evaluation running"))
                .WithSecurity("ApiKey"));

            app.Get(CollectionPath, async (ApiRequest req) =>
            {
                AuthContext ctx = await authenticate(req.Http).ConfigureAwait(false);
                if (!authz.IsAuthorized(ctx, "GET", CollectionPath)) return (object)RouteAuthRefusal.Refuse(req, ctx);
                int limit = DefaultLimit;
                string? rawLimit = QueryValueReader.Read(req, "limit");
                if (!String.IsNullOrWhiteSpace(rawLimit) && !Int32.TryParse(rawLimit, NumberStyles.Integer, CultureInfo.InvariantCulture, out limit))
                {
                    req.Http.Response.StatusCode = 400;
                    return (object)new ApiErrorResponse { Error = ApiResultEnum.BadRequest, Message = "limit must be an integer." };
                }

                try
                {
                    List<FullEvaluation> items = await _Service.ListAsync(ctx, QueryValueReader.Read(req, "captainId"), limit, req.Http.Token).ConfigureAwait(false);
                    return (object)items;
                }
                catch (UnauthorizedAccessException ex)
                {
                    return (object)Forbidden(req, ex);
                }
            },
            api => api
                .WithTag("Evaluations")
                .WithSummary("List Full Evaluate runs")
                .WithDescription("Global administrators only. Lists Full Evaluate runs newest first, optionally for one captain. An evaluation that was running when the Admiral stopped is listed as Interrupted. limit is 1 to " + FullEvaluateService.MaximumListLimit + ", default " + DefaultLimit + ".")
                .WithParameter(OpenApiParameterMetadata.Query("captainId", "Only this captain's evaluations", false))
                .WithParameter(OpenApiParameterMetadata.Query("limit", "Most evaluations to return", false))
                .WithResponse(200, OpenApiJson.For<List<FullEvaluation>>("Evaluations"))
                .WithResponse(403, OpenApiJson.For<ApiErrorResponse>("Caller is not a global administrator"))
                .WithSecurity("ApiKey"));

            app.Get(ItemPath, async (ApiRequest req) =>
            {
                AuthContext ctx = await authenticate(req.Http).ConfigureAwait(false);
                if (!authz.IsAuthorized(ctx, "GET", req.Http.Request.Url.RawWithoutQuery)) return (object)RouteAuthRefusal.Refuse(req, ctx);
                try
                {
                    FullEvaluation? evaluation = await _Service.GetAsync(ctx, req.Parameters["id"] ?? String.Empty, req.Http.Token).ConfigureAwait(false);
                    if (evaluation == null)
                    {
                        req.Http.Response.StatusCode = 404;
                        return (object)new ApiErrorResponse { Error = ApiResultEnum.NotFound, Message = "Evaluation not found" };
                    }

                    return (object)evaluation;
                }
                catch (UnauthorizedAccessException ex)
                {
                    return (object)Forbidden(req, ex);
                }
            },
            api => api
                .WithTag("Evaluations")
                .WithSummary("Get a Full Evaluate run")
                .WithDescription("Global administrators only. Returns one Full Evaluate run with its probe results, battery counts, verdict and narrative.")
                .WithResponse(200, OpenApiJson.For<FullEvaluation>("Evaluation"))
                .WithResponse(403, OpenApiJson.For<ApiErrorResponse>("Caller is not a global administrator"))
                .WithResponse(404, OpenApiJson.For<ApiErrorResponse>("Evaluation not found"))
                .WithSecurity("ApiKey"));
        }

        #endregion

        #region Private-Methods

        private static ApiErrorResponse Forbidden(ApiRequest req, UnauthorizedAccessException ex)
        {
            req.Http.Response.StatusCode = 403;
            return new ApiErrorResponse { Error = ApiResultEnum.Forbidden, Message = ex.Message };
        }

        #endregion
    }
}
