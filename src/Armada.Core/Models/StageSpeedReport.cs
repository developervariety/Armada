namespace Armada.Core.Models
{
    using System;
    using System.Collections.Generic;
    using Armada.Core.Enums;

    /// <summary>
    /// Stage speed figures per captain and persona, read from completed production attempts.
    /// </summary>
    public class StageSpeedReport
    {
        #region Public-Members

        /// <summary>
        /// Routing strategy in effect.
        /// </summary>
        public StageSpeedStrategyEnum Strategy { get; set; } = StageSpeedStrategyEnum.TieBreak;

        /// <summary>
        /// Most completed attempts kept per captain and persona.
        /// </summary>
        public int ObservationWindow { get; set; } = 50;

        /// <summary>
        /// Fewest completed attempts an entry needs before routing uses it.
        /// </summary>
        public int MinimumSamples { get; set; } = 3;

        /// <summary>
        /// When the figures were read.
        /// </summary>
        public DateTime GeneratedUtc { get; set; } = DateTime.UtcNow;

        /// <summary>
        /// Ended attempts left out because their mission is evaluation work.
        /// </summary>
        public int ExcludedEvaluationAttempts { get; set; } = 0;

        /// <summary>
        /// Ended attempts left out because their mission no longer exists.
        /// </summary>
        public int ExcludedOrphanAttempts { get; set; } = 0;

        /// <summary>
        /// Whether the read stopped at its row limit.
        /// </summary>
        public bool Truncated { get; set; } = false;

        /// <summary>
        /// Entries, one per captain and persona.
        /// </summary>
        public List<StageSpeedEntry> Entries { get; set; } = new List<StageSpeedEntry>();

        #endregion
    }
}
