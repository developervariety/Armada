namespace Armada.Core.Services
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Threading;
    using System.Threading.Tasks;
    using Armada.Core.Authorization;
    using Armada.Core.Database;
    using Armada.Core.Enums;
    using Armada.Core.Models;

    /// <summary>
    /// Explains why a voyage has not finished: one blocker per unfinished stage, read from the fork's own state —
    /// operator holds, Check gates, stage dependencies, the dispatch and vessel holds, assignment waits and mission
    /// status. Read-only: it changes nothing.
    /// </summary>
    public sealed class VoyageBlockerService
    {
        #region Private-Members

        private readonly DatabaseDriver _Database;
        private readonly Func<DateTime> _Clock;

        #endregion

        #region Constructors-and-Factories

        /// <summary>
        /// Instantiate.
        /// </summary>
        /// <param name="database">Database driver.</param>
        /// <param name="clock">UTC clock, or null for <see cref="DateTime.UtcNow"/>.</param>
        /// <exception cref="ArgumentNullException">Thrown when database is null.</exception>
        public VoyageBlockerService(DatabaseDriver database, Func<DateTime>? clock = null)
        {
            _Database = database ?? throw new ArgumentNullException(nameof(database));
            _Clock = clock ?? (() => DateTime.UtcNow);
        }

        #endregion

        #region Public-Methods

        /// <summary>
        /// Build the blocker report of one voyage the caller can read.
        /// </summary>
        /// <param name="auth">Caller.</param>
        /// <param name="voyageId">Voyage identifier.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The report, or null when the voyage does not exist or is outside the caller's scope.</returns>
        public async Task<VoyageBlockerReport?> GetAsync(AuthContext auth, string voyageId, CancellationToken token = default)
        {
            if (auth == null) throw new ArgumentNullException(nameof(auth));
            if (String.IsNullOrWhiteSpace(voyageId)) return null;
            Voyage? voyage = await CallerScopedRead.ReadVoyageAsync(_Database, auth, voyageId.Trim(), token).ConfigureAwait(false);
            if (voyage == null) return null;

            List<Mission> missions = await _Database.Missions.EnumerateByVoyageAsync(voyage.Id, token).ConfigureAwait(false);
            Dictionary<string, Mission> externalDependencies = await ReadExternalDependenciesAsync(auth, missions, token).ConfigureAwait(false);
            DispatchHoldSnapshot? dispatchHold = await _Database.DispatchHolds.ReadAsync(token).ConfigureAwait(false);
            List<DispatchHoldSnapshot> vesselHolds = await _Database.DispatchHolds.ReadVesselsAsync(token).ConfigureAwait(false);
            List<CheckRun> checks = await ReadChecksAsync(voyage, missions, token).ConfigureAwait(false);
            return Explain(voyage, missions, checks, dispatchHold, vesselHolds, auth.IsAdmin, _Clock(), externalDependencies);
        }

        /// <summary>
        /// Explain a voyage from records already read.
        /// </summary>
        /// <param name="voyage">Voyage.</param>
        /// <param name="missions">The voyage's missions.</param>
        /// <param name="checks">Checks of the voyage and its missions.</param>
        /// <param name="dispatchHold">The engaged dispatch hold, or null.</param>
        /// <param name="vesselHolds">Engaged vessel holds.</param>
        /// <param name="showHoldReasons">True to quote operator hold reasons (global administrators only).</param>
        /// <param name="generatedUtc">Build time.</param>
        /// <returns>The report.</returns>
        public static VoyageBlockerReport Explain(
            Voyage voyage,
            List<Mission> missions,
            List<CheckRun> checks,
            DispatchHoldSnapshot? dispatchHold,
            List<DispatchHoldSnapshot> vesselHolds,
            bool showHoldReasons,
            DateTime generatedUtc)
        {
            return Explain(voyage, missions, checks, dispatchHold, vesselHolds, showHoldReasons, generatedUtc, null);
        }

        /// <summary>
        /// Explain a voyage from records already read, including dependencies outside this voyage when known.
        /// </summary>
        /// <param name="voyage">Voyage.</param>
        /// <param name="missions">The voyage's missions.</param>
        /// <param name="checks">Checks of the voyage and its missions.</param>
        /// <param name="dispatchHold">The engaged dispatch hold, or null.</param>
        /// <param name="vesselHolds">Engaged vessel holds.</param>
        /// <param name="showHoldReasons">True to quote operator hold reasons (global administrators only).</param>
        /// <param name="generatedUtc">Build time.</param>
        /// <param name="externalDependencies">Dependencies outside this voyage keyed by mission ID, or null.</param>
        /// <returns>The report.</returns>
        public static VoyageBlockerReport Explain(
            Voyage voyage,
            List<Mission> missions,
            List<CheckRun> checks,
            DispatchHoldSnapshot? dispatchHold,
            List<DispatchHoldSnapshot> vesselHolds,
            bool showHoldReasons,
            DateTime generatedUtc,
            Dictionary<string, Mission>? externalDependencies)
        {
            if (voyage == null) throw new ArgumentNullException(nameof(voyage));
            missions ??= new List<Mission>();
            checks ??= new List<CheckRun>();
            vesselHolds ??= new List<DispatchHoldSnapshot>();

            VoyageBlockerReport report = new VoyageBlockerReport
            {
                VoyageId = voyage.Id,
                Title = voyage.Title,
                VoyageStatus = voyage.Status,
                Finished = TerminalVoyageMissionRule.IsTerminalVoyage(voyage.Status),
                GeneratedUtc = generatedUtc,
                Stages = missions.Count,
                FinishedStages = missions.Count(IsFinished)
            };
            if (report.Finished) return report;

            Dictionary<string, Mission> byId = missions.ToDictionary(mission => mission.Id, StringComparer.Ordinal);
            foreach (Mission mission in missions.Where(item => !IsFinished(item))
                .OrderBy(item => item.StageOrder ?? Int32.MaxValue).ThenBy(item => item.CreatedUtc))
            {
                VoyageBlocker blocker = new VoyageBlocker
                {
                    MissionId = mission.Id,
                    Title = mission.Title,
                    Persona = mission.Persona,
                    StageOrder = mission.StageOrder,
                    MissionStatus = mission.Status
                };
                Classify(blocker, voyage.Status, mission, byId, externalDependencies, checks, dispatchHold, vesselHolds, showHoldReasons);
                report.Blockers.Add(blocker);
            }

            return report;
        }

        #endregion

        #region Private-Methods

        private async Task<Dictionary<string, Mission>> ReadExternalDependenciesAsync(AuthContext auth, List<Mission> missions, CancellationToken token)
        {
            Dictionary<string, Mission> external = new Dictionary<string, Mission>(StringComparer.Ordinal);
            HashSet<string> inVoyage = missions.Select(mission => mission.Id).ToHashSet(StringComparer.Ordinal);
            foreach (string? depId in missions.Select(mission => mission.DependsOnMissionId).Distinct(StringComparer.Ordinal))
            {
                if (String.IsNullOrWhiteSpace(depId) || inVoyage.Contains(depId!)) continue;
                Mission? dependency = await CallerScopedRead.ReadMissionAsync(_Database, auth, depId!, token).ConfigureAwait(false);
                if (dependency != null) external[depId!] = dependency;
            }

            return external;
        }

        private async Task<List<CheckRun>> ReadChecksAsync(Voyage voyage, List<Mission> missions, CancellationToken token)
        {
            List<CheckRun> checks = new List<CheckRun>();
            HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
            EnumerationResult<CheckRun> voyageChecks = await _Database.CheckRuns.EnumerateAsync(new CheckRunQuery
            { VoyageId = voyage.Id, PageSize = 200, IncludeOutput = false }, token).ConfigureAwait(false);
            foreach (CheckRun check in voyageChecks.Objects) if (seen.Add(check.Id)) checks.Add(check);
            foreach (Mission mission in missions.Where(item => item.Status == MissionStatusEnum.WorkProduced || item.HeldForOperatorReview))
            {
                EnumerationResult<CheckRun> missionChecks = await _Database.CheckRuns.EnumerateAsync(new CheckRunQuery
                { MissionId = mission.Id, PageSize = 100, IncludeOutput = false }, token).ConfigureAwait(false);
                foreach (CheckRun check in missionChecks.Objects) if (seen.Add(check.Id)) checks.Add(check);
            }

            return checks;
        }

        private static bool IsFinished(Mission mission)
        {
            return mission.Status == MissionStatusEnum.Complete || mission.Status == MissionStatusEnum.Cancelled;
        }

        private static void Classify(
            VoyageBlocker blocker,
            VoyageStatusEnum voyageStatus,
            Mission mission,
            Dictionary<string, Mission> byId,
            Dictionary<string, Mission>? externalDependencies,
            List<CheckRun> checks,
            DispatchHoldSnapshot? dispatchHold,
            List<DispatchHoldSnapshot> vesselHolds,
            bool showHoldReasons)
        {
            DateTime since = mission.LastUpdateUtc;

            if (mission.HeldForOperatorReview)
            {
                string reason = mission.HeldForOperatorReviewReason ?? String.Empty;
                if (reason.StartsWith(JudgeCheckWaitHold.ReasonPrefix, StringComparison.Ordinal)
                    || reason.StartsWith(JudgeRevisionCheckWaitHold.ReasonPrefix, StringComparison.Ordinal))
                {
                    CheckRun? failed = FailedCheckAt(mission, checks);
                    if (failed != null)
                        Set(blocker, VoyageBlockerReasonEnum.ChecksFailed, since, VoyageBlockerOwnerEnum.Operator, failed.Id, VoyageBlockerActionEnum.ResolveCheck,
                            "The Judge passed, but Check " + failed.Id + " (" + failed.Type + ") failed at the reviewed commit; resolve it or restart the stage.");
                    else
                        Set(blocker, VoyageBlockerReasonEnum.WaitingOnChecks, since, VoyageBlockerOwnerEnum.Checks, null, VoyageBlockerActionEnum.Wait,
                            "The Judge passed and the stage waits for every Check to pass at the reviewed commit.");
                    return;
                }

                Set(blocker, VoyageBlockerReasonEnum.HeldForOperator, since, VoyageBlockerOwnerEnum.Operator, null, VoyageBlockerActionEnum.ReviewHold,
                    "The stage is held for an operator: " + (String.IsNullOrWhiteSpace(reason) ? "no reason recorded" : reason) + ".");
                return;
            }

            switch (mission.Status)
            {
                case MissionStatusEnum.Review:
                    Set(blocker, VoyageBlockerReasonEnum.HeldForReview, mission.ReviewRequestedUtc ?? since, VoyageBlockerOwnerEnum.Reviewer, null,
                        VoyageBlockerActionEnum.ReviewWork, "The stage's work waits for a reviewer to approve or deny it.");
                    return;
                case MissionStatusEnum.Failed:
                    Set(blocker, VoyageBlockerReasonEnum.Failed, mission.CompletedUtc ?? since, VoyageBlockerOwnerEnum.Operator, null,
                        VoyageBlockerActionEnum.RestartStage, "The stage failed" + Suffix(mission.FailureReason) + ".");
                    return;
                case MissionStatusEnum.LandingFailed:
                    Set(blocker, VoyageBlockerReasonEnum.LandingFailed, since, VoyageBlockerOwnerEnum.Operator, null,
                        VoyageBlockerActionEnum.RetryLanding, "The stage's work could not land" + Suffix(mission.FailureReason) + ".");
                    return;
                case MissionStatusEnum.Testing:
                    Set(blocker, VoyageBlockerReasonEnum.LandingInProgress, since, VoyageBlockerOwnerEnum.MergeQueue, null,
                        VoyageBlockerActionEnum.Wait, "The merge queue is testing or merging the stage's work.");
                    return;
                case MissionStatusEnum.PullRequestOpen:
                    Set(blocker, VoyageBlockerReasonEnum.AwaitingPullRequest, since, VoyageBlockerOwnerEnum.Reviewer, null,
                        VoyageBlockerActionEnum.ReviewWork, "The stage's pull request waits to merge" + Suffix(mission.PrUrl) + ".");
                    return;
                case MissionStatusEnum.WorkProduced:
                    ClassifyWorkProduced(blocker, mission, checks, since);
                    return;
                case MissionStatusEnum.Assigned:
                case MissionStatusEnum.InProgress:
                    StageOverBudgetEntry? overBudget = StageTimeObservations.GetOverBudget(mission.Id);
                    if (overBudget != null && String.Equals(overBudget.CaptainId, mission.CaptainId, StringComparison.Ordinal))
                    {
                        Set(blocker, VoyageBlockerReasonEnum.OverBudget, overBudget.DetectedUtc, VoyageBlockerOwnerEnum.Operator,
                            mission.CaptainId, VoyageBlockerActionEnum.RestartStage, "The stage " + overBudget.Detail + ".");
                        return;
                    }

                    Set(blocker, VoyageBlockerReasonEnum.Running, mission.ProcessStartedUtc ?? mission.StartedUtc ?? since, VoyageBlockerOwnerEnum.Captain,
                        mission.CaptainId, VoyageBlockerActionEnum.Wait, "Captain " + (mission.CaptainId ?? "(unknown)") + " is working the stage.");
                    return;
                case MissionStatusEnum.Pending:
                    ClassifyPending(blocker, voyageStatus, mission, byId, externalDependencies, dispatchHold, vesselHolds, showHoldReasons, since);
                    return;
                default:
                    Set(blocker, VoyageBlockerReasonEnum.Unknown, since, VoyageBlockerOwnerEnum.Operator, null, VoyageBlockerActionEnum.Wait,
                        "No rule explains status " + mission.Status + ".");
                    return;
            }
        }

        private static void ClassifyWorkProduced(VoyageBlocker blocker, Mission mission, List<CheckRun> checks, DateTime since)
        {
            CheckRun? failed = FailedCheckAt(mission, checks);
            if (failed != null)
            {
                Set(blocker, VoyageBlockerReasonEnum.ChecksFailed, failed.CompletedUtc ?? since, VoyageBlockerOwnerEnum.Operator, failed.Id,
                    VoyageBlockerActionEnum.ResolveCheck, "Check " + failed.Id + " (" + failed.Type + ") failed at the stage's commit and was not resolved.");
                return;
            }

            CheckRun? open = ChecksAt(mission, checks).FirstOrDefault(check => check.Status == CheckRunStatusEnum.Pending || check.Status == CheckRunStatusEnum.Running);
            if (open != null)
            {
                Set(blocker, VoyageBlockerReasonEnum.WaitingOnChecks, open.CreatedUtc, VoyageBlockerOwnerEnum.Checks, open.Id, VoyageBlockerActionEnum.Wait,
                    "Check " + open.Id + " (" + open.Type + ") is " + open.Status + " at the stage's commit.");
                return;
            }

            Set(blocker, VoyageBlockerReasonEnum.AwaitingLanding, since, VoyageBlockerOwnerEnum.Admiral, null, VoyageBlockerActionEnum.Wait,
                "The stage produced work that waits for the next stage or for landing.");
        }

        private static void ClassifyPending(
            VoyageBlocker blocker,
            VoyageStatusEnum voyageStatus,
            Mission mission,
            Dictionary<string, Mission> byId,
            Dictionary<string, Mission>? externalDependencies,
            DispatchHoldSnapshot? dispatchHold,
            List<DispatchHoldSnapshot> vesselHolds,
            bool showHoldReasons,
            DateTime since)
        {
            if (!String.IsNullOrWhiteSpace(mission.DependsOnMissionId))
            {
                Mission? dependency = null;
                bool known = byId.TryGetValue(mission.DependsOnMissionId!, out dependency)
                    || (externalDependencies != null && externalDependencies.TryGetValue(mission.DependsOnMissionId!, out dependency));
                if (known && dependency!.Status != MissionStatusEnum.Complete)
                {
                    Set(blocker, VoyageBlockerReasonEnum.WaitingOnDependency, since, VoyageBlockerOwnerEnum.Dependency, mission.DependsOnMissionId,
                        VoyageBlockerActionEnum.InspectDependency, "The stage waits for mission " + mission.DependsOnMissionId + " (" + dependency.Status + ") to complete.");
                    return;
                }
                if (!known && mission.AssignmentState == MissionAssignmentStateEnum.WaitingForDependency)
                {
                    Set(blocker, VoyageBlockerReasonEnum.WaitingOnDependency, since, VoyageBlockerOwnerEnum.Dependency, mission.DependsOnMissionId,
                        VoyageBlockerActionEnum.InspectDependency, "The stage waits for mission " + mission.DependsOnMissionId + " (outside this voyage) to complete.");
                    return;
                }
            }

            if (dispatchHold != null && String.IsNullOrWhiteSpace(dispatchHold.VesselId))
            {
                Set(blocker, VoyageBlockerReasonEnum.DispatchHeld, dispatchHold.SetByUtc, VoyageBlockerOwnerEnum.Operator, null,
                    VoyageBlockerActionEnum.ReleaseDispatchHold, "Dispatch is held by an operator" + (showHoldReasons ? Suffix(dispatchHold.Reason) : String.Empty) + ".");
                return;
            }

            DispatchHoldSnapshot? vesselHold = vesselHolds.FirstOrDefault(hold => !String.IsNullOrWhiteSpace(mission.VesselId)
                && String.Equals(hold.VesselId, mission.VesselId, StringComparison.Ordinal));
            if (vesselHold != null)
            {
                Set(blocker, VoyageBlockerReasonEnum.VesselHeld, vesselHold.SetByUtc, VoyageBlockerOwnerEnum.Operator, mission.VesselId,
                    VoyageBlockerActionEnum.ReleaseVesselHold, "The stage's vessel is held by an operator" + (showHoldReasons ? Suffix(vesselHold.Reason) : String.Empty) + ".");
                return;
            }

            if (voyageStatus == VoyageStatusEnum.Building)
            {
                Set(blocker, VoyageBlockerReasonEnum.WaitingForCapacity, since, VoyageBlockerOwnerEnum.Admiral, null,
                    VoyageBlockerActionEnum.Wait, "The voyage is still being built and waits for creation to finish before assigning stages.");
                return;
            }

            string hold = Suffix(mission.AssignmentHoldReason);
            switch (mission.AssignmentState)
            {
                case MissionAssignmentStateEnum.WaitingForDependency:
                    if (String.Equals(mission.AssignmentHoldReason, MissionAssignmentHold.SliceParallelLimit, StringComparison.Ordinal))
                    {
                        Set(blocker, VoyageBlockerReasonEnum.WaitingForCapacity, since, VoyageBlockerOwnerEnum.Admiral, mission.AssignmentHoldEntityId,
                            VoyageBlockerActionEnum.Wait, "The slice waits: the plan's parallel slice limit is reached" + Suffix(mission.AssignmentHoldEntityId) + ".");
                        return;
                    }

                    if (String.Equals(mission.AssignmentHoldReason, MissionAssignmentHold.SliceOverlap, StringComparison.Ordinal))
                    {
                        Set(blocker, VoyageBlockerReasonEnum.WaitingOnDependency, since, VoyageBlockerOwnerEnum.Dependency, mission.AssignmentHoldEntityId,
                            VoyageBlockerActionEnum.InspectDependency, "The slice waits for running slice " + (mission.AssignmentHoldEntityId ?? "(unknown)")
                            + ": their owned or read paths overlap, or one of them declares no owned paths.");
                        return;
                    }

                    Set(blocker, VoyageBlockerReasonEnum.WaitingOnDependency, since, VoyageBlockerOwnerEnum.Dependency, mission.AssignmentHoldEntityId,
                        VoyageBlockerActionEnum.InspectDependency, "The stage waits for a dependency" + hold + ".");
                    return;
                case MissionAssignmentStateEnum.Failed:
                    Set(blocker, VoyageBlockerReasonEnum.NoEligibleCaptain, since, VoyageBlockerOwnerEnum.Operator, null,
                        VoyageBlockerActionEnum.ProvideCaptain, "No captain could be assigned to the stage" + hold + ".");
                    return;
                case MissionAssignmentStateEnum.Provisioning:
                    Set(blocker, VoyageBlockerReasonEnum.Running, since, VoyageBlockerOwnerEnum.Admiral, mission.CaptainId,
                        VoyageBlockerActionEnum.Wait, "The stage's dock is being provisioned" + hold + ".");
                    return;
                case MissionAssignmentStateEnum.LaunchFailing:
                    string launchDetail = !String.IsNullOrWhiteSpace(mission.AssignmentHoldReason)
                        ? hold
                        : Suffix(mission.FailureReason);
                    Set(blocker, VoyageBlockerReasonEnum.WaitingForCapacity, since, VoyageBlockerOwnerEnum.Admiral, mission.AssignmentHoldEntityId,
                        VoyageBlockerActionEnum.Wait, "The stage's launch or dock provisioning is failing and backing off" + launchDetail + ".");
                    return;
                case MissionAssignmentStateEnum.WaitingForVesselMutex:
                case MissionAssignmentStateEnum.WaitingForIdleCaptain:
                case MissionAssignmentStateEnum.WaitingForResourcePressure:
                case MissionAssignmentStateEnum.WaitingForProviderUsage:
                    Set(blocker, VoyageBlockerReasonEnum.WaitingForCapacity, since, VoyageBlockerOwnerEnum.Admiral, mission.AssignmentHoldEntityId,
                        VoyageBlockerActionEnum.Wait, "The stage waits: " + mission.AssignmentState + hold + ".");
                    return;
                default:
                    Set(blocker, VoyageBlockerReasonEnum.WaitingForCapacity, since, VoyageBlockerOwnerEnum.Admiral, null,
                        VoyageBlockerActionEnum.Wait, "The stage is ready and waits for the next assignment pass" + hold + ".");
                    return;
            }
        }

        // The Checks measured at the stage's commit: its own, and the voyage's that name the same commit.
        private static List<CheckRun> ChecksAt(Mission mission, List<CheckRun> checks)
        {
            if (String.IsNullOrWhiteSpace(mission.CommitHash))
                return checks.Where(check => String.Equals(check.MissionId, mission.Id, StringComparison.Ordinal)).ToList();
            return checks.Where(check => String.Equals(check.CommitHash, mission.CommitHash, StringComparison.OrdinalIgnoreCase)
                && (String.IsNullOrWhiteSpace(check.MissionId) || String.Equals(check.MissionId, mission.Id, StringComparison.Ordinal))).ToList();
        }

        // A failed Check counts only while it is the latest Check of its type at the commit: a later pass supersedes it.
        private static CheckRun? FailedCheckAt(Mission mission, List<CheckRun> checks)
        {
            if (String.IsNullOrWhiteSpace(mission.CommitHash)) return null;
            return ChecksAt(mission, checks)
                .GroupBy(check => check.Type)
                .Select(group => group.OrderByDescending(check => check.CreatedUtc).First())
                .FirstOrDefault(check => check.Status == CheckRunStatusEnum.Failed);
        }

        private static void Set(VoyageBlocker blocker, VoyageBlockerReasonEnum reason, DateTime? since, VoyageBlockerOwnerEnum owner, string? ownerId, VoyageBlockerActionEnum action, string detail)
        {
            blocker.Reason = reason;
            blocker.SinceUtc = since;
            blocker.Owner = owner;
            blocker.OwnerId = ownerId;
            blocker.NextAction = action;
            blocker.Detail = detail;
        }

        private static string Suffix(string? text)
        {
            return String.IsNullOrWhiteSpace(text) ? String.Empty : ": " + text.Trim();
        }

        #endregion
    }
}
