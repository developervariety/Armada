namespace Armada.Core.Enums
{
    using System.Text.Json.Serialization;

    /// <summary>
    /// Kind of a typed mission note. A note carries orchestration text for the captain's brief in its own row, so the
    /// mission description keeps the operator's text.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum MissionNoteKindEnum
    {
        /// <summary>
        /// Rework instructions from a denied review. One note per mission; a later denial replaces it.
        /// </summary>
        ReviewFeedback,

        /// <summary>
        /// Guidance from a conditional approval of the previous pipeline stage. One note per mission.
        /// </summary>
        ReviewerGuidance,

        /// <summary>
        /// An orchestrator note from a stage handoff check, keyed by the check that wrote it. The first note of a key
        /// is kept; a repeated handoff does not add it again.
        /// </summary>
        OrchestratorNote,

        /// <summary>
        /// The finding of a blocked verifier that a Worker rework stage must resolve, with any operator guidance.
        /// </summary>
        BlockedVerifierFinding
    }
}
