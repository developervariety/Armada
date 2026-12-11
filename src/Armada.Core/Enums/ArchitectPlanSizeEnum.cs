namespace Armada.Core.Enums
{
    using System.Text.Json.Serialization;

    /// <summary>
    /// The size class the pre-Architect probe assigns to a planning request. It selects the slice cap the Architect
    /// is asked to stay within.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum ArchitectPlanSizeEnum
    {
        /// <summary>A change that fits one slice.</summary>
        Small,

        /// <summary>A change that fits a few slices.</summary>
        Medium,

        /// <summary>A change large enough for several parallel slices.</summary>
        Large
    }
}
