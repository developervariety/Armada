namespace Armada.Core.Enums
{
    using System.Text.Json.Serialization;

    /// <summary>
    /// Who must act for a voyage blocker to clear.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum VoyageBlockerOwnerEnum
    {
        /// <summary>The captain working the stage.</summary>
        Captain,

        /// <summary>The Admiral: scheduling, assignment or landing passes clear it without a person.</summary>
        Admiral,

        /// <summary>An operator must act.</summary>
        Operator,

        /// <summary>A reviewer must approve or deny.</summary>
        Reviewer,

        /// <summary>The Checks of the stage must finish or be resolved.</summary>
        Checks,

        /// <summary>The merge queue is testing or merging the work.</summary>
        MergeQueue,

        /// <summary>Another stage must finish first.</summary>
        Dependency
    }
}
