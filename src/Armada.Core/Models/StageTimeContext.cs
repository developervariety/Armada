namespace Armada.Core.Models
{
    /// <summary>
    /// The resolved stage time limits of one running mission, with the reroutes for time it has already taken.
    /// </summary>
    public sealed class StageTimeContext
    {
        #region Public-Members

        /// <summary>
        /// Resolved limits and their sources.
        /// </summary>
        public StageTimeResolution Resolution { get; set; } = new StageTimeResolution();

        /// <summary>
        /// Number of <c>mission.stage_rerouted</c> events the mission already has.
        /// </summary>
        public int ReroutesSoFar { get; set; } = 0;

        /// <summary>
        /// Model endpoint of the running captain, or null.
        /// </summary>
        public string? EndpointId { get; set; } = null;

        #endregion
    }
}
