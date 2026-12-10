namespace Armada.Runtimes
{
    using System;

    /// <summary>
    /// Names the open-model serving failures the API runtime can recover from in the run: a tool call the
    /// server could not parse, a generation the server stopped for repetition, and a model that was still
    /// loading or a proxy that timed out before the first byte.
    /// </summary>
    public static class OpenModelErrorPatterns
    {
        #region Public-Members

        /// <summary>The server could not parse the tool call the model wrote.</summary>
        public const string ToolCallParseError = "tool_call_parse_error";

        /// <summary>The server stopped a generation that repeated itself.</summary>
        public const string DegenerateOutput = "degenerate_output";

        /// <summary>The model was still loading when the request arrived.</summary>
        public const string ModelLoading = "model_loading";

        /// <summary>A proxy or gateway timed out before the model sent its first byte.</summary>
        public const string ProxyTimeout = "proxy_timeout";

        #endregion

        #region Public-Methods

        /// <summary>
        /// Name the recoverable failure class an error body shows, or null when it shows none.
        /// </summary>
        /// <param name="httpStatusCode">HTTP status the provider returned, when known.</param>
        /// <param name="message">Provider error text.</param>
        /// <returns>One of the class constants, or null.</returns>
        public static string? Match(int? httpStatusCode, string? message)
        {
            string text = (message ?? String.Empty).ToLowerInvariant();

            if (text.Contains("error parsing tool call")
                || text.Contains("failed to parse tool call")
                || text.Contains("could not parse tool call")
                || text.Contains("malformed tool call"))
                return ToolCallParseError;

            if (text.Contains("token repeat limit")
                || text.Contains("repeated token limit")
                || text.Contains("repetition limit reached"))
                return DegenerateOutput;

            if (text.Contains("loading model")
                || text.Contains("model is loading")
                || text.Contains("is currently loading")
                || text.Contains("is still loading")
                || text.Contains("waiting for llama runner to start")
                || text.Contains("model is not ready")
                || text.Contains("model not ready")
                || text.Contains("model is not yet loaded"))
                return ModelLoading;

            if (httpStatusCode == 504
                || text.Contains("gateway time-out")
                || text.Contains("gateway timeout")
                || text.Contains("upstream request timeout")
                || text.Contains("upstream timed out")
                || text.Contains("time to first byte"))
                return ProxyTimeout;

            return null;
        }

        /// <summary>
        /// Whether a failed response is a malformed tool call or a repetition stop, which a corrective turn can fix.
        /// Only a 400 or a 5xx status (or no status) qualifies; an authentication or rate-limit failure never does.
        /// </summary>
        /// <param name="httpStatusCode">HTTP status the provider returned, when known.</param>
        /// <param name="body">Provider error text.</param>
        /// <returns>True when a corrective turn applies.</returns>
        public static bool IsMalformedOrDegenerateGeneration(int? httpStatusCode, string? body)
        {
            if (httpStatusCode.HasValue && httpStatusCode.Value != 400 && (httpStatusCode.Value < 500 || httpStatusCode.Value > 599)) return false;
            if (String.IsNullOrWhiteSpace(body)) return false;
            string? type = Match(httpStatusCode, body);
            if (type == ToolCallParseError || type == DegenerateOutput) return true;
            string text = body!.ToLowerInvariant();
            bool namesToolCall = text.Contains("tool call") || text.Contains("tool_call") || text.Contains("function call") || text.Contains("arguments");
            bool namesJsonFailure = text.Contains("unexpected end of json")
                || text.Contains("invalid character")
                || text.Contains("cannot unmarshal")
                || text.Contains("failed to parse json")
                || text.Contains("invalid json");
            return namesToolCall && namesJsonFailure;
        }

        /// <summary>
        /// Whether a failed response is a cold model load or a first-byte proxy timeout, which the same request
        /// sent again after a short wait can pass.
        /// </summary>
        /// <param name="httpStatusCode">HTTP status the provider returned, when known.</param>
        /// <param name="body">Provider error text.</param>
        /// <returns>True when the failure is a cold load or a first-byte timeout.</returns>
        public static bool IsColdLoad(int? httpStatusCode, string? body)
        {
            if (httpStatusCode.HasValue && httpStatusCode.Value != 503 && httpStatusCode.Value != 504 && httpStatusCode.Value != 500 && httpStatusCode.Value != 502)
                return false;
            string? type = Match(httpStatusCode, body);
            return type == ModelLoading || type == ProxyTimeout;
        }

        #endregion
    }
}
