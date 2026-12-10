namespace Armada.Core.Models
{
    using System.Text.Json.Serialization;

    /// <summary>
    /// One <c>step_update</c> payload of the Antigravity CLI stream-json output.
    /// </summary>
    public class AntigravityStepUpdate
    {
        #region Public-Members

        /// <summary>
        /// Step type of the user's prompt.
        /// </summary>
        public const string StepTypeUserInput = "user_input";

        /// <summary>
        /// Step type of the agent's reply.
        /// </summary>
        public const string StepTypeAgentResponse = "agent_response";

        /// <summary>
        /// Conversation identifier.
        /// </summary>
        [JsonPropertyName("conversation_id")]
        public string? ConversationId { get; set; } = null;

        /// <summary>
        /// Index of the step in the conversation.
        /// </summary>
        [JsonPropertyName("step_index")]
        public int? StepIndex { get; set; } = null;

        /// <summary>
        /// Step state, for example ACTIVE or DONE.
        /// </summary>
        [JsonPropertyName("state")]
        public string? State { get; set; } = null;

        /// <summary>
        /// Step type, for example <see cref="StepTypeAgentResponse"/>.
        /// </summary>
        [JsonPropertyName("step_type")]
        public string? StepType { get; set; } = null;

        /// <summary>
        /// Text appended to the step since the previous update.
        /// </summary>
        [JsonPropertyName("text_delta")]
        public string? TextDelta { get; set; } = null;

        /// <summary>
        /// Token counts of the step, when reported.
        /// </summary>
        [JsonPropertyName("usage")]
        public AntigravityUsage? Usage { get; set; } = null;

        #endregion
    }
}
