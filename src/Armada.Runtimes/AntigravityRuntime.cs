namespace Armada.Runtimes
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.Text;
    using SyslogLogging;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services;

    /// <summary>
    /// Agent runtime adapter for the Google Antigravity CLI (<c>agy</c>). Captains run in print mode
    /// (<c>agy --output-format stream-json [--dangerously-skip-permissions] [--model] [--effort] --print &lt;prompt&gt;</c>)
    /// with the dock as the working directory. The final reply is the terminal <c>result</c> event's <c>response</c>;
    /// without a result, it is the text of the last agent reply step. A failed result stores no final reply and is read
    /// as provider evidence. The auto-updater is always disabled for captain runs. A subscription account selects its
    /// profile with <c>--gemini_dir</c> (<see cref="CaptainAccountLaunch.BuildArguments"/>), and every launch-plan
    /// argument is inserted before the prompt, so the prompt stays the last argument.
    /// </summary>
    public class AntigravityRuntime : BaseAgentRuntime
    {
        #region Public-Members

        /// <summary>
        /// Runtime display name.
        /// </summary>
        public override string Name => "Antigravity";

        /// <summary>
        /// Session resume (<c>--conversation</c>) is not wired through Armada.
        /// </summary>
        public override bool SupportsResume => false;

        /// <summary>
        /// Print mode offers no read-only tool set: without the permission flag it soft-denies only the calls that need
        /// approval, which is not a guaranteed read-only boundary. A read-only launch is refused.
        /// </summary>
        public override bool SupportsReadOnlyNativeTools => false;

        /// <summary>
        /// Path to the agy executable.
        /// </summary>
        /// <exception cref="ArgumentNullException">The value is null or empty.</exception>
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

        /// <summary>
        /// Label written into this runtime's provider failure records.
        /// </summary>
        private const string RuntimeLabel = "antigravity";

        private string _ExecutablePath = "agy";

        private readonly StreamingTextLineAssembler _AssistantText = new StreamingTextLineAssembler();
        private readonly StringBuilder _StepText = new StringBuilder();
        private int? _StepIndex = null;
        private bool _ResultSeen = false;

        #endregion

        #region Constructors-and-Factories

        /// <summary>
        /// Instantiate.
        /// </summary>
        /// <param name="logging">Logging module.</param>
        public AntigravityRuntime(LoggingModule logging) : base(logging)
        {
        }

        #endregion

        #region Public-Methods

        /// <summary>
        /// Whether a captured output line is an Antigravity stream-json event, so callers can keep raw JSON out of
        /// human-readable output.
        /// </summary>
        /// <param name="line">Raw output line.</param>
        /// <returns>True when the line is an Antigravity event.</returns>
        public static bool IsProtocolEventLine(string? line)
        {
            return AntigravityStreamEvent.TryParse(line, out AntigravityStreamEvent? _);
        }

        #endregion

        #region Private-Methods

        /// <summary>
        /// Get the agy command.
        /// </summary>
        /// <returns>The resolved executable.</returns>
        protected override string GetCommand()
        {
            return ResolveExecutable(_ExecutablePath);
        }

        /// <summary>
        /// Build the print-mode arguments (<see cref="AntigravityCommandBuilder.BuildPrintArguments"/>).
        /// </summary>
        /// <param name="workingDirectory">Working directory (the process starts there; not an argument).</param>
        /// <param name="prompt">The prompt.</param>
        /// <param name="model">Model, or null.</param>
        /// <param name="finalMessageFilePath">Final-message file, or null.</param>
        /// <param name="captain">Captain, or null.</param>
        /// <returns>The arguments.</returns>
        protected override List<string> BuildArguments(
            string workingDirectory,
            string prompt,
            string? model,
            string? finalMessageFilePath,
            Captain? captain)
        {
            string? effort = CaptainRuntimeOptions.GetReasoningEffort(captain);
            if (effort != null && !CaptainRuntimeOptions.AntigravityReasoningEfforts.Contains(effort.Trim())) effort = null;
            bool autoApprove = NativeToolAccess != NativeToolAccessEnum.ReadOnly;
            return AntigravityCommandBuilder.BuildPrintArguments(prompt, model, effort, autoApprove);
        }

        /// <summary>
        /// Insert launch-plan arguments (the account profile, isolation, Harbor) before the print flag, so the prompt
        /// stays the last argument.
        /// </summary>
        /// <param name="arguments">The runtime's arguments, modified in place.</param>
        /// <param name="extraArguments">The arguments to add.</param>
        protected override void AppendLaunchArguments(List<string> arguments, IReadOnlyList<string> extraArguments)
        {
            if (arguments == null) throw new ArgumentNullException(nameof(arguments));
            if (extraArguments == null || extraArguments.Count == 0) return;
            int index = AntigravityCommandBuilder.IndexOfPrint(arguments);
            if (index < 0) arguments.AddRange(extraArguments);
            else arguments.InsertRange(index, extraArguments);
        }

        /// <summary>
        /// Disable the agy auto-updater for every captain run, so a run never replaces the executable mid-mission.
        /// </summary>
        /// <param name="startInfo">The process start.</param>
        /// <param name="captain">Captain, or null.</param>
        /// <param name="model">Model, or null.</param>
        protected override void ApplyEnvironment(ProcessStartInfo startInfo, Captain? captain, string? model = null)
        {
            startInfo.Environment[CaptainAccountLaunch.AntigravityDisableAutoUpdateVariable] = "true";
        }

        /// <summary>
        /// Read sign-in, quota, unknown-model, HTTP status and Google RPC cues from agy stderr.
        /// </summary>
        /// <param name="processId">Agent process identifier.</param>
        /// <param name="line">Raw stderr line.</param>
        protected override void HandleRawErrorLine(int processId, string line)
        {
            RuntimeProviderError? error = RuntimeProviderErrorParser.ParseAntigravityStderrLine(line);
            if (error != null) PublishProviderError(processId, error);
        }

        /// <summary>
        /// Track the reply and the terminal result: a successful result stores its response as the final reply and
        /// publishes its token usage; a failed result clears the reply and publishes provider evidence.
        /// </summary>
        /// <param name="processId">Agent process identifier.</param>
        /// <param name="line">Raw stdout line.</param>
        protected override void HandleRawOutputLine(int processId, string line)
        {
            if (!AntigravityStreamEvent.TryParse(line, out AntigravityStreamEvent? evt) || evt == null) return;

            AntigravityResult? result = evt.TerminalResult;
            if (result != null)
            {
                _ResultSeen = true;
                if (result.IsSuccess)
                {
                    string reply = result.Response ?? _StepText.ToString();
                    SetFinalReply(String.IsNullOrWhiteSpace(reply) ? null : reply.Trim());
                }
                else
                {
                    SetFinalReply(null);
                    RuntimeProviderError? error = RuntimeProviderErrorParser.ParseAntigravityResult(result);
                    if (error != null) PublishProviderError(processId, error);
                }

                if (result.Usage != null) PublishUsage(processId, result.Usage);
                return;
            }

            string? delta = evt.ReplyTextDelta;
            if (delta == null || _ResultSeen) return;
            int? index = evt.StepUpdate?.StepIndex;
            if (_StepIndex != index)
            {
                _StepText.Clear();
                _StepIndex = index;
            }

            _StepText.Append(delta);
            string bounded = BoundFinalReplyText(_StepText.ToString());
            if (bounded.Length < _StepText.Length)
            {
                _StepText.Clear();
                _StepText.Append(bounded);
            }

            SetFinalReply(String.IsNullOrWhiteSpace(bounded) ? null : bounded.Trim());
        }

        /// <summary>
        /// Keep agy JSONL readable while preserving assistant protocol markers.
        /// </summary>
        /// <param name="line">Raw stdout line.</param>
        /// <returns>The rendered line.</returns>
        protected override string TransformOutputLine(string line)
        {
            return String.Join(Environment.NewLine, BuildRecords(line));
        }

        /// <summary>
        /// Render one agy stream-json event as zero or more mission-log records.
        /// </summary>
        /// <param name="line">Raw stdout line.</param>
        /// <returns>The records.</returns>
        protected override IEnumerable<string> TransformOutputRecords(string line)
        {
            return BuildRecords(line);
        }

        /// <summary>
        /// Write the unfinished streamed line when the process exits.
        /// </summary>
        /// <returns>The records.</returns>
        protected override IEnumerable<string> BuildProcessExitRecords()
        {
            List<string> records = new List<string>();
            AppendFlushed(records);
            return records;
        }

        /// <summary>
        /// Clear buffered reply text before each local or Harbor launch.
        /// </summary>
        protected override void ResetFinalReplyState()
        {
            _AssistantText.Flush();
            _StepText.Clear();
            _StepIndex = null;
            _ResultSeen = false;
        }

        private List<string> BuildRecords(string line)
        {
            List<string> records = new List<string>();
            if (!AntigravityStreamEvent.TryParse(line, out AntigravityStreamEvent? evt) || evt == null)
            {
                AppendFlushed(records);
                records.Add(line);
                return records;
            }

            string? delta = evt.ReplyTextDelta;
            if (delta != null)
            {
                foreach (string completed in _AssistantText.Append(delta))
                {
                    if (completed.Length > 0) records.Add(completed);
                }
                return records;
            }

            AppendFlushed(records);

            AntigravityResult? result = evt.TerminalResult;
            if (result != null && result.IsError)
            {
                string turns = result.NumTurns.HasValue ? " (" + Math.Max(0, result.NumTurns.Value) + " turns)" : String.Empty;
                records.Add(StructuredRuntimeLogFormatter.BuildProviderFailureRecord(RuntimeLabel, result.Error, turns));
            }

            return records;
        }

        private void AppendFlushed(List<string> records)
        {
            string rest = _AssistantText.Flush();
            if (rest.Length > 0) records.Add(rest);
        }

        private void PublishUsage(int processId, AntigravityUsage reported)
        {
            // agy's input_tokens is the whole prompt, cache reads included, and it reports no cache writes. Thinking
            // tokens are billed as output: they are added unless the provider total shows output already holds them.
            long input = Math.Max(0, reported.InputTokens ?? 0);
            long output = Math.Max(0, reported.OutputTokens ?? 0);
            long thinking = Math.Max(0, reported.ThinkingTokens ?? 0);
            bool thinkingInsideOutput = reported.TotalTokens.HasValue && input + output == reported.TotalTokens.Value;
            if (!thinkingInsideOutput) output += thinking;
            RuntimeTokenUsage usage = RuntimeTokenUsage.FromInclusiveInput(
                "antigravity.result.usage",
                reported.InputTokens,
                reported.CacheReadTokens,
                0,
                output);
            usage.Runtime = Name;
            usage.ReasoningTokens = thinking;
            usage.ProviderTotalTokens = reported.TotalTokens.HasValue ? Math.Max(0, reported.TotalTokens.Value) : null;
            PublishTokenUsage(processId, usage);
        }

        #endregion
    }
}
