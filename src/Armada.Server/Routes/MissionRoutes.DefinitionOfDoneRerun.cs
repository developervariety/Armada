namespace Armada.Server.Routes
{
    using System.Text.Json;
    using Armada.Core.Authorization;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Core.Services.Interfaces;
    using WatsonWebserver;
    using WatsonWebserver.Core;
    using WatsonWebserver.Core.OpenApi;

    public partial class MissionRoutes
    {
        private void RegisterDefinitionOfDoneRerunRoutes(Webserver app,
            Func<HttpContextBase, Task<AuthContext>> authenticate, IAuthorizationService authz)
        {
            app.Post<MissionDefinitionOfDoneRerunRequest>("/api/v1/missions/{id}/rerun-definition-of-done", async (ApiRequest req) =>
            {
                AuthContext caller = await authenticate(req.Http).ConfigureAwait(false);
                if (!authz.IsAuthorized(caller, req.Http.Request.Method.ToString(), req.Http.Request.Url.RawWithoutQuery))
                    return RouteAuthRefusal.Refuse(req, caller);
                if (!caller.IsAdmin || !String.IsNullOrWhiteSpace(caller.MissionId)
                    || !String.IsNullOrWhiteSpace(caller.AskThreadId) || !String.IsNullOrWhiteSpace(caller.AskTurnId))
                    return RouteAuthRefusal.Forbid(req, "definition_of_done_rerun_admin_required");
                try
                {
                    MissionDefinitionOfDoneRerunRequest? body = JsonSerializer.Deserialize<MissionDefinitionOfDoneRerunRequest>(req.Http.Request.DataAsString, _jsonOptions);
                    if (body == null) throw new ArgumentException("definition_of_done_rerun_reason_required");
                    if (_missionService is not MissionService service)
                        throw new InvalidOperationException("definition_of_done_rerun_service_unavailable");
                    return (object)await service.RerunDefinitionOfDoneAsync(caller, req.Parameters["id"], body).ConfigureAwait(false);
                }
                catch (UnauthorizedAccessException ex) { return RouteAuthRefusal.Forbid(req, ex.Message); }
                catch (Exception ex) when (ex is ArgumentException || ex is JsonException)
                { req.Http.Response.StatusCode = 400; return new ApiErrorResponse { Error = ApiResultEnum.BadRequest, Message = ex.Message }; }
                catch (InvalidOperationException ex)
                { req.Http.Response.StatusCode = 409; return new ApiErrorResponse { Error = ApiResultEnum.Conflict, Message = ex.Message }; }
            }, api => api.WithTag("Missions").WithSummary("Run an operator-only original-base DoD evaluation")
                .WithDescription("NoAutoAcceptance: records verification only; never reopens, accepts, lands or launches a captain. Failed idle missions with a retained local dock and immutable first-run base only; missing evidence and Harbor refuse. Default restart remains unchanged.")
                .WithParameter(OpenApiParameterMetadata.Path("id", "Mission ID"))
                .WithRequestBody(OpenApiJson.BodyFor<MissionDefinitionOfDoneRerunRequest>("Exact source/base/launch expectations and operator reason", true))
                .WithResponse(200, OpenApiJson.For<MissionDefinitionOfDoneRerunReceipt>("Audited gate-only receipt; not acceptance"))
                .WithResponse(400, OpenApiResponseMetadata.BadRequest())
                .WithResponse(403, OpenApiJson.For<ApiErrorResponse>("Global non-mission, non-Ask administrator required"))
                .WithResponse(409, OpenApiJson.For<ApiErrorResponse>("Named source/base/dock/scope/permission/conflict refusal"))
                .WithSecurity("ApiKey"));
        }
    }
}
