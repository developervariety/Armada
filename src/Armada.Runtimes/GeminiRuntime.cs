namespace Armada.Runtimes
{
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using System.Diagnostics;
    using System.Text.Json;
    using System.Text.Json.Serialization;
    using SyslogLogging;

    /// <summary>
    /// Agent runtime adapter for Google Gemini CLI.
    /// </summary>
    public class GeminiRuntime : BaseAgentRuntime
    {
        #region Public-Members

        /// <summary>
        /// Runtime display name.
        /// </summary>
        public override string Name => "Gemini";

        /// <summary>
        /// Gemini CLI does not support session resume.
        /// </summary>
        public override bool SupportsResume => false;

        /// <summary>
        /// Path to the gemini CLI executable.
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

        /// <summary>
        /// Approval mode for Gemini operations.
        /// Current CLI values include default, auto_edit, yolo, and plan.
        /// </summary>
        public string ApprovalMode { get; set; } = "yolo";

        /// <summary>
        /// Approval mode of a read-only launch: Gemini's plan mode offers only read-only tools.
        /// </summary>
        public const string ReadOnlyApprovalMode = "plan";

        /// <summary>
        /// Gemini expresses read-only native tools through its plan approval mode.
        /// </summary>
        public override bool SupportsReadOnlyNativeTools => true;

        #endregion

        #region Private-Members

        /// <summary>
        /// Label written into this runtime's provider failure records.
        /// </summary>
        private const string RuntimeLabel = "gemini";

        private string _ExecutablePath = "gemini";

        // Streamed assistant text is joined into whole lines before it becomes a record, so a
        // protocol marker split across two delta events still starts a line of one record.
        private readonly StreamingTextLineAssembler _AssistantText = new StreamingTextLineAssembler();

        /// <summary>
        /// Assistant text since the last tool-use boundary. Gemini's terminal result identifies
        /// which buffered assistant turn is the final reply.
        /// </summary>
        private string _FinalTurnBuffer = String.Empty;

        private bool _FinalTurnCommitted;

        #endregion

        #region Constructors-and-Factories

        /// <summary>
        /// Instantiate.
        /// </summary>
        /// <param name="logging">Logging module.</param>
        public GeminiRuntime(LoggingModule logging) : base(logging)
        {
        }

        #endregion

        #region Private-Methods

        /// <summary>
        /// Get the gemini CLI command.
        /// </summary>
        protected override string GetCommand()
        {
            return ResolveExecutable(_ExecutablePath);
        }

        /// <summary>
        /// Build Gemini CLI arguments.
        /// </summary>
        protected override List<string> BuildArguments(
            string workingDirectory,
            string prompt,
            string? model,
            string? finalMessageFilePath,
            Captain? captain)
        {
            List<string> args = new List<string>();

            if (!String.IsNullOrEmpty(model))
            {
                args.Add("--model");
                args.Add(model);
            }

            // No -p: Gemini runs headless when stdin is not a terminal and takes the piped
            // text as the prompt (see UsePromptStdin).
            args.Add("--approval-mode");
            args.Add(NativeToolAccess == NativeToolAccessEnum.ReadOnly ? ReadOnlyApprovalMode : ApprovalMode);
            args.Add("--output-format");
            args.Add("stream-json");

            return args;
        }

        /// <summary>
        /// Gemini reads its prompt from stdin when stdin is not a terminal. The prompt never goes on
        /// the command line, which Windows caps at 32,767 characters (8,191 through cmd.exe, which
        /// runs the npm .cmd shim); a mission brief exceeds both.
        /// </summary>
        protected override bool UsePromptStdin => true;

        /// <summary>
        /// Open models served through this CLI can leak a think block into the reply, so leaked reasoning is removed
        /// from the final reply and from a final-message file the CLI wrote itself.
        /// </summary>
        protected override bool StripsReasoningFromFinalReply => true;

        /// <summary>Read explicit provider status cues from Gemini stderr.</summary>
        /// <param name="processId">Agent process identifier.</param>
        /// <param name="line">Raw stderr line.</param>
        protected override void HandleRawErrorLine(int processId, string line)
        {
            RuntimeProviderError? error = RuntimeProviderErrorParser.ParseStatusCue(line);
            if (error != null) PublishProviderError(processId, error);
        }

        /// <summary>
        /// Capture Gemini CLI's exact terminal per-model statistics.
        /// </summary>
        protected override void HandleRawOutputLine(int processId, string line)
        {
            GeminiEvent? evt = Deserialize(line);
            if (evt == null || !String.Equals(evt.Type, "result", StringComparison.Ordinal)) return;

            if (String.Equals(evt.Status, "success", StringComparison.Ordinal))
            {
                SetFinalReply(_FinalTurnBuffer);
                _FinalTurnCommitted = true;
            }
            else
            {
                _FinalTurnBuffer = String.Empty;
                _FinalTurnCommitted = false;
                SetFinalReply(null);
            }

            if (evt.Stats?.Models == null) return;

            Dictionary<string, GeminiModelStats> models = evt.Stats.Models;
            // Gemini's input_tokens is the whole prompt, cached content included, and Gemini
            // reports no cache writes.
            foreach (KeyValuePair<string, GeminiModelStats> model in models)
            {
                RuntimeTokenUsage usage = RuntimeTokenUsage.FromInclusiveInput(
                    "gemini.result.stats.models",
                    model.Value.InputTokens,
                    model.Value.Cached,
                    0,
                    model.Value.OutputTokens);
                usage.Runtime = Name;
                usage.Model = model.Key;
                usage.ProviderTotalTokens = model.Value.TotalTokens.HasValue
                    ? NonNegative(model.Value.TotalTokens)
                    : null;
                PublishTokenUsage(processId, usage);
            }
        }

        /// <summary>
        /// Keep Gemini JSONL readable while preserving assistant protocol markers.
        /// </summary>
        protected override string TransformOutputLine(string line)
        {
            return String.Join(Environment.NewLine, BuildRecords(line));
        }

        /// <summary>
        /// Render one Gemini stream-json event as zero or more mission-log records.
        /// </summary>
        protected override IEnumerable<string> TransformOutputRecords(string line)
        {
            return BuildRecords(line);
        }

        /// <summary>
        /// Write the unfinished streamed line when the process exits without a terminal event.
        /// </summary>
        protected override IEnumerable<string> BuildProcessExitRecords()
        {
            List<string> records = new List<string>();
            AppendFlushed(records);
            return records;
        }

        /// <summary>
        /// Clear buffered turn text before each local or Harbor launch.
        /// </summary>
        protected override void ResetFinalReplyState()
        {
            _FinalTurnBuffer = String.Empty;
            _FinalTurnCommitted = false;
        }

        /// <summary>
        /// Build the records for one event. Assistant text streamed as delta pieces is emitted one whole line
        /// at a time; any other event first writes the unfinished streamed line so the text keeps its order.
        /// </summary>
        private List<string> BuildRecords(string line)
        {
            List<string> records = new List<string>();
            GeminiEvent? evt = Deserialize(line);
            if (evt == null)
            {
                AppendFlushed(records);
                records.Add(line);
                return records;
            }

            bool assistantMessage = String.Equals(evt.Type, "message", StringComparison.Ordinal) &&
                String.Equals(evt.Role, "assistant", StringComparison.Ordinal);

            if (assistantMessage && evt.Content != null && FinalReplyRequested)
            {
                if (_FinalTurnCommitted)
                    _FinalTurnBuffer = String.Empty;
                _FinalTurnCommitted = false;
                SetFinalReply(null);
            }

            if (assistantMessage && evt.Delta == true)
            {
                if (FinalReplyRequested && !String.IsNullOrEmpty(evt.Content))
                    _FinalTurnBuffer = BoundFinalReplyText(_FinalTurnBuffer + evt.Content);

                foreach (string completed in _AssistantText.Append(evt.Content))
                {
                    if (completed.Length > 0) records.Add(completed);
                }
                return records;
            }

            AppendFlushed(records);

            if (assistantMessage && evt.Content != null && FinalReplyRequested)
                _FinalTurnBuffer = BoundFinalReplyText(evt.Content);

            if (assistantMessage && !String.IsNullOrEmpty(evt.Content))
            {
                records.Add(evt.Content);
                return records;
            }

            if (String.Equals(evt.Type, "tool_use", StringComparison.Ordinal))
            {
                _FinalTurnBuffer = String.Empty;
                _FinalTurnCommitted = false;
                SetFinalReply(null);
            }

            if (StructuredRuntimeLogFormatter.TryBuildToolActivity(line, WorkingDirectory, out string activity))
            {
                records.Add(activity);
                return records;
            }

            // A failure event carries no assistant or tool field, and suppressing it would hide the failure.
            if (StructuredRuntimeLogFormatter.TryBuildErrorRecord(line, RuntimeLabel, out string error))
                records.Add(error);

            return records;
        }

        private void AppendFlushed(List<string> records)
        {
            string rest = _AssistantText.Flush();
            if (rest.Length > 0) records.Add(rest);
        }

        private static GeminiEvent? Deserialize(string line)
        {
            try
            {
                return JsonSerializer.Deserialize<GeminiEvent>(line);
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

        #endregion

        #region Private-Types

        private sealed class GeminiEvent
        {
            [JsonPropertyName("type")]
            public string? Type { get; set; }

            /// <summary>Terminal completion status supplied by Gemini.</summary>
            [JsonPropertyName("status")]
            public string? Status { get; set; }

            [JsonPropertyName("role")]
            public string? Role { get; set; }

            [JsonPropertyName("content")]
            [JsonConverter(typeof(LenientStringConverter))]
            public string? Content { get; set; }

            /// <summary>
            /// True when the message is one streamed piece of a longer assistant message.
            /// </summary>
            [JsonPropertyName("delta")]
            public bool? Delta { get; set; }

            [JsonPropertyName("stats")]
            public GeminiStats? Stats { get; set; }
        }

        private sealed class GeminiStats
        {
            [JsonPropertyName("models")]
            public Dictionary<string, GeminiModelStats>? Models { get; set; }
        }

        private sealed class GeminiModelStats
        {
            [JsonPropertyName("total_tokens")]
            public long? TotalTokens { get; set; }

            [JsonPropertyName("input_tokens")]
            public long? InputTokens { get; set; }

            [JsonPropertyName("output_tokens")]
            public long? OutputTokens { get; set; }

            [JsonPropertyName("cached")]
            public long? Cached { get; set; }
        }

        #endregion
    }
}
