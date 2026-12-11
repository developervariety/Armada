namespace Armada.Core.Enums
{
    using System.Text.Json.Serialization;

    /// <summary>
    /// Why an unfinished stage keeps its voyage open. Each stage has exactly one reason.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum VoyageBlockerReasonEnum
    {
        /// <summary>A captain is working the stage.</summary>
        Running,

        /// <summary>The stage waits for a free captain, a vessel slot, host capacity or provider usage.</summary>
        WaitingForCapacity,

        /// <summary>No captain could be assigned to the stage.</summary>
        NoEligibleCaptain,

        /// <summary>The stage waits for an earlier stage to finish.</summary>
        WaitingOnDependency,

        /// <summary>The operator dispatch hold is engaged, so no stage is assigned.</summary>
        DispatchHeld,

        /// <summary>The stage's vessel is held, so no stage on it is assigned.</summary>
        VesselHeld,

        /// <summary>The stage waits for its Checks at the reviewed commit.</summary>
        WaitingOnChecks,

        /// <summary>A Check failed at the stage's commit and was not resolved.</summary>
        ChecksFailed,

        /// <summary>The stage is held for an operator.</summary>
        HeldForOperator,

        /// <summary>The stage waits for a reviewer to approve or deny its work.</summary>
        HeldForReview,

        /// <summary>The stage produced work that waits to land.</summary>
        AwaitingLanding,

        /// <summary>The stage's work is being tested or merged.</summary>
        LandingInProgress,

        /// <summary>The stage's pull request waits to merge.</summary>
        AwaitingPullRequest,

        /// <summary>The stage's work could not land.</summary>
        LandingFailed,

        /// <summary>The stage failed.</summary>
        Failed,

        /// <summary>No rule explains the stage's state.</summary>
        Unknown,

        /// <summary>The running stage used its stage time budget and stays on its captain (warn only, a pin, or no higher tier).</summary>
        OverBudget
    }
}
