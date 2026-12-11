namespace Armada.Core.Enums
{
    using System.Text.Json.Serialization;

    /// <summary>
    /// What the admiral does about one stage time overrun.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum StageOverrunDecisionEnum
    {
        /// <summary>Nothing: no limit is crossed.</summary>
        None,

        /// <summary>Record the overrun; the run continues.</summary>
        WarnOnly,

        /// <summary>Stop the run and give the stage to another eligible captain with a fresh budget.</summary>
        Reroute,

        /// <summary>Stop the run and raise the stage's tier floor one step, so Smart Routing places it higher.</summary>
        Escalate,

        /// <summary>Stop the run and fail the stage.</summary>
        Fail,

        /// <summary>
        /// The overrun asks for a reroute, but the mission may not be rerouted (a strict pin, a requested captain,
        /// evaluation work, Harbor-bound work, or no higher tier to escalate to): it is recorded and the run continues.
        /// </summary>
        ReportOnly
    }
}
