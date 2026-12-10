namespace Armada.Core.Models
{
    using System;
    using Armada.Core.Enums;

    /// <summary>
    /// Why one unfinished stage of a voyage has not finished: a typed reason, since when, who must act, and the next
    /// action that clears it.
    /// </summary>
    public sealed class VoyageBlocker
    {
        #region Public-Members

        /// <summary>Mission of the stage.</summary>
        public string MissionId { get; set; } = String.Empty;

        /// <summary>Mission title.</summary>
        public string? Title { get; set; } = null;

        /// <summary>Persona of the stage, or null.</summary>
        public string? Persona { get; set; } = null;

        /// <summary>Stage order, or null when the mission came from no pipeline stage.</summary>
        public int? StageOrder { get; set; } = null;

        /// <summary>Mission status the blocker was read from.</summary>
        public MissionStatusEnum MissionStatus { get; set; } = MissionStatusEnum.Pending;

        /// <summary>Why the stage is not finished.</summary>
        public VoyageBlockerReasonEnum Reason { get; set; } = VoyageBlockerReasonEnum.Unknown;

        /// <summary>Best known time the blocker started, or null.</summary>
        public DateTime? SinceUtc { get; set; } = null;

        /// <summary>Who must act.</summary>
        public VoyageBlockerOwnerEnum Owner { get; set; } = VoyageBlockerOwnerEnum.Admiral;

        /// <summary>Identifier of the owner when it is a record (captain, mission or check), or null.</summary>
        public string? OwnerId { get; set; } = null;

        /// <summary>The next action that clears the blocker.</summary>
        public VoyageBlockerActionEnum NextAction { get; set; } = VoyageBlockerActionEnum.Wait;

        /// <summary>One sentence that says what the blocker is and what clears it.</summary>
        public string Detail { get; set; } = String.Empty;

        #endregion
    }
}
