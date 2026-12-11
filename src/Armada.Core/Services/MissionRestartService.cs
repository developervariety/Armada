namespace Armada.Core.Services
{
    using System.Text;
    using Armada.Core.Database;
    using Armada.Core.Authorization;
    using Armada.Core.Enums;
    using Armada.Core.Harbor;
    using Armada.Core.Models;
    using Armada.Core.Settings;
    using SyslogLogging;

    /// <summary>
    /// Restarts terminal missions through the same durable capacity gate as new dispatches.
    /// </summary>
    public sealed class MissionRestartService
    {
        private readonly DatabaseDriver _Database;
        private readonly FleetCapacityAdmission _Capacity;
        private readonly LoggingModule? _Logging;
        private readonly ArmadaSettings _Settings;

        /// <summary>Instantiate.</summary>
        public MissionRestartService(DatabaseDriver database, ArmadaSettings settings, LoggingModule? logging = null)
        {
            _Database = database ?? throw new ArgumentNullException(nameof(database));
            _Logging = logging;
            _Settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _Capacity = new FleetCapacityAdmission(database, settings, logging);
        }

        /// <summary>
        /// Refusal code for a LandingFailed mission, whose produced work is landed with retry-landing instead.
        /// </summary>
        public const string UseRetryLandingCode = "use_retry_landing";

        /// <summary>
        /// Refusal code for a mission in any other status that cannot be restarted.
        /// </summary>
        public const string NotRestartableCode = "mission_not_restartable";

        /// <summary>
        /// Refusal code for a mission whose voyage has ended; its work is dispatched on a new voyage instead.
        /// </summary>
        public const string VoyageEndedCode = "voyage_ended";

        /// <summary>
        /// Failure-reason prefix recorded on an upstream stage that a restart of a later stage superseded.
        /// </summary>
        public const string SupersededByRestartPrefix = "Superseded by an operator restart";

        /// <summary>
        /// Title prefix of the Worker rework stage a blocked verifier's restart writes.
        /// </summary>
        public const string BlockedVerifierReworkPrefix = "Rework: ";

        /// <summary>
        /// Refusal code prefix for a blocked verifier with no upstream Worker in its voyage to rework the code.
        /// </summary>
        public const string BlockedVerifierWithoutWorkerCode = "blocked_verifier_without_worker";

        /// <summary>
        /// Heading of the blocked finding section in a Worker rework brief. A later rework of the same chain replaces
        /// everything from this heading on, so repeated rounds do not stack old findings.
        /// </summary>
        public const string BlockedFindingHeading = "## Blocked verifier finding";

        /// <summary>
        /// Reason code recorded on a blocked verifier run that a restart keeps beside the mission output.
        /// </summary>
        internal const string BlockedVerifierRestartReasonCode = "blocked_verifier_restart";

        private const string _OperatorGuidanceHeading = "## Operator guidance";

        /// <summary>
        /// The one restart eligibility rule: only a Failed or Cancelled mission is restarted. A LandingFailed mission
        /// holds produced work that a restart would discard, so it is refused with a pointer to retry-landing.
        /// </summary>
        /// <param name="mission">Mission to restart.</param>
        /// <param name="code">Refusal code, or null when the mission may be restarted.</param>
        /// <returns>The refusal reason, or null when the mission may be restarted.</returns>
        public static string? FindIneligibility(Mission mission, out string? code)
        {
            if (mission == null) throw new ArgumentNullException(nameof(mission));
            code = null;
            if (mission.Status == MissionStatusEnum.Failed || mission.Status == MissionStatusEnum.Cancelled) return null;
            if (mission.Status == MissionStatusEnum.LandingFailed)
            {
                code = UseRetryLandingCode;
                return "Mission " + mission.Id + " is LandingFailed and keeps its produced work; land it with retry-landing "
                    + "(POST /api/v1/missions/" + mission.Id + "/retry-landing, or armada_retry_landing) instead of restarting it.";
            }
            code = NotRestartableCode;
            return "Only Failed or Cancelled missions can be restarted (current: " + mission.Status + ").";
        }

        /// <summary>
        /// The voyage half of the restart rule. A mission whose voyage is live, or that has no voyage, may be restarted.
        /// A mission whose voyage has ended (Complete, Failed or Cancelled) is not, because assignment cancels a Pending
        /// mission of an ended voyage, with one exception (<see cref="PlanUpstreamFailureReopenAsync"/>): on a voyage that
        /// ended Failed, the stage that failed, or a downstream stage cancelled because an upstream stage failed, is
        /// restarted on the commit of the last stage that produced verified work, and its voyage is reopened. The refusal
        /// names the voyage and its status and points to a new voyage or a rescue instead.
        /// </summary>
        /// <param name="mission">Mission to restart.</param>
        /// <param name="voyage">The mission's voyage, or null when it has none.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The refusal reason, or null when the voyage allows the restart.</returns>
        public async Task<string?> FindVoyageIneligibilityAsync(Mission mission, Voyage? voyage, CancellationToken token = default)
        {
            if (mission == null) throw new ArgumentNullException(nameof(mission));
            if (voyage == null || !TerminalVoyageMissionRule.IsTerminalVoyage(voyage.Status)) return null;
            MissionRestartReopenPlan plan = await PlanUpstreamFailureReopenAsync(mission, voyage, token).ConfigureAwait(false);
            return plan.Refusal;
        }

        /// <summary>
        /// Plan the restart of a stage of an ended voyage. Allowed only when every condition holds: the voyage ended
        /// Failed (a Complete voyage landed its work and a Cancelled one was stopped by an operator); and the mission is
        /// either a stage that failed on its own (Failed, with no terminal-voyage reconciliation marker and not superseded
        /// by an earlier restart), or a stage Cancelled with the reason the dependency walker records for a stage
        /// stranded behind a failed upstream stage. A stage an operator stopped is the one exception to the voyage
        /// status: it is restarted when its voyage ended Failed or Cancelled. A stage that depends on another must reach, through stages that are
        /// Failed or Cancelled, a stage of the same voyage that handed off work with a commit: one that is WorkProduced,
        /// Complete or PullRequestOpen, or one the terminal-voyage rule moved from WorkProduced to Failed or Cancelled
        /// because its work was not landed. A cancelled stage needs at least one skipped stage between it and that stage.
        /// A never-started Judge cancelled by the dependency-cancellation walker may instead resume directly after its
        /// completed producer, with required producer approval retained; it cannot skip an unfinished producer.
        /// A skipped stage must not have moved the branch: it carries the anchor's commit, or it never started and
        /// carries none. Otherwise the restart would review a branch tip no stage verified. A failed first stage, with no
        /// dependency, runs again from its own start.
        /// </summary>
        /// <param name="mission">Mission to restart.</param>
        /// <param name="voyage">The mission's ended voyage.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The plan, with <see cref="MissionRestartReopenPlan.Refusal"/> set when the restart is refused.</returns>
        public async Task<MissionRestartReopenPlan> PlanUpstreamFailureReopenAsync(Mission mission, Voyage voyage, CancellationToken token = default)
        {
            if (mission == null) throw new ArgumentNullException(nameof(mission));
            if (voyage == null) throw new ArgumentNullException(nameof(voyage));

            string ended = "Mission " + mission.Id + " belongs to voyage " + voyage.Id + ", which is " + voyage.Status
                + "; a mission of an ended voyage is cancelled instead of assigned, so it is not restarted. ";
            const string pointer = "Dispatch a new voyage (or a rescue mission) for this work instead.";

            bool strandedStage = mission.Status == MissionStatusEnum.Cancelled
                && (mission.FailureReason ?? String.Empty).StartsWith(MissionDependentCancellation.BlockedByFailedDependencyPrefix, StringComparison.Ordinal)
                && !String.IsNullOrWhiteSpace(mission.DependsOnMissionId);
            // A never-started final review can remain cancelled after its earlier cancelled producer chain
            // has recovered. It may resume only directly after its completed, approved producer below.
            bool recoveredProducerReview = mission.Status == MissionStatusEnum.Cancelled
                && PersonaCatalog.Matches(mission.Persona, PersonaCatalog.Judge)
                && !mission.StartedUtc.HasValue && !mission.ProcessId.HasValue
                && String.IsNullOrEmpty(mission.CommitHash)
                && (mission.FailureReason ?? String.Empty).StartsWith("Blocked by cancelled dependency ", StringComparison.Ordinal)
                && (mission.FailureReason ?? String.Empty).EndsWith(".", StringComparison.Ordinal)
                && !String.IsNullOrWhiteSpace(mission.DependsOnMissionId);
            bool failedStage = mission.Status == MissionStatusEnum.Failed
                && !TerminalVoyageMissionRule.IsReconciledOutcome(mission)
                && !(mission.FailureReason ?? String.Empty).StartsWith(SupersededByRestartPrefix, StringComparison.Ordinal);
            // An operator stop ends the stage Cancelled and its voyage Failed or Cancelled; restarting that stage is the
            // operator's recovery, so it reopens the voyage the same way a failed stage does.
            bool stoppedStage = mission.Status == MissionStatusEnum.Cancelled
                && OperatorStop.IsOperatorStopped(mission.FailureReason)
                && (voyage.Status == VoyageStatusEnum.Failed || voyage.Status == VoyageStatusEnum.Cancelled);

            if (!stoppedStage && (voyage.Status != VoyageStatusEnum.Failed || (!strandedStage && !failedStage && !recoveredProducerReview)))
            {
                return MissionRestartReopenPlan.Refuse(ended + pointer);
            }

            if ((failedStage || stoppedStage) && String.IsNullOrWhiteSpace(mission.DependsOnMissionId))
            {
                return MissionRestartReopenPlan.ReopenFromStart();
            }

            List<Mission> skipped = new List<Mission>();
            HashSet<string> visited = new HashSet<string>(StringComparer.Ordinal) { mission.Id };
            string? nextId = mission.DependsOnMissionId;
            Mission? anchor = null;
            while (!String.IsNullOrWhiteSpace(nextId) && visited.Add(nextId!))
            {
                Mission? upstream = await _Database.Missions.ReadAsync(nextId!, token).ConfigureAwait(false);
                if (upstream == null || !String.Equals(upstream.VoyageId, voyage.Id, StringComparison.Ordinal)) break;
                if (MissionService.IsDependencySatisfyingStatus(upstream.Status) || IsUnlandedProducedWork(upstream))
                {
                    anchor = upstream;
                    break;
                }
                if (upstream.Status != MissionStatusEnum.Failed && upstream.Status != MissionStatusEnum.Cancelled) break;
                skipped.Add(upstream);
                nextId = upstream.DependsOnMissionId;
            }

            if (anchor == null || String.IsNullOrWhiteSpace(anchor.CommitHash) || (strandedStage && skipped.Count == 0))
            {
                return MissionRestartReopenPlan.Refuse(ended + "No earlier stage of its chain produced verified work to run it on. " + pointer);
            }

            if (recoveredProducerReview && (skipped.Count != 0 || anchor.Status != MissionStatusEnum.Complete
                || anchor.ProcessId.HasValue || anchor.VesselId != mission.VesselId
                || !OwnershipPolicy.SameTenant(anchor.TenantId, mission.TenantId)
                || OwnershipPolicy.UserOfRecord(anchor.UserId) != OwnershipPolicy.UserOfRecord(mission.UserId)
                || (anchor.RequiresReview && (!anchor.ReviewedUtc.HasValue || String.IsNullOrEmpty(anchor.ReviewedByUserId)))))
            {
                return MissionRestartReopenPlan.Refuse(ended + "The cancelled review requires its directly completed and approved producer. " + pointer);
            }

            if (recoveredProducerReview)
            {
                string cancellation = mission.FailureReason!;
                const string prefix = "Blocked by cancelled dependency ";
                string cancelledId = cancellation.Substring(prefix.Length, cancellation.Length - prefix.Length - 1);
                Mission? ancestor = anchor;
                HashSet<string> cancellationChain = new HashSet<string>(StringComparer.Ordinal);
                bool recordedDependencyFound = false;
                while (ancestor != null && cancellationChain.Add(ancestor.Id)
                    && ancestor.VoyageId == voyage.Id && ancestor.VesselId == mission.VesselId
                    && OwnershipPolicy.SameTenant(ancestor.TenantId, mission.TenantId)
                    && OwnershipPolicy.UserOfRecord(ancestor.UserId) == OwnershipPolicy.UserOfRecord(mission.UserId))
                {
                    if (ancestor.Id == cancelledId) { recordedDependencyFound = true; break; }
                    if (String.IsNullOrEmpty(ancestor.DependsOnMissionId)) break;
                    ancestor = await _Database.Missions.ReadAsync(ancestor.DependsOnMissionId, token).ConfigureAwait(false);
                }
                if (!recordedDependencyFound)
                    return MissionRestartReopenPlan.Refuse(ended + "The recorded cancelled dependency is not in the producer's chain. " + pointer);
            }

            foreach (Mission stage in skipped)
            {
                bool keptAnchorCommit = String.Equals(stage.CommitHash, anchor.CommitHash, StringComparison.OrdinalIgnoreCase);
                bool neverRan = String.IsNullOrWhiteSpace(stage.CommitHash) && stage.StartedUtc == null;
                if (!keptAnchorCommit && !neverRan)
                {
                    return MissionRestartReopenPlan.Refuse(ended + "Upstream stage " + stage.Id + " (" + stage.Status + ") "
                        + (String.IsNullOrWhiteSpace(stage.CommitHash) ? "ran and left no recorded commit" : "moved the branch to " + stage.CommitHash)
                        + " past " + anchor.Id + " at " + anchor.CommitHash + ", so no stage verified the branch tip. " + pointer);
                }
            }

            return MissionRestartReopenPlan.Reopen(anchor, skipped);
        }

        /// <summary>
        /// Whether a stage produced work that the terminal-voyage rule then moved to Failed or Cancelled only because
        /// its voyage ended without landing it. The rule moves only WorkProduced missions, so the marker with an
        /// unlanded reason and a recorded commit means the stage handed off that commit.
        /// </summary>
        private static bool IsUnlandedProducedWork(Mission stage)
        {
            return TerminalVoyageMissionRule.IsReconciledOutcome(stage)
                && String.Equals(stage.ReconciledReason, TerminalVoyageMissionRule.ReasonWorkUnlanded, StringComparison.Ordinal)
                && !String.IsNullOrWhiteSpace(stage.CommitHash);
        }

        /// <summary>
        /// Reset a Failed or Cancelled mission of a live voyage (or of no voyage) to Pending after reserving its work
        /// unit; the failed stage of a Failed voyage, or a downstream stage cancelled behind it, reopens that voyage
        /// (<see cref="PlanUpstreamFailureReopenAsync"/>). A mission refused by <see cref="FindIneligibility"/> or
        /// <see cref="FindVoyageIneligibilityAsync"/> throws
        /// <see cref="InvalidOperationException"/> with the refusal reason and is not changed.
        /// A verifier stage (Test Engineer, Linter, Usability Engineer) that failed BLOCKED inside a voyage cannot change
        /// production code, so running it again on the same commit blocks again. Its restart writes a Worker rework
        /// stage in the same voyage instead (<see cref="BlockedVerifierReworkPrefix"/>): the Worker runs on the
        /// verifier's upstream commit with the nearest upstream Worker's brief, the blocked finding and the operator's
        /// description as guidance, and the verifier returns to Pending behind it. The Worker is returned. A blocked
        /// verifier with no upstream Worker in its voyage is refused with <see cref="InvalidOperationException"/> and
        /// nothing is changed; one outside a voyage restarts itself.
        /// </summary>
        /// <param name="mission">Mission to restart.</param>
        /// <param name="title">Optional new title; blank keeps the current one.</param>
        /// <param name="description">Optional new description; blank keeps the current one. For a blocked verifier it is
        /// guidance for the Worker rework stage, and the verifier keeps its brief.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The restarted mission, or the Worker rework stage for a blocked verifier.</returns>
        public Task<Mission> RestartAsync(
            Mission mission,
            string? title = null,
            string? description = null,
            CancellationToken token = default)
        {
            return RestartAsync(mission, title, description, false, null, token);
        }

        /// <summary>
        /// Restart one mission and optionally update its requested captain inside the same checked mission status write,
        /// after eligibility, voyage-reopen and fleet-capacity checks pass.
        /// </summary>
        /// <param name="mission">Mission to restart.</param>
        /// <param name="title">Optional new title; blank keeps the current one.</param>
        /// <param name="description">Optional new description; blank keeps the current one.</param>
        /// <param name="updateRequestedCaptainId">True to set or clear <see cref="Mission.RequestedCaptainId"/> in the restart write.</param>
        /// <param name="requestedCaptainId">Requested captain identifier, or null to clear.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The restarted mission, or the Worker rework stage for a blocked verifier.</returns>
        public async Task<Mission> RestartAsync(
            Mission mission,
            string? title,
            string? description,
            bool updateRequestedCaptainId,
            string? requestedCaptainId,
            CancellationToken token = default)
        {
            if (mission == null) throw new ArgumentNullException(nameof(mission));
            using (IDisposable recoveryLock = await MissionRecoveryGuard.AcquireAsync(_Database, mission.Id, token).ConfigureAwait(false))
            {
                mission = await _Database.Missions.ReadAsync(mission.Id, token).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("Mission no longer exists.");
                string? activeRescue = await MissionRecoveryGuard.FindActiveDescendantAsync(_Database, mission, token).ConfigureAwait(false);
                if (activeRescue != null)
                    throw new InvalidOperationException("active_rescue_descendant: restart refused while rescue descendant " + activeRescue + " is active.");
                string? ineligible = FindIneligibility(mission, out _);
                if (ineligible != null) throw new InvalidOperationException(ineligible);
                Voyage? voyage = await ReadVoyageAsync(mission, token).ConfigureAwait(false);
                MissionRestartReopenPlan? reopen = null;
                if (voyage != null && TerminalVoyageMissionRule.IsTerminalVoyage(voyage.Status))
                {
                    reopen = await PlanUpstreamFailureReopenAsync(mission, voyage, token).ConfigureAwait(false);
                    if (reopen.Refusal != null) throw new InvalidOperationException(reopen.Refusal);
                }
                if (String.IsNullOrWhiteSpace(mission.VesselId))
                    throw new InvalidOperationException("Mission does not have an associated vessel.");

                Vessel? vessel = await _Database.Vessels.ReadAsync(mission.VesselId, token).ConfigureAwait(false);
                if (vessel == null) throw new InvalidOperationException("Vessel not found: " + mission.VesselId);

                Mission? reworkSource = await FindBlockedVerifierReworkSourceAsync(mission, token).ConfigureAwait(false);

                await using FleetCapacityReservation admission = await _Capacity
                    .AcquireAsync(vessel, mission.VoyageId, token).ConfigureAwait(false);

                string? blockedFinding = reworkSource == null ? null : ReadBlockedFinding(mission);
                if (!String.IsNullOrWhiteSpace(title)) mission.Title = title;
                if (reworkSource == null && !String.IsNullOrWhiteSpace(description)) mission.Description = description;
                if (reworkSource != null && !String.IsNullOrEmpty(mission.AgentOutput))
                {
                    mission.PreservedRunOutput = MissionService.AppendPreservedRun(mission.PreservedRunOutput, mission.AgentOutput, BlockedVerifierRestartReasonCode);
                    mission.AgentOutput = null;
                }
                CarryRejectedJudgeFindings(mission);
                mission.Status = MissionStatusEnum.Pending;
                mission.CreatedUtc = DateTime.UtcNow;
                mission.CaptainId = null;
                mission.BranchName = null;
                mission.PrUrl = null;
                mission.CommitHash = null;
                mission.DockId = null;
                mission.ProcessId = null;
                mission.DiffSnapshot = null;
                mission.FailureReason = null;
                TerminalVoyageMissionRule.ClearReconciledOutcome(mission);
                mission.StartedUtc = null;
                mission.CompletedUtc = null;
                mission.LastUpdateUtc = DateTime.UtcNow;
                if (updateRequestedCaptainId)
                    mission.RequestedCaptainId = String.IsNullOrWhiteSpace(requestedCaptainId) ? null : requestedCaptainId.Trim();
                if (reopen != null && voyage != null) await ApplyReopenAsync(mission, voyage, vessel, reopen, token).ConfigureAwait(false);
                Mission? rework = null;
                if (reworkSource != null)
                {
                    rework = await CreateBlockedVerifierReworkAsync(mission, reworkSource, blockedFinding!, description, token).ConfigureAwait(false);
                    mission.DependsOnMissionId = rework.Id;
                    mission.StartFromRef = null;
                }
                mission = await MissionStatusWrites.WriteAsync(_Database.Missions, mission, _Logging, token).ConfigureAwait(false);
                try
                {
                    await admission.VerifyOwnershipAsync(token).ConfigureAwait(false);
                }
                catch
                {
                    const string lostAdmission = "Mission restart cancelled because fleet-capacity admission was lost.";
                    mission.Status = MissionStatusEnum.Cancelled;
                    mission.FailureReason = lostAdmission;
                    mission.CompletedUtc = DateTime.UtcNow;
                    mission.LastUpdateUtc = DateTime.UtcNow;
                    await MissionStatusWrites.WriteAsync(_Database.Missions, mission, _Logging, CancellationToken.None).ConfigureAwait(false);
                    if (rework != null)
                    {
                        rework.Status = MissionStatusEnum.Cancelled;
                        rework.FailureReason = lostAdmission;
                        rework.CompletedUtc = DateTime.UtcNow;
                        rework.LastUpdateUtc = DateTime.UtcNow;
                        await MissionStatusWrites.WriteAsync(_Database.Missions, rework, _Logging, CancellationToken.None).ConfigureAwait(false);
                    }
                    throw;
                }

                await MissionAttemptFactRecorder.RecordAsync(_Database, mission, MissionAttemptFactTypeEnum.Restarted, "restarted", _Logging, token).ConfigureAwait(false);
                if (rework != null)
                {
                    _Logging?.Info("[MissionRestartService] restart of blocked " + mission.Persona + " stage " + mission.Id
                        + " wrote Worker rework stage " + rework.Id + " from " + reworkSource!.Id + "; the verifier runs again after it");
                    return rework;
                }
                return mission;
            }
        }

        /// <summary>
        /// Reason code recorded on the earlier Judge run that a restart keeps beside the mission output.
        /// </summary>
        internal const string RestartedRunReasonCode = "operator_restart";

        /// <summary>
        /// A restarted Judge whose earlier run rejected the work (FAIL or NEEDS_REVISION) carries a bounded,
        /// historical excerpt of that run in its description (<see cref="PriorJudgeFindingsBlock"/>), so the new
        /// run re-checks each finding instead of starting blind. The complete earlier output moves to the
        /// mission's preserved runs, where the mission-output read path lists it before the new run. A Judge whose
        /// earlier run did not reject, a Judge that never ran, and every other persona are left unchanged.
        /// </summary>
        private static void CarryRejectedJudgeFindings(Mission mission)
        {
            if (!PersonaCatalog.Matches(mission.Persona, PersonaCatalog.Judge)) return;
            if (!MissionService.IsJudgeRejection(mission.AgentOutput)) return;

            mission.Description = PriorJudgeFindingsBlock.Apply(mission.Description, mission.AgentOutput, mission.Id);
            mission.PreservedRunOutput = MissionService.AppendPreservedRun(mission.PreservedRunOutput, mission.AgentOutput, RestartedRunReasonCode);
            mission.AgentOutput = null;
        }

        /// <summary>
        /// Apply a reopen plan. The restarted stage depends on the anchor stage, so the handoff prepares it on the
        /// anchor's branch and commit; an anchor the terminal-voyage rule moved off WorkProduced returns to
        /// WorkProduced with its earlier reason. Each skipped upstream stage is recorded Cancelled as superseded by this
        /// restart, keeping its earlier status and reason in its failure reason. Every later stage cancelled behind the
        /// restarted stage returns to Pending, so the rest of the chain runs again once the restarted stage hands off.
        /// The voyage returns to InProgress, and its Checks are armed again, because ending the voyage discarded the
        /// Pending ones.
        /// </summary>
        private async Task ApplyReopenAsync(Mission mission, Voyage voyage, Vessel vessel, MissionRestartReopenPlan plan, CancellationToken token)
        {
            DateTime now = DateTime.UtcNow;
            string runsOn = plan.Anchor == null ? "its own start" : plan.Anchor.Id + " at " + plan.Anchor.CommitHash;

            if (plan.Anchor != null)
            {
                mission.DependsOnMissionId = plan.Anchor.Id;
                // Capture the verified source before the restart is saved. A reclaimed checkout
                // or deleted branch must not make later assignment choose the default branch.
                if (!HasHarborOwnedRestartSource(mission, plan.Anchor, vessel)
                    && String.Equals(mission.VesselId, plan.Anchor.VesselId, StringComparison.Ordinal)
                    && OwnershipPolicy.SameTenant(mission.TenantId, plan.Anchor.TenantId)
                    && String.Equals(OwnershipPolicy.UserOfRecord(mission.UserId), OwnershipPolicy.UserOfRecord(plan.Anchor.UserId), StringComparison.Ordinal))
                {
                    mission.StartFromRef = plan.Anchor.CommitHash;
                }
                if (IsUnlandedProducedWork(plan.Anchor))
                {
                    Mission anchor = plan.Anchor;
                    string? reason = anchor.FailureReason;
                    int separator = reason == null ? -1 : reason.IndexOf(TerminalVoyageMissionRule.PreviousReasonSeparator, StringComparison.Ordinal);
                    anchor.FailureReason = separator >= 0 ? reason!.Substring(separator + TerminalVoyageMissionRule.PreviousReasonSeparator.Length) : null;
                    anchor.Status = MissionStatusEnum.WorkProduced;
                    TerminalVoyageMissionRule.ClearReconciledOutcome(anchor);
                    anchor.LastUpdateUtc = now;
                    await MissionStatusWrites.WriteAsync(_Database.Missions, anchor, _Logging, token).ConfigureAwait(false);
                }
            }

            foreach (Mission stage in plan.Superseded)
            {
                string earlier = stage.Status + (String.IsNullOrWhiteSpace(stage.FailureReason) ? "" : ": " + stage.FailureReason);
                stage.Status = MissionStatusEnum.Cancelled;
                stage.FailureReason = SupersededByRestartPrefix + " of " + mission.Id + ", which runs on " + runsOn + ". It was " + earlier;
                stage.CompletedUtc = stage.CompletedUtc ?? now;
                stage.LastUpdateUtc = now;
                await MissionStatusWrites.WriteAsync(_Database.Missions, stage, _Logging, token).ConfigureAwait(false);
            }

            int resumed = await ResumeStrandedDependentsAsync(mission, now, token).ConfigureAwait(false);

            voyage.Status = VoyageStatusEnum.InProgress;
            voyage.CompletedUtc = null;
            voyage.LastUpdateUtc = now;
            await _Database.Voyages.UpdateAsync(voyage, token).ConfigureAwait(false);

            int armed = await new VoyageCheckArmingService(_Database, _Settings, _Logging)
                .ArmAsync(voyage, vessel, "restart_reopen", token).ConfigureAwait(false);
            _Logging?.Info("[MissionRestartService] reopened voyage " + voyage.Id + " to restart " + mission.Id + " on "
                + runsOn + "; superseded " + plan.Superseded.Count + " stage(s); resumed " + resumed
                + " later stage(s); armed " + armed + " check(s)");
        }

        private bool HasHarborOwnedRestartSource(Mission mission, Mission anchor, Vessel vessel)
        {
            // Restart has not selected a captain. A captain-specific owned route can override
            // a native vessel route, including while Harbor is disabled. Keep its revision payload
            // unchanged until assignment can resolve the actual captain and checkout owner.
            if (!String.IsNullOrWhiteSpace(mission.HarborJobId)
                || !String.IsNullOrWhiteSpace(mission.DockProvisionAttemptId)
                || !String.IsNullOrWhiteSpace(anchor.HarborJobId)
                || !String.IsNullOrWhiteSpace(anchor.DockProvisionAttemptId)) return true;
            if (HarborMissionRouting.ResolveConfiguredForVessel(_Settings.Harbor, vessel.Id)?.CheckoutMode
                == HarborCheckoutModeEnum.HarborOwned) return true;
            if (_Settings.Harbor?.MissionRoutes != null)
            {
                foreach (HarborMissionRoute route in _Settings.Harbor.MissionRoutes)
                {
                    if (route != null && !String.IsNullOrWhiteSpace(route.CaptainId)
                        && route.CheckoutMode == HarborCheckoutModeEnum.HarborOwned) return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Whether a mission is a verifier stage (Test Engineer, Linter, Usability Engineer) of a voyage that failed
        /// BLOCKED. Such a stage cannot change production code, so its restart routes to a Worker rework stage.
        /// </summary>
        /// <param name="mission">Mission.</param>
        /// <returns>True for a blocked verifier stage of a voyage.</returns>
        public static bool IsBlockedVerifierStage(Mission mission)
        {
            if (mission == null) throw new ArgumentNullException(nameof(mission));
            if (mission.Status != MissionStatusEnum.Failed || String.IsNullOrWhiteSpace(mission.VoyageId)) return false;
            bool verifier = PersonaCatalog.Matches(mission.Persona, PersonaCatalog.TestEngineer)
                || PersonaCatalog.Matches(mission.Persona, PersonaCatalog.Linter)
                || PersonaCatalog.Matches(mission.Persona, PersonaCatalog.UsabilityEngineer);
            if (!verifier) return false;
            return CaptainBlockedResult.IsBlockedFailure(mission.FailureReason) || CaptainBlockedResult.IsBlocked(mission.AgentOutput);
        }

        /// <summary>
        /// Find the nearest upstream Worker of a blocked verifier stage, through its dependency chain in the same voyage.
        /// Returns null for any other mission. A blocked verifier with no upstream Worker is refused, because no stage
        /// could change the code it blocked on.
        /// </summary>
        private async Task<Mission?> FindBlockedVerifierReworkSourceAsync(Mission mission, CancellationToken token)
        {
            if (!IsBlockedVerifierStage(mission)) return null;
            HashSet<string> visited = new HashSet<string>(StringComparer.Ordinal) { mission.Id };
            string? nextId = mission.DependsOnMissionId;
            while (!String.IsNullOrWhiteSpace(nextId) && visited.Add(nextId!))
            {
                Mission? upstream = await _Database.Missions.ReadAsync(nextId!, token).ConfigureAwait(false);
                if (upstream == null || !String.Equals(upstream.VoyageId, mission.VoyageId, StringComparison.Ordinal)) break;
                if (PersonaCatalog.Matches(upstream.Persona, PersonaCatalog.Worker)) return upstream;
                nextId = upstream.DependsOnMissionId;
            }
            throw new InvalidOperationException(BlockedVerifierWithoutWorkerCode + ": the " + mission.Persona + " stage " + mission.Id
                + " ended BLOCKED, and no Worker stage before it in voyage " + mission.VoyageId
                + " can change the code it blocked on. Restarting the verifier alone would block again. "
                + "Dispatch a Worker mission for the finding instead.");
        }

        private static string ReadBlockedFinding(Mission verifier)
        {
            if (CaptainBlockedResult.TryRead(verifier.AgentOutput, out string question) && !String.IsNullOrWhiteSpace(question))
                return question;
            string reason = verifier.FailureReason ?? String.Empty;
            int heading = reason.IndexOf(CaptainBlockedResult.QuestionHeading, StringComparison.Ordinal);
            if (heading >= 0)
            {
                string afterHeading = reason.Substring(heading + CaptainBlockedResult.QuestionHeading.Length).Trim();
                if (afterHeading.Length > 0) return afterHeading;
            }
            return String.IsNullOrWhiteSpace(reason) ? "The verifier ended BLOCKED and stated no finding." : reason.Trim();
        }

        /// <summary>
        /// Write the Worker rework stage of a blocked verifier's restart. It runs where the verifier would have run (the
        /// verifier's upstream stage and start commit, after any voyage reopen), carries the source Worker's brief, the
        /// blocked finding and the operator's guidance, and the source Worker's model, mode and playbooks.
        /// </summary>
        private async Task<Mission> CreateBlockedVerifierReworkAsync(
            Mission verifier,
            Mission source,
            string finding,
            string? guidance,
            CancellationToken token)
        {
            string sourceTitle = source.Title ?? String.Empty;
            if (sourceTitle.StartsWith(BlockedVerifierReworkPrefix, StringComparison.Ordinal))
                sourceTitle = sourceTitle.Substring(BlockedVerifierReworkPrefix.Length);
            // With typed notes the rework's description carries the source Worker's brief, and the finding is a typed
            // note the brief renders after it, so a later round replaces the finding without rewriting the description.
            bool typedNotes = _Database.MissionNotes != null;
            string reworkDescription;
            if (typedNotes)
            {
                List<MissionNote> sourceNotes = await _Database.MissionNotes!.EnumerateByMissionAsync(source.Id, token).ConfigureAwait(false);
                sourceNotes.RemoveAll(n => n.Kind == MissionNoteKindEnum.BlockedVerifierFinding);
                reworkDescription = BuildReworkBase(MissionNoteRenderer.Render(source.Description, sourceNotes));
            }
            else
            {
                reworkDescription = BuildReworkBrief(source.Description, verifier, finding, guidance);
            }

            Mission rework = new Mission
            {
                TenantId = verifier.TenantId,
                UserId = verifier.UserId,
                VesselId = verifier.VesselId,
                VoyageId = verifier.VoyageId,
                Persona = source.Persona,
                Title = BlockedVerifierReworkPrefix + sourceTitle,
                Description = reworkDescription,
                Status = MissionStatusEnum.Pending,
                DependsOnMissionId = verifier.DependsOnMissionId,
                StartFromRef = verifier.StartFromRef,
                PreferredModel = source.PreferredModel,
                Mode = source.Mode,
                Priority = verifier.Priority,
                StageOrder = source.StageOrder,
                IsEvaluation = verifier.IsEvaluation,
                SelectedPlaybooks = new List<SelectedPlaybook>(source.SelectedPlaybooks ?? new List<SelectedPlaybook>()),
                CreatedUtc = DateTime.UtcNow,
                LastUpdateUtc = DateTime.UtcNow
            };
            rework = await _Database.Missions.CreateAsync(rework, token).ConfigureAwait(false);
            if (typedNotes)
            {
                await _Database.MissionNotes!.UpsertAsync(new MissionNote(rework.Id, MissionNoteKindEnum.BlockedVerifierFinding,
                    MissionNoteRenderer.BlockedVerifierFindingKey, BuildFindingSection(verifier, finding, guidance)), token).ConfigureAwait(false);
            }
            List<MissionPlaybookSnapshot> snapshots = await _Database.Playbooks.GetMissionSnapshotsAsync(source.Id, token).ConfigureAwait(false);
            if (snapshots.Count > 0)
                await _Database.Playbooks.SetMissionSnapshotsAsync(rework.Id, snapshots, token).ConfigureAwait(false);
            return rework;
        }

        /// <summary>
        /// Build a Worker rework brief: the source Worker's brief without an earlier round's finding, the blocked
        /// finding, and the operator guidance when it is not blank.
        /// </summary>
        /// <param name="sourceBrief">The nearest upstream Worker's brief.</param>
        /// <param name="verifier">The blocked verifier stage.</param>
        /// <param name="finding">The blocked finding.</param>
        /// <param name="guidance">Operator guidance, or null.</param>
        /// <returns>The rework brief.</returns>
        internal static string BuildReworkBrief(string? sourceBrief, Mission verifier, string finding, string? guidance)
        {
            string brief = BuildReworkBase(sourceBrief);
            string section = BuildFindingSection(verifier, finding, guidance);
            return brief.Length > 0 ? brief + "\n\n" + section : section;
        }

        /// <summary>
        /// The source Worker's brief without an earlier round's finding.
        /// </summary>
        /// <param name="sourceBrief">The nearest upstream Worker's brief.</param>
        /// <returns>The brief, trimmed.</returns>
        internal static string BuildReworkBase(string? sourceBrief)
        {
            string brief = sourceBrief ?? String.Empty;
            int earlier = brief.IndexOf(BlockedFindingHeading, StringComparison.Ordinal);
            if (earlier >= 0) brief = brief.Substring(0, earlier);
            return brief.TrimEnd();
        }

        /// <summary>
        /// The blocked-finding section of a Worker rework brief, with the operator guidance when it is not blank.
        /// </summary>
        /// <param name="verifier">The blocked verifier stage.</param>
        /// <param name="finding">The blocked finding.</param>
        /// <param name="guidance">Operator guidance, or null.</param>
        /// <returns>The section text.</returns>
        internal static string BuildFindingSection(Mission verifier, string finding, string? guidance)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append(BlockedFindingHeading).Append("\n\n");
            sb.Append("The ").Append(verifier.Persona).Append(" stage ").Append(verifier.Id)
                .Append(" ended BLOCKED on a defect it cannot fix, because a verifier does not change production code. ")
                .Append("Change the code so the finding is resolved. The ").Append(verifier.Persona)
                .Append(" stage runs again on your commit.\n\n");
            sb.Append(finding.Trim());
            if (!String.IsNullOrWhiteSpace(guidance))
            {
                sb.Append("\n\n").Append(_OperatorGuidanceHeading).Append("\n\n").Append(guidance!.Trim());
            }
            return sb.ToString();
        }

        /// <summary>
        /// Return to Pending every stage of the voyage that waits, directly or through other stages, on the restarted
        /// stage and was cancelled because a stage it depends on failed. A stage cancelled for any other reason, and
        /// everything behind it, is left as it is.
        /// </summary>
        private async Task<int> ResumeStrandedDependentsAsync(Mission restarted, DateTime now, CancellationToken token)
        {
            if (String.IsNullOrWhiteSpace(restarted.VoyageId)) return 0;
            List<Mission> voyageMissions = await _Database.Missions.EnumerateByVoyageAsync(restarted.VoyageId!, token).ConfigureAwait(false);
            HashSet<string> chain = new HashSet<string>(StringComparer.Ordinal) { restarted.Id };
            int resumed = 0;
            bool discoveredMore = true;
            while (discoveredMore)
            {
                discoveredMore = false;
                foreach (Mission dependent in voyageMissions)
                {
                    if (dependent == null || chain.Contains(dependent.Id)) continue;
                    if (String.IsNullOrEmpty(dependent.DependsOnMissionId) || !chain.Contains(dependent.DependsOnMissionId!)) continue;
                    if (dependent.Status != MissionStatusEnum.Cancelled
                        || !(dependent.FailureReason ?? String.Empty).StartsWith(MissionDependentCancellation.BlockedByFailedDependencyPrefix, StringComparison.Ordinal))
                        continue;

                    chain.Add(dependent.Id);
                    discoveredMore = true;
                    dependent.Status = MissionStatusEnum.Pending;
                    dependent.FailureReason = null;
                    dependent.CaptainId = null;
                    dependent.DockId = null;
                    dependent.ProcessId = null;
                    dependent.CommitHash = null;
                    dependent.StartedUtc = null;
                    dependent.CompletedUtc = null;
                    TerminalVoyageMissionRule.ClearReconciledOutcome(dependent);
                    dependent.LastUpdateUtc = now;
                    await MissionStatusWrites.WriteAsync(_Database.Missions, dependent, _Logging, token).ConfigureAwait(false);
                    resumed++;
                }
            }
            return resumed;
        }

        /// <summary>
        /// Read the voyage a mission belongs to, as <see cref="FindVoyageIneligibilityAsync"/> judges it.
        /// </summary>
        /// <param name="mission">Mission.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The voyage, or null when the mission has none or it no longer exists.</returns>
        public async Task<Voyage?> ReadVoyageAsync(Mission mission, CancellationToken token = default)
        {
            if (mission == null) throw new ArgumentNullException(nameof(mission));
            if (String.IsNullOrWhiteSpace(mission.VoyageId)) return null;
            return await _Database.Voyages.ReadAsync(mission.VoyageId, token).ConfigureAwait(false);
        }
    }
}
