namespace Armada.Server.Routes
{
    using System;
    using System.Threading.Tasks;
    using WatsonWebserver;
    using WatsonWebserver.Core;
    using WatsonWebserver.Core.OpenApi;
    using Armada.Core.Models;
    using Armada.Core.Services.Interfaces;

    public sealed partial class FleetActionRoutes
    {
        /// <summary>Route of the built-in action catalog.</summary>
        public const string BuiltInCatalogPath = "/api/v1/fleet-actions/built-ins/catalog";

        /// <summary>Route template that installs one built-in action.</summary>
        public const string BuiltInInstallPath = "/api/v1/fleet-actions/built-ins/{key}/install";

        /// <summary>Route template that starts a follow-up of a report-only run.</summary>
        public const string FollowUpPath = "/api/v1/fleet-action-runs/{id}/follow-up";

        private void RegisterBuiltIns(Webserver app, Func<HttpContextBase, Task<AuthContext>> authenticate, IAuthorizationService authz)
        {
            app.Get(BuiltInCatalogPath, req => ExecuteAsync(req, authenticate, authz,
                async caller => (object)await _Service.ListBuiltInsAsync(caller).ConfigureAwait(false)),
                api => api.WithTag("Fleet Actions").WithSummary("List built-in mission actions")
                    .WithDescription("Lists the built-in prompt-only Mission actions. A report-only built-in starts its template with the line [report-only]; its runs dispatch Audit missions that commit nothing and keep each report on its target.")
                    .WithResponse(200, OpenApiJson.For<FleetActionBuiltIn[]>("Built-in actions")).WithSecurity("ApiKey"));
            app.Post(BuiltInInstallPath, req => ExecuteAsync(req, authenticate, authz,
                async caller => (object)await _Service.InstallBuiltInAsync(caller, req.Parameters["key"]).ConfigureAwait(false)),
                api => api.WithTag("Fleet Actions").WithSummary("Install a built-in mission action")
                    .WithDescription("Creates an action owned by the caller from one built-in. The installed action can be edited like any other.")
                    .WithResponse(200, OpenApiJson.For<FleetAction>("Installed action")).WithSecurity("ApiKey"));
            app.Post(FollowUpPath, req => ExecuteAsync(req, authenticate, authz,
                async caller => (object)await _Service.StartFollowUpAsync(caller, req.Parameters["id"], ReadBody<FleetActionFollowUpRequest>(req)).ConfigureAwait(false)),
                api => api.WithTag("Fleet Actions").WithSummary("Save a follow-up run of a report-only run")
                    .WithDescription("Saves a run of actionId (default: the source run's action) scoped to the targets of an ended report-only run whose reports counted findings. Each target's prompt carries its own report. A target whose report states no findings count is not included.")
                    .WithRequestBody(OpenApiJson.BodyFor<FleetActionFollowUpRequest>("Stable request ID, optional action and report mode", true))
                    .WithResponse(200, OpenApiJson.For<FleetActionRun>("Saved follow-up run")).WithSecurity("ApiKey"));
        }
    }
}
