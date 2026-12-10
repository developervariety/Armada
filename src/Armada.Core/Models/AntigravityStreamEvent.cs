namespace Armada.Core.Models
{
    using System;
    using System.Collections.Generic;
    using System.Text.Json;
    using System.Text.Json.Serialization;

    /// <summary>
    /// One line of <c>agy --output-format stream-json --print</c> output: an <c>init</c>, <c>step_update</c> or
    /// <c>result</c> event.
    /// </summary>
    public class AntigravityStreamEvent
    {
        #region Public-Members

        /// <summary>
        /// Event name of the session start.
        /// </summary>
        public const string EventInit = "init";

        /// <summary>
        /// Event name of a step update.
        /// </summary>
        public const string EventStepUpdate = "step_update";

        /// <summary>
        /// Event name of the terminal result.
        /// </summary>
        public const string EventResult = "result";

        /// <summary>
        /// Every event name the Antigravity stream-json output uses.
        /// </summary>
        public static readonly IReadOnlyCollection<string> KnownEvents = new HashSet<string>(StringComparer.Ordinal)
        {
            EventInit, EventStepUpdate, EventResult
        };

        /// <summary>
        /// Event name.
        /// </summary>
        [JsonPropertyName("event")]
        public string? Event { get; set; } = null;

        /// <summary>
        /// Step update payload of a <see cref="EventStepUpdate"/> event.
        /// </summary>
        [JsonPropertyName("step_update")]
        public AntigravityStepUpdate? StepUpdate { get; set; } = null;

        /// <summary>
        /// Result payload of a <see cref="EventResult"/> event.
        /// </summary>
        [JsonPropertyName("result")]
        public AntigravityResult? Result { get; set; } = null;

        /// <summary>
        /// The reply text a step update adds, or null when the event is not an agent reply fragment.
        /// </summary>
        [JsonIgnore]
        public string? ReplyTextDelta
        {
            get
            {
                if (!String.Equals(Event, EventStepUpdate, StringComparison.Ordinal) || StepUpdate == null) return null;
                if (!String.Equals(StepUpdate.StepType, AntigravityStepUpdate.StepTypeAgentResponse, StringComparison.Ordinal)) return null;
                return String.IsNullOrEmpty(StepUpdate.TextDelta) ? null : StepUpdate.TextDelta;
            }
        }

        /// <summary>
        /// The result of a <see cref="EventResult"/> event, or null.
        /// </summary>
        [JsonIgnore]
        public AntigravityResult? TerminalResult => String.Equals(Event, EventResult, StringComparison.Ordinal) ? Result : null;

        #endregion

        #region Public-Methods

        /// <summary>
        /// Read one output line as an Antigravity event. A line that is not a JSON object with a known event name is not
        /// an event.
        /// </summary>
        /// <param name="line">The output line.</param>
        /// <param name="value">The event, or null.</param>
        /// <returns>True when the line is an Antigravity event.</returns>
        public static bool TryParse(string? line, out AntigravityStreamEvent? value)
        {
            value = null;
            if (String.IsNullOrWhiteSpace(line)) return false;
            string trimmed = line.Trim();
            if (!trimmed.StartsWith("{", StringComparison.Ordinal)) return false;

            AntigravityStreamEvent? parsed;
            try
            {
                parsed = JsonSerializer.Deserialize<AntigravityStreamEvent>(trimmed);
            }
            catch (JsonException)
            {
                return false;
            }

            if (parsed?.Event == null || !KnownEvents.Contains(parsed.Event)) return false;
            value = parsed;
            return true;
        }

        #endregion
    }
}
