namespace Armada.Core.Enums
{
    using System.Runtime.Serialization;
    using System.Text.Json.Serialization;

    /// <summary>
    /// State of a durable mission launch intent.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum MissionLaunchIntentStateEnum
    {
        /// <summary>Written before the agent process is spawned; the process is not yet recorded on the mission.</summary>
        [EnumMember(Value = "Recorded")]
        Recorded,

        /// <summary>The process started and its identifier is recorded on the mission.</summary>
        [EnumMember(Value = "Started")]
        Started,

        /// <summary>The launch failed before a process was recorded.</summary>
        [EnumMember(Value = "Failed")]
        Failed,

        /// <summary>Found open after an admiral restart and closed by startup recovery.</summary>
        [EnumMember(Value = "Recovered")]
        Recovered
    }
}
