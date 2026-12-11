namespace Armada.Helm.Commands
{
    using System.ComponentModel;
    using System.IO;
    using System.Collections.Generic;
    using System.Linq;
    using System.Net.Http;
    using System.Text.Json;
    using System.Text.Json.Nodes;
    using System.Text.Json.Serialization;
    using System.Threading;
    using Spectre.Console.Cli;
    using SyslogLogging;
    using Armada.Core;
    using Armada.Core.Database;
    using Armada.Core.Recovery;
    using Armada.Core.Services;
    using Armada.Core.Services.Interfaces;
    using Armada.Core.Settings;
    using Armada.Runtimes;
    using Armada.Server;
    using Armada.Server.Mcp;

    /// <summary>
    /// Run Armada as an MCP server over stdio (stdin/stdout).
    /// Designed to be launched by Codex, Claude Code, or other MCP clients as a subprocess.
    /// </summary>
    [Description("Run MCP server over stdio for direct MCP client integration")]
    public class McpStdioCommand : AsyncCommand<McpStdioSettings>
    {
        #region Public-Methods

        /// <inheritdoc />
        protected override async Task<int> ExecuteAsync(CommandContext context, McpStdioSettings settings, CancellationToken cancellationToken)
        {
            // Load settings using Armada's configured serializer/options so camelCase settings.json is honored.
            ArmadaSettings armadaSettings = await ArmadaSettings.LoadAsync().ConfigureAwait(false);
            armadaSettings.InitializeDirectories();

            // Quiet logging -- stderr only, no console (stdout is the MCP transport)
            LoggingModule logging = new LoggingModule();
            logging.Settings.EnableConsole = false;
            logging.Settings.FileLogging = FileLoggingMode.FileWithDate;
            if (!Directory.Exists(armadaSettings.LogDirectory))
                Directory.CreateDirectory(armadaSettings.LogDirectory);
            logging.Settings.LogFilename = Path.Combine(armadaSettings.LogDirectory, "mcp-stdio.log");

            // Initialize database using DatabaseDriverFactory (supports SQLite, MySQL, PostgreSQL, SQL Server)
            DatabaseDriver database = DatabaseDriverFactory.Create(armadaSettings.Database, logging);
            await database.InitializeAsync().ConfigureAwait(false);

            // Create stdio MCP server
            ArmadaMcpStdioServer mcpServer = new ArmadaMcpStdioServer();
            mcpServer.ServerName = Constants.ProductName;
            mcpServer.ServerVersion = Constants.ProductVersion;

            // Register all Armada tools
            IGitService git = new GitService(logging, database: database);
            HttpClient codeIndexHttpClient = new HttpClient();
            IEmbeddingClient embeddingClient = await EmbeddingClientFactory.CreateAsync(armadaSettings, database, logging, codeIndexHttpClient, cancellationToken).ConfigureAwait(false);
            OpenCodeServerLauncher openCodeServerLauncher = new OpenCodeServerLauncher(armadaSettings, logging, codeIndexHttpClient);
            IInferenceClient inferenceClient = CodeIndexInferenceClientFactory.Create(armadaSettings, logging, codeIndexHttpClient);
            Armada.Core.Services.Pricing.WeathertopPricingService weathertopPricing = new Armada.Core.Services.Pricing.WeathertopPricingService(armadaSettings.Weathertop, logging);
            try
            {
                await openCodeServerLauncher.StartAsync(cancellationToken).ConfigureAwait(false);
                weathertopPricing.Start();
                ICodeIndexService codeIndexService = new CodeIndexService(logging, database, armadaSettings, git, embeddingClient, inferenceClient);
                RegisterTools(WithRequiredArgumentGuard(mcpServer.RegisterTool), database, armadaSettings, logging, git, codeIndexService, weathertopPricing);

                // Run until stdin closes or process is killed
                using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                Console.CancelKeyPress += (s, e) =>
                {
                    e.Cancel = true;
                    cts.Cancel();
                };

                // The stdio host runs in-process with this machine's settings file and database
                // credentials, so its caller is the local operator. The identity is set explicitly
                // here; no tool falls back to a default context when a caller is missing.
                Armada.Core.Models.AuthContext localOperator = Armada.Core.Models.AuthContext.Authenticated(
                    Constants.DefaultTenantId,
                    Constants.DefaultUserId,
                    true,
                    true,
                    "LocalStdio",
                    null,
                    "Local stdio operator");
                using (McpCallerContext.Begin(localOperator))
                {
                    await mcpServer.RunAsync(cts.Token).ConfigureAwait(false);
                }
            }
            finally
            {
                weathertopPricing.Dispose();
                openCodeServerLauncher.Dispose();
            }

            return 0;
        }

        /// <summary>
        /// Wrap a stdio tool registration so a call that omits an argument the tool's input schema lists as required,
        /// or sends it as null, is answered with a tool error that names the missing arguments, and the handler is not
        /// run. The stdio server answers that error with the request id, so the client reads a clear refusal for that
        /// call and the session keeps serving later calls. Arguments are checked after the transport normalised them.
        /// </summary>
        /// <param name="register">The transport's registration delegate.</param>
        /// <returns>A registration delegate that installs the guard on every tool.</returns>
        public static RegisterToolDelegate WithRequiredArgumentGuard(RegisterToolDelegate register)
        {
            if (register == null) throw new ArgumentNullException(nameof(register));
            return (name, description, inputSchema, handler) =>
            {
                List<string> required = ReadRequiredArgumentNames(inputSchema);
                if (required.Count == 0 || handler == null)
                {
                    register(name, description, inputSchema, handler!);
                    return;
                }

                register(name, description, inputSchema, async args =>
                {
                    List<string> missing = FindMissingArguments(required, args);
                    if (missing.Count > 0)
                    {
                        return new RequiredArgumentError
                        {
                            Error = "missing required argument(s) for " + name + ": " + String.Join(", ", missing)
                        };
                    }
                    return await handler(args).ConfigureAwait(false);
                });
            };
        }

        /// <summary>
        /// Build the local service graph the stdio host runs against and register every Armada MCP tool
        /// with it. The stdio host supplies the same services the admiral supplies to its HTTP MCP
        /// endpoint, so each tool that depends on an optional service behaves the same on both hosts.
        /// </summary>
        /// <param name="register">Tool registration delegate.</param>
        /// <param name="database">Initialized database driver.</param>
        /// <param name="armadaSettings">Loaded settings.</param>
        /// <param name="logging">Logging module.</param>
        /// <param name="git">Git service shared with the code index.</param>
        /// <param name="codeIndexService">Optional code index service.</param>
        /// <param name="weathertopPricing">Optional started Weathertop pricing service; when omitted, a non-started local instance is registered.</param>
        public static void RegisterTools(
            RegisterToolDelegate register,
            DatabaseDriver database,
            ArmadaSettings armadaSettings,
            LoggingModule logging,
            IGitService git,
            ICodeIndexService? codeIndexService,
            Armada.Core.Services.Pricing.WeathertopPricingService? weathertopPricing = null)
        {
            if (register == null) throw new ArgumentNullException(nameof(register));
            if (database == null) throw new ArgumentNullException(nameof(database));
            if (armadaSettings == null) throw new ArgumentNullException(nameof(armadaSettings));
            if (logging == null) throw new ArgumentNullException(nameof(logging));
            if (git == null) throw new ArgumentNullException(nameof(git));

            IDockService dockService = new DockService(logging, database, armadaSettings, git);
            ICaptainService captainService = new CaptainService(logging, database, armadaSettings, git, dockService);
            IPromptTemplateService promptTemplateService = new PromptTemplateService(database, logging, armadaSettings.AdditionalPromptTemplates);
            IMessageTemplateService messageTemplateService = new MessageTemplateService(logging, promptTemplateService);
            IMissionService missionService = new MissionService(logging, database, armadaSettings, dockService, captainService, promptTemplateService, git);
            IVoyageService voyageService = new VoyageService(logging, database);
            IAdmiralService admiral = new AdmiralService(logging, database, armadaSettings, captainService, missionService, voyageService, dockService);
            AgentRuntimeFactory runtimeFactory = new AgentRuntimeFactory(logging, armadaSettings.CodeIndex.OpenCodeServer, armadaSettings.ModelProviders);
            runtimeFactory.AdmiralSecretNames = () => CaptainEnvironmentScrub.ConfiguredNames(armadaSettings);
            runtimeFactory.ClaudeCodeEntrypoint = () => armadaSettings.ClaudeCodeEntrypoint;
            AgentLifecycleHandler agentLifecycle = new AgentLifecycleHandler(
                logging,
                database,
                armadaSettings,
                runtimeFactory,
                admiral,
                messageTemplateService,
                promptTemplateService,
                null,
                (_, _, _, _, _, _, _, _) => Task.CompletedTask);

            IMergeFailureClassifier mergeFailureClassifier = new MergeFailureClassifier();
            LandingService landingService = new LandingService(logging, database, armadaSettings, git);
            ObjectiveService objectiveService = new ObjectiveService(database);
            IncidentService incidentService = new IncidentService(database);
            WorkflowProfileService workflowProfileService = new WorkflowProfileService(database, logging);
            VesselReadinessService readinessService = new VesselReadinessService(database, workflowProfileService, logging);
            CheckRunService checkRunService = new CheckRunService(database, workflowProfileService, readinessService, logging);
            ObjectiveDispatchPreviewService objectiveDispatchPreviewService = new ObjectiveDispatchPreviewService(
                database,
                workflowProfileService,
                readinessService,
                git,
                armadaSettings);
            MergeQueueService concreteMergeQueue = new MergeQueueService(logging, database, armadaSettings, git, mergeFailureClassifier, codeIndexService: codeIndexService);
            IntegrationCandidateValidator integrationValidator = new IntegrationCandidateValidator(
                logging, database, armadaSettings, checkRunService, workflowProfileService);
            landingService.SetIntegrationValidator(integrationValidator);
            concreteMergeQueue.SetIntegrationValidator(integrationValidator);
            IMergeQueueService mergeQueueService = concreteMergeQueue;

            // The mission status transition tool refuses without the shared transition service, so the
            // stdio host builds it the same way the admiral does, over its own landing handler.
            Func<string, string, string?, string?, string?, string?, string?, string?, Task> emitEvent = (_, _, _, _, _, _, _, _) => Task.CompletedTask;
            armadaSettings.RemoteTrigger ??= new RemoteTriggerSettings();
            IRemoteTriggerService remoteTriggerService = new RemoteTriggerService(
                armadaSettings.RemoteTrigger,
                new RemoteTriggerHttpClient(logging),
                new AgentWakeProcessHost(logging),
                database,
                logging);
            MissionLandingHandler missionLanding = new MissionLandingHandler(
                logging,
                database,
                armadaSettings,
                git,
                mergeQueueService,
                landingService,
                new AutoLandEvaluator(),
                new ConventionChecker(),
                new CriticalTriggerEvaluator(),
                messageTemplateService,
                promptTemplateService,
                dockService,
                remoteTriggerService,
                null,
                codeIndexService);
            MissionStatusTransitionService statusTransitions = new MissionStatusTransitionService(
                database,
                admiral,
                missionService,
                git,
                agentLifecycle.IsMissionProcessActiveAsync,
                missionLanding.HandleMissionCompleteAsync,
                emitEvent,
                logging);

            // The record-backed services the admiral supplies to its HTTP MCP endpoint act on the shared database
            // and this host's storage, so the stdio host supplies them too. Services that live only inside the
            // running admiral process (the dispatch hold, the objective scheduler, planning and refinement session
            // coordinators, harbor jobs and the context index)
            // are not built here; their tools remain listed and return Unavailable when called.
            DeploymentEnvironmentService environmentService = new DeploymentEnvironmentService(database, workflowProfileService, logging);
            ReleaseWebhookDispatcher? releaseWebhookDispatcher = armadaSettings.CdWebhook != null && armadaSettings.CdWebhook.IsConfigured()
                ? new ReleaseWebhookDispatcher(armadaSettings.CdWebhook, logging)
                : null;
            ReleaseService releaseService = new ReleaseService(database, workflowProfileService, logging, releaseWebhookDispatcher);
            DeploymentService deploymentService = new DeploymentService(database, workflowProfileService, environmentService, checkRunService, logging);
            RunbookService runbookService = new RunbookService(database, logging);
            CaptainQuarantineService captainQuarantine = new CaptainQuarantineService(database, armadaSettings, logging, new ProviderResetQuotaProbe());
            UnlandedBranchService? unlandedBranches = git is IBranchInventory branchInventory
                ? new UnlandedBranchService(database, branchInventory, logging)
                : null;
            TerminalVoyageMissionReconciler terminalVoyageMissions = new TerminalVoyageMissionReconciler(logging, database, git);
            DiskLifecycleService diskLifecycle = new DiskLifecycleService(database, armadaSettings, logging);
            Armada.Core.Services.Pricing.WeathertopPricingService resolvedWeathertopPricing = weathertopPricing
                ?? new Armada.Core.Services.Pricing.WeathertopPricingService(armadaSettings.Weathertop, logging);
            Armada.Core.Database.ReliabilityAttemptProjection reliabilityProjection = Armada.Core.Database.ReliabilityAttemptProjection.Create(database);
            ModelReliabilityScorecardService modelReliabilityScorecard = new ModelReliabilityScorecardService(reliabilityProjection);
            PipelineReliabilityService pipelineReliability = new PipelineReliabilityService(reliabilityProjection);
            VoyageBlockerService voyageBlockers = new VoyageBlockerService(database);
            StageSubmissionService stageSubmissions = new StageSubmissionService(database, logging);
            Armada.Core.Database.StageSpeedStatistics stageSpeedStatistics = Armada.Core.Database.StageSpeedStatistics.Create(database);
            StageSpeedService stageSpeed = new StageSpeedService(database, armadaSettings, stageSpeedStatistics);

            McpToolRegistrar.RegisterAll(
                register,
                database,
                admiral,
                armadaSettings,
                git,
                mergeQueueService,
                dockService,
                landingService,
                onStopCaptain: async (captainId) =>
                {
                    Armada.Core.Models.Captain? captain = await database.Captains.ReadAsync(captainId).ConfigureAwait(false);
                    if (captain != null)
                        await agentLifecycle.HandleStopAgentAsync(captain).ConfigureAwait(false);
                },
                agentLifecycle: agentLifecycle,
                templateService: promptTemplateService,
                logging: logging,
                remoteTriggerService: remoteTriggerService,
                codeIndexService: codeIndexService,
                checkRunService: checkRunService,
                objectiveService: objectiveService,
                releaseService: releaseService,
                cdWebhookDispatcher: releaseWebhookDispatcher,
                deploymentService: deploymentService,
                runbookService: runbookService,
                incidentService: incidentService,
                captainQuarantine: captainQuarantine,
                unlandedBranches: unlandedBranches,
                diskLifecycle: diskLifecycle,
                terminalVoyageMissions: terminalVoyageMissions,
                objectiveDispatchPreviewService: objectiveDispatchPreviewService,
                statusTransitions: statusTransitions,
                missionService: missionService,
                weathertopPricing: resolvedWeathertopPricing,
                modelReliabilityScorecard: modelReliabilityScorecard,
                pipelineReliability: pipelineReliability,
                voyageBlockers: voyageBlockers,
                stageSubmissions: stageSubmissions,
                stageSpeed: stageSpeed);
        }

        #endregion

        #region Private-Members

        private static readonly JsonSerializerOptions _SchemaReadOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        };

        #endregion

        #region Private-Methods

        private static List<string> ReadRequiredArgumentNames(object? inputSchema)
        {
            List<string> names = new List<string>();
            if (inputSchema == null) return names;
            try
            {
                string json = JsonSerializer.Serialize(inputSchema, inputSchema.GetType());
                RequiredArgumentSchema? schema = JsonSerializer.Deserialize<RequiredArgumentSchema>(json, _SchemaReadOptions);
                if (schema?.Required == null) return names;
                foreach (string? entry in schema.Required)
                {
                    if (!String.IsNullOrWhiteSpace(entry) && !names.Contains(entry!, StringComparer.Ordinal)) names.Add(entry!);
                }
            }
            catch (JsonException)
            {
                // A schema whose required list is not a list of names declares no checkable requirement.
                names.Clear();
            }
            catch (NotSupportedException)
            {
                names.Clear();
            }
            return names;
        }

        private static List<string> FindMissingArguments(List<string> required, JsonElement? args)
        {
            Dictionary<string, JsonNode?>? supplied = null;
            if (args.HasValue)
            {
                try
                {
                    supplied = args.Value.Deserialize<Dictionary<string, JsonNode?>>();
                }
                catch (JsonException)
                {
                    supplied = null;
                }
            }

            List<string> missing = new List<string>();
            foreach (string name in required)
            {
                if (supplied == null || !supplied.TryGetValue(name, out JsonNode? value) || value == null)
                    missing.Add(name);
            }
            return missing;
        }

        #endregion

        #region Private-Classes

        private sealed class RequiredArgumentSchema
        {
            [JsonPropertyName("required")]
            public List<string?>? Required { get; set; } = null;
        }

        private sealed class RequiredArgumentError
        {
            public string Error { get; set; } = String.Empty;
        }

        #endregion
    }
}
