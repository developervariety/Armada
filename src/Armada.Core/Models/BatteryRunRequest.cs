namespace Armada.Core.Models
{
    using System.Collections.Generic;

    /// <summary>
    /// Request to start a battery run.
    /// </summary>
    public class BatteryRunRequest
    {
        #region Public-Members

        /// <summary>
        /// Pack to run.
        /// </summary>
        public string? PackId { get; set; } = null;

        /// <summary>
        /// Captain that must run every task (cpt_ prefix).
        /// </summary>
        public string? CaptainId { get; set; } = null;

        /// <summary>
        /// Create the pack's fixture vessel when it does not exist yet. Without it, a missing vessel refuses the run.
        /// </summary>
        public bool CreateFixtureVessel { get; set; } = false;

        /// <summary>
        /// Pipeline (name or identifier) to run each task under, or null for the fixture's Worker-only pipeline. With a
        /// pipeline, each task is one voyage through every stage of that pipeline, staffed by
        /// <see cref="CaptainOverrides"/>. The task is graded on the first stage that failed, or else on the latest
        /// commit a stage recorded.
        /// </summary>
        public string? Pipeline { get; set; } = null;

        /// <summary>
        /// Captain per persona for <see cref="Pipeline"/>, for example Architect, Worker and Judge. Refused without a
        /// pipeline. Every persona of the pipeline needs an entry. The Worker entry, when given, must name <see cref="CaptainId"/>; when absent the run adds it. Every
        /// stage must run on the captain staffed for its persona, or the task is graded CouldNotRun.
        /// </summary>
        public List<CaptainAssignmentOverride>? CaptainOverrides { get; set; } = null;

        #endregion

        #region Constructors-and-Factories

        /// <summary>
        /// Instantiate.
        /// </summary>
        public BatteryRunRequest()
        {
        }

        #endregion
    }
}
