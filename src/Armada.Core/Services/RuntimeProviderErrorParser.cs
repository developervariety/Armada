namespace Armada.Core.Services
{
    using System;
    using System.Text.Json;
    using System.Text.RegularExpressions;
    using Armada.Core.Models;

    /// <summary>Extracts compact provider evidence from explicit transport error cues.</summary>
    public static class RuntimeProviderErrorParser
    {
        #region Public-Members

        /// <summary>The model server's runner process died (Ollama runner, vLLM engine, LM Studio model crash).</summary>
        public const string OpenModelRunnerTerminated = "runner_terminated";

        /// <summary>The model server could not fit the model in memory.</summary>
        public const string OpenModelOutOfMemory = "model_out_of_memory";

        /// <summary>The model or server cannot do tool calling as configured.</summary>
        public const string OpenModelToolCallingUnsupported = "tool_calling_unsupported";

        /// <summary>The model is still loading.</summary>
        public const string OpenModelLoading = "model_loading";

        /// <summary>The server could not parse the tool call the model produced.</summary>
        public const string OpenModelToolCallParseError = "tool_call_parse_error";

        #endregion

        #region Private-Members

        private static readonly Regex _StatusCue = new Regex(
            @"(?:\bAPI Error:\s*(?:HTTP\s+)?|\bHTTP(?:/\d(?:\.\d)?)?\s+|\bstatus(?:[_ ]code)?(?:\s*[:=]\s*|\s+)|\bresponse\s+status(?:\s*[:=]\s*|\s+))(?<status>[4-5]\d\d)\b",
            RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex _ApiErrorLine = new Regex(
            @"^API Error:\s*(?<status>[4-5]\d\d)(?:\s+(?<body>\{.*\}))?\s*$",
            RegexOptions.Singleline | RegexOptions.Compiled);

        private static readonly Regex _GoogleRpcError = new Regex(
            @"(?:^\s*|""status""\s*:\s*""|(?:\bgoogle\.rpc\b|\bGoogle RPC\b|\bRPC status\b)[^\r\n]{0,80}\b)"
            + @"(?<type>RESOURCE_EXHAUSTED|UNAUTHENTICATED|PERMISSION_DENIED)\b",
            RegexOptions.Compiled);

        private static readonly Regex _ClaudeUsageLimit = new Regex(
            @"^Claude AI usage limit reached\|[0-9]{9,11}$",
            RegexOptions.Compiled);

        #endregion

        #region Public-Methods

        /// <summary>Read an HTTP status or explicit Google RPC code from one stderr line.</summary>
        /// <param name="line">One raw stderr line.</param>
        /// <returns>Compact provider evidence, or null when the line has no supported cue.</returns>
        public static RuntimeProviderError? ParseStatusCue(string? line)
        {
            if (String.IsNullOrWhiteSpace(line)) return null;

            Match match = _StatusCue.Match(line);
            if (match.Success && Int32.TryParse(match.Groups["status"].Value, out int status))
                return new RuntimeProviderError { HttpStatusCode = status, ErrorType = MatchOpenModelError(status, line) };

            Match rpcMatch = _GoogleRpcError.Match(line);
            if (rpcMatch.Success)
            {
                string errorType = rpcMatch.Groups["type"].Value switch
                {
                    "RESOURCE_EXHAUSTED" => "rate_limit_exceeded",
                    "UNAUTHENTICATED" => "authentication_error",
                    "PERMISSION_DENIED" => "permission_error",
                    _ => String.Empty
                };
                if (!String.IsNullOrEmpty(errorType)) return new RuntimeProviderError { ErrorType = errorType };
            }

            // An open-model server (Ollama, vLLM, LM Studio, llama.cpp, LiteLLM) often reports a failure with no
            // status cue. Without a status, only a server's own failure signature counts, so a build or test tool
            // that prints "out of memory" or "not found" is never read as a model server error.
            string? serverSignature = MatchOpenModelServerSignature(line.ToLowerInvariant());
            if (serverSignature != null) return new RuntimeProviderError { ErrorType = serverSignature };

            return null;
        }

        /// <summary>Read status and a machine type/code from an exact provider API error line.</summary>
        /// <param name="errorText">Provider error text beginning with <c>API Error:</c>.</param>
        /// <returns>Compact typed evidence, or null when no supported field is present.</returns>
        public static RuntimeProviderError? ParseApiError(string? errorText)
        {
            if (String.IsNullOrEmpty(errorText)) return null;

            Match match = _ApiErrorLine.Match(errorText);
            if (!match.Success || !Int32.TryParse(match.Groups["status"].Value, out int status)) return null;

            string? errorType = ReadMachineErrorType(match.Groups["body"].Value)
                ?? MatchOpenModelError(status, errorText);
            return new RuntimeProviderError
            {
                HttpStatusCode = status,
                ErrorType = errorType
            };
        }

        /// <summary>Read Claude's exact usage-limit result protocol, which carries a reset epoch in its text.</summary>
        /// <param name="resultText">Errored Claude result text.</param>
        /// <returns>Usage-limit evidence, or null when the exact protocol line does not match.</returns>
        public static RuntimeProviderError? ParseClaudeUsageLimit(string? resultText)
        {
            if (String.IsNullOrEmpty(resultText) || !_ClaudeUsageLimit.IsMatch(resultText)) return null;
            return new RuntimeProviderError { ErrorType = "usage_limit_reached" };
        }

        /// <summary>
        /// Give an open-model server's error message a machine error type. Ollama, vLLM, LM Studio, llama.cpp and
        /// LiteLLM report most failures as a plain message with no error code; only the provider error text is
        /// passed in, never mission output.
        /// </summary>
        /// <param name="httpStatusCode">The HTTP status, when known. A 400 that names a tool, function or schema is a
        /// <c>schema_validation_failed</c>; other statuses do not use that rule.</param>
        /// <param name="message">The provider error message or response body.</param>
        /// <returns>The error type, or null when the message names nothing known.</returns>
        public static string? MatchOpenModelError(int? httpStatusCode, string? message)
        {
            if (String.IsNullOrWhiteSpace(message)) return null;
            string text = message.ToLowerInvariant();

            string? signature = MatchOpenModelServerSignature(text);
            if (signature != null) return signature;

            if (MentionsContextLimit(text)) return "context_limit_exceeded";

            if (text.Contains("out of memory")
                || text.Contains("requires more system memory")
                || text.Contains("cudamalloc failed")
                || text.Contains("insufficient system resources")
                || text.Contains("insufficient memory"))
                return OpenModelOutOfMemory;

            if (text.Contains("no models loaded")
                || text.Contains("not attached to this virtual model runner")
                || (text.Contains("model") && (text.Contains("not found") || text.Contains("does not exist"))))
                return "model_not_found";

            if (httpStatusCode == 400
                && (text.Contains("schema") || text.Contains("tool") || text.Contains("function")))
                return "schema_validation_failed";

            return null;
        }

        /// <summary>
        /// Whether a provider message says the request exceeded the model's context window.
        /// </summary>
        /// <param name="message">The provider error message.</param>
        /// <returns>True when the message names the context or token limit.</returns>
        public static bool MentionsContextLimit(string? message)
        {
            if (String.IsNullOrWhiteSpace(message)) return false;
            string lower = message.ToLowerInvariant();
            return lower.Contains("context length")
                || lower.Contains("context window")
                || lower.Contains("context_length")
                || lower.Contains("maximum context")
                || lower.Contains("contextwindowexceeded")
                || lower.Contains("too many tokens")
                || lower.Contains("prompt is too long")
                || lower.Contains("prompt is longer than")
                || lower.Contains("num_ctx");
        }

        #endregion

        #region Private-Methods

        // Failure signatures only an open-model server or its proxy prints. Each is specific enough to read from a
        // line with no status cue.
        private static string? MatchOpenModelServerSignature(string text)
        {
            if (text.Contains("does not support tools")
                || text.Contains("tool choice requires --enable-auto-tool-choice")
                || text.Contains("does not support function calling")
                || text.Contains("tools are not supported"))
                return OpenModelToolCallingUnsupported;

            if (text.Contains("error parsing tool call")
                || text.Contains("failed to parse tool call")
                || text.Contains("could not parse tool call")
                || text.Contains("malformed tool call"))
                return OpenModelToolCallParseError;

            if (text.Contains("runner process has terminated")
                || text.Contains("runner process no longer running")
                || text.Contains("engine loop has died")
                || text.Contains("enginedeaderror")
                || text.Contains("enginecore encountered an issue")
                || text.Contains("model has crashed"))
                return OpenModelRunnerTerminated;

            if (text.Contains("model is loading")
                || text.Contains("is currently loading"))
                return OpenModelLoading;

            if (text.Contains("litellm.notfounderror")) return "model_not_found";
            if (text.Contains("litellm.authenticationerror")) return "authentication_error";
            if (text.Contains("litellm.apiconnectionerror")) return "llm_connection_error";
            if (text.Contains("litellm.timeout")) return "llm_timeout";
            if (text.Contains("litellm.serviceunavailableerror") || text.Contains("litellm.internalservererror")) return "server_error";
            return null;
        }

        private static string? ReadMachineErrorType(string body)
        {
            if (String.IsNullOrEmpty(body)) return null;
            try
            {
                ProviderErrorEnvelope? envelope = JsonSerializer.Deserialize<ProviderErrorEnvelope>(body);
                if (envelope == null) return null;
                if (!String.IsNullOrWhiteSpace(envelope.Error?.Type)) return envelope.Error!.Type;
                if (!String.IsNullOrWhiteSpace(envelope.Error?.Code)) return envelope.Error!.Code;
                if (!String.IsNullOrWhiteSpace(envelope.Type)) return envelope.Type;
                return envelope.Code;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        #endregion
    }
}
