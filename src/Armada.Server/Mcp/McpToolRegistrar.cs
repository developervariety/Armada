namespace Armada.Server.Mcp
{
    using System;
    using System.Collections.Generic;
    using System.Text.Json;
    using System.Threading.Tasks;
    using Armada.Server;
    using Armada.Core.Database;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Core.Services.Interfaces;
    using Armada.Core.Settings;
    using Armada.Server.Mcp.Tools;
    using SyslogLogging;

    /// <summary>
    /// Delegate matching the RegisterTool signature shared by MCP transports.
    /// </summary>
    public delegate void RegisterToolDelegate(
        string name,
        string description,
        object inputSchema,
        Func<JsonElement?, Task<object>> handler);

    /// <summary>
    /// Registers all Armada MCP tools on any MCP server transport.
    /// </summary>
    public static class McpToolRegistrar
    {
        /// <summary>
        /// Register all Armada tools using the provided registration delegate.
        /// </summary>
        /// <param name="register">Tool registration delegate.</param>
        /// <param name="database">Database driver for direct queries.</param>
        /// <param name="admiral">Admiral service for orchestration operations.</param>
        /// <param name="settings">Application settings for log/diff paths.</param>
        /// <param name="git">Git service for diff operations.</param>
        /// <param name="mergeQueue">Merge queue service.</param>
        /// <param name="dockService">Dock service for dock management.</param>
        /// <param name="landingService">Landing service for retry landing operations.</param>
        /// <param name="onStop">Callback to stop the server.</param>
        /// <param name="onStopCaptain">Callback to kill a captain's agent process by captain ID. Called before RecallCaptainAsync.</param>
        /// <param name="agentLifecycle">Agent lifecycle handler used for captain model validation.</param>
        /// <param name="templateService">Prompt template service for template operations.</param>
        /// <param name="logging">Logging module for tools that need validation services.</param>
        /// <param name="remoteTriggerService">Remote trigger service for event-driven wake-up integration.</param>
        /// <param name="codeIndexService">Code index service for search and context-pack tools.</param>
        /// <param name="checkRunService">Optional structured check-run service for delivery checks.</param>
        /// <param name="objectiveService">Optional objective service for scope capture workflows.</param>
        /// <param name="planningSessionCoordinator">Optional planning coordinator for scope readiness workflows.</param>
        /// <param name="objectiveRefinementCoordinator">Optional refinement coordinator for backlog refinement workflows.</param>
        /// <param name="releaseService">Optional release service for delivery release workflows.</param>
        /// <param name="deploymentService">Optional deployment service for delivery deployment workflows.</param>
        /// <param name="runbookService">Optional runbook service for guided operational workflows.</param>
        /// <param name="incidentService">Optional incident service for operational incident workflows.</param>
        /// <param name="objectiveScheduler">Optional autonomous objective scheduler for scheduler control tools.</param>
        /// <param name="captainQuarantine">Optional captain quarantine service enabling the bench and unbench tools.</param>
        /// <param name="unlandedBranches">Optional unlanded-branch reporting service enabling armada_unlanded_branches.</param>
        /// <param name="objectiveDispatchPreviewService">Optional read-only objective dispatch preview service.</param>
        /// <param name="missionService">Optional mission service enabling armada_review_hold and armada_handoff_hold.</param>
        /// <param name="captainAdministration">Shared captain stop-all and deletion service. When null, one is built from <paramref name="admiral"/> and the supplied session coordinators.</param>
        /// <param name="missionOperations">Shared mission and voyage operations (cancel, purge, restart). When null, one is built from <paramref name="admiral"/>, <paramref name="settings"/> and <paramref name="dockService"/> that writes no events.</param>
        /// <param name="askActions">Optional saved-chat proposal gate. Standalone tools keep their ordinary behavior.</param>
        /// <param name="askThreads">Optional saved Ask conversation service enabling the read-only conversation tools.</param>
        /// <param name="askToolPermissions">Optional native tool permission service enabling the permission prompt tool; a host without one, such as the stdio server, does not register the tool.</param>
        /// <param name="batteryRuns">Optional fixture battery service; without one the battery packs tool reports itself unavailable.</param>
        /// <param name="vesselCheckoutImportService">Optional local checkout service; its discovery and import tools remain registered with named unavailable results when absent.</param>
        /// <param name="weathertopPricing">Optional Weathertop rate-card service enabling get_usage_pricing_status and estimate_usage_cost.</param>
        /// <param name="modelReliabilityScorecard">Optional model reliability scorecard service enabling armada_model_reliability.</param>
        /// <param name="pipelineReliability">Optional pipeline reliability service enabling armada_pipeline_reliability.</param>
        /// <param name="voyageBlockers">Optional voyage blocker service enabling armada_voyage_blockers.</param>
        /// <param name="stageSubmissions">Optional typed stage submission service enabling armada_submit_plan/verdict/result.</param>
        /// <param name="stageSpeed">Optional stage speed service enabling armada_stage_speed.</param>
        public static void RegisterAll(
            RegisterToolDelegate register,
            DatabaseDriver database,
            IAdmiralService admiral,
            ArmadaSettings? settings = null,
            IGitService? git = null,
            IMergeQueueService? mergeQueue = null,
            IDockService? dockService = null,
            ILandingService? landingService = null,
            Action? onStop = null,
            Func<string, Task>? onStopCaptain = null,
            AgentLifecycleHandler? agentLifecycle = null,
            IPromptTemplateService? templateService = null,
            LoggingModule? logging = null,
            IRemoteTriggerService? remoteTriggerService = null,
            ICodeIndexService? codeIndexService = null,
            CheckRunService? checkRunService = null,
            ObjectiveService? objectiveService = null,
            PlanningSessionCoordinator? planningSessionCoordinator = null,
            ObjectiveRefinementCoordinator? objectiveRefinementCoordinator = null,
            ReleaseService? releaseService = null,
            IReleaseWebhookDispatcher? cdWebhookDispatcher = null,
            DeploymentService? deploymentService = null,
            RunbookService? runbookService = null,
            IncidentService? incidentService = null,
            AutonomousObjectiveScheduler? objectiveScheduler = null,
            ICaptainQuarantineService? captainQuarantine = null,
            UnlandedBranchService? unlandedBranches = null,
            Armada.Core.Services.DiskLifecycleService? diskLifecycle = null,
            LongRunningJobService? longRunningJobs = null,
            Armada.Core.Services.DispatchHold? dispatchHold = null,
            Armada.Core.Services.TerminalVoyageMissionReconciler? terminalVoyageMissions = null,
            ObjectiveDispatchPreviewService? objectiveDispatchPreviewService = null,
            MissionStatusTransitionService? statusTransitions = null,
            Armada.Core.Services.HarborJobService? harborJobs = null,
            Armada.Core.Services.Interfaces.ITypedDecisionClient? typedDecisionClient = null,
            Armada.Core.Services.TypedDecisionRecorder? typedDecisionRecorder = null,
            Armada.Core.Services.TypedDecisionEvalService? typedDecisionEval = null,
            Armada.Core.Services.TypedDecisions.TypedDecisionSampleStore? typedDecisionSamples = null,
            Armada.Core.Services.PapercutMergeAdapter? papercutMergeAdapter = null,
            Armada.Core.Services.InboxTriageAdapter? inboxTriageAdapter = null,
            Armada.Core.Services.FollowUpRoutingAdapter? followUpRoutingAdapter = null,
            Armada.Core.Services.TypedChangeQualityAdapter? changeQualityAdapter = null,
            Armada.Core.Services.TypedDispatchStalenessAdapter? dispatchStalenessAdapter = null,
            Armada.Core.Services.Interfaces.IFollowUpRouter? changeQualityFollowUpRouter = null,
            Armada.Core.Context.ContextRetrievalService? contextRetrieval = null,
            Armada.Core.Services.Interfaces.IMissionService? missionService = null,
            CaptainAdministrationService? captainAdministration = null,
            MissionOperations? missionOperations = null,
            AskActionService? askActions = null,
            VesselCheckoutImportService? vesselCheckoutImportService = null,
            CaptainModelProbeService? captainModelProbe = null,
            AskThreadService? askThreads = null,
            AskToolPermissionService? askToolPermissions = null,
            BatteryRunService? batteryRuns = null,
            Armada.Core.Services.Pricing.WeathertopPricingService? weathertopPricing = null,
            ModelReliabilityScorecardService? modelReliabilityScorecard = null,
            PipelineReliabilityService? pipelineReliability = null,
            VoyageBlockerService? voyageBlockers = null,
            StageSubmissionService? stageSubmissions = null,
            StageSpeedService? stageSpeed = null)
        {
            // Every tool's abbreviated id arguments resolve at this one seam before the tool runs.
            register = McpAbbreviatedIdArguments.Wrap(register, database);
            if (askActions != null) register = askActions.Wrap(register);
            ArmadaSettings effectiveSettings = settings ?? new ArmadaSettings();
            missionOperations = missionOperations ?? new MissionOperations(
                database,
                effectiveSettings,
                dockService,
                (captainId, token) => admiral.RecallCaptainAsync(captainId, token),
                OperationNotifier.None,
                logging);
            longRunningJobs = longRunningJobs ?? new LongRunningJobService();

            McpStatusTools.Register(register, admiral, onStop);
            McpLongRunningJobTools.Register(register, longRunningJobs);
            McpEnumerateTools.Register(register, database, mergeQueue);
            McpFleetTools.Register(register, database);
            McpVesselTools.Register(register, database, dockService, missionOperations);
            McpVesselCheckoutTools.Register(register, vesselCheckoutImportService);
            McpVoyageTools.Register(register, database, admiral, settings, onStopCaptain, logging, codeIndexService, objectiveService, longRunningJobs, objectiveDispatchPreviewService, dispatchStalenessAdapter, missionOperations);
            McpMissionTools.Register(register, database, admiral, settings, git, landingService, statusTransitions, missionOperations, longRunningJobs);

            // The mission change summary resolves its mission, vessel and both commits from the caller and recorded
            // mission evidence, so it sits in the caller-scoped catalogue beside unified recall.
            McpMissionChangeSummaryTools.Register(register, database, effectiveSettings, git, logging);
            McpMissionAttemptTools.Register(register, database);
            McpBatteryTools.Register(register, batteryRuns, database);
            if (captainAdministration == null)
            {
                captainAdministration = new CaptainAdministrationService(database, (captainId, token) => admiral.RecallCaptainAsync(captainId, token), logging);
                if (agentLifecycle != null)
                {
                    captainAdministration.StopProcess = agentLifecycle.HandleStopAgentAsync;
                    captainAdministration.ValidateModel = agentLifecycle.ValidateCaptainModelDetailedAsync;
                }
                captainAdministration.AttachSessionCoordinators(planningSessionCoordinator, objectiveRefinementCoordinator);
            }
            McpCaptainTools.Register(register, database, admiral, settings, onStopCaptain, agentLifecycle, logging, captainQuarantine, captainAdministration, missionOperations.Notifier, captainModelProbe);
            McpCaptainDiagnosticsTools.Register(register, database, codeIndexService);
            if (unlandedBranches != null) McpUnlandedBranchTools.Register(register, unlandedBranches);
            McpCampaignStatusTools.Register(register, database);
            McpDispatchHoldTools.Register(register, database, dispatchHold, longRunningJobs);
            McpSignalTools.Register(register, database);
            McpEventTools.Register(register, database, missionOperations.Notifier);
            McpTokenUsageTools.Register(register, database);
            McpProductionTools.Register(register, database);
            McpPapercutTools.Register(register, database, papercutMergeAdapter);
            McpMemoryProposalTools.Register(register, database);
            McpAskThreadTools.Register(register, askThreads);
            if (askToolPermissions != null) McpAskToolPermissionTools.Register(register, askToolPermissions);
            if (logging != null) McpInboxTools.Register(register, database, logging, inboxTriageAdapter);
            McpDockTools.Register(register, database, dockService, missionOperations.Notifier);
            if (logging != null) McpPlaybookTools.Register(register, database, logging);
            if (mergeQueue != null) McpMergeQueueTools.Register(register, mergeQueue, longRunningJobs, database, missionOperations.Notifier, git);
            if (checkRunService != null) McpCheckRunTools.Register(register, database, checkRunService);
            if (objectiveService != null) McpObjectiveTools.Register(register, database, objectiveService, planningSessionCoordinator, objectiveRefinementCoordinator, objectiveDispatchPreviewService);
            if (releaseService != null) McpReleaseTools.Register(register, releaseService);
            if (cdWebhookDispatcher != null) McpCdWebhookTools.Register(register, cdWebhookDispatcher);
            if (deploymentService != null) McpDeploymentTools.Register(register, deploymentService);
            if (runbookService != null) McpRunbookTools.Register(register, runbookService);
            if (logging != null)
            {
                WorkflowProfileService workflowProfiles = new WorkflowProfileService(database, logging);
                DeploymentEnvironmentService environments = new DeploymentEnvironmentService(database, workflowProfiles, logging);
                McpWorkflowProfileTools.Register(register, database, workflowProfiles);
                McpEnvironmentTools.Register(register, environments);
                if (runbookService != null)
                    McpOperationalAssetTools.Register(register, database, workflowProfiles, environments, runbookService);
            }
            if (incidentService != null) McpIncidentTools.Register(register, incidentService, objectiveService);
            if (objectiveService != null) McpObjectiveSchedulerTools.Register(register, objectiveScheduler, database, objectiveService);
            if (templateService != null) McpPromptTemplateTools.Register(register, database, templateService);
            McpPersonaTools.Register(register, database);
            McpPipelineTools.Register(register, database);
            ContextRecallBudget contextRecallBudget = new ContextRecallBudget(database, effectiveSettings);
            McpMemoryTools.Register(register, database, logging, effectiveSettings, contextRecallBudget);
            McpSuiteLeaseTools.Register(register, database, logging, persistCommandGrant: effectiveSettings.RequireManagedCaptainCommandLease);

            McpContextSearchTools.Register(register,
                new ContextSearchService(database, contextRetrieval, effectiveSettings.CodeIndex.Enabled ? codeIndexService : null, logging,
                    logging != null ? new ContextSemanticResolver(database, effectiveSettings.ContextRetrieval, logging) : null),
                effectiveSettings.ContextRetrieval, database, contextRecallBudget);

            // The captain-facing typed-decision tools sit in the mission-scoped catalogue beside the
            // memory tools. They need the recorder, which needs a logging module; where none was
            // supplied (a minimal test harness) the tools are simply not registered.
            Armada.Core.Services.TypedDecisionRecorder? typedRecorder = typedDecisionRecorder
                ?? (logging != null ? new Armada.Core.Services.TypedDecisionRecorder(database, logging) : null);
            if (typedRecorder != null)
            {
                // The D26 prior-art premise tool runs the deterministic retriever for the captain's plan.
                // The retriever needs git tracked-content search and branch inventory (a GitService is
                // both); where no git service is available the tool still registers but finds no
                // candidates, and it is dormant until the prior_art decision leaves Off regardless.
                Armada.Core.Services.Interfaces.IPriorArtRetriever? priorArtRetriever =
                    git is Armada.Core.Services.Interfaces.IBranchInventory branchInventory
                        ? new Armada.Core.Services.PriorArtRetriever(
                            new Armada.Core.Services.GitPriorArtSource(git, branchInventory, database, logging), logging)
                        : null;

                McpTypedDecisionTools.Register(
                    register,
                    database,
                    typedDecisionClient,
                    typedRecorder,
                    effectiveSettings,
                    logging,
                    priorArtRetriever);

                // The operator-facing data tools over the same programme: record that a gated outcome
                // was wrong, and report what the host has retained. Operator-scoped, so they are not in
                // the caller-scoped catalogue a mission captain reaches.
                McpTypedDecisionDataTools.Register(
                    register,
                    database,
                    typedRecorder,
                    typedDecisionSamples,
                    () => effectiveSettings.TypedDecisions,
                    logging);
            }
            McpTypedDecisionEvalTools.Register(register, typedDecisionEval);
            if (settings != null) McpBackupTools.Register(register, new DatabaseBackupService(database, settings));
            McpAgentWakeTools.Register(register, remoteTriggerService);
            McpAuditTools.Register(register, database, remoteTriggerService, followUpRoutingAdapter);
            McpChangeQualityTools.Register(register, changeQualityAdapter, changeQualityFollowUpRouter, logging);
            McpArchitectTools.Register(register, database, new ArchitectOutputParser(), admiral, codeIndexService, logging, settings, dispatchStalenessAdapter);
            if (codeIndexService != null)
            {
                McpCodeIndexTools.Register(register, codeIndexService, longRunningJobs);
            }
            if (diskLifecycle != null) McpDiskLifecycleTools.Register(register, diskLifecycle, longRunningJobs);
            if (logging != null) McpTraceTools.Register(register, new TraceRecorder(database, logging));
            if (terminalVoyageMissions != null) McpTerminalVoyageMissionTools.Register(register, terminalVoyageMissions, longRunningJobs);
            McpHarborJobTools.Register(register, harborJobs);
            if (weathertopPricing != null) McpWeathertopTools.Register(register, weathertopPricing, database);
            if (incidentService != null) McpIncidentAutoCloseHoldTools.Register(register, incidentService);
            if (modelReliabilityScorecard != null && pipelineReliability != null) McpReliabilityTools.Register(register, modelReliabilityScorecard, pipelineReliability);
            if (voyageBlockers != null) McpVoyageBlockerTools.Register(register, voyageBlockers);
            McpStageSubmissionTools.Register(register, database, stageSubmissions ?? new StageSubmissionService(database, logging));
            if (stageSpeed != null) McpStageSpeedTools.Register(register, stageSpeed);
            if (missionService != null) McpReviewHoldTools.Register(register, missionService);
            if (missionService != null) McpMissionAutomaticWorkPermissionTools.Register(register, database, missionService);
            if (missionService != null) McpHandoffHoldTools.Register(register, missionService);
            if (missionService != null) McpTerminalLandingContinuationTools.Register(register, missionService);
        }
    }
}
