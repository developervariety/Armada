namespace Armada.Core.Enums
{
    using System.Text.Json.Serialization;

    /// <summary>
    /// Lifecycle of a Full Evaluate run.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum FullEvaluationStatusEnum
    {
        /// <summary>
        /// Probes or the battery run are still running.
        /// </summary>
        Running,

        /// <summary>
        /// The probes ran and the battery run ended or was skipped.
        /// </summary>
        Completed,

        /// <summary>
        /// The evaluation stopped on an error; the error is on the evaluation.
        /// </summary>
        Failed,

        /// <summary>
        /// The Admiral stopped while the evaluation was running.
        /// </summary>
        Interrupted
    }
}
