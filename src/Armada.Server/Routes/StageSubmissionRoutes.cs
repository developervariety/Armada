namespace Armada.Server.Routes
{
    using System;
    using System.Threading.Tasks;
    using WatsonWebserver;
    using WatsonWebserver.Core;
    using WatsonWebserver.Core.OpenApi;
    using Armada.Core.Database;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Core.Services.Interfaces;

    /// <summary>
    /// REST route <c>GET /api/v1/missions/{id}/submissions</c>: the typed plan, verdict and result submissions of one
    /// mission, newest first. It reads through <see cref="StageSubmissionReader"/>, the same rule the MCP read tool
    /// <c>get_mission_submissions</c> uses, so a caller reads only missions in its tenant and user scope and a mission
    /// credential reads only its own mission.
    /// </summary>
    public class StageSubmissionRoutes
    {
        #region Public-Members

        /// <summary>
        /// Route template of the submissions resource.
        /// </summary>
        public const string RouteTemplate = "/api/v1/missions/{id}/submissions";

        #endregion

        #region Private-Members

        private readonly DatabaseDriver _Database;

        #endregion

        #region Constructors-and-Factories

        /// <summary>
        /// Instantiate.
        /// </summary>
        /// <param name="database">Database driver.</param>
        public StageSubmissionRoutes(DatabaseDriver database)
        {
            _Database = database ?? throw new ArgumentNullException(nameof(database));
        }

        #endregion

        #region Public-Methods

        /// <summary>
        /// Register the submissions route.
        /// </summary>
        /// <param name="app">Webserver.</param>
        /// <param name="authenticate">Authentication middleware.</param>
        /// <param name="authz">Authorization service.</param>
        public void Register(
            Webserver app,
            Func<HttpContextBase, Task<AuthContext>> authenticate,
            IAuthorizationService authz)
        {
            if (app == null) throw new ArgumentNullException(nameof(app));
            if (authenticate == null) throw new ArgumentNullException(nameof(authenticate));
            if (authz == null) throw new ArgumentNullException(nameof(authz));

            app.Get(RouteTemplate, async (ApiRequest req) =>
            {
                AuthContext ctx = await authenticate(req.Http).ConfigureAwait(false);
                if (!authz.IsAuthorized(ctx, req.Http.Request.Method.ToString(), req.Http.Request.Url.RawWithoutQuery))
                    return RouteAuthRefusal.Refuse(req, ctx);
                RouteRecordIdResult recordId = await RouteRecordId.ResolveAsync(req, ctx, _Database, "Mission").ConfigureAwait(false);
                if (recordId.Refusal != null) return recordId.Refusal;

                StageSubmissionReport? report = await StageSubmissionReader.ReadAsync(
                    _Database, ctx, recordId.Id, req.Http.Token).ConfigureAwait(false);
                if (report == null)
                {
                    req.Http.Response.StatusCode = 404;
                    return new ApiErrorResponse { Error = ApiResultEnum.NotFound, Message = "Mission not found" };
                }
                return (object)report;
            },
            api => api
                .WithTag("Missions")
                .WithSummary("List the typed stage submissions of a mission")
                .WithDescription("Lists the plan, verdict and result submissions a captain made for the mission through the typed submit tools, newest first, each with its validity and the validation errors of a refused payload. Reads only missions in the caller's scope; a mission credential reads only its own mission.")
                .WithParameter(OpenApiParameterMetadata.Path("id", "Mission ID (msn_ prefix)"))
                .WithResponse(200, OpenApiJson.For<StageSubmissionReport>("Mission submissions"))
                .WithResponse(404, OpenApiResponseMetadata.NotFound())
                .WithSecurity("ApiKey"));
        }

        #endregion
    }
}
