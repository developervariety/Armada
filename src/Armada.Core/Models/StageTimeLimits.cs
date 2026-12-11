namespace Armada.Core.Models
{
    using System;

    /// <summary>
    /// Bounds of the stage time fields. A value outside a bound is clamped to it; null means "inherit".
    /// </summary>
    public static class StageTimeLimits
    {
        #region Public-Members

        /// <summary>Smallest first-response timeout, in milliseconds.</summary>
        public const int MinimumFirstResponseTimeoutMs = 1000;

        /// <summary>Largest first-response timeout, in milliseconds (one hour).</summary>
        public const int MaximumFirstResponseTimeoutMs = 3600000;

        /// <summary>Smallest stage budget, in minutes.</summary>
        public const int MinimumStageBudgetMinutes = 1;

        /// <summary>Largest stage budget, in minutes (one day).</summary>
        public const int MaximumStageBudgetMinutes = 1440;

        #endregion

        #region Public-Methods

        /// <summary>Clamp a first-response timeout, keeping null.</summary>
        /// <param name="value">Requested value.</param>
        /// <returns>The clamped value, or null.</returns>
        public static int? ClampFirstResponseTimeoutMs(int? value)
        {
            if (!value.HasValue) return null;
            return Math.Max(MinimumFirstResponseTimeoutMs, Math.Min(MaximumFirstResponseTimeoutMs, value.Value));
        }

        /// <summary>Clamp a stage budget, keeping null.</summary>
        /// <param name="value">Requested value.</param>
        /// <returns>The clamped value, or null.</returns>
        public static int? ClampStageBudgetMinutes(int? value)
        {
            if (!value.HasValue) return null;
            return Math.Max(MinimumStageBudgetMinutes, Math.Min(MaximumStageBudgetMinutes, value.Value));
        }

        #endregion
    }
}
