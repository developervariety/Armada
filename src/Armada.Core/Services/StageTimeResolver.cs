namespace Armada.Core.Services
{
    using System;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Settings;

    /// <summary>
    /// Resolves the stage time values for one mission on one captain. Each value comes from the first level that sets
    /// it: the pipeline stage, then the persona, then the captain, then (first-response timeout only) the captain's
    /// model endpoint, then the server settings. A stage budget given when the mission was restarted wins over every
    /// level. Pure and thread safe.
    /// </summary>
    public static class StageTimeResolver
    {
        #region Public-Methods

        /// <summary>
        /// Resolve the values.
        /// </summary>
        /// <param name="stage">The mission's pipeline stage, or null.</param>
        /// <param name="persona">The mission's persona, or null.</param>
        /// <param name="captain">The captain running the mission, or null.</param>
        /// <param name="endpoint">The captain's model endpoint, or null.</param>
        /// <param name="server">Server defaults.</param>
        /// <param name="restartBudgetMinutes">Stage budget given at restart, or null.</param>
        /// <returns>The resolved values.</returns>
        public static StageTimeResolution Resolve(
            IStageTimeOverride? stage,
            IStageTimeOverride? persona,
            IStageTimeOverride? captain,
            ModelEndpoint? endpoint,
            StageTimeSettings server,
            int? restartBudgetMinutes = null)
        {
            if (server == null) throw new ArgumentNullException(nameof(server));
            StageTimeResolution resolution = new StageTimeResolution();

            if (stage?.FirstResponseTimeoutMs != null) Set(resolution, stage.FirstResponseTimeoutMs, StageTimeResolution.SourceStage);
            else if (persona?.FirstResponseTimeoutMs != null) Set(resolution, persona.FirstResponseTimeoutMs, StageTimeResolution.SourcePersona);
            else if (captain?.FirstResponseTimeoutMs != null) Set(resolution, captain.FirstResponseTimeoutMs, StageTimeResolution.SourceCaptain);
            else if (endpoint?.FirstResponseTimeoutMs != null) Set(resolution, endpoint.FirstResponseTimeoutMs, StageTimeResolution.SourceEndpoint);
            else if (server.FirstResponseTimeoutMs != null) Set(resolution, server.FirstResponseTimeoutMs, StageTimeResolution.SourceServer);

            int? restart = StageTimeLimits.ClampStageBudgetMinutes(restartBudgetMinutes);
            if (restart != null) SetBudget(resolution, restart, StageTimeResolution.SourceRestart);
            else if (stage?.StageBudgetMinutes != null) SetBudget(resolution, stage.StageBudgetMinutes, StageTimeResolution.SourceStage);
            else if (persona?.StageBudgetMinutes != null) SetBudget(resolution, persona.StageBudgetMinutes, StageTimeResolution.SourcePersona);
            else if (captain?.StageBudgetMinutes != null) SetBudget(resolution, captain.StageBudgetMinutes, StageTimeResolution.SourceCaptain);
            else if (server.StageBudgetMinutes != null) SetBudget(resolution, server.StageBudgetMinutes, StageTimeResolution.SourceServer);

            if (stage?.OverrunAction != null) SetAction(resolution, stage.OverrunAction.Value, StageTimeResolution.SourceStage);
            else if (persona?.OverrunAction != null) SetAction(resolution, persona.OverrunAction.Value, StageTimeResolution.SourcePersona);
            else if (captain?.OverrunAction != null) SetAction(resolution, captain.OverrunAction.Value, StageTimeResolution.SourceCaptain);
            else SetAction(resolution, server.OverrunAction, StageTimeResolution.SourceServer);

            return resolution;
        }

        #endregion

        #region Private-Methods

        private static void Set(StageTimeResolution resolution, int? value, string source)
        {
            resolution.FirstResponseTimeoutMs = value;
            resolution.FirstResponseTimeoutSource = source;
        }

        private static void SetBudget(StageTimeResolution resolution, int? value, string source)
        {
            resolution.StageBudgetMinutes = value;
            resolution.StageBudgetSource = source;
        }

        private static void SetAction(StageTimeResolution resolution, OverrunActionEnum value, string source)
        {
            resolution.OverrunAction = value;
            resolution.OverrunActionSource = source;
        }

        #endregion
    }
}
