namespace Armada.Runtimes
{
    using System;
    using System.Collections.Generic;
    using System.Text;
    using System.Text.Json;

    /// <summary>
    /// The submit-only turns the API runtime sends after a model finishes without a valid typed submission. Each turn
    /// offers only the Armada submit tools and asks the model to submit the stage output it just produced. At most
    /// <see cref="MaxTurns"/> turns run; a refused submission's errors go into the next turn. A submit turn never
    /// changes the run's exit code or its final message: the printed output stays the fallback.
    /// </summary>
    public static class NativeSubmitTurn
    {
        #region Public-Members

        /// <summary>Most submit-only turns after the model finishes.</summary>
        public const int MaxTurns = 2;

        /// <summary>The Armada MCP submit tools.</summary>
        public static IReadOnlyCollection<string> ToolNames => _ToolNames;

        #endregion

        #region Private-Members

        private static readonly HashSet<string> _ToolNames = new HashSet<string>(StringComparer.Ordinal)
        {
            "armada_submit_plan",
            "armada_submit_verdict",
            "armada_submit_result"
        };

        private static readonly JsonSerializerOptions _JsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        };

        #endregion

        #region Public-Methods

        /// <summary>
        /// Whether a tool is one of the Armada submit tools.
        /// </summary>
        /// <param name="name">Tool name.</param>
        /// <returns>True for a submit tool.</returns>
        public static bool IsSubmitTool(string? name)
        {
            return name != null && _ToolNames.Contains(name);
        }

        /// <summary>
        /// The user turn that asks for the submission.
        /// </summary>
        /// <param name="offered">Submit tools offered in this turn.</param>
        /// <param name="feedback">Errors from the previous refused submission, or null.</param>
        /// <returns>The turn text.</returns>
        public static string Prompt(IReadOnlyList<string> offered, string? feedback)
        {
            if (offered == null) throw new ArgumentNullException(nameof(offered));
            StringBuilder sb = new StringBuilder();
            if (String.IsNullOrWhiteSpace(feedback))
                sb.Append("Your work is finished. Submit your final stage output now with the submit tool for your persona (");
            else
                sb.Append("Armada refused your submission:\n").Append(feedback!.Trim())
                    .Append("\nFix only the format and submit again with the submit tool for your persona (");
            sb.Append(String.Join(", ", offered));
            sb.Append("). Submit the same plan, verdict or report you already wrote; do not change its content or start new work. Call only the submit tool.");
            return sb.ToString();
        }

        /// <summary>
        /// Whether a submit tool's answer says the submission was stored and valid.
        /// </summary>
        /// <param name="resultText">The tool result text.</param>
        /// <returns>True when the answer reports a valid submission.</returns>
        public static bool ReadAccepted(string? resultText)
        {
            SubmitAnswer? answer = Read(resultText);
            return answer != null && answer.Valid == true;
        }

        /// <summary>
        /// The feedback a refused or invalid submission gives the next turn.
        /// </summary>
        /// <param name="resultText">The tool result text.</param>
        /// <returns>The errors or refusal message, or the raw text when it does not parse.</returns>
        public static string Feedback(string? resultText)
        {
            SubmitAnswer? answer = Read(resultText);
            if (answer == null) return (resultText ?? String.Empty).Trim();
            List<string> lines = new List<string>();
            if (!String.IsNullOrWhiteSpace(answer.Error)) lines.Add(answer.Error!.Trim());
            if (answer.Errors != null)
            {
                foreach (string error in answer.Errors)
                {
                    if (!String.IsNullOrWhiteSpace(error)) lines.Add("- " + error.Trim());
                }
            }

            return lines.Count == 0 ? (resultText ?? String.Empty).Trim() : String.Join("\n", lines);
        }

        #endregion

        #region Private-Methods

        private static SubmitAnswer? Read(string? resultText)
        {
            if (String.IsNullOrWhiteSpace(resultText)) return null;
            try
            {
                return JsonSerializer.Deserialize<SubmitAnswer>(resultText!, _JsonOptions);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        #endregion

        #region Private-Classes

        private sealed class SubmitAnswer
        {
            public bool? Valid { get; set; } = null;

            public List<string>? Errors { get; set; } = null;

            public string? Error { get; set; } = null;
        }

        #endregion
    }
}
