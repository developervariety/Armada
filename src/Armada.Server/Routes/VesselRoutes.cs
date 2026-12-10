namespace Armada.Server.Routes
{
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.IO;
    using System.Text.Json;
    using System.Text.Json.Nodes;
    using WatsonWebserver;
    using WatsonWebserver.Core;
    using WatsonWebserver.Core.OpenApi;
    using Armada.Server;
    using Armada.Core;
    using Armada.Core.Authorization;
    using Armada.Core.Database;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Core.Services.Interfaces;
    using Armada.Core.Settings;

    /// <summary>
    /// REST API routes for vessel management.
    /// </summary>
    public class VesselRoutes
    {
        private sealed class RepositoryResolution
        {
            public string Path { get; set; } = String.Empty;
            public string Source { get; set; } = String.Empty;
        }

        private readonly DatabaseDriver _database;
        private readonly VesselReadinessService _readiness;
        private readonly LandingPreviewService _landingPreview;
        private readonly Func<string, string, string?, string?, string?, string?, string?, string?, Task> _emitEvent;
        private readonly JsonSerializerOptions _jsonOptions;
        private MissionOperations? _operations;
        private readonly IDockService? _dockService;
        private readonly VesselContextService? _contextService;
        private readonly IBranchInventory? _branchInventory;
        private readonly VesselBranchWriteService? _branchWrites;
        private readonly RepositoryHealthService? _repositoryHealth;
        private readonly VesselGitStatusCache _gitStatus;

        /// <summary>
        /// Instantiate.
        /// </summary>
        /// <param name="database">Database driver.</param>
        /// <param name="readiness">Vessel readiness evaluator.</param>
        /// <param name="landingPreview">Landing preview evaluator.</param>
        /// <param name="emitEvent">Event broadcast callback.</param>
        /// <param name="jsonOptions">JSON serializer options.</param>
        /// <param name="dockService">Optional dock service for worktree cleanup during vessel deletion.</param>
        /// <param name="contextService">Optional vessel context service.</param>
        /// <param name="branchInventory">Optional read-only branch inventory.</param>
        /// <param name="branchWrites">Optional guarded branch push and merge service; when null the write routes report unavailable.</param>
        /// <param name="operations">Shared mission and voyage operations; vessel delete runs through them. When null, one is
        /// built that removes docks through <paramref name="dockService"/>, writes vessel events through
        /// <paramref name="emitEvent"/>, and releases a running captain in the database without stopping its process.</param>
        /// <param name="repositoryHealth">Advisory repository health. When null the route reports that health is not available.</param>
        /// <param name="gitStatus">Short-lived cache of vessel git status reads. When null, one reads git for the route.</param>
        public VesselRoutes(
            DatabaseDriver database,
            VesselReadinessService readiness,
            LandingPreviewService landingPreview,
            Func<string, string, string?, string?, string?, string?, string?, string?, Task> emitEvent,
            JsonSerializerOptions jsonOptions,
            IDockService? dockService = null,
            VesselContextService? contextService = null,
            IBranchInventory? branchInventory = null,
            VesselBranchWriteService? branchWrites = null,
            MissionOperations? operations = null,
            RepositoryHealthService? repositoryHealth = null,
            VesselGitStatusCache? gitStatus = null)
        {
            _gitStatus = gitStatus ?? new VesselGitStatusCache(ReadGitStatusAsync);
            _branchWrites = branchWrites;
            _repositoryHealth = repositoryHealth;
            _operations = operations;
            _database = database;
            _readiness = readiness ?? throw new ArgumentNullException(nameof(readiness));
            _landingPreview = landingPreview ?? throw new ArgumentNullException(nameof(landingPreview));
            _emitEvent = emitEvent;
            _jsonOptions = jsonOptions;
            _dockService = dockService;
            _contextService = contextService;
            _branchInventory = branchInventory;
        }

        private async Task<object> HandleBranchWriteAsync(
            ApiRequest req,
            Func<WatsonWebserver.Core.HttpContextBase, Task<AuthContext>> authenticate,
            IAuthorizationService authz,
            string operation)
        {
            AuthContext ctx = await authenticate(req.Http).ConfigureAwait(false);
            if (!authz.IsAuthorized(ctx, req.Http.Request.Method.ToString(), req.Http.Request.Url.RawWithoutQuery)
                || !(ctx.IsAdmin || ctx.IsTenantAdmin))
            {
                return RouteAuthRefusal.Refuse(req, ctx, "Branch writes require an administrator for the vessel's tenant");
            }

            string id = req.Parameters["id"];
            Vessel? vessel = ctx.IsAdmin
                ? await _database.Vessels.ReadAsync(id).ConfigureAwait(false)
                : await _database.Vessels.ReadAsync(ctx.TenantId!, id).ConfigureAwait(false);
            if (vessel == null)
            {
                req.Http.Response.StatusCode = 404;
                return new ApiErrorResponse { Error = ApiResultEnum.NotFound, Message = "Vessel not found" };
            }
            if (_branchWrites == null)
            {
                req.Http.Response.StatusCode = 503;
                return new BranchWriteResult { Operation = operation, VesselId = id, Reason = BranchWriteReasons.Unavailable, Message = "Branch write controls are not available on this server." };
            }

            BranchWriteResult result = operation == "push"
                ? await _branchWrites.PushAsync(vessel, req.GetData<BranchPushRequest>()).ConfigureAwait(false)
                : await _branchWrites.MergeAsync(vessel, req.GetData<BranchMergeRequest>()).ConfigureAwait(false);

            if (result.Succeeded)
            {
                string eventType = operation == "push" ? "vessel.branch_pushed" : "vessel.branch_merged";
                string message = operation == "push"
                    ? "Pushed " + result.SourceRef + " to " + result.Remote + "/" + result.TargetRef + " at " + result.TargetCommit
                    : "Merged " + result.SourceRef + " into " + result.TargetRef + " (" + result.Strategy + ") at " + result.TargetCommit;
                await _emitEvent(eventType, message, "vessel", vessel.Id, null, null, vessel.Id, null).ConfigureAwait(false);
                return result;
            }

            req.Http.Response.StatusCode = BranchWriteStatusCode(result.Reason);
            return result;
        }

        private static int BranchWriteStatusCode(string? reason)
        {
            switch (reason)
            {
                case BranchWriteReasons.InvalidRequest:
                case BranchWriteReasons.InvalidRef:
                case BranchWriteReasons.SameRef:
                case BranchWriteReasons.InvalidStrategy:
                case BranchWriteReasons.RemoteNotAllowed:
                    return 400;
                case BranchWriteReasons.VerificationFailed:
                case BranchWriteReasons.GitFailed:
                    return 500;
                default:
                    return 409;
            }
        }

        private RepositoryResolution? ResolveRepository(Vessel vessel)
        {
            if (!String.IsNullOrWhiteSpace(vessel.LocalPath) && Directory.Exists(vessel.LocalPath)) return new RepositoryResolution { Path = vessel.LocalPath, Source = "LocalPath" };
            if (!String.IsNullOrWhiteSpace(vessel.WorkingDirectory) && Directory.Exists(vessel.WorkingDirectory)) return new RepositoryResolution { Path = vessel.WorkingDirectory, Source = "WorkingDirectory" };
            return null;
        }

        /// <summary>
        /// Register routes with the application.
        /// </summary>
        /// <param name="app">Webserver.</param>
        /// <param name="authenticate">Authentication middleware.</param>
        /// <param name="authz">Authorization service.</param>
        public void Register(
            Webserver app,
            Func<WatsonWebserver.Core.HttpContextBase, Task<AuthContext>> authenticate,
            IAuthorizationService authz)
        {
            // Vessels
            app.Get("/api/v1/vessels", async (ApiRequest req) =>
            {
                AuthContext ctx = await authenticate(req.Http).ConfigureAwait(false);
                if (!authz.IsAuthorized(ctx, req.Http.Request.Method.ToString(), req.Http.Request.Url.RawWithoutQuery))
                {
                    return RouteAuthRefusal.Refuse(req, ctx);
                }
                EnumerationQuery query = new EnumerationQuery();
                query.ApplyQuerystringOverrides(key => QueryValueReader.Read(req, key));
                Stopwatch sw = Stopwatch.StartNew();
                EnumerationResult<Vessel> result = ctx.IsAdmin
                    ? await _database.Vessels.EnumerateAsync(query).ConfigureAwait(false)
                    : ctx.IsTenantAdmin
                        ? await _database.Vessels.EnumerateAsync(ctx.TenantId!, query).ConfigureAwait(false)
                        : await _database.Vessels.EnumerateAsync(ctx.TenantId!, ctx.UserId!, query).ConfigureAwait(false);
                result.TotalMs = Math.Round(sw.Elapsed.TotalMilliseconds, 2);
                return result;
            },
            api => api
                .WithTag("Vessels")
                .WithSummary("List all vessels")
                .WithDescription("Returns all registered vessels (git repositories), optionally filtered by fleet.")
                .WithParameter(OpenApiParameterMetadata.Query("fleetId", "Filter by fleet ID", false))
                .WithResponse(200, OpenApiJson.For<EnumerationResult<Vessel>>("Paginated vessel list"))
                .WithSecurity("ApiKey"));

            app.Post<EnumerationQuery>("/api/v1/vessels/enumerate", async (ApiRequest req) =>
            {
                AuthContext ctx = await authenticate(req.Http).ConfigureAwait(false);
                if (!authz.IsAuthorized(ctx, req.Http.Request.Method.ToString(), req.Http.Request.Url.RawWithoutQuery))
                {
                    return RouteAuthRefusal.Refuse(req, ctx);
                }
                EnumerationQuery query = JsonSerializer.Deserialize<EnumerationQuery>(req.Http.Request.DataAsString, _jsonOptions) ?? new EnumerationQuery();
                query.ApplyQuerystringOverrides(key => QueryValueReader.Read(req, key));
                Stopwatch sw = Stopwatch.StartNew();
                EnumerationResult<Vessel> result = ctx.IsAdmin
                    ? await _database.Vessels.EnumerateAsync(query).ConfigureAwait(false)
                    : ctx.IsTenantAdmin
                        ? await _database.Vessels.EnumerateAsync(ctx.TenantId!, query).ConfigureAwait(false)
                        : await _database.Vessels.EnumerateAsync(ctx.TenantId!, ctx.UserId!, query).ConfigureAwait(false);
                result.TotalMs = Math.Round(sw.Elapsed.TotalMilliseconds, 2);
                return result;
            },
            api => api
                .WithTag("Vessels")
                .WithSummary("Enumerate vessels")
                .WithDescription("Paginated enumeration of vessels with optional filtering and sorting.")
                .WithRequestBody(OpenApiJson.BodyFor<EnumerationQuery>("Enumeration query", false))
                .WithSecurity("ApiKey"));

            // Vessel create and update register without a body type: the framework binds a typed body
            // case-sensitively before the handler runs, which rejects an autoLandPredicate object sent under a
            // PascalCase key. The handlers extract the predicate and deserialize the rest themselves.
            app.Post("/api/v1/vessels", async (ApiRequest req) =>
            {
                AuthContext ctx = await authenticate(req.Http).ConfigureAwait(false);
                if (!authz.IsAuthorized(ctx, req.Http.Request.Method.ToString(), req.Http.Request.Url.RawWithoutQuery))
                {
                    return RouteAuthRefusal.Refuse(req, ctx);
                }
                string? autoLandPredicateJson = ValidateAndExtractAutoLandPredicate(
                    req.Http.Request.DataAsString,
                    out string createBodyText,
                    out string? createAlpError);
                if (createAlpError != null)
                {
                    req.Http.Response.StatusCode = 400;
                    return new ApiErrorResponse { Error = ApiResultEnum.BadRequest, Message = createAlpError };
                }
                Vessel vessel = JsonSerializer.Deserialize<Vessel>(createBodyText, _jsonOptions)
                    ?? throw new InvalidOperationException("Request body could not be deserialized as Vessel.");
                string? generatedRefusal = Armada.Core.Services.GeneratedArtifactLanding.ValidateDeclaration(vessel.GeneratedArtifacts);
                if (generatedRefusal != null)
                {
                    req.Http.Response.StatusCode = 400;
                    return new ApiErrorResponse { Error = ApiResultEnum.BadRequest, Message = generatedRefusal };
                }
                if (String.IsNullOrEmpty(vessel.RepoUrl))
                {
                    req.Http.Response.StatusCode = 400;
                    return new ApiErrorResponse { Error = ApiResultEnum.BadRequest, Message = "repoUrl is required when creating a vessel" };
                }
                string? createPathError = VesselPathPolicy.ValidateCreate(ctx, vessel, out bool createPathForbidden);
                if (createPathError != null)
                {
                    if (createPathForbidden) return RouteAuthRefusal.Forbid(req, createPathError);
                    req.Http.Response.StatusCode = 400;
                    return new ApiErrorResponse { Error = ApiResultEnum.BadRequest, Message = createPathError };
                }
                // The fleet a vessel joins is read in the caller's scope like the vessel itself.
                if (!String.IsNullOrWhiteSpace(vessel.FleetId)
                    && await Armada.Core.Authorization.CallerScopedRead.ReadFleetAsync(_database, ctx, vessel.FleetId).ConfigureAwait(false) == null)
                {
                    req.Http.Response.StatusCode = 404;
                    return new ApiErrorResponse { Error = ApiResultEnum.NotFound, Message = "Fleet not found" };
                }
                string? createPipelineRefusal = await Armada.Core.Services.PipelineReferenceRule.RefusalAsync(
                    _database, vessel.DefaultPipelineId, null, Armada.Core.Services.PipelineReferenceRule.VesselDefaultSource).ConfigureAwait(false);
                if (createPipelineRefusal != null)
                {
                    req.Http.Response.StatusCode = 400;
                    return new ApiErrorResponse { Error = ApiResultEnum.BadRequest, Message = createPipelineRefusal };
                }
                vessel.TenantId = ctx.TenantId;
                vessel.UserId = ctx.UserId;
                vessel.AutoLandPredicate = autoLandPredicateJson;
                vessel.NormalizeGitHubTokenOverride();
                vessel = await _database.Vessels.CreateAsync(vessel).ConfigureAwait(false);
                req.Http.Response.StatusCode = 201;
                return vessel;
            },
            api => api
                .WithTag("Vessels")
                .WithSummary("Create a vessel")
                .WithDescription("Registers a new vessel (git repository) and returns it with an assigned ID.")
                .WithRequestBody(OpenApiJson.BodyFor<Vessel>("Vessel data", true))
                .WithResponse(201, OpenApiJson.For<Vessel>("Created vessel"))
                .WithSecurity("ApiKey"));

            app.Get("/api/v1/vessels/{id}", async (ApiRequest req) =>
            {
                AuthContext ctx = await authenticate(req.Http).ConfigureAwait(false);
                if (!authz.IsAuthorized(ctx, req.Http.Request.Method.ToString(), req.Http.Request.Url.RawWithoutQuery))
                {
                    return RouteAuthRefusal.Refuse(req, ctx);
                }
                string id = req.Parameters["id"];
                Vessel? vessel = ctx.IsAdmin
                    ? await _database.Vessels.ReadAsync(id).ConfigureAwait(false)
                    : ctx.IsTenantAdmin
                        ? await _database.Vessels.ReadAsync(ctx.TenantId!, id).ConfigureAwait(false)
                        : await _database.Vessels.ReadAsync(ctx.TenantId!, ctx.UserId!, id).ConfigureAwait(false);
                if (vessel == null) { req.Http.Response.StatusCode = 404; return new ApiErrorResponse { Error = ApiResultEnum.NotFound, Message = "Vessel not found" }; }
                return (object)vessel;
            },
            api => api
                .WithTag("Vessels")
                .WithSummary("Get a vessel")
                .WithDescription("Returns a single vessel by ID.")
                .WithParameter(OpenApiParameterMetadata.Path("id", "Vessel ID (vsl_ prefix)"))
                .WithResponse(200, OpenApiJson.For<Vessel>("Vessel details"))
                .WithResponse(404, OpenApiResponseMetadata.NotFound())
                .WithSecurity("ApiKey"));

            app.Put("/api/v1/vessels/{id}", async (ApiRequest req) =>
            {
                AuthContext ctx = await authenticate(req.Http).ConfigureAwait(false);
                if (!authz.IsAuthorized(ctx, req.Http.Request.Method.ToString(), req.Http.Request.Url.RawWithoutQuery))
                {
                    return RouteAuthRefusal.Refuse(req, ctx);
                }
                string id = req.Parameters["id"];
                Vessel? existing = ctx.IsAdmin
                    ? await _database.Vessels.ReadAsync(id).ConfigureAwait(false)
                    : ctx.IsTenantAdmin
                        ? await _database.Vessels.ReadAsync(ctx.TenantId!, id).ConfigureAwait(false)
                        : await _database.Vessels.ReadAsync(ctx.TenantId!, ctx.UserId!, id).ConfigureAwait(false);
                if (existing == null) { req.Http.Response.StatusCode = 404; return new ApiErrorResponse { Error = ApiResultEnum.NotFound, Message = "Vessel not found" }; }
                string? updateAlpJson = ValidateAndExtractAutoLandPredicate(
                    req.Http.Request.DataAsString,
                    out string updateBodyText,
                    out string? updateAlpError);
                if (updateAlpError != null)
                {
                    req.Http.Response.StatusCode = 400;
                    return new ApiErrorResponse { Error = ApiResultEnum.BadRequest, Message = updateAlpError };
                }
                string? updateMissingFields = VesselReplacementFields.MissingFieldsMessage(
                    JsonSerializer.Deserialize<VesselReplacementFields>(updateBodyText, _jsonOptions), "PUT /api/v1/vessels/{id}");
                if (updateMissingFields != null)
                {
                    req.Http.Response.StatusCode = 400;
                    return new ApiErrorResponse { Error = ApiResultEnum.BadRequest, Message = updateMissingFields };
                }
                Vessel updated = JsonSerializer.Deserialize<Vessel>(updateBodyText, _jsonOptions)
                    ?? throw new InvalidOperationException("Request body could not be deserialized as Vessel.");
                string? generatedRefusal = Armada.Core.Services.GeneratedArtifactLanding.ValidateDeclaration(updated.GeneratedArtifacts);
                if (generatedRefusal != null)
                {
                    req.Http.Response.StatusCode = 400;
                    return new ApiErrorResponse { Error = ApiResultEnum.BadRequest, Message = generatedRefusal };
                }
                updated.AutoLandPredicate = updateAlpJson;
                VesselUpdateMerge.KeepServerOwnedFields(existing, updated);
                // A changed fleet is read in the caller's scope; an unchanged one is never refused.
                if (!String.IsNullOrWhiteSpace(updated.FleetId)
                    && !String.Equals(updated.FleetId, existing.FleetId, StringComparison.Ordinal)
                    && await Armada.Core.Authorization.CallerScopedRead.ReadFleetAsync(_database, ctx, updated.FleetId).ConfigureAwait(false) == null)
                {
                    req.Http.Response.StatusCode = 404;
                    return new ApiErrorResponse { Error = ApiResultEnum.NotFound, Message = "Fleet not found" };
                }
                string? updatePathError = VesselPathPolicy.ApplyUpdate(ctx, existing, updated, out bool updatePathForbidden);
                if (updatePathError != null)
                {
                    if (updatePathForbidden) return RouteAuthRefusal.Forbid(req, updatePathError);
                    req.Http.Response.StatusCode = 400;
                    return new ApiErrorResponse { Error = ApiResultEnum.BadRequest, Message = updatePathError };
                }
                string? updatePipelineRefusal = await Armada.Core.Services.PipelineReferenceRule.RefusalAsync(
                    _database, updated.DefaultPipelineId, existing.DefaultPipelineId, Armada.Core.Services.PipelineReferenceRule.VesselDefaultSource).ConfigureAwait(false);
                if (updatePipelineRefusal != null)
                {
                    req.Http.Response.StatusCode = 400;
                    return new ApiErrorResponse { Error = ApiResultEnum.BadRequest, Message = updatePipelineRefusal };
                }
                updated = await _database.Vessels.UpdateAsync(updated).ConfigureAwait(false);
                return (object)updated;
            },
            api => api
                .WithTag("Vessels")
                .WithSummary("Update a vessel")
                .WithDescription("Replaces an existing vessel by ID. The body is the whole vessel; a body without Name or RepoUrl, or with DefaultBranch null, is refused with 400 naming the missing fields.")
                .WithParameter(OpenApiParameterMetadata.Path("id", "Vessel ID (vsl_ prefix)"))
                .WithRequestBody(OpenApiJson.BodyFor<Vessel>("Updated vessel data", true))
                .WithResponse(200, OpenApiJson.For<Vessel>("Updated vessel"))
                .WithResponse(400, OpenApiResponseMetadata.BadRequest())
                .WithResponse(404, OpenApiResponseMetadata.NotFound())
                .WithSecurity("ApiKey"));

            app.Patch<Vessel>("/api/v1/vessels/{id}/context", async (ApiRequest req) =>
            {
                AuthContext ctx = await authenticate(req.Http).ConfigureAwait(false);
                if (!authz.IsAuthorized(ctx, req.Http.Request.Method.ToString(), req.Http.Request.Url.RawWithoutQuery))
                {
                    return RouteAuthRefusal.Refuse(req, ctx);
                }
                string id = req.Parameters["id"];
                Vessel? existing = ctx.IsAdmin
                    ? await _database.Vessels.ReadAsync(id).ConfigureAwait(false)
                    : ctx.IsTenantAdmin
                        ? await _database.Vessels.ReadAsync(ctx.TenantId!, id).ConfigureAwait(false)
                        : await _database.Vessels.ReadAsync(ctx.TenantId!, ctx.UserId!, id).ConfigureAwait(false);
                if (existing == null) { req.Http.Response.StatusCode = 404; return new ApiErrorResponse { Error = ApiResultEnum.NotFound, Message = "Vessel not found" }; }
                Vessel patch = JsonSerializer.Deserialize<Vessel>(req.Http.Request.DataAsString, _jsonOptions)
                    ?? throw new InvalidOperationException("Request body could not be deserialized as Vessel.");
                if (patch.ProjectContext != null)
                    existing.ProjectContext = patch.ProjectContext;
                if (patch.StyleGuide != null)
                    existing.StyleGuide = patch.StyleGuide;
                if (patch.ModelContext != null)
                    existing.ModelContext = patch.ModelContext;
                existing = await _database.Vessels.UpdateAsync(existing).ConfigureAwait(false);
                return (object)existing;
            },
            api => api
                .WithTag("Vessels")
                .WithSummary("Update vessel context")
                .WithDescription("Updates only the ProjectContext and StyleGuide fields of a vessel.")
                .WithParameter(OpenApiParameterMetadata.Path("id", "Vessel ID (vsl_ prefix)"))
                .WithRequestBody(OpenApiJson.BodyFor<Vessel>("Vessel context data (projectContext, styleGuide)", true))
                .WithResponse(200, OpenApiJson.For<Vessel>("Updated vessel"))
                .WithResponse(404, OpenApiResponseMetadata.NotFound())
                .WithSecurity("ApiKey"));

            app.Get("/api/v1/vessels/{id}/git-status", async (ApiRequest req) =>
            {
                AuthContext ctx = await authenticate(req.Http).ConfigureAwait(false);
                if (!authz.IsAuthorized(ctx, req.Http.Request.Method.ToString(), req.Http.Request.Url.RawWithoutQuery))
                {
                    return RouteAuthRefusal.Refuse(req, ctx);
                }
                string id = req.Parameters["id"];
                Vessel? vessel = await Armada.Core.Authorization.CallerScopedRead.ReadVesselAsync(_database, ctx, id).ConfigureAwait(false);
                if (vessel == null) { req.Http.Response.StatusCode = 404; return new ApiErrorResponse { Error = ApiResultEnum.NotFound, Message = "Vessel not found" }; }
                if (String.IsNullOrEmpty(vessel.WorkingDirectory) || !Directory.Exists(vessel.WorkingDirectory))
                    return (object)new VesselGitStatus { VesselId = id, Error = "No working directory configured or directory does not exist" };

                return (object)await _gitStatus.GetAsync(vessel).ConfigureAwait(false);
            },
            api => api
                .WithTag("Vessels")
                .WithSummary("Get vessel git status")
                .WithDescription("Returns commits ahead/behind the remote default branch for the vessel's working directory. The Admiral reuses a status it read for two minutes (fifteen seconds after a failed read), so the checkout is fetched at most that often however often a list refreshes.")
                .WithParameter(OpenApiParameterMetadata.Path("id", "Vessel ID (vsl_ prefix)"))
                .WithSecurity("ApiKey"));

            app.Get("/api/v1/vessels/{id}/toolchain-suggestion", async (ApiRequest req) =>
            {
                AuthContext ctx = await authenticate(req.Http).ConfigureAwait(false);
                if (!authz.IsAuthorized(ctx, req.Http.Request.Method.ToString(), req.Http.Request.Url.RawWithoutQuery))
                {
                    return RouteAuthRefusal.Refuse(req, ctx);
                }

                string id = req.Parameters["id"];
                Vessel? vessel = await Armada.Core.Authorization.CallerScopedRead.ReadVesselAsync(_database, ctx, id).ConfigureAwait(false);
                if (vessel == null)
                {
                    req.Http.Response.StatusCode = 404;
                    return new ApiErrorResponse { Error = ApiResultEnum.NotFound, Message = "Vessel not found" };
                }

                ToolchainSuggestion suggestion = VesselToolchainDetector.Detect(vessel.WorkingDirectory);
                suggestion.VesselId = vessel.Id;
                return (object)suggestion;
            },
            api => api
                .WithTag("Vessels")
                .WithSummary("Suggest toolchain commands for a vessel checkout")
                .WithDescription("Reads marker files in the vessel working directory and returns suggested build, test and lint commands. The read does not create or change a workflow profile or a vessel command.")
                .WithParameter(OpenApiParameterMetadata.Path("id", "Vessel ID (vsl_ prefix)"))
                .WithResponse(200, OpenApiJson.For<ToolchainSuggestion>("Suggested commands"))
                .WithResponse(404, OpenApiResponseMetadata.NotFound())
                .WithSecurity("ApiKey"));

            app.Get("/api/v1/vessels/{id}/branches", async (ApiRequest req) =>
            {
                AuthContext ctx = await authenticate(req.Http).ConfigureAwait(false);
                if (!authz.IsAuthorized(ctx, req.Http.Request.Method.ToString(), req.Http.Request.Url.RawWithoutQuery))
                {
                    return RouteAuthRefusal.Refuse(req, ctx);
                }

                string id = req.Parameters["id"];
                Vessel? vessel = ctx.IsAdmin
                    ? await _database.Vessels.ReadAsync(id).ConfigureAwait(false)
                    : ctx.IsTenantAdmin
                        ? await _database.Vessels.ReadAsync(ctx.TenantId!, id).ConfigureAwait(false)
                        : await _database.Vessels.ReadAsync(ctx.TenantId!, ctx.UserId!, id).ConfigureAwait(false);
                if (vessel == null)
                {
                    req.Http.Response.StatusCode = 404;
                    return new ApiErrorResponse { Error = ApiResultEnum.NotFound, Message = "Vessel not found" };
                }
                string defaultBranch = String.IsNullOrWhiteSpace(vessel.DefaultBranch) ? "main" : vessel.DefaultBranch;
                if (_branchInventory == null)
                {
                    req.Http.Response.StatusCode = 503;
                    return ApiStatusErrorResponse.ServiceUnavailable("Git branch inventory is not available");
                }
                BranchWriteControls writeControls = _branchWrites == null
                    ? new BranchWriteControls { MergeUnavailableReason = BranchWriteReasons.Unavailable, PushUnavailableReason = BranchWriteReasons.Unavailable }
                    : await _branchWrites.DescribeControlsAsync(vessel, ctx.IsAdmin || ctx.IsTenantAdmin).ConfigureAwait(false);
                RepositoryResolution? repository = ResolveRepository(vessel);
                if (repository == null)
                {
                    return new BranchListResponse { VesselId = id, DefaultBranch = defaultBranch, Source = "unavailable", HeadState = "unknown", Error = "No repository found for this vessel", WriteControls = writeControls };
                }
                try
                {
                    IReadOnlyList<BranchInfo> branches = await _branchInventory.ListBranchesAsync(repository.Path, defaultBranch).ConfigureAwait(false);
                    string? headRef = null;
                    string headState = "unknown";
                    bool isBare = await _branchInventory.IsBareRepositoryAsync(repository.Path).ConfigureAwait(false);
                    RepositoryHeadInspection head = await _branchInventory.InspectRepositoryHeadAsync(repository.Path).ConfigureAwait(false);
                    headRef = head.HeadRef;
                    if (head.IsDetached) headState = "detached";
                    else if (!String.IsNullOrWhiteSpace(headRef)) headState = "attached";
                    else throw new InvalidOperationException("Repository HEAD inspection returned no state.");
                    if (isBare) headState = "bare";
                    if (headRef != null && headRef.StartsWith("refs/heads/", StringComparison.Ordinal))
                        headRef = headRef.Substring("refs/heads/".Length);
                    return new BranchListResponse
                    {
                        VesselId = id,
                        DefaultBranch = defaultBranch,
                        Source = repository.Source,
                        HeadState = headState,
                        HeadRef = headRef,
                        Branches = new List<BranchInfo>(branches),
                        BranchCount = branches.Count,
                        WriteControls = writeControls
                    };
                }
                catch (InvalidOperationException)
                {
                    return new BranchListResponse { VesselId = id, DefaultBranch = defaultBranch, Source = repository.Source, HeadState = "unknown", Error = "Git branch inspection failed.", WriteControls = writeControls };
                }
            },
            api => api
                .WithTag("Vessels")
                .WithSummary("List vessel branches")
                .WithDescription("Returns local branches and their divergence from the configured default branch without changing repository refs, plus the push and merge controls the caller may request.")
                .WithParameter(OpenApiParameterMetadata.Path("id", "Vessel ID (vsl_ prefix)"))
                .WithResponse(200, OpenApiJson.For<BranchListResponse>("Branch listing"))
                .WithResponse(503, OpenApiJson.For<ApiStatusErrorResponse>("Git branch inventory is not available (Code ServiceUnavailable)"))
                .WithSecurity("ApiKey"));

            app.Post<BranchPushRequest>("/api/v1/vessels/{id}/branches/push", async (ApiRequest req) =>
            {
                return await HandleBranchWriteAsync(req, authenticate, authz, "push").ConfigureAwait(false);
            },
            api => api
                .WithTag("Vessels")
                .WithSummary("Push a vessel branch to origin")
                .WithDescription("Pushes one landing-repository branch to the vessel's configured origin without force. Requires an administrator for the vessel's tenant. Refusals name a reason code and change no refs.")
                .WithParameter(OpenApiParameterMetadata.Path("id", "Vessel ID (vsl_ prefix)"))
                .WithRequestBody(OpenApiJson.BodyFor<BranchPushRequest>("SourceRef, TargetRef and Remote (origin)", true))
                .WithResponse(200, OpenApiJson.For<BranchWriteResult>("Verified push"))
                .WithResponse(409, OpenApiJson.For<BranchWriteResult>("Refused push"))
                .WithSecurity("ApiKey"));

            app.Post<BranchMergeRequest>("/api/v1/vessels/{id}/branches/merge", async (ApiRequest req) =>
            {
                return await HandleBranchWriteAsync(req, authenticate, authz, "merge").ConfigureAwait(false);
            },
            api => api
                .WithTag("Vessels")
                .WithSummary("Merge vessel branches in the landing repository")
                .WithDescription("Merges one landing-repository branch into another by fast-forward or explicit merge commit. Never pushes, never rewrites the target. Requires an administrator for the vessel's tenant.")
                .WithParameter(OpenApiParameterMetadata.Path("id", "Vessel ID (vsl_ prefix)"))
                .WithRequestBody(OpenApiJson.BodyFor<BranchMergeRequest>("SourceRef, TargetRef and Strategy (FastForward or MergeCommit)", true))
                .WithResponse(200, OpenApiJson.For<BranchWriteResult>("Verified merge"))
                .WithResponse(409, OpenApiJson.For<BranchWriteResult>("Refused merge"))
                .WithSecurity("ApiKey"));

            app.Get("/api/v1/vessels/{id}/readiness", async (ApiRequest req) =>
            {
                AuthContext ctx = await authenticate(req.Http).ConfigureAwait(false);
                if (!authz.IsAuthorized(ctx, req.Http.Request.Method.ToString(), req.Http.Request.Url.RawWithoutQuery))
                {
                    return RouteAuthRefusal.Refuse(req, ctx);
                }

                string id = req.Parameters["id"];
                Vessel? vessel = ctx.IsAdmin
                    ? await _database.Vessels.ReadAsync(id).ConfigureAwait(false)
                    : ctx.IsTenantAdmin
                        ? await _database.Vessels.ReadAsync(ctx.TenantId!, id).ConfigureAwait(false)
                        : await _database.Vessels.ReadAsync(ctx.TenantId!, ctx.UserId!, id).ConfigureAwait(false);
                if (vessel == null)
                {
                    req.Http.Response.StatusCode = 404;
                    return new ApiErrorResponse { Error = ApiResultEnum.NotFound, Message = "Vessel not found" };
                }

                string? explicitProfileId = NormalizeEmpty(QueryValueReader.Read(req, "workflowProfileId"));
                string? environmentName = NormalizeEmpty(QueryValueReader.Read(req, "environmentName"));
                bool includeWorkflowRequirements = ParseBoolean(QueryValueReader.Read(req, "includeWorkflowRequirements"), true);

                CheckRunTypeEnum? checkType = null;
                string? checkTypeRaw = NormalizeEmpty(QueryValueReader.Read(req, "checkType"));
                if (!String.IsNullOrWhiteSpace(checkTypeRaw))
                {
                    if (!Enum.TryParse(checkTypeRaw, true, out CheckRunTypeEnum parsedCheckType))
                    {
                        req.Http.Response.StatusCode = 400;
                        return new ApiErrorResponse { Error = ApiResultEnum.BadRequest, Message = "Invalid checkType" };
                    }

                    checkType = parsedCheckType;
                }

                return await _readiness.EvaluateAsync(
                    ctx,
                    vessel,
                    explicitProfileId,
                    checkType,
                    environmentName,
                    includeWorkflowRequirements).ConfigureAwait(false);
            },
            api => api
                .WithTag("Vessels")
                .WithSummary("Get vessel readiness")
                .WithDescription("Returns readiness warnings and blocking issues for a vessel, optionally scoped to a requested workflow check.")
                .WithParameter(OpenApiParameterMetadata.Path("id", "Vessel ID (vsl_ prefix)"))
                .WithParameter(OpenApiParameterMetadata.Query("workflowProfileId", "Optional explicit workflow-profile override", false))
                .WithParameter(OpenApiParameterMetadata.Query("checkType", "Optional check type to evaluate as a preflight", false))
                .WithParameter(OpenApiParameterMetadata.Query("environmentName", "Optional environment name for deploy, rollback, smoke-test, or health-check readiness", false))
                .WithParameter(OpenApiParameterMetadata.Query("includeWorkflowRequirements", "When false, only vessel and repository basics are evaluated", false))
                .WithResponse(200, OpenApiJson.For<VesselReadinessResult>("Vessel readiness summary"))
                .WithResponse(404, OpenApiResponseMetadata.NotFound())
                .WithSecurity("ApiKey"));

            app.Get("/api/v1/vessels/{id}/repository-health", async (ApiRequest req) =>
            {
                AuthContext ctx = await authenticate(req.Http).ConfigureAwait(false);
                if (!authz.IsAuthorized(ctx, req.Http.Request.Method.ToString(), req.Http.Request.Url.RawWithoutQuery))
                {
                    return RouteAuthRefusal.Refuse(req, ctx);
                }
                if (_repositoryHealth == null)
                {
                    req.Http.Response.StatusCode = 503;
                    return ApiStatusErrorResponse.ServiceUnavailable("Repository health is not available");
                }

                string id = req.Parameters["id"];
                RepositoryHealthReport? report = await _repositoryHealth.EvaluateAsync(ctx, id).ConfigureAwait(false);
                if (report == null)
                {
                    req.Http.Response.StatusCode = 404;
                    return new ApiErrorResponse { Error = ApiResultEnum.NotFound, Message = "Vessel not found" };
                }

                return report;
            },
            api => api
                .WithTag("Vessels")
                .WithSummary("Get advisory repository health")
                .WithDescription("Returns read-only repository health findings for a vessel. The report does not block dispatch, readiness, preflight, Checks, or the definition-of-done gate. A Harbor-owned vessel is read on its owner host. An offline owner returns unavailable.")
                .WithParameter(OpenApiParameterMetadata.Path("id", "Vessel ID (vsl_ prefix)"))
                .WithResponse(200, OpenApiJson.For<RepositoryHealthReport>("Advisory repository health"))
                .WithResponse(404, OpenApiResponseMetadata.NotFound())
                .WithResponse(503, OpenApiJson.For<ApiStatusErrorResponse>("Repository health is not available (Code ServiceUnavailable)"))
                .WithSecurity("ApiKey"));

            app.Get("/api/v1/vessels/{id}/landing-preview", async (ApiRequest req) =>
            {
                AuthContext ctx = await authenticate(req.Http).ConfigureAwait(false);
                if (!authz.IsAuthorized(ctx, req.Http.Request.Method.ToString(), req.Http.Request.Url.RawWithoutQuery))
                {
                    return RouteAuthRefusal.Refuse(req, ctx);
                }

                string id = req.Parameters["id"];
                Vessel? vessel = ctx.IsAdmin
                    ? await _database.Vessels.ReadAsync(id).ConfigureAwait(false)
                    : ctx.IsTenantAdmin
                        ? await _database.Vessels.ReadAsync(ctx.TenantId!, id).ConfigureAwait(false)
                        : await _database.Vessels.ReadAsync(ctx.TenantId!, ctx.UserId!, id).ConfigureAwait(false);
                if (vessel == null)
                {
                    req.Http.Response.StatusCode = 404;
                    return new ApiErrorResponse { Error = ApiResultEnum.NotFound, Message = "Vessel not found" };
                }

                string? sourceBranch = NormalizeEmpty(QueryValueReader.Read(req, "sourceBranch"));
                return await _landingPreview.PreviewForVesselAsync(ctx, vessel, sourceBranch).ConfigureAwait(false);
            },
            api => api
                .WithTag("Vessels")
                .WithSummary("Preview landing readiness")
                .WithDescription("Predicts how Armada would land a branch for this vessel, including branch policy, check requirements, and likely blockers.")
                .WithParameter(OpenApiParameterMetadata.Path("id", "Vessel ID (vsl_ prefix)"))
                .WithParameter(OpenApiParameterMetadata.Query("sourceBranch", "Optional branch name to preview", false))
                .WithResponse(200, OpenApiJson.For<LandingPreviewResult>("Landing preview"))
                .WithResponse(404, OpenApiResponseMetadata.NotFound())
                .WithSecurity("ApiKey"));

            app.Post<VesselBuildContextRequest>("/api/v1/vessels/{id}/build-context", async (ApiRequest req) =>
            {
                AuthContext ctx = await authenticate(req.Http).ConfigureAwait(false);
                if (!authz.IsAuthorized(ctx, req.Http.Request.Method.ToString(), req.Http.Request.Url.RawWithoutQuery))
                {
                    return RouteAuthRefusal.Refuse(req, ctx);
                }

                if (_contextService == null)
                {
                    req.Http.Response.StatusCode = 501;
                    return ApiStatusErrorResponse.NotImplemented("Model Context building is not available on this server.");
                }

                string buildId = req.Parameters["id"];
                Vessel? buildVessel = ctx.IsAdmin
                    ? await _database.Vessels.ReadAsync(buildId).ConfigureAwait(false)
                    : ctx.IsTenantAdmin
                        ? await _database.Vessels.ReadAsync(ctx.TenantId!, buildId).ConfigureAwait(false)
                        : await _database.Vessels.ReadAsync(ctx.TenantId!, ctx.UserId!, buildId).ConfigureAwait(false);
                if (buildVessel == null)
                {
                    req.Http.Response.StatusCode = 404;
                    return new ApiErrorResponse { Error = ApiResultEnum.NotFound, Message = "Vessel not found" };
                }

                VesselBuildContextRequest request = JsonSerializer.Deserialize<VesselBuildContextRequest>(req.Http.Request.DataAsString, _jsonOptions)
                    ?? new VesselBuildContextRequest();
                if (String.IsNullOrWhiteSpace(request.CaptainId))
                {
                    req.Http.Response.StatusCode = 400;
                    return new ApiErrorResponse { Error = ApiResultEnum.BadRequest, Message = "captainId is required." };
                }

                // The captain runs against this vessel's repository, so it is read in the caller's scope like the vessel.
                Captain? buildCaptain = await Armada.Core.Authorization.CallerScopedRead.ReadCaptainAsync(_database, ctx, request.CaptainId).ConfigureAwait(false);
                if (buildCaptain == null)
                {
                    req.Http.Response.StatusCode = 404;
                    return new ApiErrorResponse { Error = ApiResultEnum.NotFound, Message = "Captain not found" };
                }

                try
                {
                    Vessel updated = await _contextService.BuildAsync(buildVessel.Id, buildCaptain.Id, request.Notes).ConfigureAwait(false);
                    return (object)updated;
                }
                catch (TimeoutException ex)
                {
                    req.Http.Response.StatusCode = 504;
                    return ApiStatusErrorResponse.GatewayTimeout(ex.Message);
                }
                catch (InvalidOperationException ex)
                {
                    req.Http.Response.StatusCode = 409;
                    return new ApiErrorResponse { Error = ApiResultEnum.Conflict, Message = ex.Message };
                }
            },
            api => api
                .WithTag("Vessels")
                .WithSummary("Build or refine the vessel Model Context")
                .WithDescription("Launches the chosen captain in a worktree of the vessel repository to analyze it and write a Model Context document. Refines the existing context when one is present. Runs synchronously and can take several minutes. The captain must be visible to the caller; otherwise 404 and nothing runs.")
                .WithParameter(OpenApiParameterMetadata.Path("id", "Vessel ID (vsl_ prefix)"))
                .WithRequestBody(OpenApiJson.BodyFor<VesselBuildContextRequest>("Build context request", true))
                .WithResponse(200, OpenApiJson.For<Vessel>("Updated vessel with new Model Context"))
                .WithResponse(404, OpenApiResponseMetadata.NotFound())
                .WithResponse(501, OpenApiJson.For<ApiStatusErrorResponse>("Model context building is not available on this server (Code NotImplemented)"))
                .WithResponse(504, OpenApiJson.For<ApiStatusErrorResponse>("Model context build timed out (Code GatewayTimeout)"))
                .WithSecurity("ApiKey"));

            app.Delete("/api/v1/vessels/{id}", async (ApiRequest req) =>
            {
                AuthContext ctx = await authenticate(req.Http).ConfigureAwait(false);
                if (!authz.IsAuthorized(ctx, req.Http.Request.Method.ToString(), req.Http.Request.Url.RawWithoutQuery))
                {
                    return RouteAuthRefusal.Refuse(req, ctx);
                }
                string id = req.Parameters["id"];
                Vessel? vessel = ctx.IsAdmin
                    ? await _database.Vessels.ReadAsync(id).ConfigureAwait(false)
                    : ctx.IsTenantAdmin
                        ? await _database.Vessels.ReadAsync(ctx.TenantId!, id).ConfigureAwait(false)
                        : await _database.Vessels.ReadAsync(ctx.TenantId!, ctx.UserId!, id).ConfigureAwait(false);
                if (vessel == null) { req.Http.Response.StatusCode = 404; return new ApiErrorResponse { Error = ApiResultEnum.NotFound, Message = "Vessel not found" }; }

                // REST, WebSocket and MCP share one vessel delete: running captains are recalled, every mission is
                // deleted, docks are purged through the dock service, and a vessel.deleted event is written.
                await Operations.DeleteVesselAsync(vessel, vesselId => DeleteVesselRowAsync(ctx, vesselId)).ConfigureAwait(false);
                req.Http.Response.StatusCode = 204;
                return null;
            },
            api => api
                .WithTag("Vessels")
                .WithSummary("Delete a vessel")
                .WithDescription("Deletes a vessel. The captain of every live mission on it is recalled, which stops its agent process; every mission of the vessel is deleted; its docks are purged through the dock service; its dock directory and bare repository are removed; and a vessel.deleted event is written. WebSocket delete_vessel and MCP armada_delete_vessel run the same delete.")
                .WithParameter(OpenApiParameterMetadata.Path("id", "Vessel ID (vsl_ prefix)"))
                .WithResponse(204, OpenApiResponseMetadata.NoContent())
                .WithSecurity("ApiKey"));

            app.Post<DeleteMultipleRequest>("/api/v1/vessels/delete/multiple", async (ApiRequest req) =>
            {
                AuthContext ctx = await authenticate(req.Http).ConfigureAwait(false);
                if (!authz.IsAuthorized(ctx, req.Http.Request.Method.ToString(), req.Http.Request.Url.RawWithoutQuery))
                {
                    return RouteAuthRefusal.Refuse(req, ctx);
                }
                DeleteMultipleRequest? body = JsonSerializer.Deserialize<DeleteMultipleRequest>(req.Http.Request.DataAsString, _jsonOptions);
                if (body == null || body.Ids == null || body.Ids.Count == 0)
                    return (object)new ApiErrorResponse { Error = ApiResultEnum.BadRequest, Message = "Ids is required and must not be empty" };
                try
                {
                    CollectionLimits.RequireRequestItems(body.Ids, "Ids");
                }
                catch (CollectionLimitExceededException limit)
                {
                    return RequestErrorResponse.BadRequest(req, limit);
                }

                DeleteMultipleResult result = new DeleteMultipleResult();
                foreach (string id in body.Ids)
                {
                    if (String.IsNullOrEmpty(id))
                    {
                        result.Skipped.Add(new DeleteMultipleSkipped(id ?? "", "Empty ID"));
                        continue;
                    }
                    Vessel? existing = ctx.IsAdmin
                        ? await _database.Vessels.ReadAsync(id).ConfigureAwait(false)
                        : ctx.IsTenantAdmin
                            ? await _database.Vessels.ReadAsync(ctx.TenantId!, id).ConfigureAwait(false)
                            : await _database.Vessels.ReadAsync(ctx.TenantId!, ctx.UserId!, id).ConfigureAwait(false);
                    if (existing == null)
                    {
                        result.Skipped.Add(new DeleteMultipleSkipped(id, "Not found"));
                        continue;
                    }

                    await Operations.DeleteVesselAsync(existing, vesselId => DeleteVesselRowAsync(ctx, vesselId)).ConfigureAwait(false);
                    result.Deleted++;
                }

                await _emitEvent("vessel.batch_deleted", "Batch deleted " + result.Deleted + " vessels",
                    "vessel", null, null, null, null, null).ConfigureAwait(false);

                result.ResolveStatus();
                return (object)result;
            },
            api => api
                .WithTag("Vessels")
                .WithSummary("Batch delete multiple vessels")
                .WithDescription("Permanently deletes multiple vessels from the database by ID. Returns a summary of deleted and skipped entries. This cannot be undone.")
                .WithRequestBody(OpenApiJson.BodyFor<DeleteMultipleRequest>("List of vessel IDs to delete"))
                .WithResponse(200, OpenApiJson.For<DeleteMultipleResult>("Delete result summary"))
                .WithSecurity("ApiKey"));
        }

        /// <summary>
        /// Cleans up filesystem and database resources associated with a vessel before deletion.
        /// Removes docks/worktrees, the bare repository, and cancels active missions.
        /// Cleanup failures are silently caught to avoid blocking the vessel delete.
        /// </summary>
        private MissionOperations Operations => _operations ??= new MissionOperations(
            _database,
            new ArmadaSettings(),
            _dockService,
            null,
            new OperationNotifier(_emitEvent, null, null));

        private Task DeleteVesselRowAsync(AuthContext ctx, string vesselId)
        {
            if (ctx.IsAdmin) return _database.Vessels.DeleteAsync(vesselId);
            if (ctx.IsTenantAdmin) return _database.Vessels.DeleteAsync(ctx.TenantId!, vesselId);
            return _database.Vessels.DeleteAsync(ctx.TenantId!, ctx.UserId!, vesselId);
        }

        /// <summary>
        /// Extracts and validates the <c>autoLandPredicate</c> JSON object from a raw request body.
        /// Strips the property so the remainder can be deserialized as <see cref="Vessel"/> without type conflict.
        /// Returns the validated JSON string on success, null when the property is absent or null.
        /// Sets <paramref name="error"/> and returns null on shape validation failure.
        /// </summary>
        private static string? ValidateAndExtractAutoLandPredicate(
            string rawBody,
            out string cleanedBody,
            out string? error)
        {
            cleanedBody = rawBody;
            error = null;
            try
            {
                JsonNode? bodyNode = JsonNode.Parse(rawBody);
                string? alpKey = null;
                if (bodyNode is JsonObject candidate)
                {
                    // The vessel body binds case-insensitively, so the predicate key must match the same way;
                    // an unmatched object key would reach the string property and fail deserialization.
                    foreach (KeyValuePair<string, JsonNode?> property in candidate)
                    {
                        if (String.Equals(property.Key, "autoLandPredicate", StringComparison.OrdinalIgnoreCase))
                        {
                            alpKey = property.Key;
                            break;
                        }
                    }
                }
                if (bodyNode is JsonObject bodyObj && alpKey != null)
                {
                    JsonNode? alpNode = bodyObj[alpKey];
                    bodyObj.Remove(alpKey);
                    cleanedBody = bodyObj.ToJsonString();
                    if (alpNode != null)
                    {
                        string alpRaw = alpNode.ToJsonString();
                        try
                        {
                            JsonSerializer.Deserialize<Armada.Core.Models.AutoLandPredicate>(
                                alpRaw,
                                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                            return alpRaw;
                        }
                        catch (JsonException ex)
                        {
                            error = "invalid autoLandPredicate JSON: " + ex.Message;
                            return null;
                        }
                    }
                }
            }
            catch { }
            return null;
        }

        /// <summary>
        /// Read how far a checkout is from the remote default branch. A failed fetch leaves the last known remote
        /// state; a failed count is reported in the status.
        /// </summary>
        private static async Task<VesselGitStatus> ReadGitStatusAsync(string vesselId, string workingDirectory, string baseBranch)
        {
            try
            {
                // Fetch latest from remote (best-effort; a failed fetch leaves the last known remote state).
                try { await RunGitCommandAsync(workingDirectory, "fetch", "origin", "--quiet").ConfigureAwait(false); }
                catch (InvalidOperationException) { /* offline or no remote */ }

                string aheadStr = await RunGitCommandAsync(workingDirectory, "rev-list", "--count", "origin/" + baseBranch + "..HEAD").ConfigureAwait(false);
                string behindStr = await RunGitCommandAsync(workingDirectory, "rev-list", "--count", "HEAD..origin/" + baseBranch).ConfigureAwait(false);

                Int32.TryParse(aheadStr.Trim(), out int ahead);
                Int32.TryParse(behindStr.Trim(), out int behind);
                return new VesselGitStatus { VesselId = vesselId, CommitsAhead = ahead, CommitsBehind = behind };
            }
            catch (Exception ex)
            {
                return new VesselGitStatus { VesselId = vesselId, Error = "Git error: " + ex.Message };
            }
        }

        /// <summary>
        /// Run a git command and return stdout.
        /// </summary>
        private static async Task<string> RunGitCommandAsync(string workingDirectory, params string[] args)
        {
            // Network git shares the admiral's git timeout; no prompt can hold the request open.
            TimeSpan timeout = GitProcessTimeouts.Resolve();
            BoundedProcessRequest request = new BoundedProcessRequest(GitProcessStartInfo.Create(workingDirectory, args), timeout)
            {
                OutputLimitBytes = 1024 * 1024
            };
            BoundedProcessResult result = await BoundedProcessRunner.RunAsync(request).ConfigureAwait(false);
            if (result.TimedOut)
                throw new InvalidOperationException("git " + args[0] + " timed out after " + timeout.TotalSeconds.ToString("F0") + " seconds.");
            if (result.ExitCode != 0)
                throw new InvalidOperationException("git exited with code " + (result.ExitCode ?? -1) + ": " + result.StandardError.Trim());
            return result.StandardOutput;
        }

        private static string? NormalizeEmpty(string? value)
        {
            return String.IsNullOrWhiteSpace(value) ? null : value.Trim();
        }

        private static bool ParseBoolean(string? value, bool defaultValue)
        {
            if (String.IsNullOrWhiteSpace(value)) return defaultValue;
            return Boolean.TryParse(value, out bool parsed) ? parsed : defaultValue;
        }
    }
}
