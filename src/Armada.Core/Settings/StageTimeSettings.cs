namespace Armada.Core.Settings
{
    using System;
    using Armada.Core.Enums;
    using Armada.Core.Models;

    /// <summary>
    /// Server-wide stage time defaults. They apply when no pipeline stage, persona, captain or model endpoint sets a
    /// value. With no budget and no first-response timeout set anywhere, nothing is enforced.
    /// </summary>
    public class StageTimeSettings
    {
        #region Public-Members

        /// <summary>
        /// Default milliseconds a run may take before its first output, or null for no first-response timeout.
        /// Clamped to [1000, 3600000].
        /// </summary>
        public int? FirstResponseTimeoutMs
        {
            get => _FirstResponseTimeoutMs;
            set => _FirstResponseTimeoutMs = StageTimeLimits.ClampFirstResponseTimeoutMs(value);
        }

        /// <summary>
        /// Default minutes one captain may spend on a stage across its runs, or null for no budget. Clamped to [1, 1440].
        /// </summary>
        public int? StageBudgetMinutes
        {
            get => _StageBudgetMinutes;
            set => _StageBudgetMinutes = StageTimeLimits.ClampStageBudgetMinutes(value);
        }

        /// <summary>
        /// Default action when a budget or first-response timeout is exceeded. Default RerouteThenEscalate.
        /// </summary>
        public OverrunActionEnum OverrunAction { get; set; } = OverrunActionEnum.RerouteThenEscalate;

        /// <summary>
        /// Reroutes for time one mission may take before its tier floor is raised instead. Default 1; clamped to [0, 5].
        /// </summary>
        public int MaxReroutesPerStage
        {
            get => _MaxReroutesPerStage;
            set => _MaxReroutesPerStage = Math.Max(0, Math.Min(5, value));
        }

        /// <summary>
        /// First-response latencies kept per captain and per model endpoint for the first-response reads. Default 50;
        /// clamped to [5, 1000].
        /// </summary>
        public int FirstResponseObservationWindow
        {
            get => _FirstResponseObservationWindow;
            set => _FirstResponseObservationWindow = Math.Max(5, Math.Min(1000, value));
        }

        #endregion

        #region Public-Methods

        /// <summary>
        /// Copy runtime-tunable settings in place so live holders observe updated values on hot reload.
        /// </summary>
        /// <param name="source">Source settings, or null to restore defaults.</param>
        public void CopyFrom(StageTimeSettings? source)
        {
            StageTimeSettings resolved = source ?? new StageTimeSettings();
            FirstResponseTimeoutMs = resolved.FirstResponseTimeoutMs;
            StageBudgetMinutes = resolved.StageBudgetMinutes;
            OverrunAction = resolved.OverrunAction;
            MaxReroutesPerStage = resolved.MaxReroutesPerStage;
            FirstResponseObservationWindow = resolved.FirstResponseObservationWindow;
        }

        #endregion

        #region Private-Members

        private int? _FirstResponseTimeoutMs = null;
        private int? _StageBudgetMinutes = null;
        private int _MaxReroutesPerStage = 1;
        private int _FirstResponseObservationWindow = 50;

        #endregion
    }
}
