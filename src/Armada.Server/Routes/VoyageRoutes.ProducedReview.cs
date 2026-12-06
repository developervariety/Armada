namespace Armada.Server.Routes
{
    using System;
    using System.Collections.Generic;
    using System.Text.Json;
    using System.Threading.Tasks;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Core.Services.Interfaces;
    using Armada.Core.Settings;
    using WatsonWebserver;
    using WatsonWebserver.Core;
    using WatsonWebserver.Core.OpenApi;

    public partial class VoyageRoutes
    {
        private void RegisterProducedReview(Webserver app, Func<HttpContextBase, Task<AuthContext>> authenticate,
            IAuthorizationService authz)
        {
            ArmadaSettings settings = _settings ?? new ArmadaSettings();
            GitService git = new GitService(_logging, database: _database);
            WorkflowProfileService profiles = new WorkflowProfileService(_database, _logging);
            ObjectiveDispatchPreviewService preview = _objectiveDispatchPreview ?? new ObjectiveDispatchPreviewService(
                _database, profiles, new VesselReadinessService(_database, profiles, _logging), git, settings);
            VoyageDispatchService dispatch = new VoyageDispatchService(_database, _admiral, _logging, _codeIndexService,
                _objectives, settings, preview, _dispatchStalenessAdapter);
            ProducedReviewService service = new ProducedReviewService(_database, _admiral, settings, git, dispatch);
            app.Post("/api/v1/missions/{id}/produced-review", async (ApiRequest req) =>
            {
                AuthContext caller = await authenticate(req.Http).ConfigureAwait(false);
                if (!authz.IsAuthorized(caller, req.Http.Request.Method.ToString(), req.Http.Request.Url.RawWithoutQuery)
                    || !caller.IsAdmin || !String.IsNullOrWhiteSpace(caller.MissionId)
                    || !String.IsNullOrWhiteSpace(caller.AskThreadId) || !String.IsNullOrWhiteSpace(caller.AskTurnId))
                    return RouteAuthRefusal.Refuse(req, caller);
                try
                {
                    ProducedReviewRequest request = JsonSerializer.Deserialize<ProducedReviewRequest>(req.Http.Request.DataAsString,
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? throw new ArgumentException("Body required.");
                    return (object)await service.ExecuteAsync(caller, req.Parameters["id"], request).ConfigureAwait(false);
                }
                catch (UnauthorizedAccessException) { return ProducedReviewError(req, 403, ApiResultEnum.Forbidden, "produced_review_exact_operator_owner_required"); }
                catch (KeyNotFoundException) { return ProducedReviewError(req, 404, ApiResultEnum.NotFound, "produced_review_not_found"); }
                catch (Exception exception) when (exception is ArgumentException || exception is JsonException)
                { return ProducedReviewError(req, 400, ApiResultEnum.BadRequest, "produced_review_request_invalid"); }
                catch (InvalidOperationException exception)
                { return ProducedReviewError(req, 409, ApiResultEnum.Conflict, exception.Message); }
            }, api => api.WithTag("Missions").WithSummary("Preview or request an independent produced-stage review")
                .WithDescription("Exact-owner global operator only. Preserve original reports, statuses, charges and holds. Dispatch a separate pinned Research objective through standard preflight and the complete original-role pipeline, including Judge. No restart, stage skip, captain pin or Verification grant.")
                .WithRequestBody(OpenApiJson.BodyFor<ProducedReviewRequest>("Read-only preview or exact fingerprint apply", true))
                .WithResponse(200, OpenApiJson.For<ProducedReviewPlan>("Input-bound preview or durable independent-review receipt")).WithSecurity("ApiKey"));
        }

        private static ApiErrorResponse ProducedReviewError(ApiRequest request, int status, ApiResultEnum code, string message)
        {
            request.Http.Response.StatusCode = status;
            return new ApiErrorResponse { Error = code, Message = message };
        }
    }
}
