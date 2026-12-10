namespace Armada.Core.Enums
{
    using System.Runtime.Serialization;
    using System.Text.Json.Serialization;

    /// <summary>
    /// Assignment pipeline state for a mission.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum MissionAssignmentStateEnum
    {
        /// <summary>
        /// Mission is waiting to enter assignment evaluation.
        /// </summary>
        [EnumMember(Value = "Pending")]
        Pending,

        /// <summary>
        /// Mission is waiting for a dependency to complete.
        /// </summary>
        [EnumMember(Value = "WaitingForDependency")]
        WaitingForDependency,

        /// <summary>
        /// Mission is waiting for its vessel mutex to become available.
        /// </summary>
        [EnumMember(Value = "WaitingForVesselMutex")]
        WaitingForVesselMutex,

        /// <summary>
        /// Mission is waiting for an eligible idle captain.
        /// </summary>
        [EnumMember(Value = "WaitingForIdleCaptain")]
        WaitingForIdleCaptain,

        /// <summary>
        /// Mission is waiting for host/container resource capacity to return
        /// (memory or active captain/build pressure) before it may be launched.
        /// </summary>
        [EnumMember(Value = "WaitingForResourcePressure")]
        WaitingForResourcePressure,

        /// <summary>
        /// Mission assignment is provisioning required resources.
        /// </summary>
        [EnumMember(Value = "Provisioning")]
        Provisioning,

        /// <summary>
        /// Mission has been assigned through the assignment pipeline.
        /// </summary>
        [EnumMember(Value = "Assigned")]
        Assigned,

        /// <summary>
        /// Mission assignment failed.
        /// </summary>
        [EnumMember(Value = "Failed")]
        Failed,

        /// <summary>Mission is waiting for account allowance or reserved provider capacity.</summary>
        [EnumMember(Value = "WaitingForProviderUsage")]
        WaitingForProviderUsage,

        /// <summary>
        /// Dock provisioning failed and the mission waits out a growing backoff before the next attempt.
        /// Repeated failures with the same cause end in a terminal mission failure.
        /// </summary>
        [EnumMember(Value = "LaunchFailing")]
        LaunchFailing
    }
}
