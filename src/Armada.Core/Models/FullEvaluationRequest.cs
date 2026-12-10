namespace Armada.Core.Models
{
    using System;
    using System.Collections.Generic;

    /// <summary>
    /// Request to start a Full Evaluate run: quick probes of one captain's model, then one battery run.
    /// </summary>
    public class FullEvaluationRequest
    {
        #region Public-Members

        /// <summary>
        /// Minimum number of probes.
        /// </summary>
        public const int MinimumProbes = 1;

        /// <summary>
        /// Maximum number of probes.
        /// </summary>
        public const int MaximumProbes = 5;

        /// <summary>
        /// Captain under evaluation (cpt_ prefix).
        /// </summary>
        public string? CaptainId { get; set; } = null;

        /// <summary>
        /// Battery pack the battery run uses.
        /// </summary>
        public string? PackId { get; set; } = null;

        /// <summary>
        /// Number of quick probes, clamped to 1 through 5. Default 1.
        /// </summary>
        public int ProbeCount
        {
            get => _ProbeCount;
            set => _ProbeCount = Math.Clamp(value, MinimumProbes, MaximumProbes);
        }

        /// <summary>
        /// Create the pack's fixture vessel when it does not exist yet.
        /// </summary>
        public bool CreateFixtureVessel { get; set; } = false;

        /// <summary>
        /// Pipeline for the battery run, or null for the fixture's Worker-only pipeline. See
        /// <see cref="BatteryRunRequest.Pipeline"/>.
        /// </summary>
        public string? Pipeline { get; set; } = null;

        /// <summary>
        /// Captain per persona for <see cref="Pipeline"/>. See <see cref="BatteryRunRequest.CaptainOverrides"/>.
        /// </summary>
        public List<CaptainAssignmentOverride>? CaptainOverrides { get; set; } = null;

        #endregion

        #region Private-Members

        private int _ProbeCount = MinimumProbes;

        #endregion
    }
}
