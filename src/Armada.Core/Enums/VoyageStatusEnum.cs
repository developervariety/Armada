namespace Armada.Core.Enums
{
    using System.Runtime.Serialization;
    using System.Text.Json.Serialization;

    /// <summary>
    /// Status of a voyage.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum VoyageStatusEnum
    {
        /// <summary>
        /// Voyage created and every mission persisted; missions are admitted for assignment.
        /// </summary>
        [EnumMember(Value = "Open")]
        Open,

        /// <summary>
        /// Voyage has active missions in progress.
        /// </summary>
        [EnumMember(Value = "InProgress")]
        InProgress,

        /// <summary>
        /// All missions in the voyage are complete.
        /// </summary>
        [EnumMember(Value = "Complete")]
        Complete,

        /// <summary>
        /// Voyage reached a terminal state with one or more failed missions.
        /// </summary>
        [EnumMember(Value = "Failed")]
        Failed,

        /// <summary>
        /// Voyage was cancelled.
        /// </summary>
        [EnumMember(Value = "Cancelled")]
        Cancelled,

        /// <summary>
        /// Voyage row written while its missions are still being created. No mission of a Building voyage is
        /// admitted for assignment; the dispatch moves the voyage to Open after every mission exists.
        /// </summary>
        [EnumMember(Value = "Building")]
        Building
    }
}
