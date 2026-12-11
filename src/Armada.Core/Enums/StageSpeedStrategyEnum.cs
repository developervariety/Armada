namespace Armada.Core.Enums
{
    using System.Text.Json.Serialization;

    /// <summary>
    /// How observed stage speed takes part in captain selection. Speed only orders captains that eligibility (persona
    /// lock, tier floor, pins, requested captains, persona model lists) already admitted; it never removes one.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum StageSpeedStrategyEnum
    {
        /// <summary>
        /// Speed is the last tie-break between captains of one tier that are equal on every other ranking key, and it
        /// applies only when each of those captains has enough completed stages of the persona.
        /// </summary>
        TieBreak,

        /// <summary>
        /// Within the lowest admitted tier, a captain with a lower observed stage duration for the persona ranks first;
        /// captains without enough completed stages follow in their usual order.
        /// </summary>
        Fastest,

        /// <summary>Speed takes no part in selection.</summary>
        Off
    }
}
