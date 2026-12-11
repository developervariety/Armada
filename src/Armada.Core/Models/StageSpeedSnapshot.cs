namespace Armada.Core.Models
{
    using System;
    using System.Collections.Generic;
    using Armada.Core.Enums;

    /// <summary>
    /// The stage speed of each captain for one persona, as routing reads it. Only entries with enough samples are
    /// present. Speed only orders captains; it never removes one from the choice.
    /// </summary>
    public sealed class StageSpeedSnapshot
    {
        #region Public-Members

        /// <summary>
        /// Routing strategy.
        /// </summary>
        public StageSpeedStrategyEnum Strategy { get; set; } = StageSpeedStrategyEnum.TieBreak;

        /// <summary>
        /// Persona the figures describe.
        /// </summary>
        public string? Persona { get; set; } = null;

        /// <summary>
        /// Median completed stage duration in milliseconds, keyed by captain identifier.
        /// </summary>
        public Dictionary<string, long> P50ByCaptain { get; set; } = new Dictionary<string, long>(StringComparer.Ordinal);

        /// <summary>
        /// Whether speed can change any choice.
        /// </summary>
        public bool IsActive => Strategy != StageSpeedStrategyEnum.Off && P50ByCaptain.Count > 0;

        #endregion

        #region Public-Methods

        /// <summary>
        /// Read a captain's median duration.
        /// </summary>
        /// <param name="captainId">Captain identifier.</param>
        /// <param name="p50Ms">Median in milliseconds.</param>
        /// <returns>True when the captain has enough samples.</returns>
        public bool TryGetP50(string? captainId, out long p50Ms)
        {
            p50Ms = 0;
            if (String.IsNullOrEmpty(captainId)) return false;
            return P50ByCaptain.TryGetValue(captainId, out p50Ms);
        }

        #endregion
    }
}
