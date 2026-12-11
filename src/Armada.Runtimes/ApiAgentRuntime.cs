namespace Armada.Runtimes
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.IO;
    using System.Net.Http;
    using System.Text;
    using System.Text.Json;
    using System.Threading;
    using System.Threading.Tasks;
    using Armada.Core;
    using Armada.Core.Models;
    using Armada.Core.Enums;
    using Armada.Core.Services;
    using Armada.Runtimes.Interfaces;
    using Armada.Runtimes.Mcp;
    using Armada.Runtimes.Tools;
    using Armada.Runtimes.Tools.Tasks;
    using PolyPrompt.Clients;
    using PolyPrompt.Models;
    using SyslogLogging;
    using ArmadaToolDefinition = Armada.Runtimes.Tools.ToolDefinition;
    using PolyToolDefinition = PolyPrompt.Models.ToolDefinition;

    /// <summary>
    /// An agent runtime that drives a configured inference <see cref="ModelEndpoint"/> as a captain. Instead of
    /// spawning a CLI harness, it runs an in-process tool-calling loop (via PolyPrompt) over the Armada
    /// built-in coding tools, executing every tool against the mission's working directory. It surfaces the
    /// same <see cref="IAgentRuntime"/> events as a process-backed runtime (started, output, exited), so the
    /// agent lifecycle handler treats it identically. Processless: it uses a synthetic process id and
    /// cooperative cancellation keyed by that id.
    /// </summary>
    public class ApiAgentRuntime : IAgentRuntime, IRuntimeProviderErrorSource
    {
        #region Public-Members

        /// <inheritdoc />
        public string Name => "ApiEndpoint:" + _Endpoint.Name;

        /// <inheritdoc />
        public bool SupportsResume => false;

        /// <inheritdoc />
        public bool SupportsPlanningSessions => false;

        /// <inheritdoc />
        public event Action<int, string>? OnOutputReceived;

        /// <inheritdoc />
        public event Action<int, string>? OnStdoutReceived;

        /// <inheritdoc />
        public event Action<int, RuntimeTokenUsage>? OnTokenUsageReceived;

        /// <inheritdoc />
        public event Action<int, RuntimeTokenUsage>? OnProviderProgressReceived;

        /// <inheritdoc />
        public event Action<int, RuntimeProviderError>? OnProviderErrorReceived;

        /// <summary>
        /// Raised after each conversation compaction pass that replaced at least one tool result. The int parameter
        /// is the process ID; the record says how many results were replaced, how many bytes were removed per tool,
        /// and whether the pass was the hard-ceiling pass. It is a separate channel from the emitted output stream,
        /// which carries only the records a terminal marker and a Judge verdict are parsed from.
        /// </summary>
        public event Action<int, RuntimeContextCompaction>? OnContextCompacted;

        /// <inheritdoc />
        public event Action<int>? OnProcessStarted;

        /// <inheritdoc />
        public event Action<int, int?>? OnProcessExited;

        /// <summary>
        /// Armada MCP tool access for the caller of the next run, or null for none. Only a caller-bound session
        /// credential grants access: the runtime never reads an MCP credential from the launch environment or the
        /// isolation plan, so the admiral launch credential cannot widen what a chat caller may do. A run reads
        /// this value once when it starts.
        /// </summary>
        public CallerMcpToolAccess? McpToolAccess { get; set; } = null;

        /// <summary>
        /// Whether the next run may run shell commands in its workspace through <see cref="Tools.RunCommandTool"/>.
        /// Off by default. The mission launch path turns it on, because a Worker, Test Engineer, Judge or Linter
        /// cannot do its work without git and the vessel's test command. The dashboard chat path leaves it off: a
        /// chat caller is a different principal from a dispatched mission, and a command tool there would hand the
        /// caller a shell in the admiral's container. A run reads this value once when it starts.
        /// </summary>
        public bool CommandToolEnabled { get; set; } = false;

        /// <summary>Opt-in trusted command admission; unsupported launch routes must refuse this requirement.</summary>
        public bool RequireCommandLease { get; set; }

        /// <summary>Trusted assignment-commit barrier, awaited before model calls and MCP/tool setup.</summary>
        public Func<CancellationToken, Task>? BeforeRunAsync { get; set; }

        /// <summary>Trusted notification after this loop, its tools and its synthetic registration have ended.</summary>
        public Action? AfterRun { get; set; }

        /// <summary>Await exact stopped-launch resource cleanup before publishing the exit callback.</summary>
        public Func<Task>? AfterRunAsync { get; set; }

        /// <summary>Server-supplied host-slot admission, never model output or tool arguments.</summary>
        public Func<string, string, int, CancellationToken, Task<IDisposable>>? AdmitCommandAsync { get; set; }

        /// <summary>
        /// Context window of the served model in tokens, when known. The constructor sets it from the endpoint: the
        /// operator-configured window, else the window the model server reported at validation, else null. With a
        /// window, each tool result the model reads is capped at <see cref="ToolOutputWindowPercent"/> of it (at 3.2
        /// characters per token), never below 24,000 bytes and never above the fixed tool-output cap, and older turns
        /// are compacted once the conversation's token estimate passes <see cref="CompactionWindowPercent"/> of the
        /// window. Null keeps the fixed byte thresholds.
        /// </summary>
        public int? ContextWindowTokens
        {
            get => _ContextWindowTokens;
            set => _ContextWindowTokens = value.HasValue && value.Value > 0 ? value : null;
        }

        /// <summary>
        /// Share of the context window one tool result may fill, in percent. Clamped to 1..50; default 12.
        /// </summary>
        public int ToolOutputWindowPercent
        {
            get => _ToolOutputWindowPercent;
            set => _ToolOutputWindowPercent = Math.Clamp(value, 1, 50);
        }

        /// <summary>
        /// Whether an Ollama endpoint's model is loaded with a keep-alive request before the first turn. Default true.
        /// </summary>
        public bool OllamaWarmupEnabled { get; set; } = true;

        /// <summary>
        /// Identical consecutive tool calls before the corrective note; the run stops at twice this number.
        /// Clamped to 2..20; default 3.
        /// </summary>
        public int RepeatedToolCallLimit
        {
            get => _RepeatedToolCallLimit;
            set => _RepeatedToolCallLimit = Math.Clamp(value, 2, 20);
        }


        #endregion

        #region Private-Members

        /// <summary>Hard ceiling for one conversation; a run that is still above it after compaction stops.</summary>
        internal const int MaximumConversationBytes = 8 * 1024 * 1024;

        /// <summary>Size at which older tool results are compacted, well below the hard ceiling.</summary>
        internal const int CompactionThresholdBytes = 1024 * 1024;

        /// <summary>Share of a known context window, in percent, at which the ordinary compaction pass starts.</summary>
        internal const int CompactionWindowPercent = 60;

        /// <summary>Share of a known context window, in percent, at which the forced pass also shrinks protected results.</summary>
        internal const int ForcedCompactionWindowPercent = 90;

        /// <summary>Smallest compaction threshold a known context window can set, in bytes.</summary>
        internal const int MinimumWindowCompactionBytes = 16 * 1024;

        /// <summary>Most recent messages always kept whole, so the model never loses the turn it is mid-way through.</summary>
        internal const int RecentMessagesKeptWhole = 12;

        /// <summary>Prefix of a replaced tool result, so a second pass never compacts the same message twice.</summary>
        internal const string CompactedToolResultMarker = "[compacted]";

        /// <summary>Characters of an unspared tool result kept after compaction, plus a one-line note.
        /// The pairing stays; only the body shrinks.</summary>
        internal const int TruncatedHeadChars = 300;

        /// <summary>Smallest per-result cap a known context window can set, in bytes.</summary>
        internal const int MinimumWindowToolOutputBytes = 24_000;

        /// <summary>Characters per token used to turn a context window into a byte cap.</summary>
        internal const double CharactersPerToken = 3.2;

        /// <summary>Times a cold-load or first-byte-timeout failure is sent again before it ends the run.</summary>
        internal const int ColdLoadRetries = 2;

        /// <summary>Wait before a request that failed on a cold model load is sent again.</summary>
        internal TimeSpan ColdLoadRetryDelay { get; set; } = TimeSpan.FromSeconds(15);

        private int? _ContextWindowTokens = null;
        private int _ToolOutputWindowPercent = 12;
        private int _RepeatedToolCallLimit = RepeatedToolCallGuard.DefaultLimit;

        private sealed class TrackedRun
        {
            internal CancellationTokenSource Cancellation = null!;
            internal readonly TaskCompletionSource<bool> Stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private static readonly ConcurrentDictionary<int, TrackedRun> _Running = new();

        private readonly ModelEndpoint _Endpoint;
        private readonly LoggingModule _Logging;
        private readonly int _MaxIterations;
        private readonly EndpointLaunchOptions _LaunchOptions;
        private readonly Func<ModelEndpoint, LoggingModule, CompletionClientBase> _ClientFactory;
        private HttpClient? _TransportClient;
        private readonly string _Header = "[ApiAgentRuntime] ";
        private StreamWriter? _LogWriter;
        private readonly object _LogLock = new object();

        #endregion

        #region Constructors-and-Factories

        /// <summary>
        /// Instantiate for a specific inference endpoint.
        /// </summary>
        /// <param name="endpoint">The inference model endpoint to drive.</param>
        /// <param name="logging">Logging module.</param>
        /// <param name="maxIterations">Maximum tool-call iterations before the loop stops. Null uses the endpoint
        /// launch option, which defaults to 100. An explicit value is clamped to 1..1000.</param>
        /// <param name="clientFactory">Optional inference-client factory seam for testing; defaults to the
        /// production <see cref="ModelEndpointClientFactory"/>.</param>
        public ApiAgentRuntime(
            ModelEndpoint endpoint,
            LoggingModule logging,
            int? maxIterations = null,
            Func<ModelEndpoint, LoggingModule, CompletionClientBase>? clientFactory = null)
        {
            _Endpoint = endpoint ?? throw new ArgumentNullException(nameof(endpoint));
            _Logging = logging ?? throw new ArgumentNullException(nameof(logging));
            if (!_Endpoint.Enabled) throw new InvalidOperationException("The model endpoint is disabled.");
            if (_Endpoint.Kind != ModelEndpointKindEnum.Inference) throw new InvalidOperationException("The API agent runtime requires an inference endpoint.");
            _LaunchOptions = (_Endpoint.LaunchOptions ?? new EndpointLaunchOptions()).Copy();
            EndpointLaunchOptionsRules.Validate(_LaunchOptions);
            int iterations = maxIterations ?? _LaunchOptions.MaxIterations;
            _MaxIterations = Math.Clamp(iterations, 1, 1000);
            ContextWindowTokens = EndpointContextDiscovery.WindowOf(_Endpoint);
            _ClientFactory = clientFactory ?? new Func<ModelEndpoint, LoggingModule, CompletionClientBase>(
                (ep, log) => CreateProductionClient(ep, log));
        }

        #endregion

        #region Public-Methods

        /// <summary>
        /// Whether an API-endpoint captain loop is currently running under the given synthetic process id.
        /// </summary>
        /// <param name="processId">Synthetic process id.</param>
        /// <returns>True when the loop is tracked and alive.</returns>
        public static bool IsTracked(int processId)
        {
            return _Running.ContainsKey(processId);
        }

        /// <summary>
        /// Requests cancellation for a tracked API-endpoint run without resolving its endpoint again.
        /// This permits a captain to stop after an operator disables or edits its endpoint.
        /// </summary>
        /// <param name="processId">Synthetic process id.</param>
        /// <returns>True when a tracked run received the cancellation request.</returns>
        public static bool CancelTracked(int processId)
        {
            if (!_Running.TryGetValue(processId, out TrackedRun? run)) return false;
            try
            {
                run.Cancellation.Cancel();
                return true;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
        }

        /// <inheritdoc />
        public Task<int> StartAsync(
            string workingDirectory,
            string prompt,
            Dictionary<string, string>? environment = null,
            string? logFilePath = null,
            string? finalMessageFilePath = null,
            string? model = null,
            Captain? captain = null,
            bool showThinking = false,
            CancellationToken token = default,
            CaptainLaunchIsolationPlan? isolationPlan = null)
        {
            if (String.IsNullOrWhiteSpace(workingDirectory)) throw new ArgumentNullException(nameof(workingDirectory));
            token.ThrowIfCancellationRequested();

            int processId = ProcessSupervisor.AllocateSyntheticProcessId();
            CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(token);
            TrackedRun run = new() { Cancellation = cts };
            _Running[processId] = run;

            try
            {
                ProcessSupervisor.RegisterSyntheticProcess(processId);
                OpenLog(logFilePath, prompt);
                OnProcessStarted?.Invoke(processId);
            }
            catch
            {
                _Running.TryRemove(new KeyValuePair<int, TrackedRun>(processId, run));
                ProcessSupervisor.UnregisterSyntheticProcess(processId);
                run.Stopped.TrySetResult(true);
                try { cts.Dispose(); } catch { }
                CloseLog();
                throw;
            }

            // Run the loop in the background so StartAsync returns the pid promptly, mirroring a process launch.
            CallerMcpToolAccess? mcpAccess = McpToolAccess;
            bool commandToolEnabled = CommandToolEnabled;
            bool requireCommandLease = RequireCommandLease;
            Func<string, string, int, CancellationToken, Task<IDisposable>>? admitCommandAsync = AdmitCommandAsync;
            Func<CancellationToken, Task>? beforeRunAsync = BeforeRunAsync;
            Action? afterRun = AfterRun;
            Func<Task>? afterRunAsync = AfterRunAsync;
            _ = Task.Run(() => RunLoopAsync(processId, workingDirectory, prompt, model, finalMessageFilePath, mcpAccess, commandToolEnabled, requireCommandLease, admitCommandAsync, beforeRunAsync, afterRun, afterRunAsync, cts));

            return Task.FromResult(processId);
        }

        /// <summary>
        /// Select the MCP tools a run is offered beside its workspace tools. A built-in workspace tool keeps its
        /// name, so a remote tool that repeats a taken name is dropped; the first tool of a repeated remote name
        /// wins. A caller that reports the tools a run would receive selects them through this same rule, so the
        /// report and the run resolve one selection, not two copies.
        /// </summary>
        /// <param name="builtInToolNames">Names of the built-in workspace tools the run already offers.</param>
        /// <param name="remoteTools">Tools the MCP endpoint offers this caller.</param>
        /// <returns>The remote tools to add, in the order the endpoint listed them.</returns>
        public static List<McpRemoteTool> SelectOfferedMcpTools(IEnumerable<string> builtInToolNames, IEnumerable<McpRemoteTool> remoteTools)
        {
            if (remoteTools == null) throw new ArgumentNullException(nameof(remoteTools));

            HashSet<string> taken = new HashSet<string>(StringComparer.Ordinal);
            if (builtInToolNames != null)
            {
                foreach (string name in builtInToolNames)
                {
                    if (!String.IsNullOrWhiteSpace(name)) taken.Add(name);
                }
            }

            List<McpRemoteTool> offered = new List<McpRemoteTool>();
            foreach (McpRemoteTool remote in remoteTools)
            {
                if (remote == null || String.IsNullOrWhiteSpace(remote.Name)) continue;
                if (!taken.Add(remote.Name)) continue;
                offered.Add(remote);
            }

            return offered;
        }

        /// <inheritdoc />
        public Task<AgentStopResult> StopAsync(int processId, CancellationToken token = default) => StopTrackedAsync(processId, token);

        /// <summary>Cancel and await the same tracked run regardless of which runtime instance requests stop.</summary>
        public static async Task<AgentStopResult> StopTrackedAsync(int processId, CancellationToken token = default)
        {
            if (!_Running.TryGetValue(processId, out TrackedRun? run)) return AgentStopResult.NotRunning();
            try { run.Cancellation.Cancel(); }
            catch (ObjectDisposedException) { }
            catch (AggregateException) { }
            try { await run.Stopped.Task.WaitAsync(TimeSpan.FromSeconds(5), token).ConfigureAwait(false); }
            catch (TimeoutException) { return AgentStopResult.Refused("managed_loop_stop_unconfirmed", "Cancellation was requested, but the managed loop has not stopped."); }
            return AgentStopResult.Stopped();
        }

        /// <inheritdoc />
        public Task<bool> IsRunningAsync(int processId, CancellationToken token = default)
        {
            return Task.FromResult(_Running.ContainsKey(processId));
        }

        #endregion

        #region Private-Methods

        private async Task RunLoopAsync(
            int processId,
            string workingDirectory,
            string prompt,
            string? model,
            string? finalMessageFilePath,
            CallerMcpToolAccess? mcpAccess,
            bool commandToolEnabled,
            bool requireCommandLease,
            Func<string, string, int, CancellationToken, Task<IDisposable>>? admitCommandAsync,
            Func<CancellationToken, Task>? beforeRunAsync,
            Action? afterRun,
            Func<Task>? afterRunAsync,
            CancellationTokenSource cts)
        {
            int exitCode = 0;
            string finalText = String.Empty;
            CancellationToken token = cts.Token;
            McpConnection? mcpConnection = null;

            try
            {
                if (beforeRunAsync != null) await beforeRunAsync(token).ConfigureAwait(false);
                using CompletionClientBase client = _ClientFactory(_Endpoint, _Logging);
                string? effectiveModel = String.IsNullOrWhiteSpace(model) ? _Endpoint.Model : model;
                if (!String.IsNullOrWhiteSpace(effectiveModel)) client.Model = effectiveModel;
                if (_LaunchOptions.MaxTokens.HasValue) client.MaxTokens = _LaunchOptions.MaxTokens.Value;
                await WarmOllamaModelAsync(processId, effectiveModel, token).ConfigureAwait(false);

                TaskPlan taskPlan = new TaskPlan();
                BuiltInToolRegistry registry = new BuiltInToolRegistry(taskPlan, commandToolEnabled, requireCommandLease, admitCommandAsync);
                List<PolyToolDefinition> tools = BuildToolDefinitions(registry);
                FilterOfferedTools(registry, tools);

                HashSet<string> mcpToolNames = new HashSet<string>(StringComparer.Ordinal);
                if (mcpAccess != null && EndpointLaunchPolicy.OffersTools(_LaunchOptions) && !_LaunchOptions.ReadOnlyTools)
                {
                    mcpConnection = await ConnectMcpToolsAsync(processId, mcpAccess, tools, mcpToolNames, token).ConfigureAwait(false);
                    FilterOfferedMcpTools(tools, mcpToolNames);
                }
                FilterToAllowList(tools);
                DeferredMcpToolCatalog? deferredCatalog = mcpConnection?.DeferredCatalog;

                List<ChatMessage> messages = new List<ChatMessage>();
                string systemPrompt = BuildSystemPrompt(workingDirectory);
                if (deferredCatalog != null)
                    systemPrompt += "\nFor more Armada MCP tools, use armada_discover_mcp_tools. Its results add full schemas for the next request; it does not execute those tools.";
                messages.Add(ChatMessage.System(systemPrompt));
                messages.Add(ChatMessage.User(prompt));

                // Cache capability is announced once, never inferred from a zero counter.
                string cacheCapability = _Endpoint.Provider == ModelProviderEnum.Anthropic
                    ? "Anthropic prompt caching is requested through the stable system and launch prefix; provider minimums still apply."
                    : "this transport cannot mark a prompt-cache breakpoint; provider automatic caching may still apply.";
                _Logging.Info(_Header + "process " + processId + ": " + cacheCapability);

                RepeatedToolCallGuard repeatGuard = new RepeatedToolCallGuard { Limit = _RepeatedToolCallLimit };
                int toolOutputLimit = ToolOutputLimitBytes(_ContextWindowTokens, _ToolOutputWindowPercent);
                int corrections = 0;
                double? correctedTemperature = null;
                bool stopRun = false;
                bool submissionAccepted = false;
                for (int iteration = 0; iteration < _MaxIterations; iteration++)
                {
                    token.ThrowIfCancellationRequested();
                    await EnsureConversationBoundsAsync(processId, messages, prompt, token).ConfigureAwait(false);

                    ToolChatRequest request = new ToolChatRequest();
                    request.Messages = messages;
                    request.Tools = tools;
                    if (!String.IsNullOrWhiteSpace(effectiveModel)) request.Model = effectiveModel;
                    if (_LaunchOptions.MaxTokens.HasValue) request.MaxTokens = _LaunchOptions.MaxTokens;
                    if (correctedTemperature.HasValue) request.Temperature = correctedTemperature;
                    correctedTemperature = null;

                    ToolChatStreamingResponse response = await SendTurnAsync(processId, client, request, token).ConfigureAwait(false);
                    EnsureResponseBounds(response);
                    RuntimeTokenUsage progress = new RuntimeTokenUsage
                    {
                        Runtime = Name,
                        Model = effectiveModel ?? String.Empty,
                        Source = "api_endpoint"
                    };
                    if (response.Usage != null)
                    {
                        RuntimeTokenUsage usage = BuildUsageSample(_Endpoint.Provider, response.Usage);
                        usage.Runtime = Name;
                        usage.Model = effectiveModel ?? String.Empty;
                        PublishTokenUsage(processId, usage);
                    }
                    try { OnProviderProgressReceived?.Invoke(processId, progress); } catch { }

                    if (!response.Success
                        && corrections < MalformedCallCorrection.MaxRetries
                        && iteration < _MaxIterations - 1
                        && MalformedCallCorrection.Applies(response))
                    {
                        // A malformed tool call or a repetition stop is not resent unchanged: the next request carries a
                        // corrective turn and a higher temperature. The provider error ends the run only after the retries.
                        corrections++;
                        correctedTemperature = MalformedCallCorrection.Temperature(null, corrections);
                        _Logging.Warn(_Header + "process " + processId + ": malformed or repeating generation ("
                            + (response.StatusCode.HasValue ? "HTTP " + response.StatusCode.Value + " " : String.Empty)
                            + Truncate(response.Error ?? "no detail", 200) + "); corrective turn " + corrections + " of "
                            + MalformedCallCorrection.MaxRetries + " at temperature "
                            + correctedTemperature.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".");
                        messages.Add(ChatMessage.User(MalformedCallCorrection.Message(response.Error, tools)));
                        continue;
                    }

                    if (!response.Success)
                    {
                        // A cold model load or a first-byte proxy timeout that outlasted the in-run retries is named
                        // with its HTTP status, so the admiral reads it as a transient gateway failure and re-runs the
                        // mission once instead of failing it as a model fault.
                        string? openModelClass = OpenModelErrorPatterns.IsColdLoad(response.StatusCode, response.Error)
                            ? OpenModelErrorPatterns.Match(response.StatusCode, response.Error)
                            : null;
                        if (response.StatusCode.HasValue || openModelClass != null)
                        {
                            PublishProviderError(processId, new RuntimeProviderError { HttpStatusCode = response.StatusCode, ErrorType = openModelClass });
                        }

                        string failure = String.IsNullOrWhiteSpace(response.Error)
                            ? "inference request returned an unsuccessful response."
                            : response.Error;
                        if (openModelClass != null)
                            failure = (response.StatusCode.HasValue ? "HTTP " + response.StatusCode.Value + " " : String.Empty)
                                + openModelClass + " after " + (ColdLoadRetries + 1) + " attempts: " + failure;
                        Emit(processId, StructuredRuntimeLogFormatter.BuildProviderFailureRecord("api", "inference call failed: " + failure));
                        exitCode = 1;
                        break;
                    }

                    corrections = 0;
                    if (response.ToolCalls == null)
                        response.ToolCalls = new List<ToolCall>();
                    RecoverTextToolCalls(processId, response, tools);

                    // Reasoning must never reach the text a terminal marker or a Judge verdict is parsed
                    // from. PolyPrompt keeps the provider's reasoning channel out of Text already, but a
                    // proxy can still leak think markup INTO the content, and a stray closing tag has been
                    // observed in a mission log. Strip it before the text is emitted or kept as the final
                    // message; response.Reasoning is deliberately never emitted and never parsed.
                    string visibleText = StripReasoningMarkup(response.Text);
                    if (!String.IsNullOrEmpty(visibleText))
                    {
                        finalText = ToolExecution.LimitOutput(visibleText, ToolSafetyLimits.MaxProcessOutputBytes);
                        Emit(processId, finalText);
                    }

                    if (response.ToolCalls.Count > 16)
                    {
                        Emit(processId, "[error] inference response requested too many tools in one turn.");
                        exitCode = 1;
                        break;
                    }
                    messages.Add(HistoryMessage(response));

                    if (response.ToolCalls == null || response.ToolCalls.Count == 0)
                    {
                        // No more tool calls: the model has finished.
                        break;
                    }

                    foreach (ToolCall call in response.ToolCalls)
                    {
                        token.ThrowIfCancellationRequested();
                        int repeats = repeatGuard.Observe(call);
                        if (repeatGuard.IsExhausted(repeats))
                        {
                            // Twice the limit ends the run as a task failure, so escalation can choose another captain.
                            PublishProviderError(processId, new RuntimeProviderError { ErrorType = OpenModelErrorPatterns.DegenerateOutput });
                            Emit(processId, StructuredRuntimeLogFormatter.BuildProviderFailureRecord("api",
                                "the model called " + call.Name + " with identical arguments " + repeats + " times in a row; the run stopped."));
                            exitCode = 1;
                            stopRun = true;
                            break;
                        }

                        string resultContent;
                        if (IsDisallowedToolCall(registry, mcpToolNames, call.Name))
                        {
                            resultContent = JsonSerializer.Serialize(new
                            {
                                error = "tool_not_allowed",
                                message = "Tool '" + call.Name + "' is not allowed for this endpoint."
                            });
                        }
                        else
                        {
                            resultContent = deferredCatalog != null && String.Equals(call.Name, DeferredMcpToolCatalog.DiscoveryName, StringComparison.Ordinal)
                                ? ExecuteDiscoveryTool(processId, deferredCatalog, call, workingDirectory)
                                : mcpConnection?.Client != null && mcpToolNames.Contains(call.Name)
                                    ? await ExecuteMcpToolAsync(processId, mcpConnection.Client, call, workingDirectory, token).ConfigureAwait(false)
                                    : await ExecuteToolAsync(processId, registry, call, workingDirectory, token).ConfigureAwait(false);
                        }
                        if (NativeSubmitTurn.IsSubmitTool(call.Name) && NativeSubmitTurn.ReadAccepted(resultContent))
                            submissionAccepted = true;
                        resultContent = ToolExecution.LimitOutput(resultContent, toolOutputLimit);
                        string? repeatNote = repeatGuard.Note(call.Name, repeats);
                        if (repeatNote != null)
                        {
                            resultContent += "\n\n" + repeatNote;
                            _Logging.Warn(_Header + "process " + processId + ": " + call.Name + " called with identical arguments "
                                + repeats + " times in a row; corrective note added.");
                        }

                        messages.Add(ChatMessage.ToolResult(call.Id, call.Name, resultContent));
                    }

                    if (stopRun) break;

                    if (iteration == _MaxIterations - 1)
                    {
                        Emit(processId, "[error] maximum tool iterations reached (" + _MaxIterations + "); the run did not complete.");
                        exitCode = 2;
                    }
                }

                if (exitCode == 0 && !stopRun && !submissionAccepted && mcpConnection != null)
                {
                    try
                    {
                        await RunNativeSubmitTurnsAsync(processId, client, effectiveModel, prompt, messages, registry, mcpToolNames, mcpConnection, workingDirectory, token).ConfigureAwait(false);
                    }
                    catch (Exception submitError) when (submitError is not OperationCanceledException)
                    {
                        _Logging.Warn(_Header + "process " + processId + ": submit turns stopped (" + submitError.Message
                            + "); the printed output stays the stage result.");
                    }
                }

                if (exitCode == 0) WriteFinalMessage(finalMessageFilePath, finalText);
            }
            catch (OperationCanceledException)
            {
                exitCode = -1;
                Emit(processId, "[cancelled] the captain run was stopped.");
            }
            catch (Exception e)
            {
                exitCode = 1;
                if (e is HttpRequestException httpRequestException && httpRequestException.StatusCode.HasValue)
                {
                    PublishProviderError(processId, new RuntimeProviderError
                    {
                        HttpStatusCode = (int)httpRequestException.StatusCode.Value
                    });
                }
                _Logging.Warn(_Header + "loop error for process " + processId + ": " + e.Message);
                Emit(processId, StructuredRuntimeLogFormatter.BuildProviderFailureRecord("api", e.Message));
            }
            finally
            {
                mcpConnection?.Client.Dispose();
                CloseLog();
                try { _TransportClient?.Dispose(); } catch { }
                _TransportClient = null;
                ProcessSupervisor.UnregisterSyntheticProcess(processId);
                try { cts.Dispose(); } catch { }
                try { afterRun?.Invoke(); } catch { }
                if (_Running.TryGetValue(processId, out TrackedRun? stoppedRun))
                {
                    // A completed stop receipt and exit callback must not expose the stopped loop as running.
                    _Running.TryRemove(new KeyValuePair<int, TrackedRun>(processId, stoppedRun));
                    stoppedRun.Stopped.TrySetResult(true);
                }
                try { if (afterRunAsync != null) await afterRunAsync().ConfigureAwait(false); }
                catch (Exception ex) { _Logging.Warn("managed_stopped_lease_cleanup_pending: " + ex.GetType().Name); }
                RaiseProcessExited(processId, exitCode);
            }
        }

        private async Task<string> ExecuteToolAsync(int processId, BuiltInToolRegistry registry, ToolCall call, string workingDirectory, CancellationToken token)
        {
            string argsJson = String.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson;
            string? detail = ReadPrimaryArgument(argsJson);

            try
            {
                ToolResult result = await registry.ExecuteAsync(call.Id ?? String.Empty, call.Name, argsJson, workingDirectory, token).ConfigureAwait(false);
                EmitToolActivity(
                    processId,
                    call.Name,
                    detail,
                    result.Success ? StructuredRuntimeLogFormatter.OkStatus : StructuredRuntimeLogFormatter.ErrorStatus,
                    workingDirectory,
                    result.Success ? null : ReadFailureClass(result.Content));
                return result.Content ?? String.Empty;
            }
            catch (Exception ex)
            {
                string failureClass = ClassifyToolException(ex);
                string message = "Tool execution failed: " + Truncate(ex.Message, 200);
                EmitToolActivity(processId, call.Name, detail, StructuredRuntimeLogFormatter.ErrorStatus, workingDirectory, failureClass);
                return JsonSerializer.Serialize(new { error = failureClass, message });
            }
        }

        /// <summary>
        /// Remove model reasoning markup from assistant text. A provider that serves a reasoning model
        /// through an OpenAI-compatible shim normally streams reasoning on its own channel, but a leaked
        /// think block or a lone closing tag inside the content reaches the same text a terminal marker
        /// and a Judge verdict are parsed from, and a review without exactly one standalone verdict line is
        /// discarded and re-run.
        /// </summary>
        /// <remarks>
        /// A matched block is dropped whole. A lone closing tag means the opener was lost, so everything
        /// before it was reasoning and is dropped with it. A lone opening tag means the model was still
        /// reasoning at the end, so everything after it is dropped. Text with no markup is returned
        /// unchanged, including its whitespace, so an ordinary answer is never reshaped.
        /// </remarks>
        /// <param name="text">Assistant text as the client returned it.</param>
        /// <returns>Text safe to emit and to parse for markers.</returns>
        internal static string StripReasoningMarkup(string? text)
        {
            if (String.IsNullOrEmpty(text)) return String.Empty;
            if (text!.IndexOf("<think", StringComparison.OrdinalIgnoreCase) < 0
                && text.IndexOf("</think", StringComparison.OrdinalIgnoreCase) < 0)
            {
                return text;
            }

            string stripped = System.Text.RegularExpressions.Regex.Replace(
                text,
                "<think[^>]*>.*?</think\\s*>",
                String.Empty,
                System.Text.RegularExpressions.RegexOptions.Singleline | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

            int lastClose = stripped.LastIndexOf("</think", StringComparison.OrdinalIgnoreCase);
            if (lastClose >= 0)
            {
                int closeEnd = stripped.IndexOf('>', lastClose);
                stripped = closeEnd >= 0 ? stripped.Substring(closeEnd + 1) : String.Empty;
            }

            int firstOpen = stripped.IndexOf("<think", StringComparison.OrdinalIgnoreCase);
            if (firstOpen >= 0) stripped = stripped.Substring(0, firstOpen);

            return stripped.Trim();
        }

        /// <summary>
        /// Name the class of a tool failure that came back as an exception. Every one of these used to be
        /// reported as invalid arguments, which made a path refused at the workspace boundary and a file
        /// above the read limit indistinguishable from a malformed tool-call payload, in the log and in the
        /// result the model reads.
        /// </summary>
        /// <param name="exception">Exception thrown by the tool.</param>
        /// <returns>Short failure class.</returns>
        internal static string ClassifyToolException(Exception exception)
        {
            if (exception is WorkspaceBoundaryException) return "boundary_refused";
            if (exception is WorkspaceEnumerationLimitException) return "enumeration_limit";
            if (exception is ToolSizeLimitException) return "size_limit";
            if (exception is JsonException) return "invalid_arguments";

            // ToolArgumentParser wraps a malformed payload's JsonException in an ArgumentException, and a
            // missing required argument is an ArgumentException too; both are the caller's arguments.
            if (exception is ArgumentException) return "invalid_arguments";
            if (exception is OperationCanceledException) return "cancelled";
            if (exception is UnauthorizedAccessException) return "permission_denied";
            if (exception is FileNotFoundException || exception is DirectoryNotFoundException) return "not_found";
            if (exception is IOException) return "io_error";
            return "tool_failed";
        }

        /// <summary>
        /// Read the failure class a tool already reported in its own result. Tool results carry
        /// <c>{ "error": "...", "message": "..." }</c>; only the class is taken, because the message
        /// carries absolute workspace paths that must not reach a log line.
        /// </summary>
        /// <param name="content">Tool result content.</param>
        /// <returns>Failure class, or null when the content does not name one.</returns>
        internal static string? ReadFailureClass(string? content)
        {
            if (String.IsNullOrWhiteSpace(content)) return null;

            try
            {
                using JsonDocument document = JsonDocument.Parse(content);
                if (document.RootElement.ValueKind != JsonValueKind.Object) return null;
                if (!document.RootElement.TryGetProperty("error", out JsonElement error)) return null;
                if (error.ValueKind != JsonValueKind.String) return null;
                return error.GetString();
            }
            catch (JsonException)
            {
                return null;
            }
        }

        /// <summary>
        /// Connect to the Armada MCP endpoint with the caller's credential and add the tools it offers that caller.
        /// A built-in workspace tool keeps its name: a remote tool with the same name is not added. When the
        /// endpoint cannot be reached or refuses the credential, the run continues with the workspace tools
        /// only and the reason is logged, never written into the reply.
        /// </summary>
        private async Task<McpConnection?> ConnectMcpToolsAsync(
            int processId,
            CallerMcpToolAccess access,
            List<PolyToolDefinition> tools,
            HashSet<string> mcpToolNames,
            CancellationToken token)
        {
            HashSet<string> builtInNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (PolyToolDefinition builtIn in tools) builtInNames.Add(builtIn.Name);

            McpToolClient mcpClient = new McpToolClient(access.Endpoint, access.SessionToken, _Logging);
            try
            {
                await mcpClient.InitializeAsync(token).ConfigureAwait(false);
                List<McpRemoteTool> remoteTools = await mcpClient.ListToolsAsync(token).ConfigureAwait(false);
                List<McpRemoteTool> selected = SelectOfferedMcpTools(builtInNames, remoteTools);
                List<PolyToolDefinition> remoteDefinitions = new List<PolyToolDefinition>();
                List<PolyToolDefinition> submitDefinitions = new List<PolyToolDefinition>();
                foreach (McpRemoteTool remote in selected)
                {
                    PolyToolDefinition definition = PolyToolDefinition.Function(remote.Name, remote.Description, remote.InputSchema);
                    remoteDefinitions.Add(definition);
                    if (NativeSubmitTurn.IsSubmitTool(remote.Name)) submitDefinitions.Add(definition);
                    mcpToolNames.Add(remote.Name);
                }

                bool discoveryNameCollision = builtInNames.Contains(DeferredMcpToolCatalog.DiscoveryName);
                foreach (McpRemoteTool remote in selected)
                {
                    if (String.Equals(remote.Name, DeferredMcpToolCatalog.DiscoveryName, StringComparison.Ordinal))
                    {
                        discoveryNameCollision = true;
                        break;
                    }
                }

                DeferredMcpToolCatalog? deferredCatalog = null;
                if (remoteDefinitions.Count > DeferredMcpToolCatalog.EagerCatalogLimit && !discoveryNameCollision)
                {
                    deferredCatalog = new DeferredMcpToolCatalog(remoteDefinitions, tools);
                    tools.Add(deferredCatalog.DiscoveryToolDefinition);
                }
                else
                {
                    tools.AddRange(remoteDefinitions);
                }

                WriteLog("[mcp] " + mcpToolNames.Count + " Armada MCP tool(s) available to process " + processId);
                return new McpConnection(mcpClient, deferredCatalog, submitDefinitions);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                mcpClient.Dispose();
                throw;
            }
            catch (Exception ex) when (ex is McpClientException || ex is HttpRequestException || ex is TaskCanceledException)
            {
                mcpClient.Dispose();
                mcpToolNames.Clear();
                string reason = "Armada MCP tools are unavailable for process " + processId + ": " + ex.Message;
                _Logging.Warn(_Header + reason);
                WriteLog("[mcp] " + reason);
                return null;
            }
        }

        private sealed class McpConnection
        {
            internal McpConnection(McpToolClient client, DeferredMcpToolCatalog? deferredCatalog, List<PolyToolDefinition> submitTools)
            {
                Client = client;
                DeferredCatalog = deferredCatalog;
                SubmitTools = submitTools;
            }

            internal McpToolClient Client { get; }

            internal DeferredMcpToolCatalog? DeferredCatalog { get; }

            internal List<PolyToolDefinition> SubmitTools { get; }
        }

        /// <summary>
        /// Ask a finished model for its typed submission: up to <see cref="NativeSubmitTurn.MaxTurns"/> turns that offer
        /// only the submit tools the launch allows. A refused submission's errors go into the next turn. A failed
        /// request or a turn with no submit call ends the turns; none of this changes the run's exit code or final text.
        /// </summary>
        private async Task RunNativeSubmitTurnsAsync(
            int processId,
            CompletionClientBase client,
            string? effectiveModel,
            string goal,
            List<ChatMessage> messages,
            BuiltInToolRegistry registry,
            HashSet<string> mcpToolNames,
            McpConnection mcpConnection,
            string workingDirectory,
            CancellationToken token)
        {
            HashSet<string>? allowed = EndpointLaunchPolicy.AllowedNames(_LaunchOptions);
            List<PolyToolDefinition> offered = new List<PolyToolDefinition>();
            List<string> offeredNames = new List<string>();
            foreach (PolyToolDefinition definition in mcpConnection.SubmitTools)
            {
                if (!mcpToolNames.Contains(definition.Name)) continue;
                if (allowed != null && !allowed.Contains(definition.Name)) continue;
                if (IsDisallowedToolCall(registry, mcpToolNames, definition.Name)) continue;
                offered.Add(definition);
                offeredNames.Add(definition.Name);
            }
            if (offered.Count == 0) return;

            string? feedback = null;
            for (int turn = 1; turn <= NativeSubmitTurn.MaxTurns; turn++)
            {
                token.ThrowIfCancellationRequested();
                messages.Add(ChatMessage.User(NativeSubmitTurn.Prompt(offeredNames, feedback)));
                await EnsureConversationBoundsAsync(processId, messages, goal, token).ConfigureAwait(false);

                ToolChatRequest request = new ToolChatRequest();
                request.Messages = messages;
                request.Tools = offered;
                if (!String.IsNullOrWhiteSpace(effectiveModel)) request.Model = effectiveModel;
                if (_LaunchOptions.MaxTokens.HasValue) request.MaxTokens = _LaunchOptions.MaxTokens;

                ToolChatStreamingResponse response = await SendTurnAsync(processId, client, request, token).ConfigureAwait(false);
                if (!response.Success)
                {
                    _Logging.Warn(_Header + "process " + processId + ": submit turn " + turn + " failed ("
                        + Truncate(response.Error ?? "no detail", 200) + "); the printed output stays the stage result.");
                    return;
                }

                if (response.Usage != null)
                {
                    RuntimeTokenUsage usage = BuildUsageSample(_Endpoint.Provider, response.Usage);
                    usage.Runtime = Name;
                    usage.Model = effectiveModel ?? String.Empty;
                    PublishTokenUsage(processId, usage);
                }

                if (response.ToolCalls == null) response.ToolCalls = new List<ToolCall>();
                RecoverTextToolCalls(processId, response, offered);
                messages.Add(HistoryMessage(response));
                if (response.ToolCalls.Count == 0)
                {
                    _Logging.Info(_Header + "process " + processId + ": submit turn " + turn
                        + " made no submit call; the printed output stays the stage result.");
                    return;
                }

                bool accepted = false;
                feedback = null;
                foreach (ToolCall call in response.ToolCalls)
                {
                    string resultContent;
                    if (!offeredNames.Contains(call.Name))
                    {
                        resultContent = JsonSerializer.Serialize(new
                        {
                            error = "tool_not_allowed",
                            message = "Only the submit tools are available in this turn."
                        });
                    }
                    else
                    {
                        resultContent = await ExecuteMcpToolAsync(processId, mcpConnection.Client, call, workingDirectory, token).ConfigureAwait(false);
                        if (NativeSubmitTurn.ReadAccepted(resultContent)) accepted = true;
                        else feedback = NativeSubmitTurn.Feedback(resultContent);
                    }

                    messages.Add(ChatMessage.ToolResult(call.Id, call.Name, resultContent));
                }

                if (accepted)
                {
                    _Logging.Info(_Header + "process " + processId + ": typed submission accepted on submit turn " + turn + ".");
                    return;
                }
            }

            _Logging.Info(_Header + "process " + processId + ": no valid typed submission after "
                + NativeSubmitTurn.MaxTurns + " submit turns; the printed output stays the stage result.");
        }

        private async Task<string> ExecuteMcpToolAsync(int processId, McpToolClient mcpClient, ToolCall call, string workingDirectory, CancellationToken token)
        {
            string argsJson = String.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson;
            try
            {
                McpToolCallResult result = await mcpClient.CallToolAsync(call.Name, argsJson, token).ConfigureAwait(false);
                EmitToolActivity(
                    processId,
                    call.Name,
                    null,
                    result.IsError ? StructuredRuntimeLogFormatter.ErrorStatus : StructuredRuntimeLogFormatter.OkStatus,
                    workingDirectory,
                    result.IsError ? (ReadFailureClass(result.Text) ?? "mcp_tool_error") : null);
                return ToolExecution.LimitOutput(result.Text, ToolSafetyLimits.MaxProcessOutputBytes);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is McpClientException || ex is HttpRequestException || ex is TaskCanceledException)
            {
                EmitToolActivity(processId, call.Name, null, StructuredRuntimeLogFormatter.ErrorStatus, workingDirectory, "mcp_tool_failed");
                return JsonSerializer.Serialize(new { error = "mcp_tool_failed", message = Truncate(ex.Message, 500) });
            }
        }

        private string ExecuteDiscoveryTool(int processId, DeferredMcpToolCatalog catalog, ToolCall call, string workingDirectory)
        {
            string result = catalog.Discover(call.ArgumentsJson);
            string? failureClass = ReadFailureClass(result);
            EmitToolActivity(
                processId,
                call.Name,
                null,
                failureClass == null ? StructuredRuntimeLogFormatter.OkStatus : StructuredRuntimeLogFormatter.ErrorStatus,
                workingDirectory,
                failureClass);
            return result;
        }

        // Tool calls are runtime activity, not the model's answer: they use the shared activity record so
        // chat, planning and mission output separate them from answer text. Only the primary argument is
        // rendered; file content and other arguments are never copied into activity.
        private void EmitToolActivity(int processId, string? toolName, string? detail, string status, string workingDirectory, string? reason = null)
        {
            string record = StructuredRuntimeLogFormatter.BuildToolActivity(
                String.IsNullOrWhiteSpace(toolName) ? "unknown" : toolName,
                detail,
                status,
                workingDirectory,
                reason);
            Emit(processId, record);
        }

        private static string? ReadPrimaryArgument(string argsJson)
        {
            try
            {
                using JsonDocument document = JsonDocument.Parse(argsJson);
                if (document.RootElement.ValueKind != JsonValueKind.Object) return null;
                // "command" first: for run_command the command text IS the record, exactly as a CLI
                // harness's activity line shows the shell command it ran.
                foreach (string name in new[] { "command", "file_path", "path", "pattern" })
                {
                    if (document.RootElement.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String)
                        return value.GetString();
                }
                return null;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        /// <summary>
        /// The per-result cap for tool output. Without a known window it is the fixed tool-output cap. With one it is
        /// the given share of the window at <see cref="CharactersPerToken"/>, kept between
        /// <see cref="MinimumWindowToolOutputBytes"/> and the fixed cap, so a small window is not filled by one result.
        /// </summary>
        /// <param name="contextWindowTokens">Context window in tokens, or null when unknown.</param>
        /// <param name="percent">Share of the window one result may fill.</param>
        /// <returns>Cap in bytes.</returns>
        internal static int ToolOutputLimitBytes(int? contextWindowTokens, int percent)
        {
            int fixedCap = Math.Max(MinimumWindowToolOutputBytes, ToolSafetyLimits.MaxToolOutputBytes);
            if (!contextWindowTokens.HasValue || contextWindowTokens.Value <= 0) return fixedCap;
            double scaled = contextWindowTokens.Value * CharactersPerToken * Math.Clamp(percent, 1, 50) / 100.0;
            if (scaled >= fixedCap) return fixedCap;
            return Math.Max(MinimumWindowToolOutputBytes, (int)scaled);
        }

        /// <summary>
        /// Whether a finish reason says the reply was cut at the token limit.
        /// </summary>
        /// <param name="finishReason">Provider finish reason.</param>
        /// <returns>True for a token-limit stop.</returns>
        internal static bool IsTokenLimit(string? finishReason)
        {
            if (String.IsNullOrWhiteSpace(finishReason)) return false;
            string reason = finishReason!.Trim();
            return String.Equals(reason, "length", StringComparison.OrdinalIgnoreCase)
                || String.Equals(reason, "max_tokens", StringComparison.OrdinalIgnoreCase)
                || String.Equals(reason, "max_output_tokens", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// The assistant turn kept in the conversation. Reasoning markup that leaked into the text is not sent back to
        /// the model; a turn whose text was only reasoning keeps its tool calls and no text.
        /// </summary>
        /// <param name="response">Inference response.</param>
        /// <returns>Assistant message for the conversation.</returns>
        internal static ChatMessage HistoryMessage(ToolChatStreamingResponse response)
        {
            if (response == null) throw new ArgumentNullException(nameof(response));
            ChatMessage message = response.ToAssistantMessage();
            if (ApiContextCompactor.HasReasoning(message.Content))
            {
                string stripped = StripReasoningMarkup(message.Content);
                bool hasCalls = message.ToolCalls != null && message.ToolCalls.Count > 0;
                message.Content = stripped.Length == 0 && hasCalls ? null : stripped;
            }

            return message;
        }

        /// <summary>
        /// Turn tool calls an open model wrote as text into real calls. Only a successful reply with no native calls
        /// that was not cut at the token limit is read, and only calls to offered tools are taken; the call markup is
        /// removed from the reply text.
        /// </summary>
        /// <param name="response">Inference response; its calls and text are replaced in place.</param>
        /// <param name="tools">Tools offered on the request.</param>
        /// <returns>The parse result, or null when nothing was recovered.</returns>
        internal static TextToolCallParseResult? RecoverTextToolCalls(ToolChatStreamingResponse response, List<PolyToolDefinition> tools)
        {
            if (response == null) throw new ArgumentNullException(nameof(response));
            if (tools == null) throw new ArgumentNullException(nameof(tools));
            if (!response.Success) return null;
            if (response.ToolCalls != null && response.ToolCalls.Count > 0) return null;
            if (IsTokenLimit(response.FinishReason)) return null;
            if (String.IsNullOrWhiteSpace(response.Text)) return null;

            HashSet<string> permitted = new HashSet<string>(StringComparer.Ordinal);
            foreach (PolyToolDefinition tool in tools)
            {
                if (!String.IsNullOrWhiteSpace(tool.Name)) permitted.Add(tool.Name);
            }

            if (permitted.Count == 0) return null;
            TextToolCallParseResult parsed = TextToolCallParser.Parse(StripReasoningMarkup(response.Text), permitted);
            if (parsed.Calls.Count == 0) return null;
            if (response.ToolCalls == null) response.ToolCalls = new List<ToolCall>();
            response.ToolCalls.AddRange(parsed.Calls);
            response.Text = parsed.RemainingText;
            return parsed;
        }

        private void RecoverTextToolCalls(int processId, ToolChatStreamingResponse response, List<PolyToolDefinition> tools)
        {
            TextToolCallParseResult? parsed = RecoverTextToolCalls(response, tools);
            if (parsed == null) return;
            List<string> names = new List<string>();
            foreach (ToolCall call in parsed.Calls) names.Add(call.Name);
            _Logging.Info(_Header + "process " + processId + ": recovered " + parsed.Calls.Count + " tool call(s) the model wrote as text ("
                + (parsed.Format ?? "unknown") + "): " + String.Join(", ", names));
        }

        private async Task<ToolChatStreamingResponse> SendTurnAsync(int processId, CompletionClientBase client, ToolChatRequest request, CancellationToken token)
        {
            for (int attempt = 0; ; attempt++)
            {
                ToolChatStreamingResponse streamed = await client.ToolChatStreamingAsync(request, token).ConfigureAwait(false);
                if (streamed.Chunks != null)
                {
                    await foreach (ToolChatStreamingChunk _ in streamed.Chunks.WithCancellation(token).ConfigureAwait(false))
                    {
                    }
                }

                if (streamed.Success || attempt >= ColdLoadRetries || !OpenModelErrorPatterns.IsColdLoad(streamed.StatusCode, streamed.Error))
                    return streamed;

                // A model that is still loading, or a proxy that timed out before the first byte, is not a model
                // failure: the same request is sent again after a wait.
                _Logging.Warn(_Header + "process " + processId + ": the model was not ready ("
                    + (streamed.StatusCode.HasValue ? "HTTP " + streamed.StatusCode.Value + " " : String.Empty)
                    + Truncate(streamed.Error ?? "no detail", 200) + "); sending the request again, attempt " + (attempt + 2)
                    + " of " + (ColdLoadRetries + 1) + ".");
                if (ColdLoadRetryDelay > TimeSpan.Zero) await Task.Delay(ColdLoadRetryDelay, token).ConfigureAwait(false);
            }
        }

        private async Task WarmOllamaModelAsync(int processId, string? model, CancellationToken token)
        {
            if (!OllamaWarmupEnabled || _Endpoint.Provider != ModelProviderEnum.Ollama) return;
            HttpClient? transport = _TransportClient;
            if (transport == null) return;

            OllamaWarmupResult warmup = await OllamaModelWarmup.WarmAsync(transport, _Endpoint.BaseUrl, model, OllamaModelWarmup.DefaultTimeout, token).ConfigureAwait(false);
            if (warmup.Succeeded)
            {
                _Logging.Info(_Header + "process " + processId + ": model loaded before the first turn in " + warmup.ElapsedMs + " ms.");
            }
            else
            {
                _Logging.Warn(_Header + "process " + processId + ": model warm-up did not finish (" + (warmup.Reason ?? "no detail")
                    + "); the first turn waits for the load.");
            }
        }

        private static void EnsureResponseBounds(ToolChatStreamingResponse response)
        {
            const int maximumResponseBytes = 4 * 1024 * 1024;
            int responseBytes = Encoding.UTF8.GetByteCount(response.Text ?? String.Empty);
            if (response.ToolCalls != null)
            {
                foreach (ToolCall call in response.ToolCalls)
                    responseBytes += Encoding.UTF8.GetByteCount(call.ArgumentsJson ?? String.Empty);
            }

            if (responseBytes > maximumResponseBytes)
                throw new InvalidDataException("The model response exceeded the allowed response limit.");
        }

        /// <summary>
        /// Keep the conversation inside its ceiling by compacting it, and only throw when compaction cannot
        /// bring it back. Throwing alone converted a long run into a LOST run: the work was done and no
        /// result came back. Every message is kept so the assistant tool-call and tool-result pairing the
        /// provider requires is never broken; what shrinks is the CONTENT of older tool results, which is
        /// where the bytes are. The system prompt, the launch prompt and the most recent exchanges stay
        /// whole.
        /// </summary>
        /// <param name="messages">Conversation so far; mutated in place when it is compacted.</param>
        /// <returns>Number of tool results whose content was replaced, or zero when nothing was compacted.</returns>
        internal static int CompactConversation(List<ChatMessage> messages)
        {
            return CompactConversation(messages, Array.Empty<int>());
        }

        /// <summary>
        /// Whether the message at an index is a tool result the deterministic pass would replace.
        /// </summary>
        /// <param name="messages">Conversation so far.</param>
        /// <param name="index">Message index.</param>
        /// <returns>True when the message is an eligible, not-yet-compacted tool result.</returns>
        private static bool IsCompactionCandidate(List<ChatMessage> messages, int index)
        {
            // The first two messages are the system prompt and the launch prompt: the mission's own
            // instructions, which a captain needs at the last turn as much as the first.
            if (index < 2) return false;
            ChatMessage message = messages[index];
            if (!String.Equals(message.Role, "tool", StringComparison.OrdinalIgnoreCase)) return false;
            if (String.IsNullOrEmpty(message.Content)) return false;
            if (message.Content!.StartsWith(CompactedToolResultMarker, StringComparison.Ordinal)) return false;
            return Encoding.UTF8.GetByteCount(message.Content!) > CompactedToolResultMarker.Length;
        }

        /// <summary>
        /// Compact the conversation. A null <paramref name="sparedIndices"/> is the ceiling override:
        /// every eligible result is truncated, including diagnostic lines. An empty collection is the
        /// ordinary pass: diagnostic and test-total lines stay because that keep is a shape rule.
        /// </summary>
        /// <param name="messages">Conversation so far; mutated in place when it is compacted.</param>
        /// <param name="sparedIndices">Unused except null meaning force, including diagnostic keep skip.
        /// Ordinary callers pass an empty collection.</param>
        /// <returns>Number of tool results whose content was replaced, or zero when nothing was compacted.</returns>
        internal static int CompactConversation(List<ChatMessage> messages, IReadOnlyCollection<int>? sparedIndices)
        {
            return CompactConversation(messages, sparedIndices, null, CompactionThresholdBytes);
        }

        /// <summary>
        /// Conversation size, in bytes, at which the ordinary compaction pass starts. With a known window it is
        /// <see cref="CompactionWindowPercent"/> of the window's token estimate at <see cref="CharactersPerToken"/>,
        /// never below <see cref="MinimumWindowCompactionBytes"/> and never above <see cref="CompactionThresholdBytes"/>.
        /// </summary>
        /// <param name="contextWindowTokens">Served context window in tokens, or null when unknown.</param>
        /// <returns>Threshold in bytes.</returns>
        internal static int CompactionThresholdBytesFor(int? contextWindowTokens)
        {
            if (!contextWindowTokens.HasValue || contextWindowTokens.Value <= 0) return CompactionThresholdBytes;
            long bytes = (long)(contextWindowTokens.Value * CharactersPerToken * CompactionWindowPercent / 100.0);
            return (int)Math.Clamp(bytes, MinimumWindowCompactionBytes, CompactionThresholdBytes);
        }

        /// <summary>
        /// Conversation size, in bytes, at which the forced pass also shrinks results the ordinary pass spares. With a
        /// known window it is <see cref="ForcedCompactionWindowPercent"/> of the window's token estimate, never above the
        /// hard ceiling; without one it is the hard ceiling.
        /// </summary>
        /// <param name="contextWindowTokens">Served context window in tokens, or null when unknown.</param>
        /// <returns>Threshold in bytes.</returns>
        internal static int ForcedCompactionThresholdBytesFor(int? contextWindowTokens)
        {
            if (!contextWindowTokens.HasValue || contextWindowTokens.Value <= 0) return MaximumConversationBytes;
            long bytes = (long)(contextWindowTokens.Value * CharactersPerToken * ForcedCompactionWindowPercent / 100.0);
            return (int)Math.Clamp(bytes, CompactionThresholdBytesFor(contextWindowTokens), MaximumConversationBytes);
        }

        /// <summary>
        /// Estimated token count of a conversation at <see cref="CharactersPerToken"/>.
        /// </summary>
        /// <param name="messages">Conversation.</param>
        /// <returns>Estimated tokens.</returns>
        internal static int EstimateConversationTokens(List<ChatMessage> messages)
        {
            if (messages == null || messages.Count == 0) return 0;
            return (int)Math.Ceiling(MeasureConversationBytes(messages) / CharactersPerToken);
        }

        /// <summary>
        /// Compact the conversation and, when a record is supplied, add what each replaced result removed to it.
        /// </summary>
        /// <param name="messages">Conversation so far; mutated in place when it is compacted.</param>
        /// <param name="sparedIndices">Null for the ceiling override; otherwise the ordinary pass.</param>
        /// <param name="record">Record that receives the replaced count and the removed bytes per tool, or null.</param>
        /// <param name="thresholdBytes">Conversation size, in bytes, above which the ordinary pass compacts.</param>
        /// <returns>Number of tool results replaced plus assistant turns shrunk, or zero when nothing was compacted.</returns>
        private static int CompactConversation(List<ChatMessage> messages, IReadOnlyCollection<int>? sparedIndices, RuntimeContextCompaction? record, int thresholdBytes)
        {
            if (messages == null || messages.Count <= RecentMessagesKeptWhole) return 0;
            if (MeasureConversationBytes(messages) <= thresholdBytes) return 0;

            int compacted = 0;
            int lastProtected = messages.Count - RecentMessagesKeptWhole;
            bool force = sparedIndices == null;
            for (int index = 0; index < lastProtected; index++)
            {
                if (!force && sparedIndices!.Contains(index)) continue;
                if (!IsCompactionCandidate(messages, index)) continue;

                ChatMessage message = messages[index];
                string content = message.Content ?? String.Empty;
                if (!force && ToolOutputRetention.IsProtected(content)) continue;

                int droppedBytes = Encoding.UTF8.GetByteCount(content);
                string head = content.Length <= TruncatedHeadChars ? content : content.Substring(0, TruncatedHeadChars);
                string toolName = String.IsNullOrWhiteSpace(message.ToolName) ? "tool" : message.ToolName!;
                message.Content = CompactedToolResultMarker + " " + toolName
                    + " returned " + droppedBytes.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    + " bytes earlier in this run. Head kept:\n" + head;
                compacted++;

                if (record != null)
                {
                    long removed = Math.Max(0, droppedBytes - Encoding.UTF8.GetByteCount(message.Content));
                    record.CompactedResults++;
                    record.DroppedBytes += removed;
                    record.DroppedBytesByTool.TryGetValue(toolName, out long priorRemoved);
                    record.DroppedBytesByTool[toolName] = priorRemoved + removed;
                }
            }

            // Old assistant turns shrink too: the file text of an earlier write or edit call, which the file on disk
            // already holds, and reasoning markup that leaked into earlier text.
            Dictionary<string, long> removedByKey = new Dictionary<string, long>(StringComparer.Ordinal);
            compacted += ApiContextCompactor.CompactAssistantTurns(messages, lastProtected, removedByKey);
            if (record != null)
            {
                foreach (KeyValuePair<string, long> removed in removedByKey)
                {
                    record.DroppedBytes += removed.Value;
                    record.DroppedBytesByTool.TryGetValue(removed.Key, out long priorRemoved);
                    record.DroppedBytesByTool[removed.Key] = priorRemoved + removed.Value;
                }
            }

            return compacted;
        }

        private static int MeasureConversationBytes(List<ChatMessage> messages)
        {
            return Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(messages));
        }

        internal Task EnsureConversationBoundsAsync(int processId, List<ChatMessage> messages, string goal, CancellationToken token)
        {
            int conversationBytes = MeasureConversationBytes(messages);
            int ordinaryThreshold = CompactionThresholdBytesFor(_ContextWindowTokens);
            int forcedThreshold = ForcedCompactionThresholdBytesFor(_ContextWindowTokens);
            if (conversationBytes <= ordinaryThreshold) return Task.CompletedTask;

            RuntimeContextCompaction ordinary = NewCompactionRecord(false, conversationBytes);
            int compacted = CompactConversation(messages, Array.Empty<int>(), ordinary, ordinaryThreshold);
            if (compacted > 0)
            {
                // Reported through the log and the compaction event, never through Emit: the emitted stream is
                // the stream a terminal marker and a Judge verdict are parsed from, and it holds only canonical
                // activity records.
                conversationBytes = MeasureConversationBytes(messages);
                _Logging.Warn(_Header + "process " + processId + ": compacted " + compacted
                    + " earlier tool result(s) to stay inside the context limit; the mission instructions and the recent turns are unchanged.");
                PublishContextCompaction(processId, ordinary, conversationBytes);
            }

            if (conversationBytes > forcedThreshold)
            {
                RuntimeContextCompaction ceiling = NewCompactionRecord(true, conversationBytes);
                int forced = CompactConversation(messages, null, ceiling, forcedThreshold);
                if (forced > 0)
                {
                    conversationBytes = MeasureConversationBytes(messages);
                    _Logging.Warn(_Header + "process " + processId + ": the conversation was still over the hard ceiling, so "
                        + forced + " remaining result(s) were truncated including diagnostic lines.");
                    PublishContextCompaction(processId, ceiling, conversationBytes);
                }
            }

            if (conversationBytes > MaximumConversationBytes)
                throw new InvalidDataException("The model conversation exceeded the allowed context limit.");
            return Task.CompletedTask;
        }

        private CompletionClientBase CreateProductionClient(ModelEndpoint endpoint, LoggingModule logging)
        {
            // PolyPrompt clients apply authentication for OpenAI, Anthropic, and Gemini themselves.
            // Ollama does not, so retain the endpoint credential on that transport only.
            bool transportCredentials = endpoint.Provider == ModelProviderEnum.Ollama;
            HttpClient transport = ModelEndpointClientFactory.CreateHttpClient(endpoint, transportCredentials);
            _TransportClient = transport;
            try
            {
                return endpoint.Provider switch
                {
                    ModelProviderEnum.Ollama => new OllamaClient(endpoint.BaseUrl, endpoint.ApiKey, logging, transport),
                    ModelProviderEnum.Anthropic => new CachedAnthropicClient(endpoint.BaseUrl, endpoint.ApiKey, logging, transport),
                    ModelProviderEnum.Gemini => new GeminiClient(endpoint.BaseUrl, endpoint.ApiKey, logging, transport),
                    ModelProviderEnum.VoyageAI => throw new InvalidOperationException("VoyageAI does not support inference endpoints."),
                    ModelProviderEnum.OpenAI or ModelProviderEnum.OpenAICompatible => new OpenAiClient(endpoint.BaseUrl, endpoint.ApiKey, logging, transport),
                    _ => throw new InvalidOperationException("Unsupported model endpoint provider.")
                };
            }
            catch
            {
                transport.Dispose();
                _TransportClient = null;
                throw;
            }
        }

        private void FilterOfferedTools(BuiltInToolRegistry registry, List<PolyToolDefinition> tools)
        {
            if (!EndpointLaunchPolicy.OffersTools(_LaunchOptions))
            {
                tools.Clear();
                return;
            }

            for (int i = tools.Count - 1; i >= 0; i--)
            {
                string name = tools[i].Name;
                if (!EndpointLaunchPolicy.AllowsBuiltIn(_LaunchOptions, name, registry.GetMutationKind(name)))
                    tools.RemoveAt(i);
            }
        }

        private void FilterOfferedMcpTools(List<PolyToolDefinition> tools, HashSet<string> mcpToolNames)
        {
            List<string> dropped = new List<string>();
            foreach (string name in mcpToolNames)
            {
                if (!EndpointLaunchPolicy.AllowsMcp(_LaunchOptions, name)) dropped.Add(name);
            }
            foreach (string name in dropped) mcpToolNames.Remove(name);
            if (dropped.Count == 0) return;
            for (int i = tools.Count - 1; i >= 0; i--)
            {
                if (dropped.Contains(tools[i].Name)) tools.RemoveAt(i);
            }
        }

        private void FilterToAllowList(List<PolyToolDefinition> tools)
        {
            HashSet<string>? allowed = EndpointLaunchPolicy.AllowedNames(_LaunchOptions);
            if (allowed == null) return;
            for (int i = tools.Count - 1; i >= 0; i--)
            {
                if (!allowed.Contains(tools[i].Name)) tools.RemoveAt(i);
            }
        }

        private bool IsDisallowedToolCall(BuiltInToolRegistry registry, HashSet<string> mcpToolNames, string name)
        {
            if (mcpToolNames.Contains(name))
                return !EndpointLaunchPolicy.AllowsMcp(_LaunchOptions, name);

            bool builtIn = false;
            foreach (ArmadaToolDefinition tool in registry.GetToolDefinitions())
            {
                if (!String.Equals(tool.Name, name, StringComparison.Ordinal)) continue;
                builtIn = true;
                break;
            }
            if (builtIn)
                return !EndpointLaunchPolicy.AllowsBuiltIn(_LaunchOptions, name, registry.GetMutationKind(name));

            if (String.Equals(name, DeferredMcpToolCatalog.DiscoveryName, StringComparison.Ordinal))
                return !EndpointLaunchPolicy.AllowsMcp(_LaunchOptions, name);
            return false;
        }

        private List<PolyToolDefinition> BuildToolDefinitions(BuiltInToolRegistry registry)
        {
            List<PolyToolDefinition> definitions = new List<PolyToolDefinition>();
            foreach (ArmadaToolDefinition tool in registry.GetToolDefinitions())
            {
                Dictionary<string, object> parameters = SchemaToDictionary(tool.ParametersSchema);
                definitions.Add(PolyToolDefinition.Function(tool.Name, tool.Description, parameters));
            }

            return definitions;
        }

        private static Dictionary<string, object> SchemaToDictionary(object schema)
        {
            try
            {
                string json = JsonSerializer.Serialize(schema);
                Dictionary<string, object>? parsed = JsonSerializer.Deserialize<Dictionary<string, object>>(json);
                return parsed ?? new Dictionary<string, object>();
            }
            catch
            {
                return new Dictionary<string, object>();
            }
        }

        private string BuildSystemPrompt(string workingDirectory)
        {
            return
                "You are an autonomous coding agent operating as an Armada captain. You are working inside a git " +
                "worktree at " + workingDirectory + ". Use the tools this session provides -- the workspace tools, and " +
                "the Armada MCP tools when they are listed beside them -- to inspect and modify files and to read or " +
                "change Armada state, in order to complete the mission described by the user. Never claim a tool that " +
                "is not provided. Make focused changes, verify your " +
                "work, and when the mission is complete stop calling tools and reply with a concise summary of what " +
                "you changed. If the mission instructions define [ARMADA:...] signals, emit them as plain text lines.";
        }

        private void Emit(int processId, string line)
        {
            if (String.IsNullOrEmpty(line)) return;
            WriteLog(line);
            try { OnOutputReceived?.Invoke(processId, line); } catch { }
            try { OnStdoutReceived?.Invoke(processId, line); } catch { }
        }

        private void PublishProviderError(int processId, RuntimeProviderError error)
        {
            try { OnProviderErrorReceived?.Invoke(processId, error); }
            catch (Exception ex) { _Logging.Warn(_Header + "provider error subscriber failed for process " + processId + ": " + ex.Message); }
        }

        /// <summary>
        /// Split one inference response's usage into the three input buckets. PolyPrompt reports the provider's
        /// prompt count as it is: Anthropic's excludes cached input (cache reads and writes are reported beside it),
        /// while OpenAI, OpenAI-compatible, Gemini and Ollama include cached input in it.
        /// </summary>
        /// <param name="provider">Endpoint provider.</param>
        /// <param name="reported">Usage reported with the response.</param>
        /// <returns>The usage sample.</returns>
        internal static RuntimeTokenUsage BuildUsageSample(ModelProviderEnum provider, ChatStreamingUsage reported)
        {
            RuntimeTokenUsage usage = provider == ModelProviderEnum.Anthropic
                ? RuntimeTokenUsage.FromUncachedInput("api_endpoint", reported.PromptTokens, reported.CachedPromptTokens, reported.CacheCreationTokens, reported.CompletionTokens)
                : RuntimeTokenUsage.FromInclusiveInput("api_endpoint", reported.PromptTokens, reported.CachedPromptTokens, reported.CacheCreationTokens, reported.CompletionTokens);
            usage.ReasoningTokens = Math.Max(0, reported.ReasoningTokens ?? 0);
            usage.ProviderTotalTokens = reported.TotalTokens;
            return usage;
        }

        private RuntimeContextCompaction NewCompactionRecord(bool forced, int bytesBefore)
        {
            return new RuntimeContextCompaction
            {
                Runtime = Name,
                Model = _Endpoint.Model ?? String.Empty,
                Forced = forced,
                BytesBefore = bytesBefore
            };
        }

        private void PublishContextCompaction(int processId, RuntimeContextCompaction record, int bytesAfter)
        {
            record.BytesAfter = bytesAfter;
            try
            {
                OnContextCompacted?.Invoke(processId, record);
            }
            catch (Exception ex)
            {
                // A failing subscriber must not stop the run, but the lost record is named, not swallowed.
                _Logging.Warn(_Header + "process " + processId + ": compaction record not delivered: " + ex.Message);
            }
        }

        private void PublishTokenUsage(int processId, RuntimeTokenUsage usage)
        {
            try { OnTokenUsageReceived?.Invoke(processId, usage); } catch { }
        }

        private void RaiseProcessExited(int processId, int exitCode)
        {
            Delegate[] handlers = OnProcessExited?.GetInvocationList() ?? Array.Empty<Delegate>();
            foreach (Delegate handler in handlers)
            {
                try { ((Action<int, int?>)handler).Invoke(processId, exitCode); }
                catch { }
            }
        }

        private static string Truncate(string? value, int max)
        {
            if (String.IsNullOrEmpty(value)) return String.Empty;
            string single = value!.Replace("\r", " ").Replace("\n", " ");
            return single.Length <= max ? single : single.Substring(0, max) + "...";
        }

        private void OpenLog(string? logFilePath, string prompt)
        {
            if (String.IsNullOrEmpty(logFilePath)) return;
            try
            {
                lock (_LogLock)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(logFilePath)!);
                    _LogWriter = new StreamWriter(logFilePath, append: true) { AutoFlush = true };
                    string timestamp = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss");
                    _LogWriter.WriteLine("[" + timestamp + "] API-endpoint captain starting: " + _Endpoint.Name + " (" + _Endpoint.Provider + "/" + (_Endpoint.Model ?? "default") + ")");
                    if (!String.IsNullOrEmpty(prompt)) _LogWriter.WriteLine(prompt);
                    _LogWriter.WriteLine(String.Empty);
                }
            }
            catch
            {
                _LogWriter = null;
            }
        }

        private void WriteLog(string data)
        {
            lock (_LogLock)
            {
                try { _LogWriter?.WriteLine(data); }
                catch (ObjectDisposedException) { }
                catch { }
            }
        }

        private void CloseLog()
        {
            lock (_LogLock)
            {
                try { _LogWriter?.Flush(); } catch { }
                try { _LogWriter?.Dispose(); } catch { }
                _LogWriter = null;
            }
        }

        private void WriteFinalMessage(string? finalMessageFilePath, string finalText)
        {
            if (String.IsNullOrEmpty(finalMessageFilePath) || String.IsNullOrEmpty(finalText)) return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(finalMessageFilePath)!);
                File.WriteAllText(finalMessageFilePath, finalText);
            }
            catch (Exception e)
            {
                _Logging.Debug(_Header + "could not write final message file: " + e.Message);
            }
        }

        #endregion
    }
}
