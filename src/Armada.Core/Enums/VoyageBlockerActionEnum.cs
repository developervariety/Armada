namespace Armada.Core.Enums
{
    using System.Text.Json.Serialization;

    /// <summary>
    /// The next action that clears a voyage blocker. Each value names an existing operation.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum VoyageBlockerActionEnum
    {
        /// <summary>Nothing to do: the blocker clears by itself.</summary>
        Wait,

        /// <summary>Clear or fail the operator hold after checking the dock and the gate log (<c>armada_review_hold</c>).</summary>
        ReviewHold,

        /// <summary>Approve or deny the stage's review.</summary>
        ReviewWork,

        /// <summary>Resolve the failed Check measured at the stage's commit (<c>resolve_check</c>).</summary>
        ResolveCheck,

        /// <summary>Retry landing the stage's work (<c>armada_retry_landing</c>).</summary>
        RetryLanding,

        /// <summary>Restart the failed stage (<c>armada_restart_mission</c>).</summary>
        RestartStage,

        /// <summary>Release the operator dispatch hold (<c>armada_dispatch_hold</c>).</summary>
        ReleaseDispatchHold,

        /// <summary>Release the vessel hold (<c>armada_vessel_hold</c>).</summary>
        ReleaseVesselHold,

        /// <summary>Add or free a captain that may take the stage's persona.</summary>
        ProvideCaptain,

        /// <summary>Look at the stage this one depends on.</summary>
        InspectDependency
    }
}
