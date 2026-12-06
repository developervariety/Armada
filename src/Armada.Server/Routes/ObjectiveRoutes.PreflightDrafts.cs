namespace Armada.Server.Routes
{
    using System;
    using System.Text.Json;
    using System.Threading.Tasks;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Core.Services.Interfaces;
    using WatsonWebserver;
    using WatsonWebserver.Core;
    using WatsonWebserver.Core.OpenApi;

    public partial class ObjectiveRoutes
    {
        private void RegisterPreflightDraftRoutes(Webserver app, Func<HttpContextBase, Task<AuthContext>> authenticate,
            IAuthorizationService authz)
        {
            app.Post("/api/v1/objectives/preflight-drafts/sweep", async (ApiRequest req) =>
            {
                AuthContext? auth = await AuthorizeAsync(req, authenticate, authz).ConfigureAwait(false);
                if (auth == null) return RouteAuthRefusal.FromStatus(req);
                return await PreflightDraftActionAsync(req, async () =>
                    await _Objectives.SweepPreflightDraftsAsync(auth).ConfigureAwait(false)).ConfigureAwait(false);
            }, api => api.WithTag("Objectives").WithSummary("Draft eligible objective preflights")
                .WithDescription("Explicit operator-only sweep. No dispatch or approval. Returns drafted, persisted approved/rejected, failed counts and named failures.")
                .WithResponse(200, OpenApiJson.For<ObjectivePreflightDraftSweep>("Draft sweep result")).WithSecurity("ApiKey"));

            app.Post("/api/v1/objectives/{id}/preflight-draft", async (ApiRequest req) =>
            {
                AuthContext? auth = await AuthorizeAsync(req, authenticate, authz).ConfigureAwait(false);
                if (auth == null) return RouteAuthRefusal.FromStatus(req);
                return await PreflightDraftActionAsync(req, async () =>
                    await _Objectives.DraftPreflightAsync(auth, req.Parameters["id"]).ConfigureAwait(false)).ConfigureAwait(false);
            }, api => api.WithTag("Objectives").WithSummary("Draft an objective preflight")
                .WithDescription("Create a separately stored evidence-bound proposal for AutoDispatch ON and incomplete preflight. Unresolved answers remain Unanswered; this does not record answers or start a voyage.")
                .WithResponse(200, OpenApiJson.For<ObjectivePreflightDraft>("Stored proposal")).WithSecurity("ApiKey"));

            app.Post("/api/v1/objectives/{id}/preflight-draft/decision", async (ApiRequest req) =>
            {
                AuthContext? auth = await AuthorizeAsync(req, authenticate, authz).ConfigureAwait(false);
                if (auth == null) return RouteAuthRefusal.FromStatus(req);
                return await PreflightDraftActionAsync(req, async () =>
                {
                    ObjectivePreflightDraftDecision request = JsonSerializer.Deserialize<ObjectivePreflightDraftDecision>(
                        req.Http.Request.DataAsString, _JsonOptions) ?? throw new InvalidOperationException("preflight_draft_request_required");
                    return await _Objectives.DecidePreflightDraftAsync(auth, req.Parameters["id"], request).ConfigureAwait(false);
                }).ConfigureAwait(false);
            }, api => api.WithTag("Objectives").WithSummary("Review an objective preflight draft")
                .WithDescription("Authenticated operator approval copies reviewed answers with server identity/time only while exact inputs match. Rejection records a reason and does not change recorded preflight. Mission and Ask credentials cannot act.")
                .WithRequestBody(OpenApiJson.BodyFor<ObjectivePreflightDraftDecision>("Exact draft decision", true))
                .WithResponse(200, OpenApiJson.For<ObjectivePreflightDraft>("Decided proposal")).WithSecurity("ApiKey"));
        }

        private static async Task<object> PreflightDraftActionAsync(ApiRequest req, Func<Task<object>> action)
        {
            try { return await action().ConfigureAwait(false); }
            catch (UnauthorizedAccessException exception)
            {
                req.Http.Response.StatusCode = 403;
                return new ApiErrorResponse { Error = ApiResultEnum.Forbidden, Message = exception.Message };
            }
            catch (ObjectiveNotFoundException)
            {
                req.Http.Response.StatusCode = 404;
                return new ApiErrorResponse { Error = ApiResultEnum.NotFound, Message = "Objective not found" };
            }
            catch (InvalidOperationException exception)
            {
                req.Http.Response.StatusCode = 409;
                return new ApiErrorResponse { Error = ApiResultEnum.BadRequest, Message = exception.Message };
            }
            catch (JsonException)
            {
                req.Http.Response.StatusCode = 400;
                return new ApiErrorResponse { Error = ApiResultEnum.BadRequest, Message = "preflight_draft_invalid_json" };
            }
        }
    }
}
