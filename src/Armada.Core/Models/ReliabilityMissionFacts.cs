namespace Armada.Core.Models
{
    using System;
    using Armada.Core.Enums;

    /// <summary>
    /// Count of each durable attempt fact recorded for one production mission.
    /// </summary>
    public sealed class ReliabilityMissionFacts
    {
        #region Public-Members

        /// <summary>Mission identifier.</summary>
        public string MissionId { get; set; } = String.Empty;

        /// <summary>Automatic re-runs without operator action (repairs).</summary>
        public int Retried { get; set; } = 0;

        /// <summary>Restarts of a terminal mission by an operator or client (escalations to a person).</summary>
        public int Restarted { get; set; } = 0;

        /// <summary>Reviewer denials of the mission's work.</summary>
        public int ReviewDenied { get; set; } = 0;

        /// <summary>Times the mission reached Failed or LandingFailed.</summary>
        public int Failed { get; set; } = 0;

        /// <summary>Times the mission's work landed.</summary>
        public int Landed { get; set; } = 0;

        #endregion

        #region Public-Methods

        /// <summary>
        /// Count one fact of the given type.
        /// </summary>
        /// <param name="factType">Fact type.</param>
        public void Add(MissionAttemptFactTypeEnum factType)
        {
            switch (factType)
            {
                case MissionAttemptFactTypeEnum.Retried: Retried++; break;
                case MissionAttemptFactTypeEnum.Restarted: Restarted++; break;
                case MissionAttemptFactTypeEnum.ReviewDenied: ReviewDenied++; break;
                case MissionAttemptFactTypeEnum.Failed: Failed++; break;
                case MissionAttemptFactTypeEnum.Landed: Landed++; break;
                default: break;
            }
        }

        #endregion
    }
}
