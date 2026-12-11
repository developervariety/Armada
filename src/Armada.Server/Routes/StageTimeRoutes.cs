namespace Armada.Server.Routes
{
    using System;
    using System.Threading.Tasks;
    using WatsonWebserver;
    using WatsonWebserver.Core;
    using WatsonWebserver.Core.OpenApi;
    using Armada.Core.Database;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Core.Services.Interfaces;
    using Armada.Core.Settings;

    /// <summary>
    /// Read-only first-response figures per captain and per model endpoint: the recent window of time from process
    /// start to first output, the timeouts in that window, and the timeout the record sets. The figures are kept in
    /// memory by the stage time sweep. Each route reads its record with the caller's scope first.
    /// </summary>
    public sealed class StageTimeRoutes
    {
        #region Public-Members

        /// <summary>Route of a captain's first-response figures.</summary>
        public const string CaptainPath = "/api/v1/captains/{id}/first-response";

        /// <summary>Route of a model endpoint's first-response figures.</summary>
        public const string EndpointPath = "/api/v1/model-endpoints/{id}/first-response";

        #endregion

        #region Private-Members

        private readonly DatabaseDriver _Database;
        private readonly ModelEndpointService _Endpoints;
        private readonly ArmadaSettings _Settings;

        #endregion

        #region Constructors-and-Factories

        /// <summary>
        /// Instantiate.
        /// </summary>
        /// <param name="database">Database driver.</param>
        /// <param name="endpoints">Model endpoint service, which applies the caller's scope.</param>
        /// <param name="settings">Server settings.</param>
        /// <exception cref="ArgumentNullException">Thrown when an argument is null.</exception>
        public StageTimeRoutes(DatabaseDriver database, ModelEndpointService endpoints, ArmadaSettings settings)
        {
            _Database = database ?? throw new ArgumentNullException(nameof(database));
            _Endpoints = endpoints ?? throw new ArgumentNullException(nameof(endpoints));
            _Settings = settings ?? throw new ArgumentNullException(nameof(settings));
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

            app.Get(CaptainPath, async (ApiRequest req) =>
            {
                AuthContext ctx = await authenticate(req.Http).ConfigureAwait(false);
                if (!authz.IsAuthorized(ctx, req.Http.Request.Method.ToString(), req.Http.Request.Url.RawWithoutQuery))
                    return (object)RouteAuthRefusal.Refuse(req, ctx);
                string id = req.Parameters["id"];
                Captain? captain = ctx.IsAdmin
                    ? await _Database.Captains.ReadAsync(id).ConfigureAwait(false)
                    : ctx.IsTenantAdmin
                        ? await _Database.Captains.ReadAsync(ctx.TenantId!, id).ConfigureAwait(false)
                        : await _Database.Captains.ReadAsync(ctx.TenantId!, ctx.UserId!, id).ConfigureAwait(false);
                if (captain == null)
                {
                    req.Http.Response.StatusCode = 404;
                    return new ApiErrorResponse { Error = ApiResultEnum.NotFound, Message = "Captain not found" };
                }

                FirstResponseSummary summary = StageTimeObservations.SummarizeCaptain(captain.Id);
                summary.ConfiguredTimeoutMs = captain.FirstResponseTimeoutMs;
                summary.ServerTimeoutMs = _Settings.StageTime.FirstResponseTimeoutMs;
                return (object)summary;
            },
            api => Describe(api, "Captain first-response figures", "Captain ID (cpt_ prefix)", "Captain not found"));

            app.Get(EndpointPath, async (ApiRequest req) =>
            {
                AuthContext ctx = await authenticate(req.Http).ConfigureAwait(false);
                if (!authz.IsAuthorized(ctx, req.Http.Request.Method.ToString(), req.Http.Request.Url.RawWithoutQuery))
                    return (object)RouteAuthRefusal.Refuse(req, ctx);
                ModelEndpoint? endpoint;
                try
                {
                    endpoint = await _Endpoints.ReadAsync(ctx, req.Parameters["id"], req.Http.Token).ConfigureAwait(false);
                }
                catch (UnauthorizedAccessException ex)
                {
                    req.Http.Response.StatusCode = 403;
                    return new ApiErrorResponse { Error = ApiResultEnum.Forbidden, Message = ex.Message };
                }

                if (endpoint == null)
                {
                    req.Http.Response.StatusCode = 404;
                    return new ApiErrorResponse { Error = ApiResultEnum.NotFound, Message = "Model endpoint not found" };
                }

                FirstResponseSummary summary = StageTimeObservations.SummarizeEndpoint(endpoint.Id);
                summary.ConfiguredTimeoutMs = endpoint.FirstResponseTimeoutMs;
                summary.ServerTimeoutMs = _Settings.StageTime.FirstResponseTimeoutMs;
                return (object)summary;
            },
            api => Describe(api, "Model endpoint first-response figures", "Model endpoint ID", "Model endpoint not found"));
        }

        #endregion

        #region Private-Methods

        private static OpenApiRouteMetadata Describe(OpenApiRouteMetadata api, string summary, string idDescription, string notFound)
        {
            return api
                .WithTag("Stage Time")
                .WithSummary(summary)
                .WithDescription("Read-only time from process start to first output over the recent window, with p50, p95, the "
                    + "timeouts in the window and the configured first-response timeout. The figures are kept in memory and start "
                    + "empty when the admiral restarts.")
                .WithParameter(OpenApiParameterMetadata.Path("id", idDescription))
                .WithResponse(200, OpenApiJson.For<FirstResponseSummary>("First-response figures"))
                .WithResponse(404, OpenApiJson.For<ApiErrorResponse>(notFound))
                .WithSecurity("ApiKey");
        }

        #endregion
    }
}
