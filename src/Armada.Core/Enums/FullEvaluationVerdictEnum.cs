namespace Armada.Core.Enums
{
    using System.Text.Json.Serialization;

    /// <summary>
    /// Count-based verdict of a Full Evaluate run.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum FullEvaluationVerdictEnum
    {
        /// <summary>
        /// Every probe passed and no graded battery task failed.
        /// </summary>
        Healthy,

        /// <summary>
        /// The model answered, but a probe or a graded battery task failed.
        /// </summary>
        Degraded,

        /// <summary>
        /// Every probe failed, so the battery run was skipped.
        /// </summary>
        Unreachable,

        /// <summary>
        /// The counts do not support a verdict: no battery task was graded, or the evaluation did not finish.
        /// </summary>
        Inconclusive
    }
}
