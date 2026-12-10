namespace Armada.Core.Services
{
    using System;

    /// <summary>
    /// Raised when a checked mission save is refused twice because another writer changed the
    /// mission row between the read and the write each time.
    /// </summary>
    public class MissionStaleWriteException : InvalidOperationException
    {
        #region Public-Members

        /// <summary>
        /// Machine-readable code every surface reports for this refusal.
        /// </summary>
        public const string ReasonCode = "mission_stale_write";

        /// <summary>
        /// The refusal code.
        /// </summary>
        public string Code => ReasonCode;

        /// <summary>
        /// Mission whose save was refused.
        /// </summary>
        public string MissionId { get; }

        #endregion

        #region Constructors-and-Factories

        /// <summary>
        /// Instantiate.
        /// </summary>
        /// <param name="missionId">Mission whose save was refused.</param>
        public MissionStaleWriteException(string missionId)
            : base(ReasonCode + ": mission " + missionId + " changed while it was being saved, again after one retry; reload it and try again.")
        {
            MissionId = missionId ?? "";
        }

        #endregion
    }
}
