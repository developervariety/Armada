namespace Armada.Server.Mcp.Tools
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.IO;
    using System.Linq;
    using System.Text.Json;
    using System.Threading;
    using System.Threading.Tasks;
    using Armada.Core;
    using ArmadaConstants = Armada.Core.Constants;
    using Armada.Core.Authorization;
    using Armada.Core.Database;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Core.Services.Interfaces;
    using Armada.Core.Settings;
    using Armada.Server.Mcp;
    using SyslogLogging;

    /// <summary>
    /// Registers MCP tools for voyage operations (dispatch, status, cancel, purge).
    /// </summary>
    public static class McpVoyageTools
    {
        private static readonly JsonSerializerOptions _JsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };
        /// <summary>
        /// Registers voyage MCP tools with the server.
        /// </summary>
        /// <param name="register">Delegate to register each tool.</param>
        /// <param name="database">Database driver for voyage data access.</param>
        /// <param name="admiral">Admiral service for voyage orchestration.</param>
        /// <param name="settings">Optional settings for log/diff cleanup during purge.</param>
        /// <param name="onStopCaptain">Not used by the voyage tools: armada_cancel_voyage recalls each running captain
        /// through the shared voyage cancel, and the recall stops its agent process.</param>
        /// <param name="logging">Optional logging module. When provided it is used for downstream stage
        /// snapshot persistence; when null a silent fallback is created so snapshots are always persisted
        /// regardless of whether the caller threads logging in.</param>
        /// <param name="codeIndexService">Optional code index service used to auto-attach context packs.</param>
        /// <param name="objectiveService">Optional objective service used to validate and link voyage scope.</param>
        /// <param name="jobs">Optional long-running job service for background dispatch.</param>
        /// <param name="objectiveDispatchPreview">Optional shared objective dispatch preflight.</param>
        /// <remarks>
        /// armada_dispatch accepts an optional <c>prestagedFiles</c> array on each
        /// mission entry. Each entry copies an absolute <c>sourcePath</c> on the
        /// Admiral host into a relative <c>destPath</c> within the dock worktree
        /// before the captain process is launched. Useful for handing the captain
        /// a context snapshot, generated test fixture, or one-shot input file
        /// that should not be committed to the vessel repository.
        /// </remarks>
        public static void Register(
            RegisterToolDelegate register,
            DatabaseDriver database,
            IAdmiralService admiral,
            ArmadaSettings? settings = null,
            Func<string, Task>? onStopCaptain = null,
            LoggingModule? logging = null,
            ICodeIndexService? codeIndexService = null,
            ObjectiveService? objectiveService = null,
            LongRunningJobService? jobs = null,
            ObjectiveDispatchPreviewService? objectiveDispatchPreview = null,
            TypedDispatchStalenessAdapter? dispatchStalenessAdapter = null,
            MissionOperations? operations = null)
        {
            MissionOperations missionOperations = operations ?? new MissionOperations(
                database,
                settings ?? new ArmadaSettings(),
                null,
                (captainId, token) => admiral.RecallCaptainAsync(captainId, token),
                OperationNotifier.None,
                logging);

            register(
                "armada_dispatch",
                "Dispatch a new voyage with missions to a vessel. Each mission requires a non-empty title and description; objective context is appended to that task description. Link objectiveId for non-trivial work so the objective/backlog item carries scope and evidence lineage. Each mission may include an optional prestagedFiles array of {sourcePath, destPath} entries; the Admiral copies sourcePath (absolute, on the Admiral host) into destPath (relative, inside the dock worktree) after the dock is created and before the captain spawns. Code-index context packs are attached by default when available; set codeContextMode to off to opt out or force to require generation. Each mission may use preferredModel with a complexity tier: low, mid, or high.",
                new
                {
                    type = "object",
                    properties = new
                    {
                        title = new { type = "string", description = "Voyage title" },
                        description = new { type = "string", description = "Voyage description" },
                        vesselId = new { type = "string", description = "Target vessel ID" },
                        missions = new
                        {
                            type = "array",
                            items = new
                            {
                                type = "object",
                                properties = new
                                {
                                    title = new { type = "string", minLength = 1 },
                                    description = new { type = "string", minLength = 1, description = "Required task instructions; linked objective context is appended after validation." },
                                    prestagedFiles = new
                                    {
                                        type = "array",
                                        description = "Optional file-copy operations executed by the Admiral after the dock is created and before the captain is launched. Max 50 entries totalling 50 MB per mission.",
                                        items = new
                                        {
                                            type = "object",
                                            properties = new
                                            {
                                                sourcePath = new { type = "string", description = "Absolute path on the Admiral host" },
                                                destPath = new { type = "string", description = "Relative path within the dock worktree (no '..' segments)" }
                                            },
                                            required = new[] { "sourcePath", "destPath" }
                                        }
                                    },
                                    codeContextMode = new { type = "string", description = "Optional per-mission code context mode: auto, off, or force. Overrides the dispatch-level codeContextMode." },
                                    codeContextQuery = new { type = "string", description = "Optional per-mission code search query. Defaults to mission title plus description." },
                                    startFromRef = new { type = "string", description = "Optional starting branch, tag, or commit. Inherits the linked objective value when omitted; root missions pin the resolved commit. Dependent stages continue their predecessor branch." },
                                    preferredModel = new { type = "string", description = "Optional complexity tier. Use 'low', 'mid', or 'high'; Armada picks an available model within that tier. Omit when default routing is sufficient." },
                                    capabilityHint = new { type = "string", description = "Optional capability hint for within-tier selection: audit, reasoning-heavy, mechanical, or doc-only. Armada prefers the best-fit available captain in the chosen tier; omit when default routing is sufficient." },
                                    persona = new { type = "string", description = "Optional per-mission persona name (for example Worker, Architect, Judge, TestEngineer). Overrides the stage persona on a single-stage dispatch; ignored on multi-stage pipelines." },
                                    mode = new { type = "string", description = "Optional mission mode: Implementation (default), Audit, or Research. Implementation changes code and must commit. Audit and Research deliver a report: they receive a reduced instruction set and producing no commit is their success condition, not a failure. An unrecognized value is rejected." },
                                    dependsOnMissionId = new { type = "string", description = "Optional mission ID (msn_ prefix) this mission must wait for. The dependent mission stays Pending until the referenced mission reaches a completion state." },
                                    alias = new { type = "string", description = "Optional logical alias for this mission within this dispatch batch (e.g. 'M1', 'resolver'). Other missions in the same batch may reference it via dependsOnMissionAlias. Must be unique within the batch." },
                                    dependsOnMissionAlias = new { type = "string", description = "Optional alias of another mission in this same dispatch batch that this mission must wait for. The server resolves the alias to the concrete msn_* ID after creating the dependency mission. Takes precedence over dependsOnMissionId when both are supplied." },
                                    selectedPlaybooks = new
                                    {
                                        type = "array",
                                        description = "Optional per-mission playbook selections merged with voyage-level selectedPlaybooks (same semantics as vessel default merge)",
                                        items = new
                                        {
                                            type = "object",
                                            properties = new
                                            {
                                                playbookId = new { type = "string", description = "Playbook ID (pbk_ prefix)" },
                                                deliveryMode = new { type = "string", description = "InlineFullContent, InstructionWithReference, or AttachIntoWorktree" }
                                            },
                                            required = new[] { "playbookId", "deliveryMode" }
                                        }
                                    }
                                },
                                required = new[] { "title", "description" }
                            }
                        },
                        codeContextMode = new { type = "string", description = "Code context mode for this dispatch: auto (default), off, or force. Mission-level codeContextMode overrides this value." },
                        codeContextTokenBudget = new { type = "integer", description = "Optional token budget for each generated context pack. Defaults to a conservative 5000 tokens." },
                        codeContextMaxResults = new { type = "integer", description = "Optional maximum number of code-index evidence results per context pack. Omit to use CodeIndex settings." },
                        pipelineId = new { type = "string", description = "Pipeline ID to use for this dispatch (overrides vessel/fleet default)" },
                        pipeline = new { type = "string", description = "Pipeline name to use (convenience alias for pipelineId -- resolves by name)" },
                        objectiveId = new { type = "string", description = "Optional objective/backlog item ID (obj_ prefix) to link to the dispatched voyage" },
                        forcePreflight = new { type = "boolean", description = "Override an incomplete dispatch preflight or a D5 preflight model flag (objective_preflight_model_flag) on the linked objective (default false). Overrides only those preflight-class issues; any other blocking issue still refuses dispatch. The override is recorded as an objective event naming the blocking and model-flagged question numbers." },
                        selectedPlaybooks = new
                        {
                            type = "array",
                            description = "Ordered playbooks to apply during dispatch",
                            items = new
                            {
                                type = "object",
                                properties = new
                                {
                                    playbookId = new { type = "string", description = "Playbook ID (pbk_ prefix)" },
                                    deliveryMode = new { type = "string", description = "InlineFullContent, InstructionWithReference, or AttachIntoWorktree" }
                                },
                                required = new[] { "playbookId", "deliveryMode" }
                            }
                        },
                        captainAssignments = new
                        {
                            type = "array",
                            description = "Optional per-persona captain overrides. Each entry binds a pipeline step (persona) to a preferred captain and a fallback tier, applied to every mission of that persona including fan-out missions.",
                            items = new
                            {
                                type = "object",
                                properties = new
                                {
                                    persona = new { type = "string", description = "Persona name the override applies to, for example Worker, Architect, Judge" },
                                    captainId = new { type = "string", description = "Preferred captain ID (cpt_ prefix), or omit to leave normal routing and supply only a fallback tier" },
                                    fallbackTier = new { type = "string", description = "Capability tier used when the preferred captain is busy: Economy, Standard, or Premium" }
                                },
                                required = new[] { "persona" }
                            }
                        },
                        skipStages = new
                        {
                            type = "array",
                            description = "Optional pipeline stages you confirm this voyage does not need, for example [\"TestEngineer\"]. Each entry names one stage: a persona name when only one stage carries that persona (case and spaces are ignored, so \"ProductManager\" names the stage \"Product Manager\"), a stage order (\"5\" or \"#5\"), or a persona and its occurrence in stage order (\"Worker#2\" is the second Worker). The stages are dropped when the voyage is materialised and the remaining stages chain across the gap; one voyage.stage_skipped event is recorded per stage. The Judge can never be skipped (stage_skip_judge_refused), an entry that names no stage of the effective pipeline refuses the dispatch (stage_skip_unknown_persona), and so does a bare persona name that more than one stage carries or an order that parallel stages share (stage_skip_ambiguous_persona; the refusal lists how to name each such stage). Without skipStages, a linked objective's confirmed stored skip applies as a default, and a default entry that names no stage of the pipeline is dropped and recorded (voyage.stage_skip_default_dropped); an empty list skips nothing.",
                            items = new { type = "string" }
                        },
                        skipStagesReason = new { type = "string", description = "Optional reason for skipStages, recorded on each voyage.stage_skipped event." },
                        isEvaluation = new { type = "boolean", description = "When true, the voyage and every mission created for it are evaluation work and stay out of production summaries. The default is false." }
                    },
                    required = new[] { "title", "vesselId", "missions" }
                },
                async (args) =>
                {
                    VoyageDispatchArgs request = JsonSerializer.Deserialize<VoyageDispatchArgs>(args!.Value, _JsonOptions)!;
                    SharedVoyageDispatchRequest dispatchRequest = new SharedVoyageDispatchRequest
                    {
                        Title = request.Title,
                        Description = request.Description ?? "",
                        VesselId = request.VesselId,
                        Missions = request.Missions,
                        CodeContextMode = request.CodeContextMode,
                        CodeContextTokenBudget = request.CodeContextTokenBudget,
                        CodeContextMaxResults = request.CodeContextMaxResults,
                        PipelineId = request.PipelineId,
                        Pipeline = request.Pipeline,
                        ObjectiveId = request.ObjectiveId,
                        ForcePreflight = request.ForcePreflight,
                        ObjectiveAuthContext = McpCallerContext.Require(),
                        SelectedPlaybooks = request.SelectedPlaybooks ?? new List<SelectedPlaybook>(),
                        Settings = settings,
                        CaptainAssignments = request.CaptainAssignments,
                        SkipStages = request.SkipStages,
                        SkipStagesReason = request.SkipStagesReason,
                        IsEvaluation = request.IsEvaluation
                    };
                    VoyageDispatchService dispatchService = new VoyageDispatchService(
                        database,
                        admiral,
                        logging,
                        codeIndexService,
                        objectiveService,
                        settings,
                        objectiveDispatchPreview,
                        dispatchStalenessAdapter);

                    if (jobs != null)
                    {
                        // Validate synchronously so a bad request still fails fast with its specific
                        // code (vessel_not_found, pipeline_not_found, ...) rather than being accepted
                        // as a job. Only the expensive tail -- per-mission context packs, dock
                        // creation, captain spawn -- runs in the background, so a client deadline can
                        // no longer turn a live dispatch into an indistinguishable internal error.
                        VoyageDispatchResult? invalid = await dispatchService
                            .ValidatePreconditionsAsync(dispatchRequest).ConfigureAwait(false);
                        if (invalid != null) return invalid.Value;

                        // A refusal from the background run (a hold engaged after acceptance, a lost
                        // admission race) fails the job with the refusal body as its error: a job reads
                        // Succeeded only when a voyage exists, and a Failed job records an event on its objective.
                        return (object)jobs.Start(
                            "voyage_dispatch",
                            async (token) =>
                            {
                                VoyageDispatchResult background = await dispatchService
                                    .DispatchAsync(dispatchRequest, token).ConfigureAwait(false);
                                if (!background.Succeeded)
                                    throw new InvalidOperationException(JsonSerializer.Serialize(background.Value, background.Value.GetType()));
                                return (object?)background.Value;
                            },
                            request.ObjectiveId,
                            request.VesselId);
                    }

                    VoyageDispatchResult result = await dispatchService.DispatchAsync(dispatchRequest).ConfigureAwait(false);
                    return result.Value;
                });

            register(
                "armada_voyage_status",
                "Get status of a specific voyage. Returns summary with mission counts by default; opt in to compact mission details with includeMissions/includeFields.",
                new
                {
                    type = "object",
                    properties = new
                    {
                        voyageId = new { type = "string", description = "Voyage ID (vyg_ prefix)" },
                        summary = new { type = "boolean", description = "Return summary only with mission counts by status (default true). Set false to include mission objects." },
                        includeMissions = new { type = "boolean", description = "Include bounded mission details (default false). Only used when summary=false." },
                        includeDescription = new { type = "boolean", description = "Include Description on embedded missions (default false)" },
                        includeDiffs = new { type = "boolean", description = "Include saved diff for each mission (default false)" },
                        includeLogs = new { type = "boolean", description = "Include log excerpt for each mission (default false). Currently reserved for future use." },
                        includeFields = new { type = "array", items = new { type = "string" }, description = "Optional mission fields: titles, statuses, commitHashes, dependsOn, prestaged, persona, model, output. A nonempty list omits unrequested output; omitted or empty keeps the default bounded output preview." }
                    },
                    required = new[] { "voyageId" }
                },
                async (args) =>
                {
                    AuthContext caller = McpCallerContext.Require();
                    VoyageStatusArgs request = JsonSerializer.Deserialize<VoyageStatusArgs>(args!.Value, _JsonOptions)!;
                    string voyageId = request.VoyageId;
                    VoyageStatusReadScope? readScope = await ReadVoyageStatusReadScopeAsync(
                        database, caller, voyageId).ConfigureAwait(false);
                    if (readScope == null)
                    {
                        if (!String.IsNullOrWhiteSpace(caller.MissionId))
                            return (object)await McpMissionEvidenceScope.DenyVoyageAsync(database, caller, voyageId).ConfigureAwait(false);
                        return (object)new { Error = "Voyage not found" };
                    }
                    Voyage voyage = readScope.Voyage;
                    voyageId = voyage.Id;

                    // Default: summary mode (returns voyage metadata + mission counts by status, no mission objects)
                    bool isSummary = request.Summary != false;
                    if (isSummary)
                    {
                        Dictionary<string, long> counts = await CountVoyageMissionStatusesAsync(
                            database, voyageId, readScope).ConfigureAwait(false);
                        Dictionary<string, int> assignmentCounts = await CountVoyageMissionAssignmentsAsync(
                            database, voyageId, readScope).ConfigureAwait(false);
                        return (object)new
                        {
                            Voyage = new { voyage.Id, voyage.Title, voyage.Description, voyage.Status, voyage.CreatedUtc, voyage.LastUpdateUtc },
                            TotalMissions = counts.Values.Sum(),
                            MissionCountsByStatus = counts,
                            MissionCountsByAssignmentState = assignmentCounts
                        };
                    }

                    Dictionary<string, long> statusCounts = await CountVoyageMissionStatusesAsync(
                        database, voyageId, readScope).ConfigureAwait(false);
                    long totalMissions = statusCounts.Values.Sum();

                    // Non-summary: optionally include mission objects
                    if (request.IncludeMissions != true)
                    {
                        return (object)new { Voyage = voyage, TotalMissions = totalMissions };
                    }

                    List<Mission> missions = await ReadAllVoyageMissionsAsync(
                        database, voyageId, readScope).ConfigureAwait(false);
                    return (object)new
                    {
                        Voyage = new { voyage.Id, voyage.Title, voyage.Status, voyage.CreatedUtc, voyage.CompletedUtc, voyage.LastUpdateUtc, DescriptionLength = voyage.Description?.Length ?? 0 },
                        Missions = missions.Select(m => BuildSlimMissionStatus(m, request.IncludeFields, request.IncludeDescription == true)).ToList()
                    };
                });

            register(
                "armada_cancel_voyage",
                "Cancel an entire voyage and every Pending, Assigned, InProgress, Testing, or Review mission in it. The agent process of each running mission is stopped first.",
                new
                {
                    type = "object",
                    properties = new
                    {
                        voyageId = new { type = "string", description = "Voyage ID (vyg_ prefix)" }
                    },
                    required = new[] { "voyageId" }
                },
                async (args) =>
                {
                    VoyageIdArgs request = JsonSerializer.Deserialize<VoyageIdArgs>(args!.Value, _JsonOptions)!;
                    string voyageId = request.VoyageId;
                    Voyage? voyage = await database.Voyages.ReadAsync(voyageId).ConfigureAwait(false);
                    if (voyage == null) return (object)new { Error = "Voyage not found" };

                    // The shared voyage cancel REST and WebSocket use: every running captain is recalled (which stops
                    // its agent process) before the voyage and its missions are written Cancelled, and the event and
                    // broadcasts are written.
                    VoyageCancellationResult cancellation = await missionOperations.CancelVoyageAsync(voyage).ConfigureAwait(false);
                    return (object)new { Voyage = cancellation.Voyage, CancelledMissions = cancellation.CancelledMissions.Count };
                });

            register(
                "armada_purge_voyage",
                "Permanently delete a voyage and all its missions, with each mission's dock record, worktree, log files and saved diff. A live voyage or one holding a mission a captain is working is refused. This cannot be undone.",
                new
                {
                    type = "object",
                    properties = new
                    {
                        voyageId = new { type = "string", description = "Voyage ID (vyg_ prefix)" }
                    },
                    required = new[] { "voyageId" }
                },
                async (args) =>
                {
                    VoyageIdArgs request = JsonSerializer.Deserialize<VoyageIdArgs>(args!.Value, _JsonOptions)!;
                    string voyageId = request.VoyageId;
                    Voyage? voyage = await database.Voyages.ReadAsync(voyageId).ConfigureAwait(false);
                    if (voyage == null) return (object)new { Error = "Voyage not found" };

                    WorkPurgeResult purge = await missionOperations.PurgeVoyageAsync(voyage).ConfigureAwait(false);
                    if (!purge.Succeeded)
                        return (object)new { Error = purge.Message, Code = purge.Code };
                    return (object)new { Status = "deleted", VoyageId = voyageId, MissionsDeleted = purge.MissionsDeleted };
                });

            register(
                "armada_delete_voyages",
                "Permanently delete multiple voyages and their associated missions from the database by ID. Voyages that are Open/InProgress or have active missions are skipped. Returns a summary of deleted and skipped entries. This cannot be undone.",
                new
                {
                    type = "object",
                    properties = new
                    {
                        ids = new { type = "array", items = new { type = "string" }, description = "List of voyage IDs to delete (vyg_ prefix)" }
                    },
                    required = new[] { "ids" }
                },
                async (args) =>
                {
                    DeleteMultipleArgs request = JsonSerializer.Deserialize<DeleteMultipleArgs>(args!.Value, _JsonOptions)!;
                    if (request.Ids == null || request.Ids.Count == 0)
                        return (object)new { Error = "ids is required and must not be empty" };

                    DeleteMultipleResult result = await missionOperations.PurgeVoyagesAsync(
                        request.Ids,
                        id => database.Voyages.ReadAsync(id)).ConfigureAwait(false);
                    return (object)result;
                });
        }

        private static async Task<VoyageStatusReadScope?> ReadVoyageStatusReadScopeAsync(
            DatabaseDriver database,
            AuthContext caller,
            string voyageId)
        {
            string? tenantId;
            string? userId;
            Voyage? voyage;
            AuthContext? missionCaller = null;

            if (!String.IsNullOrWhiteSpace(caller.MissionId))
            {
                tenantId = OwnershipPolicy.TenantOf(caller);
                userId = OwnershipPolicy.UserOf(caller);
                voyage = await McpMissionEvidenceScope.ReadVoyageAsync(database, caller, voyageId).ConfigureAwait(false);
                missionCaller = caller;
            }
            else
            {
                voyage = await CallerScopedRead.ReadVoyageAsync(database, caller, voyageId).ConfigureAwait(false);
                if (caller.IsAdmin)
                {
                    tenantId = null;
                    userId = null;
                }
                else if (caller.IsTenantAdmin)
                {
                    tenantId = caller.TenantId;
                    userId = null;
                }
                else
                {
                    tenantId = caller.TenantId;
                    userId = caller.UserId;
                }
            }

            return voyage == null ? null : new VoyageStatusReadScope(voyage, tenantId, userId, missionCaller);
        }

        private static async Task<Dictionary<string, long>> CountVoyageMissionStatusesAsync(
            DatabaseDriver database,
            string voyageId,
            VoyageStatusReadScope readScope)
        {
            if (readScope.MissionCaller == null)
            {
                VoyageMissionSummary summary = await database.Missions.ReadVoyageMissionSummaryAsync(
                    voyageId, tenantId: readScope.TenantId, userId: readScope.UserId).ConfigureAwait(false);
                return summary.StatusCounts.ToDictionary(kvp => kvp.Key.ToString(), kvp => kvp.Value);
            }

            // A mission caller counts rows through the owner rule, so a voyage mission stored without a user
            // still counts toward the default owner; the scoped summary query matches stored values exactly.
            Dictionary<string, long> counts = new Dictionary<string, long>(StringComparer.Ordinal);
            List<Mission> missions = await ReadAllVoyageMissionsAsync(database, voyageId, readScope).ConfigureAwait(false);
            foreach (Mission mission in missions)
            {
                string state = mission.Status.ToString();
                counts.TryGetValue(state, out long count);
                counts[state] = count + 1;
            }
            return counts;
        }

        private static async Task<Dictionary<string, int>> CountVoyageMissionAssignmentsAsync(
            DatabaseDriver database,
            string voyageId,
            VoyageStatusReadScope readScope)
        {
            Dictionary<string, int> counts = new Dictionary<string, int>(StringComparer.Ordinal);
            EnumerationQuery query = new EnumerationQuery { VoyageId = voyageId, PageSize = 1000 };
            while (true)
            {
                EnumerationResult<MissionSummary> page = readScope.MissionCaller != null
                    ? await database.Missions.EnumerateMissionSummariesAsync(query).ConfigureAwait(false)
                    : readScope.TenantId == null
                    ? await database.Missions.EnumerateMissionSummariesAsync(query).ConfigureAwait(false)
                    : readScope.UserId == null
                        ? await database.Missions.EnumerateMissionSummariesAsync(readScope.TenantId, query).ConfigureAwait(false)
                        : await database.Missions.EnumerateMissionSummariesAsync(readScope.TenantId, readScope.UserId, query).ConfigureAwait(false);
                foreach (MissionSummary mission in page.Objects)
                {
                    if (readScope.MissionCaller != null
                        && !McpMissionEvidenceScope.SameOwner(readScope.MissionCaller, mission.TenantId, mission.UserId))
                        continue;
                    string state = mission.AssignmentState.ToString();
                    counts.TryGetValue(state, out int count);
                    counts[state] = count + 1;
                }

                if (page.PageNumber >= page.TotalPages) break;
                query.PageNumber = page.PageNumber + 1;
            }
            return counts;
        }

        private static async Task<List<Mission>> ReadAllVoyageMissionsAsync(
            DatabaseDriver database,
            string voyageId,
            VoyageStatusReadScope readScope)
        {
            List<Mission> missions = new List<Mission>();
            EnumerationQuery query = new EnumerationQuery { VoyageId = voyageId, PageSize = 1000 };
            while (true)
            {
                EnumerationResult<Mission> page = readScope.MissionCaller != null
                    ? await database.Missions.EnumerateAsync(query).ConfigureAwait(false)
                    : readScope.TenantId == null
                    ? await database.Missions.EnumerateAsync(query).ConfigureAwait(false)
                    : readScope.UserId == null
                        ? await database.Missions.EnumerateAsync(readScope.TenantId, query).ConfigureAwait(false)
                        : await database.Missions.EnumerateAsync(readScope.TenantId, readScope.UserId, query).ConfigureAwait(false);
                if (readScope.MissionCaller != null)
                {
                    foreach (Mission mission in page.Objects)
                    {
                        if (McpMissionEvidenceScope.SameOwner(readScope.MissionCaller, mission.TenantId, mission.UserId))
                            missions.Add(mission);
                    }
                }
                else
                {
                    missions.AddRange(page.Objects);
                }
                if (page.PageNumber >= page.TotalPages) break;
                query.PageNumber = page.PageNumber + 1;
            }
            return missions;
        }

        private sealed class VoyageStatusReadScope
        {
            /// <summary>Create a status read scope after the voyage is authorized.</summary>
            /// <param name="voyage">The visible voyage.</param>
            /// <param name="tenantId">Tenant filter for mission rows, or null for global scope.</param>
            /// <param name="userId">User filter for mission rows, or null for tenant or global scope.</param>
            public VoyageStatusReadScope(Voyage voyage, string? tenantId, string? userId, AuthContext? missionCaller)
            {
                Voyage = voyage;
                TenantId = tenantId;
                UserId = userId;
                MissionCaller = missionCaller;
            }

            /// <summary>Voyage metadata that the caller may read.</summary>
            public Voyage Voyage { get; }
            /// <summary>Tenant filter that applies to mission rows.</summary>
            public string? TenantId { get; }
            /// <summary>User filter that applies to mission rows.</summary>
            public string? UserId { get; }
            /// <summary>Mission caller whose shared evidence rule filters voyage members, or null for operator scope.</summary>
            public AuthContext? MissionCaller { get; }
        }

        private static object BuildSlimMissionStatus(Mission mission, List<string>? includeFields, bool includeDescription)
        {
            HashSet<string> fields = new HashSet<string>(includeFields ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
            bool defaultSlim = fields.Count == 0;
            return new
            {
                mission.Id,
                Title = defaultSlim || fields.Contains("titles") ? mission.Title : null,
                Status = defaultSlim || fields.Contains("statuses") ? mission.Status : (MissionStatusEnum?)null,
                Persona = defaultSlim || fields.Contains("persona") ? mission.Persona : null,
                PreferredModel = defaultSlim || fields.Contains("model") ? mission.PreferredModel : null,
                CommitHash = defaultSlim || fields.Contains("commitHashes") ? mission.CommitHash : null,
                DependsOnMissionId = defaultSlim || fields.Contains("dependsOn") ? mission.DependsOnMissionId : null,
                PrestagedFiles = fields.Contains("prestaged") ? mission.PrestagedFiles : null,
                mission.AssignmentState,
                mission.AssignmentHoldReason,
                mission.AssignmentHoldEntityId,
                mission.CaptainId,
                mission.ProcessId,
                mission.DockId,
                mission.BranchName,
                mission.FailureReason,
                mission.CreatedUtc,
                mission.LastUpdateUtc,
                mission.StartedUtc,
                mission.CompletedUtc,
                Description = includeDescription ? TruncateForStatus(mission.Description, 4096) : null,
                AgentOutput = defaultSlim || fields.Contains("output") ? TruncateForStatus(mission.AgentOutput, 4096) : null
            };
        }

        private static object? TruncateForStatus(string? value, int maxChars)
        {
            if (String.IsNullOrEmpty(value)) return null;
            if (value.Length <= maxChars) return new { Text = value, Truncated = false, FullLength = value.Length };
            return new { Text = value.Substring(0, maxChars), Truncated = true, FullLength = value.Length };
        }
    }
}
