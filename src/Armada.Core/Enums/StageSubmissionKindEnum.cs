namespace Armada.Core.Enums
{
    using System.Runtime.Serialization;
    using System.Text.Json.Serialization;

    /// <summary>
    /// Which typed stage output a captain submitted through a submit tool.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum StageSubmissionKindEnum
    {
        /// <summary>
        /// An Architect plan, submitted with armada_submit_plan.
        /// </summary>
        [EnumMember(Value = "Plan")]
        Plan,

        /// <summary>
        /// A Judge verdict and review, submitted with armada_submit_verdict.
        /// </summary>
        [EnumMember(Value = "Verdict")]
        Verdict,

        /// <summary>
        /// Any other stage's result report, submitted with armada_submit_result.
        /// </summary>
        [EnumMember(Value = "Result")]
        Result
    }
}
