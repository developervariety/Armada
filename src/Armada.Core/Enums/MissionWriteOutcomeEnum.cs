namespace Armada.Core.Enums
{
    using System.Runtime.Serialization;
    using System.Text.Json.Serialization;

    /// <summary>
    /// Result of a checked mission save.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum MissionWriteOutcomeEnum
    {
        /// <summary>The row still matched the loaded copy and was written.</summary>
        [EnumMember(Value = "Written")]
        Written,

        /// <summary>Another writer changed the row after it was read; nothing was written.</summary>
        [EnumMember(Value = "StaleWrite")]
        StaleWrite,

        /// <summary>The row no longer exists; nothing was written.</summary>
        [EnumMember(Value = "NotFound")]
        NotFound
    }
}
