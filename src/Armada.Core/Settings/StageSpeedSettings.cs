namespace Armada.Core.Settings
{
    using System;
    using Armada.Core.Enums;

    /// <summary>
    /// How observed stage duration takes part in captain selection, and how many completed stages it is measured over.
    /// </summary>
    public class StageSpeedSettings
    {
        #region Public-Members

        /// <summary>
        /// How speed takes part in selection. Default TieBreak: speed decides only between captains that are equal on
        /// every other key.
        /// </summary>
        public StageSpeedStrategyEnum Strategy { get; set; } = StageSpeedStrategyEnum.TieBreak;

        /// <summary>
        /// Completed stages per captain and persona that the p50 and p95 durations are computed over. Default 50;
        /// clamped to [5, 1000].
        /// </summary>
        public int ObservationWindow
        {
            get => _ObservationWindow;
            set => _ObservationWindow = Math.Max(5, Math.Min(1000, value));
        }

        /// <summary>
        /// Completed stages a captain needs for a persona before its speed counts. Default 3; clamped to [1, 100].
        /// </summary>
        public int MinimumSamples
        {
            get => _MinimumSamples;
            set => _MinimumSamples = Math.Max(1, Math.Min(100, value));
        }

        #endregion

        #region Public-Methods

        /// <summary>
        /// Copy runtime-tunable settings in place so live holders observe updated values on hot reload.
        /// </summary>
        /// <param name="source">Source settings, or null to restore defaults.</param>
        public void CopyFrom(StageSpeedSettings? source)
        {
            StageSpeedSettings resolved = source ?? new StageSpeedSettings();
            Strategy = resolved.Strategy;
            ObservationWindow = resolved.ObservationWindow;
            MinimumSamples = resolved.MinimumSamples;
        }

        #endregion

        #region Private-Members

        private int _ObservationWindow = 50;
        private int _MinimumSamples = 3;

        #endregion
    }
}
