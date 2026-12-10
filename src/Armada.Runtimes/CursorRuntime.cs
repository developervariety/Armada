namespace Armada.Runtimes
{
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using System.Diagnostics;
    using System.IO;
    using System.Text;
    using System.Text.Json;
    using System.Text.Json.Serialization;
    using SyslogLogging;

    /// <summary>
    /// Agent runtime adapter for Cursor agent CLI.
    /// </summary>
    /// <remarks>
    /// KNOWN LIMITATION -- reasoning effort not forwarded (cursor-agent CLI v2026.04.29-c83a488):
    /// cursor-agent exposes no <c>--thinking-effort</c> or <c>--reasoning-effort</c> flag as of
    /// this version. The value from <c>CaptainRuntimeOptions.ReasoningEffort</c> is validated and
    /// stored in RuntimeOptionsJson but NOT forwarded to the process. When cursor-agent CLI gains
    /// this flag, wire it in <c>BuildArguments</c> at the marked comment block.
    ///
    /// Windows install path: <c>%LOCALAPPDATA%\cursor-agent\cursor-agent.cmd</c> (official
    /// installer). Prompt is delivered via stdin (not CLI argument) to avoid the Windows
    /// cmd.exe ~8KB command-line length limit.
    /// </remarks>
    public class CursorRuntime : BaseAgentRuntime
    {
        /// <summary>
        /// Label written into this runtime's provider failure records.
        /// </summary>
        private const string RuntimeLabel = "cursor";

        #region Public-Members

        /// <summary>
        /// Runtime display name.
        /// </summary>
        public override string Name => "Cursor";

        /// <summary>
        /// Cursor does not support session resume.
        /// </summary>
        public override bool SupportsResume => false;

        /// <summary>
        /// Path to the cursor CLI executable.
        /// </summary>
        public string ExecutablePath
        {
            get => _ExecutablePath;
            set
            {
                if (String.IsNullOrEmpty(value)) throw new ArgumentNullException(nameof(ExecutablePath));
                _ExecutablePath = value;
            }
        }

        #endregion

        #region Private-Members

        private string _ExecutablePath = "cursor-agent";
        private readonly List<string> _ReplyRecords = new List<string>();
        private int _ReplyCharacters;
        private bool _ReplyRecordsUsable = true;
        private bool _ReplyEnded;


        #endregion

        #region Constructors-and-Factories

        /// <summary>
        /// Instantiate.
        /// </summary>
        /// <param name="logging">Logging module.</param>
        public CursorRuntime(LoggingModule logging) : base(logging)
        {
        }

        #endregion

        #region Private-Methods

        /// <summary>
        /// Get the cursor CLI command. Resolution order on Windows with the default
        /// "cursor-agent" command:
        /// 1. ARMADA_TEST_CURSOR_AGENT env var (test shim override, avoids polluting system paths).
        /// 2. Official Cursor installer path (%LOCALAPPDATA%\cursor-agent\cursor-agent.cmd).
        /// 3. PATH/npm fallback via ResolveExecutable.
        /// A stale npm shim at %APPDATA%\npm\cursor-agent.cmd exits 0 without invoking Cursor,
        /// silently misclassifying missions as WorkProduced; checking the official path first
        /// prevents it from winning.
        /// </summary>
        protected override string GetCommand()
        {
            // Test shim override: ARMADA_TEST_CURSOR_AGENT lets test harnesses point to a
            // shim in a temp directory without writing to real system paths (npm or the
            // official install directory).
            string? testOverride = Environment.GetEnvironmentVariable("ARMADA_TEST_CURSOR_AGENT");
            if (!String.IsNullOrEmpty(testOverride))
                return testOverride;

            // On Windows with the default command, prefer the official Cursor installer path
            // before falling through to PATH/npm. This prevents a stale npm shim from winning.
            if (OperatingSystem.IsWindows() &&
                String.Equals(_ExecutablePath, "cursor-agent", StringComparison.OrdinalIgnoreCase))
            {
                string? officialPath = GetWindowsOfficialInstallPath();
                if (!String.IsNullOrEmpty(officialPath) && File.Exists(officialPath))
                    return officialPath;
            }

            return ResolveConfiguredExecutable(_ExecutablePath);
        }

        /// <summary>
        /// Resolve the configured executable path. Virtual so tests can inject a stale
        /// npm-style fallback without touching user-global npm directories.
        /// </summary>
        protected virtual string ResolveConfiguredExecutable(string executablePath)
        {
            return ResolveExecutable(executablePath);
        }

        /// <summary>
        /// Returns the expected Windows official Cursor install command path, or null when
        /// LOCALAPPDATA is unavailable. Virtual so tests can inject a fake path without
        /// touching real system directories.
        /// </summary>
        protected virtual string? GetWindowsOfficialInstallPath()
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (String.IsNullOrEmpty(localAppData))
                return null;
            return Path.Combine(localAppData, "cursor-agent", "cursor-agent.cmd");
        }

        /// <summary>
        /// Cursor expresses read-only native tools through its ask mode.
        /// </summary>
        public override bool SupportsReadOnlyNativeTools => true;

        /// <summary>
        /// Build Cursor agent CLI arguments. Uses --print as a boolean (current
        /// cursor-agent CLI semantics; older releases accepted -p as a
        /// flag-with-value, which silently failed to enable headless mode and
        /// caused --trust to be ignored). --trust skips the "Workspace Trust
        /// Required" prompt that would otherwise hang headless invocations against
        /// fresh temp directories. The prompt is NOT included here; it is written
        /// to stdin instead (see UsePromptStdin) to avoid the Windows cmd.exe
        /// ~8KB command-line length limit when long mission briefs are dispatched
        /// via cursor-agent.cmd.
        /// </summary>
        protected override List<string> BuildArguments(
            string workingDirectory,
            string prompt,
            string? model,
            string? finalMessageFilePath,
            Captain? captain)
        {
            List<string> args = new List<string>();

            args.Add("--print");

            if (!String.IsNullOrEmpty(model))
            {
                args.Add("--model");
                args.Add(model);
            }

            // reasoningEffort from CaptainRuntimeOptions is validated and stored but not
            // forwarded: cursor-agent CLI v2026.04.29-c83a488 exposes no --thinking-effort /
            // --reasoning-effort flag. Wire this block when cursor-agent CLI gains the flag.

            if (NativeToolAccess == NativeToolAccessEnum.ReadOnly)
            {
                // Ask mode is Cursor's read-only question-and-answer mode, and --force (which pre-approves
                // commands) is left out. The sandbox stays on for anything the mode still runs.
                args.Add("--mode");
                args.Add("ask");
                args.Add("--sandbox");
                args.Add("enabled");
            }
            else
            {
                args.Add("--force");
            }
            args.Add("--trust");
            // A workspace-level .cursor/mcp.json is discovered by cursor-agent but its servers
            // stay "not loaded (needs approval)" in a non-interactive --print run, so the dock's
            // Armada MCP server never reaches the captain without this flag. --trust covers the
            // workspace only; MCP approval is a separate gate.
            args.Add("--approve-mcps");
            args.Add("--output-format");
            args.Add("stream-json");

            return args;
        }

        /// <summary>Read explicit provider status cues from Cursor stderr.</summary>
        /// <param name="processId">Agent process identifier.</param>
        /// <param name="line">Raw stderr line.</param>
        protected override void HandleRawErrorLine(int processId, string line)
        {
            RuntimeProviderError? error = RuntimeProviderErrorParser.ParseStatusCue(line);
            if (error != null) PublishProviderError(processId, error);
        }

        /// <inheritdoc />
        protected override void ResetFinalReplyState()
        {
            _ReplyRecords.Clear();
            _ReplyCharacters = 0;
            _ReplyRecordsUsable = true;
            _ReplyEnded = false;
        }

        // stream-json without --stream-partial-output emits complete assistant messages:
        // https://cursor.com/docs/cli/reference/output-format
        private void CaptureReplyRecord(CursorEvent evt)
        {
            if (!FinalReplyRequested || !_ReplyRecordsUsable) return;
            // Whole pre-tool flushes carry both metadata fields; per-delta output carries only a timestamp.
            bool wholeFlush = evt.TimestampMs.ValueKind == JsonValueKind.Number
                && evt.TimestampMs.TryGetInt64(out long timestamp) && timestamp > 0
                && evt.ModelCallId.ValueKind == JsonValueKind.String && !String.IsNullOrWhiteSpace(evt.ModelCallId.GetString());
            bool hasMetadata = evt.TimestampMs.ValueKind != JsonValueKind.Undefined && evt.TimestampMs.ValueKind != JsonValueKind.Null
                || evt.ModelCallId.ValueKind != JsonValueKind.Undefined && evt.ModelCallId.ValueKind != JsonValueKind.Null;
            bool partial = hasMetadata && !wholeFlush || String.Equals(evt.Subtype, "delta", StringComparison.Ordinal);
            string text = AssistantText(evt);
            int separator = _ReplyRecords.Count == 0 ? 0 : 2;
            if (partial || text.Length > MaximumFinalReplyCharacters - _ReplyCharacters - separator)
            {
                _ReplyRecordsUsable = false;
                _ReplyRecords.Clear();
                _ReplyCharacters = 0;
                return;
            }
            if (text.Length == 0) return;
            _ReplyRecords.Add(text);
            _ReplyCharacters += text.Length + separator;
        }

        private static string AssistantText(CursorEvent evt)
        {
            StringBuilder builder = new StringBuilder();
            if (evt.Message?.Content != null)
                foreach (CursorContent content in evt.Message.Content)
                    if (String.Equals(content.Type, "text", StringComparison.Ordinal) && !String.IsNullOrEmpty(content.Text))
                        builder.Append(content.Text);
            return builder.ToString();
        }

        /// <summary>
        /// Capture Cursor's exact terminal usage counters.
        /// </summary>
        protected override void HandleRawOutputLine(int processId, string line)
        {
            CursorEvent? evt = Deserialize(line);
            if (evt == null)
                return;

            if (String.Equals(evt.Type, "assistant", StringComparison.Ordinal))
            {
                if (_ReplyEnded) ResetFinalReplyState();
                CaptureReplyRecord(evt);
                SetFinalReply(null);
                return;
            }

            if (!String.Equals(evt.Type, "result", StringComparison.Ordinal))
                return;

            string? reply = String.Equals(evt.Subtype, "success", StringComparison.Ordinal) && evt.IsError == false
                ? evt.Result : null;
            if (_ReplyRecordsUsable && _ReplyRecords.Count > 1
                && String.Equals(reply, String.Concat(_ReplyRecords), StringComparison.Ordinal))
                reply = String.Join("\n\n", _ReplyRecords);
            SetFinalReply(reply);
            _ReplyEnded = true;

            if (evt.Usage == null)
                return;

            // cursor-agent reports cache reads and cache writes beside inputTokens, as its own
            // usage report does, so inputTokens is the uncached bucket.
            CursorUsage reported = evt.Usage;
            PublishTokenUsage(processId, RuntimeTokenUsage.FromUncachedInput(
                "cursor.result",
                reported.InputTokens,
                reported.CacheReadTokens,
                reported.CacheWriteTokens,
                reported.OutputTokens));
        }

        /// <summary>
        /// Render Cursor stream events without leaking JSON into mission logs.
        /// </summary>
        /// <remarks>
        /// cursor-agent reports a tool call as
        /// <c>{"type":"tool_call","subtype":"completed","tool_call":{"readToolCall":{...}}}</c>:
        /// the tool is named by the KEY of the payload object, and there is no "name" or "tool"
        /// property anywhere. The generic name finder therefore matched nothing and every Cursor
        /// tool call was silently dropped from the mission log, which is why Cursor logs read as
        /// clean prose with no audit trail at all. This typed model restores them.
        ///
        /// Only the terminal <c>completed</c> event is rendered. The matching <c>started</c>
        /// event describes the same call and carries no outcome, so logging both would double
        /// every line and the first copy would always claim an unknown status.
        /// </remarks>
        protected override string TransformOutputLine(string line)
        {
            CursorEvent? evt = Deserialize(line);
            if (evt == null)
                return line;

            if (String.Equals(evt.Type, "assistant", StringComparison.Ordinal) && evt.Message?.Content != null)
            {
                string text = AssistantText(evt);
                if (text.Length > 0) return text;
            }

            // Reasoning is private model deliberation, not mission progress. Every runtime drops
            // it so the log reads the same everywhere.
            if (String.Equals(evt.Type, "thinking", StringComparison.Ordinal))
                return String.Empty;

            if (String.Equals(evt.Type, "tool_call", StringComparison.Ordinal))
                return BuildToolCallActivity(evt, line, WorkingDirectory);

            if (StructuredRuntimeLogFormatter.TryBuildToolActivity(line, WorkingDirectory, out string activity))
                return activity;

            // An error event carries no assistant or tool field, and suppressing it would hide the failure.
            if (StructuredRuntimeLogFormatter.TryBuildErrorRecord(line, RuntimeLabel, out string error))
                return error;

            return String.Empty;
        }

        /// <summary>
        /// Render one cursor-agent tool_call event as a canonical activity record.
        /// </summary>
        private static string BuildToolCallActivity(CursorEvent evt, string line, string? workingDirectory)
        {
            if (!String.Equals(evt.Subtype, "completed", StringComparison.Ordinal))
                return String.Empty;

            CursorToolCall? call = null;
            string? toolName = null;

            if (evt.ToolCall != null)
            {
                foreach (KeyValuePair<string, CursorToolCall?> entry in evt.ToolCall)
                {
                    if (entry.Value == null) continue;
                    if (!entry.Key.EndsWith("ToolCall", StringComparison.OrdinalIgnoreCase)) continue;

                    toolName = entry.Key;
                    call = entry.Value;
                    break;
                }
            }

            if (call == null || String.IsNullOrWhiteSpace(toolName))
            {
                // Unknown payload shape: fall back to the generic finder rather than dropping the
                // call, so a new cursor-agent tool still leaves a trace in the log.
                string fallback;
                return StructuredRuntimeLogFormatter.TryBuildToolActivity(line, workingDirectory, out fallback)
                    ? fallback
                    : String.Empty;
            }

            string status = call.Result?.Error != null
                ? StructuredRuntimeLogFormatter.ErrorStatus
                : StructuredRuntimeLogFormatter.OkStatus;

            return StructuredRuntimeLogFormatter.BuildToolActivity(
                toolName,
                call.Args?.PrimaryDetail(),
                status,
                workingDirectory);
        }

        private static CursorEvent? Deserialize(string line)
        {
            try
            {
                return JsonSerializer.Deserialize<CursorEvent>(line);
            }
            catch
            {
                return null;
            }
        }

        private static long NonNegative(long? value)
        {
            return Math.Max(0, value ?? 0);
        }

        /// <summary>
        /// Cursor agent reads the prompt from stdin when launched with --print
        /// and no positional prompt argument. Writing via stdin avoids the
        /// Windows cmd.exe ~8KB command-line length limit that causes
        /// cursor-agent.cmd to silently fail on long mission briefs.
        /// </summary>
        protected override bool UsePromptStdin => true;

        /// <summary>
        /// Open models served through this CLI can leak a think block into the reply, so leaked reasoning is removed
        /// from the final reply and from a final-message file the CLI wrote itself.
        /// </summary>
        protected override bool StripsReasoningFromFinalReply => true;

        #endregion

        #region Private-Types

        private sealed class CursorEvent
        {
            [JsonPropertyName("type")]
            public string? Type { get; set; }

            [JsonPropertyName("subtype")]
            public string? Subtype { get; set; }

            /// <summary>Whether the terminal result reports a provider failure.</summary>
            [JsonPropertyName("is_error")]
            public bool? IsError { get; set; }

            /// <summary>
            /// Final text from Cursor's terminal result event.
            /// </summary>
            [JsonPropertyName("result")]
            [JsonConverter(typeof(LenientStringConverter))]
            public string? Result { get; set; }

            [JsonPropertyName("message")]
            public CursorMessage? Message { get; set; }

            [JsonPropertyName("timestamp_ms")]
            public JsonElement TimestampMs { get; set; }

            [JsonPropertyName("model_call_id")]
            public JsonElement ModelCallId { get; set; }

            /// <summary>
            /// Tool call payload. cursor-agent keys the payload by tool name
            /// ("readToolCall", "shellToolCall"), and mixes in non-tool bookkeeping entries
            /// ("toolCallId", "hookAdditionalContexts") at the same level.
            /// </summary>
            [JsonPropertyName("tool_call")]
            public Dictionary<string, CursorToolCall?>? ToolCall { get; set; }

            [JsonPropertyName("usage")]
            public CursorUsage? Usage { get; set; }
        }

        /// <summary>
        /// One cursor-agent tool invocation.
        /// </summary>
        [JsonConverter(typeof(CursorToolCallConverter))]
        private sealed class CursorToolCall
        {
            [JsonPropertyName("args")]
            public CursorToolArgs? Args { get; set; }

            [JsonPropertyName("result")]
            public CursorToolResult? Result { get; set; }
        }

        /// <summary>
        /// Reads a tool_call entry only when it is an object. The same map holds a string
        /// ("toolCallId") and an array ("hookAdditionalContexts"); without this the whole event
        /// would fail to deserialize and the raw JSON line would land in the mission log.
        /// </summary>
        private sealed class CursorToolCallConverter : JsonConverter<CursorToolCall?>
        {
            public override CursorToolCall? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            {
                if (reader.TokenType != JsonTokenType.StartObject)
                {
                    reader.Skip();
                    return null;
                }

                CursorToolCall call = new CursorToolCall();
                while (reader.Read())
                {
                    if (reader.TokenType == JsonTokenType.EndObject) break;
                    if (reader.TokenType != JsonTokenType.PropertyName) continue;

                    string? propertyName = reader.GetString();
                    reader.Read();

                    if (String.Equals(propertyName, "args", StringComparison.Ordinal))
                        call.Args = ReadNestedObject<CursorToolArgs>(ref reader, options);
                    else if (String.Equals(propertyName, "result", StringComparison.Ordinal))
                        call.Result = ReadNestedObject<CursorToolResult>(ref reader, options);
                    else
                        reader.Skip();
                }

                return call;
            }

            private static TValue? ReadNestedObject<TValue>(ref Utf8JsonReader reader, JsonSerializerOptions options)
                where TValue : class
            {
                if (reader.TokenType != JsonTokenType.StartObject)
                {
                    reader.Skip();
                    return null;
                }

                return JsonSerializer.Deserialize<TValue>(ref reader, options);
            }

            public override void Write(Utf8JsonWriter writer, CursorToolCall? value, JsonSerializerOptions options)
            {
                throw new NotSupportedException("Cursor tool calls are read-only telemetry.");
            }
        }

        /// <summary>
        /// The subset of cursor-agent tool arguments rendered in activity records. Any other
        /// argument is intentionally not deserialized so it cannot reach the log. A field whose
        /// value is not text reads as absent, so one mistyped argument cannot fail the event.
        /// </summary>
        private sealed class CursorToolArgs
        {
            [JsonConverter(typeof(LenientStringConverter))]
            [JsonPropertyName("path")]
            public string? Path { get; set; }

            [JsonConverter(typeof(LenientStringConverter))]
            [JsonPropertyName("filePath")]
            public string? FilePath { get; set; }

            [JsonConverter(typeof(LenientStringConverter))]
            [JsonPropertyName("relativeWorkspacePath")]
            public string? RelativeWorkspacePath { get; set; }

            [JsonConverter(typeof(LenientStringConverter))]
            [JsonPropertyName("command")]
            public string? Command { get; set; }

            [JsonConverter(typeof(LenientStringConverter))]
            [JsonPropertyName("pattern")]
            public string? Pattern { get; set; }

            [JsonConverter(typeof(LenientStringConverter))]
            [JsonPropertyName("query")]
            public string? Query { get; set; }

            [JsonConverter(typeof(LenientStringConverter))]
            [JsonPropertyName("url")]
            public string? Url { get; set; }

            /// <summary>
            /// Select the one argument that best identifies what the call acted on.
            /// </summary>
            /// <returns>Primary argument, or null when the tool takes none.</returns>
            public string? PrimaryDetail()
            {
                if (!String.IsNullOrWhiteSpace(RelativeWorkspacePath)) return RelativeWorkspacePath;
                if (!String.IsNullOrWhiteSpace(FilePath)) return FilePath;
                if (!String.IsNullOrWhiteSpace(Path)) return Path;
                if (!String.IsNullOrWhiteSpace(Command)) return Command;
                if (!String.IsNullOrWhiteSpace(Pattern)) return Pattern;
                if (!String.IsNullOrWhiteSpace(Query)) return Query;
                if (!String.IsNullOrWhiteSpace(Url)) return Url;
                return null;
            }
        }

        /// <summary>
        /// Outcome of a completed cursor-agent tool call. Only which branch is present matters;
        /// the payload itself is tool output and is never rendered.
        /// </summary>
        private sealed class CursorToolResult
        {
            [JsonPropertyName("success")]
            public CursorToolOutcome? Success { get; set; }

            [JsonPropertyName("error")]
            public CursorToolOutcome? Error { get; set; }
        }

        /// <summary>
        /// Presence marker for a result branch. Tolerates a branch reported as a bare string
        /// instead of an object.
        /// </summary>
        [JsonConverter(typeof(CursorToolOutcomeConverter))]
        private sealed class CursorToolOutcome
        {
        }

        /// <summary>
        /// Reads a result branch of any JSON shape as a presence marker.
        /// </summary>
        private sealed class CursorToolOutcomeConverter : JsonConverter<CursorToolOutcome?>
        {
            public override CursorToolOutcome? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            {
                reader.Skip();
                return new CursorToolOutcome();
            }

            public override void Write(Utf8JsonWriter writer, CursorToolOutcome? value, JsonSerializerOptions options)
            {
                throw new NotSupportedException("Cursor tool results are read-only telemetry.");
            }
        }

        private sealed class CursorMessage
        {
            [JsonPropertyName("content")]
            public List<CursorContent>? Content { get; set; }
        }

        private sealed class CursorContent
        {
            [JsonPropertyName("type")]
            public string? Type { get; set; }

            [JsonPropertyName("text")]
            public string? Text { get; set; }
        }

        private sealed class CursorUsage
        {
            [JsonPropertyName("inputTokens")]
            public long? InputTokens { get; set; }

            [JsonPropertyName("outputTokens")]
            public long? OutputTokens { get; set; }

            [JsonPropertyName("cacheReadTokens")]
            public long? CacheReadTokens { get; set; }

            [JsonPropertyName("cacheWriteTokens")]
            public long? CacheWriteTokens { get; set; }
        }

        #endregion
    }
}
