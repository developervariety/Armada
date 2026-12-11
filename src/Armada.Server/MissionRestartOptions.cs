namespace Armada.Server
{
    /// <summary>
    /// Optional stage settings a restart applies to the restarted mission.
    /// </summary>
    public class MissionRestartOptions
    {
        #region Public-Members

        /// <summary>
        /// Stage time budget in minutes for the restarted stage. It wins over the stage, persona, captain and server
        /// budgets until the next restart. Null keeps the resolved budget; zero or less clears an earlier restart budget.
        /// </summary>
        public int? StageBudgetMinutes { get; set; } = null;

        /// <summary>
        /// Captain the restarted mission asks for. Null keeps the current request; an empty string clears it. The
        /// captain must exist in the mission's tenant. A requested captain is never rerouted for time.
        /// </summary>
        public string? RequestedCaptainId { get; set; } = null;

        /// <summary>
        /// Whether any option is set.
        /// </summary>
        public bool HasAny => StageBudgetMinutes.HasValue || RequestedCaptainId != null;

        #endregion
    }
}
