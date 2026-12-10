namespace Armada.Runtimes
{
    using System;
    using System.Collections.Generic;
    using PolyPrompt.Models;

    /// <summary>
    /// Builds the corrective turn the API runtime sends after the server refused a malformed tool call or
    /// stopped a repeating generation. The next request carries this user turn and a higher temperature
    /// instead of resending the same conversation unchanged.
    /// </summary>
    public static class MalformedCallCorrection
    {
        #region Public-Members

        /// <summary>Consecutive corrective turns before the provider error ends the run.</summary>
        public const int MaxRetries = 2;

        /// <summary>Most tool names listed in the corrective turn.</summary>
        public const int MaxListedTools = 40;

        /// <summary>Highest temperature a corrective turn raises the request to.</summary>
        public const double MaxRetryTemperature = 1.0;

        /// <summary>Temperature the increase starts from when the request sets none.</summary>
        public const double DefaultStartTemperature = 0.6;

        #endregion

        #region Public-Methods

        /// <summary>
        /// Whether a failed response is one a corrective turn can fix.
        /// </summary>
        /// <param name="response">Inference response.</param>
        /// <returns>True for an unsuccessful response that names a malformed tool call or a repetition stop.</returns>
        public static bool Applies(ToolChatStreamingResponse response)
        {
            if (response == null) throw new ArgumentNullException(nameof(response));
            if (response.Success) return false;
            return OpenModelErrorPatterns.IsMalformedOrDegenerateGeneration(response.StatusCode, response.Error);
        }

        /// <summary>
        /// The corrective user turn for a failed generation.
        /// </summary>
        /// <param name="error">Provider error text.</param>
        /// <param name="tools">Tools offered on the failed request.</param>
        /// <returns>Instruction the model can act on.</returns>
        public static string Message(string? error, IReadOnlyList<ToolDefinition> tools)
        {
            if (tools == null) throw new ArgumentNullException(nameof(tools));
            string detail = Summarize(error);
            if (OpenModelErrorPatterns.Match(null, error) == OpenModelErrorPatterns.DegenerateOutput)
            {
                return "Your last reply repeated the same text until the server stopped it (" + detail + "). Do not repeat "
                    + "yourself. Continue the task with a short reply or the next tool call.";
            }

            List<string> names = new List<string>();
            foreach (ToolDefinition tool in tools)
            {
                if (!String.IsNullOrWhiteSpace(tool.Name)) names.Add(tool.Name);
            }

            string listed;
            if (names.Count == 0) listed = "none, so reply in text";
            else if (names.Count <= MaxListedTools) listed = String.Join(", ", names);
            else listed = String.Join(", ", names.GetRange(0, MaxListedTools)) + " and " + (names.Count - MaxListedTools) + " more";

            return "The server could not parse your last tool call (" + detail + "). Call one tool at a time through the "
                + "tool-calling interface, using only these tool names: " + listed + ". The arguments must be one complete "
                + "JSON object with double-quoted keys that matches the tool's parameter schema, for example "
                + "{\"file_path\": \"src/app.cs\"}. Do not write tool calls as text.";
        }

        /// <summary>
        /// Temperature for a corrective attempt: 0.2 above the starting temperature per attempt, capped at
        /// <see cref="MaxRetryTemperature"/>. A starting temperature already above the cap is kept.
        /// </summary>
        /// <param name="current">Temperature the request set, or null.</param>
        /// <param name="attempt">Corrective attempt, starting at 1.</param>
        /// <returns>Temperature for the corrective request.</returns>
        public static double Temperature(double? current, int attempt)
        {
            if (attempt < 1) throw new ArgumentOutOfRangeException(nameof(attempt));
            double start = Math.Max(0.0, current ?? DefaultStartTemperature);
            double temperature = start > MaxRetryTemperature ? start : Math.Min(MaxRetryTemperature, start + 0.2 * attempt);
            return Math.Round(temperature, 2);
        }

        #endregion

        #region Private-Methods

        private static string Summarize(string? error)
        {
            if (String.IsNullOrWhiteSpace(error)) return "no detail";
            string flat = error!.Replace("\r", " ").Replace("\n", " ").Trim();
            return flat.Length > 200 ? flat.Substring(0, 200) + "..." : flat;
        }

        #endregion
    }
}
