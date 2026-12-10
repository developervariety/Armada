namespace Armada.Server.Routes
{
    using System;
    using System.Threading.Tasks;
    using WatsonWebserver;
    using WatsonWebserver.Core;
    using WatsonWebserver.Core.OpenApi;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Core.Services.Interfaces;

    /// <summary>
    /// Read-only route that explains why a voyage has not finished: one blocker per unfinished stage.
    /// </summary>
    public sealed class VoyageBlockerRoutes
    {
        #region Public-Members

        /// <summary>Route template of the voyage blocker report.</summary>
        public const string Path = "/api/v1/voyages/{id}/blockers";

        #endregion

        #region Private-Members

        private readonly VoyageBlockerService _Service;

        #endregion

        #region Constructors-and-Factories

        /// <summary>
        /// Instantiate.
        /// </summary>
        /// <param name="service">Voyage blocker service.</param>
        /// <exception cref="ArgumentNullException">Thrown when service is null.</exception>
        public VoyageBlockerRoutes(VoyageBlockerService service)
        {
            _Service = service ?? throw new ArgumentNullException(nameof(service));
        }

        #endregion

        #region Public-Methods

        /// <summary>
        /// Register the route.
        /// </summary>
        /// <param name="app">Web server.</param>
        /// <param name="authenticate">Authentication delegate.</param>
        /// <param name="authz">Authorization service.</param>
        public void Register(Webserver app, Func<HttpContextBase, Task<AuthContext>> authenticate, IAuthorizationService authz)
        {
            if (app == null) throw new ArgumentNullException(nameof(app));
            if (authenticate == null) throw new ArgumentNullException(nameof(authenticate));
            if (authz == null) throw new ArgumentNullException(nameof(authz));

            app.Get(Path, async (ApiRequest req) =>
            {
                AuthContext ctx = await authenticate(req.Http).ConfigureAwait(false);
                if (!authz.IsAuthorized(ctx, "GET", req.Http.Request.Url.RawWithoutQuery)) return (object)RouteAuthRefusal.Refuse(req, ctx);
                VoyageBlockerReport? report = await _Service.GetAsync(ctx, req.Parameters["id"] ?? String.Empty, req.Http.Token).ConfigureAwait(false);
                if (report == null)
                {
                    req.Http.Response.StatusCode = 404;
                    return (object)new ApiErrorResponse { Error = ApiResultEnum.NotFound, Message = "Voyage not found" };
                }

                return (object)report;
            },
            api => api
                .WithTag("Voyages")
                .WithSummary("Explain what blocks a voyage")
                .WithDescription("Returns one blocker per unfinished stage (not Complete or Cancelled) of a voyage the caller can read: a typed reason, since when, the owner who must act, and the next action. It is built from operator holds, Check gates at the stage commit, stage dependencies, the dispatch and vessel holds, assignment waits and mission status. A finished voyage reports finished true and no blockers. Read-only.")
                .WithResponse(200, OpenApiJson.For<VoyageBlockerReport>("Blocker report"))
                .WithResponse(404, OpenApiJson.For<ApiErrorResponse>("Voyage not found"))
                .WithSecurity("ApiKey"));
        }

        #endregion
    }
}
