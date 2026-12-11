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

    /// <summary>
    /// Read-only stage speed figures: the p50 and p95 of completed production stage durations per captain and persona,
    /// which captain routing uses as its last tie-break. Each route applies the caller's scope.
    /// </summary>
    public sealed class StageSpeedRoutes
    {
        #region Public-Members

        /// <summary>Route of the fleet stage speed report.</summary>
        public const string FleetPath = "/api/v1/stage-speed";

        /// <summary>Route of one captain's stage speed figures.</summary>
        public const string CaptainPath = "/api/v1/captains/{id}/stage-speed";

        #endregion

        #region Private-Members

        private readonly DatabaseDriver _Database;
        private readonly StageSpeedService _Speed;

        #endregion

        #region Constructors-and-Factories

        /// <summary>
        /// Instantiate.
        /// </summary>
        /// <param name="database">Database driver.</param>
        /// <param name="speed">Stage speed service.</param>
        /// <exception cref="ArgumentNullException">Thrown when an argument is null.</exception>
        public StageSpeedRoutes(DatabaseDriver database, StageSpeedService speed)
        {
            _Database = database ?? throw new ArgumentNullException(nameof(database));
            _Speed = speed ?? throw new ArgumentNullException(nameof(speed));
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

            app.Get(FleetPath, async (ApiRequest req) =>
            {
                AuthContext ctx = await authenticate(req.Http).ConfigureAwait(false);
                if (!authz.IsAuthorized(ctx, "GET", FleetPath)) return (object)RouteAuthRefusal.Refuse(req, ctx);
                return await ExecuteAsync(req, () => _Speed.BuildAsync(ctx, QueryValueReader.Read(req, "persona"),
                    QueryValueReader.Read(req, "captainId"), req.Http.Token)).ConfigureAwait(false);
            },
            api => api
                .WithTag("Stage Speed")
                .WithSummary("Stage speed figures")
                .WithDescription("Read-only p50 and p95 of completed production stage durations per captain and persona over the "
                    + "most recent observation window. Captain routing uses the median as its last tie-break (or, with the Fastest "
                    + "strategy, as the first key inside a tier); it never removes a captain. Evaluation missions and attempts of "
                    + "deleted missions are excluded. A global administrator sees every captain; other callers see their own.")
                .WithParameter(OpenApiParameterMetadata.Query("persona", "Only entries of this persona", false))
                .WithParameter(OpenApiParameterMetadata.Query("captainId", "Only entries of this captain", false))
                .WithResponse(200, OpenApiJson.For<StageSpeedReport>("Report"))
                .WithResponse(403, OpenApiJson.For<ApiErrorResponse>("Caller may not read the report"))
                .WithSecurity("ApiKey"));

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

                return await ExecuteAsync(req, () => _Speed.BuildAsync(ctx, QueryValueReader.Read(req, "persona"), captain.Id, req.Http.Token)).ConfigureAwait(false);
            },
            api => api
                .WithTag("Stage Speed")
                .WithSummary("Captain stage speed figures")
                .WithDescription("Read-only p50 and p95 of one captain's completed production stage durations per persona.")
                .WithParameter(OpenApiParameterMetadata.Path("id", "Captain ID (cpt_ prefix)"))
                .WithParameter(OpenApiParameterMetadata.Query("persona", "Only entries of this persona", false))
                .WithResponse(200, OpenApiJson.For<StageSpeedReport>("Report"))
                .WithResponse(404, OpenApiJson.For<ApiErrorResponse>("Captain not found"))
                .WithSecurity("ApiKey"));
        }

        #endregion

        #region Private-Methods

        private static async Task<object> ExecuteAsync(ApiRequest req, Func<Task<StageSpeedReport>> build)
        {
            try
            {
                return await build().ConfigureAwait(false);
            }
            catch (UnauthorizedAccessException ex)
            {
                req.Http.Response.StatusCode = 403;
                return new ApiErrorResponse { Error = ApiResultEnum.Forbidden, Message = ex.Message };
            }
        }

        #endregion
    }
}
