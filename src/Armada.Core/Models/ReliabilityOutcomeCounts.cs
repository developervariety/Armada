namespace Armada.Core.Models
{
    using System;
    using Armada.Core.Enums;

    /// <summary>
    /// Where a set of production missions ended. Each mission counts once: Landed when a landing fact exists,
    /// otherwise by its current status.
    /// </summary>
    public sealed class ReliabilityOutcomeCounts
    {
        #region Public-Members

        /// <summary>Missions whose work landed.</summary>
        public int Landed { get; set; } = 0;

        /// <summary>Missions Complete without a landing fact (report-only or no-change work).</summary>
        public int Complete { get; set; } = 0;

        /// <summary>Missions Failed or LandingFailed.</summary>
        public int Failed { get; set; } = 0;

        /// <summary>Missions Cancelled.</summary>
        public int Cancelled { get; set; } = 0;

        /// <summary>Missions not yet terminal, or whose status is unknown.</summary>
        public int Open { get; set; } = 0;

        #endregion

        #region Public-Methods

        /// <summary>
        /// Count one mission.
        /// </summary>
        /// <param name="status">Mission status, or null when unknown.</param>
        /// <param name="facts">The mission's facts, or null when none were recorded.</param>
        public void Add(MissionStatusEnum? status, ReliabilityMissionFacts? facts)
        {
            if (facts != null && facts.Landed > 0) { Landed++; return; }
            switch (status)
            {
                case MissionStatusEnum.Complete: Complete++; break;
                case MissionStatusEnum.Failed:
                case MissionStatusEnum.LandingFailed: Failed++; break;
                case MissionStatusEnum.Cancelled: Cancelled++; break;
                default: Open++; break;
            }
        }

        #endregion
    }
}
