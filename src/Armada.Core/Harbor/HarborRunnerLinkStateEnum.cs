namespace Armada.Core.Harbor
{
    using System.Text.Json.Serialization;

    /// <summary>
    /// Link state of the Harbor runner that runs a mission's job, as the Admiral sees it now.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum HarborRunnerLinkStateEnum
    {
        /// <summary>The job is not a Harbor job this Admiral knows, so no link state applies.</summary>
        Unknown,

        /// <summary>The runner that owns the job has a current link to this Admiral.</summary>
        Linked,

        /// <summary>The runner that owns the job has no current link, so its job cannot report output.</summary>
        Unlinked
    }
}
