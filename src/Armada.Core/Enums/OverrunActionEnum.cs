namespace Armada.Core.Enums
{
    using System.Text.Json.Serialization;

    /// <summary>
    /// What the admiral does when a stage runs past its time budget on one captain, or when its captain misses the
    /// first-response timeout. A budget overrun is not a stall: the stall rule is evaluated separately and unchanged.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum OverrunActionEnum
    {
        /// <summary>
        /// Stop the run and give the stage to another eligible captain with a fresh budget; when the stage has already
        /// been rerouted for time, raise its tier floor one step instead. A mission that cannot be rerouted (a strict
        /// captain pin, a requested captain, or evaluation work) is reported and left running.
        /// </summary>
        RerouteThenEscalate,

        /// <summary>Record the overrun and leave the run alone.</summary>
        WarnOnly,

        /// <summary>Stop the run and fail the stage with the overrun as its reason.</summary>
        Fail
    }
}
