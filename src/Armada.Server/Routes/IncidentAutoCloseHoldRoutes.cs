namespace Armada.Server.Routes
{
    using System;
    using System.Text.Json;
    using System.Text.Json.Serialization;
    using System.Threading;
    using System.Threading.Tasks;
    using WatsonWebserver;
    using WatsonWebserver.Core;
    using WatsonWebserver.Core.OpenApi;
    using Armada.Core.Authorization;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Core.Services.Interfaces;

    /// <summary>
    /// REST routes that hold one incident open against automatic closure and clear that hold:
    /// <c>POST /api/v1/incidents/{id}/auto-close-hold</c> and <c>DELETE /api/v1/incidents/{id}/auto-close-hold</c>.
    /// The handlers are plain methods, so the routes register on any webserver and the decisions are testable without one.
    /// </summary>
    public class IncidentAutoCloseHoldRoutes
    {
        #region Public-Members

        /// <summary>
        /// Route template of the hold resource.
        /// </summary>
        public const string RouteTemplate = "/api/v1/incidents/{id}/auto-close-hold";

        #endregion

        #region Private-Members

        private readonly IncidentService _Incidents;

        private static readonly JsonSerializerOptions _JsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Converters = { new JsonStringEnumConverter() }
        };

        #endregion

        #region Constructors-and-Factories

        /// <summary>
        /// Instantiate.
        /// </summary>
        /// <param name="incidents">Incident service.</param>
        public IncidentAutoCloseHoldRoutes(IncidentService incidents)
        {
            _Incidents = incidents ?? throw new ArgumentNullException(nameof(incidents));
        }

        #endregion

        #region Public-Methods

        /// <summary>
        /// Register the hold and clear routes.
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

            app.Post(RouteTemplate, async (ApiRequest req) =>
            {
                AuthContext ctx = await authenticate(req.Http).ConfigureAwait(false);
                if (!authz.IsAuthorized(ctx, req.Http.Request.Method.ToString(), req.Http.Request.Url.RawWithoutQuery))
                    return RouteAuthRefusal.Refuse(req, ctx);
                IncidentAutoCloseHoldOutcome outcome = await HoldAsync(ctx, req.Parameters["id"], req.Http.Request.DataAsString).ConfigureAwait(false);
                req.Http.Response.StatusCode = outcome.StatusCode;
                return outcome.Body;
            },
            api => api
                .WithTag("Incidents")
                .WithSummary("Hold an incident open against automatic closure")
                .WithDescription("Marks one incident so the lifecycle sweep keeps recording failing and passing Check evidence as notes but does not close it, without changing the global incidentLifecycle settings. "
                    + "A reason is required. A closed or rolled-back incident returns 400 with code incident_hold_terminal.")
                .WithParameter(OpenApiParameterMetadata.Path("id", "Incident ID (inc_ prefix)"))
                .WithRequestBody(OpenApiJson.BodyFor<IncidentAutoCloseHoldRequest>("Hold reason", true))
                .WithResponse(200, OpenApiJson.For<Incident>("Held incident"))
                .WithResponse(404, OpenApiResponseMetadata.NotFound())
                .WithSecurity("ApiKey"));

            app.Delete(RouteTemplate, async (ApiRequest req) =>
            {
                AuthContext ctx = await authenticate(req.Http).ConfigureAwait(false);
                if (!authz.IsAuthorized(ctx, req.Http.Request.Method.ToString(), req.Http.Request.Url.RawWithoutQuery))
                    return RouteAuthRefusal.Refuse(req, ctx);
                IncidentAutoCloseHoldOutcome outcome = await ClearAsync(ctx, req.Parameters["id"]).ConfigureAwait(false);
                req.Http.Response.StatusCode = outcome.StatusCode;
                return outcome.Body;
            },
            api => api
                .WithTag("Incidents")
                .WithSummary("Clear an incident's auto-close hold")
                .WithDescription("Clears the hold so the next lifecycle sweep applies the normal quiet-period close, including the rule that recovery evidence must be newer than the last operator status decision.")
                .WithParameter(OpenApiParameterMetadata.Path("id", "Incident ID (inc_ prefix)"))
                .WithResponse(200, OpenApiJson.For<Incident>("Incident without a hold"))
                .WithResponse(404, OpenApiResponseMetadata.NotFound())
                .WithSecurity("ApiKey"));
        }

        /// <summary>
        /// Hold an incident for an authorized caller.
        /// </summary>
        /// <param name="ctx">Authorized caller.</param>
        /// <param name="id">Incident id.</param>
        /// <param name="body">Raw request body holding an <see cref="IncidentAutoCloseHoldRequest"/>.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The status code and body to return.</returns>
        public async Task<IncidentAutoCloseHoldOutcome> HoldAsync(AuthContext ctx, string id, string? body, CancellationToken token = default)
        {
            if (ctx == null) throw new ArgumentNullException(nameof(ctx));
            IncidentAutoCloseHoldRequest? request;
            try
            {
                request = String.IsNullOrWhiteSpace(body) ? null : JsonSerializer.Deserialize<IncidentAutoCloseHoldRequest>(body, _JsonOptions);
            }
            catch (JsonException ex)
            {
                return IncidentAutoCloseHoldOutcome.Refused(400, ApiResultEnum.BadRequest, "Request body is not a hold request: " + ex.Message, "incident_hold_invalid_body");
            }

            if (request == null || String.IsNullOrWhiteSpace(request.Reason))
                return IncidentAutoCloseHoldOutcome.Refused(400, ApiResultEnum.BadRequest, "An auto-close hold needs a reason.", "incident_hold_reason_required");

            try
            {
                Incident incident = await _Incidents.HoldAutoCloseAsync(ctx, id, request.Reason, token).ConfigureAwait(false);
                return IncidentAutoCloseHoldOutcome.Ok(incident);
            }
            catch (InvalidOperationException ex)
            {
                return Refusal(ex);
            }
        }

        /// <summary>
        /// Clear an incident's hold for an authorized caller.
        /// </summary>
        /// <param name="ctx">Authorized caller.</param>
        /// <param name="id">Incident id.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The status code and body to return.</returns>
        public async Task<IncidentAutoCloseHoldOutcome> ClearAsync(AuthContext ctx, string id, CancellationToken token = default)
        {
            if (ctx == null) throw new ArgumentNullException(nameof(ctx));
            try
            {
                Incident incident = await _Incidents.ClearAutoCloseHoldAsync(ctx, id, token).ConfigureAwait(false);
                return IncidentAutoCloseHoldOutcome.Ok(incident);
            }
            catch (InvalidOperationException ex)
            {
                return Refusal(ex);
            }
        }

        #endregion

        #region Private-Methods

        private static IncidentAutoCloseHoldOutcome Refusal(InvalidOperationException ex)
        {
            bool notFound = ex.Message.Contains("not found", StringComparison.OrdinalIgnoreCase);
            return notFound
                ? IncidentAutoCloseHoldOutcome.Refused(404, ApiResultEnum.NotFound, ex.Message, "incident_not_found")
                : IncidentAutoCloseHoldOutcome.Refused(400, ApiResultEnum.BadRequest, ex.Message, "incident_hold_terminal");
        }

        #endregion
    }
}
