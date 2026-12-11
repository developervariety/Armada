namespace Armada.Core.Services
{
    using System;
    using Armada.Core.Enums;
    using Armada.Core.Models;

    /// <summary>
    /// The pure rules of stage time budgets. A stage budget counts every run one captain makes on the stage (the ended
    /// runs held in <see cref="Mission.StageRunMs"/> plus the current one), so a relaunch on the same captain does not
    /// reset it, and a reroute gives the next captain a full budget. The first-response timeout measures only the
    /// current run, from its start to its first output. Neither is a stall: the stall rule is evaluated separately and
    /// is unchanged. Pure and thread safe.
    /// </summary>
    public static class StageTimeBudget
    {
        #region Public-Members

        /// <summary>Event recorded when a stage crosses its budget or first-response timeout.</summary>
        public const string OverBudgetEventType = "mission.stage_over_budget";

        /// <summary>Event recorded when a stage is given to another captain because of time.</summary>
        public const string ReroutedEventType = "mission.stage_rerouted";

        /// <summary>Event recorded when a stage's tier floor is raised because of time.</summary>
        public const string EscalatedEventType = "mission.stage_escalated_for_time";

        /// <summary>Event recorded when a restart gives the stage its own budget.</summary>
        public const string BudgetOverrideEventType = "mission.stage_budget_override";

        #endregion

        #region Public-Methods

        /// <summary>
        /// Measure a running mission against the resolved limits.
        /// </summary>
        /// <param name="resolution">Resolved limits.</param>
        /// <param name="mission">The running mission.</param>
        /// <param name="lastOutputUtc">Time of the captain's latest output, or null when it has produced none.</param>
        /// <param name="nowUtc">Evaluation time.</param>
        /// <param name="includeFirstResponseTimeout">When false, skip the first-response timeout check so an already-reported silent captain can still be evaluated against its stage budget.</param>
        /// <returns>The verdict.</returns>
        public static StageTimeVerdict Evaluate(StageTimeResolution resolution, Mission mission, DateTime? lastOutputUtc, DateTime nowUtc, bool includeFirstResponseTimeout = true)
        {
            if (resolution == null) throw new ArgumentNullException(nameof(resolution));
            if (mission == null) throw new ArgumentNullException(nameof(mission));
            StageTimeVerdict verdict = new StageTimeVerdict();
            DateTime? runStart = RunStartUtc(mission);
            if (!runStart.HasValue) return verdict;

            long currentRunMs = Math.Max(0L, (long)(nowUtc - runStart.Value).TotalMilliseconds);
            verdict.CurrentRunMs = currentRunMs;
            verdict.StageElapsedMs = mission.StageRunMs + currentRunMs;
            verdict.HasFirstResponse = lastOutputUtc.HasValue && lastOutputUtc.Value > runStart.Value;

            if (includeFirstResponseTimeout && resolution.FirstResponseTimeoutMs.HasValue && !verdict.HasFirstResponse
                && currentRunMs > resolution.FirstResponseTimeoutMs.Value)
            {
                verdict.Kind = StageTimeOverrunKindEnum.FirstResponseTimeout;
                verdict.LimitMs = resolution.FirstResponseTimeoutMs.Value;
                return verdict;
            }

            if (resolution.StageBudgetMinutes.HasValue)
            {
                long budgetMs = resolution.StageBudgetMinutes.Value * 60000L;
                if (verdict.StageElapsedMs > budgetMs)
                {
                    verdict.Kind = StageTimeOverrunKindEnum.OverBudget;
                    verdict.LimitMs = budgetMs;
                }
            }
            return verdict;
        }

        /// <summary>
        /// Decide what to do about an overrun.
        /// </summary>
        /// <param name="action">The resolved overrun action.</param>
        /// <param name="mission">The running mission.</param>
        /// <param name="captainTier">The running captain's effective tier.</param>
        /// <param name="reroutesSoFar">Reroutes for time this mission has already taken.</param>
        /// <param name="maxReroutes">Reroutes allowed before the tier floor is raised instead.</param>
        /// <returns>The decision.</returns>
        public static StageOverrunDecisionEnum Decide(OverrunActionEnum action, Mission mission, CaptainTierEnum captainTier, int reroutesSoFar, int maxReroutes)
        {
            if (mission == null) throw new ArgumentNullException(nameof(mission));
            switch (action)
            {
                case OverrunActionEnum.WarnOnly:
                    return StageOverrunDecisionEnum.WarnOnly;
                case OverrunActionEnum.Fail:
                    return StageOverrunDecisionEnum.Fail;
                default:
                    if (!CanReroute(mission)) return StageOverrunDecisionEnum.ReportOnly;
                    if (reroutesSoFar < maxReroutes) return StageOverrunDecisionEnum.Reroute;
                    return NextTierSelector(captainTier, mission.PreferredModel) == null
                        ? StageOverrunDecisionEnum.ReportOnly
                        : StageOverrunDecisionEnum.Escalate;
            }
        }

        /// <summary>
        /// Whether the mission may be given to another captain because of time. Evaluation work, a requested captain, a
        /// concrete model pin and Harbor-bound work stay where they are.
        /// </summary>
        /// <param name="mission">The mission.</param>
        /// <returns>True when a reroute is allowed.</returns>
        public static bool CanReroute(Mission mission)
        {
            if (mission == null) throw new ArgumentNullException(nameof(mission));
            if (mission.IsEvaluation) return false;
            if (!String.IsNullOrWhiteSpace(mission.RequestedCaptainId)) return false;
            if (!String.IsNullOrWhiteSpace(mission.HarborJobId)) return false;
            if (!String.IsNullOrWhiteSpace(mission.PreferredModel) && !PreferredModelTierSelector.IsTierSelector(mission.PreferredModel)) return false;
            return true;
        }

        /// <summary>
        /// The tier selector one step above the running captain's tier, or null when the captain is already Premium or
        /// the mission's own floor is already at or above that step.
        /// </summary>
        /// <param name="captainTier">The running captain's effective tier.</param>
        /// <param name="currentPreferredModel">The mission's current preferred model.</param>
        /// <returns>"mid" or "high", or null.</returns>
        public static string? NextTierSelector(CaptainTierEnum captainTier, string? currentPreferredModel)
        {
            CaptainTierEnum next;
            if (captainTier == CaptainTierEnum.Economy) next = CaptainTierEnum.Standard;
            else if (captainTier == CaptainTierEnum.Standard) next = CaptainTierEnum.Premium;
            else return null;

            if (!String.IsNullOrWhiteSpace(currentPreferredModel) && PreferredModelTierSelector.IsTierSelector(currentPreferredModel)
                && PreferredModelTierSelector.FloorOf(currentPreferredModel!) >= next)
                return null;
            return next == CaptainTierEnum.Standard ? "mid" : "high";
        }

        /// <summary>
        /// Start of the mission's current run: the process start when known, else the mission start.
        /// </summary>
        /// <param name="mission">The mission.</param>
        /// <returns>The start, or null when the mission has not started.</returns>
        public static DateTime? RunStartUtc(Mission mission)
        {
            if (mission == null) throw new ArgumentNullException(nameof(mission));
            return mission.ProcessStartedUtc ?? mission.StartedUtc;
        }

        /// <summary>
        /// Describe a duration for an event message, such as "42 min" or "8.5 s".
        /// </summary>
        /// <param name="milliseconds">Duration.</param>
        /// <returns>Text.</returns>
        public static string Describe(long milliseconds)
        {
            if (milliseconds >= 60000) return (milliseconds / 60000.0).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " min";
            return (milliseconds / 1000.0).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " s";
        }

        #endregion
    }
}
