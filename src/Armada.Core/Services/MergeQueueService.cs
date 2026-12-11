namespace Armada.Core.Services
{
    using System.Diagnostics;
    using System.Text.Json;
    using SyslogLogging;
    using Armada.Core.Database;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Harbor;
    using Armada.Core.Settings;
    using Armada.Core.Services.Interfaces;


    /// <summary>
    /// Merge queue that processes vessel+target-branch groups in parallel, while
    /// entries within each group are processed sequentially one at a time.  Each
    /// successful merge is landed immediately so the next entry in the same group
    /// merges against the up-to-date target branch, eliminating the cascade
    /// failures that occur with batch-style processing.
    /// </summary>
    public partial class MergeQueueService : IMergeQueueService
    {
        #region Private-Members

        private const string _ORIGIN_PREFIX = "origin/";

        private string _Header = "[MergeQueue] ";

        /// <summary>Per-stream budget for a merge-queue test command: its first failures and closing totals fit.</summary>
        private const int _TestOutputLimitBytes = 1024 * 1024;

        /// <summary>Per-stream budget for a merge-queue git command: merge, status and statistics output.</summary>
        private const int _GitOutputLimitBytes = 16 * 1024 * 1024;
        private LoggingModule _Logging;
        private DatabaseDriver _Database;
        private ArmadaSettings _Settings;
        private IGitService _Git;
        private IMergeFailureClassifier _Classifier;
        private Func<PullRequestPlatform, string, IPullRequestService>? _PullRequestServiceFactory;
        private ICodeIndexService? _CodeIndexService;
        private IMergeRecoveryHandler? _RecoveryHandler;
        private ISelfDeployService? _SelfDeployService;
        private LeakHunkAdapter? _LeakHunkAdapter;
        private JudgeFollowUpService _JudgeFollowUps;
        private LandingEvidenceCollector _LandingEvidence;
        private IncidentService _Incidents;
        private IntegrationCandidateValidator? _IntegrationValidator;
        private HarborCheckoutService? _HarborCheckouts;

        private bool _Processing = false;
        private readonly object _ProcessLock = new object();
        private readonly SemaphoreSlim _EnqueueLock = new SemaphoreSlim(1, 1);

        #endregion

        #region Constructors-and-Factories

        /// <summary>
        /// Instantiate.
        /// </summary>
        /// <param name="logging">Logging module.</param>
        /// <param name="database">Database driver.</param>
        /// <param name="settings">Application settings.</param>
        /// <param name="git">Git service.</param>
        /// <param name="classifier">Pure classifier invoked at fail-time to populate
        /// the merge entry's failure-class fields before the Failed status is persisted.</param>
        /// <param name="pullRequestServiceFactory">Optional factory that returns the right
        /// <see cref="IPullRequestService"/> for a (platform, working-directory) pair. When
        /// non-null, entries flagged with <c>AuditCriticalTrigger</c> are routed to PR fallback
        /// instead of an automatic land. When null, the legacy land-everything path applies.</param>
        /// <param name="codeIndexService">Optional code-index service invoked after a merge entry
        /// lands successfully (fire-and-forget). When null, no index refresh runs.</param>
        public MergeQueueService(
            LoggingModule logging,
            DatabaseDriver database,
            ArmadaSettings settings,
            IGitService git,
            IMergeFailureClassifier classifier,
            Func<PullRequestPlatform, string, IPullRequestService>? pullRequestServiceFactory = null,
            ICodeIndexService? codeIndexService = null)
        {
            _Logging = logging ?? throw new ArgumentNullException(nameof(logging));
            _Database = database ?? throw new ArgumentNullException(nameof(database));
            _Settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _Git = git ?? throw new ArgumentNullException(nameof(git));
            _Classifier = classifier ?? throw new ArgumentNullException(nameof(classifier));
            _PullRequestServiceFactory = pullRequestServiceFactory;
            _CodeIndexService = codeIndexService;
            _JudgeFollowUps = new JudgeFollowUpService(_Database, _Logging);
            _LandingEvidence = new LandingEvidenceCollector(_Database, _Git);
            _Incidents = new IncidentService(database);
        }

        /// <summary>
        /// Wire the recovery handler post-construction. The handler depends on
        /// IMergeQueueService (cyclic), so it cannot be supplied via the constructor;
        /// callers wire it once both services exist.
        /// </summary>
        /// <param name="handler">Recovery handler invoked on Failed-status transitions.</param>
        public void SetRecoveryHandler(IMergeRecoveryHandler handler)
        {
            _RecoveryHandler = handler;
        }

        /// <summary>
        /// Wire the self-deploy service post-construction.
        /// </summary>
        /// <param name="selfDeployService">Self-deploy service invoked after self-vessel lands.</param>
        public void SetSelfDeployService(ISelfDeployService selfDeployService)
        {
            _SelfDeployService = selfDeployService;
        }

        /// <summary>
        /// Wire the D7 <c>leak_hunk</c> advisory adapter post-construction. Null leaves the
        /// dock-boundary scan deterministic, which is the operationally-off state. The adapter runs
        /// BEHIND the deterministic scanner and can only attach advisory flags to its result: it never
        /// changes the pass verdict, never fails a merge entry, and never softens a finding.
        /// </summary>
        /// <param name="adapter">The advisory per-hunk leak adapter.</param>
        public void SetLeakHunkAdapter(LeakHunkAdapter adapter)
        {
            _LeakHunkAdapter = adapter;
        }

        /// <summary>
        /// Wire the shared integration-candidate validator post-construction. The validator depends on the
        /// check service, which is built after this one. With it, the Testing step runs the vessel's
        /// required checks against the integration commit, and the Pushing step publishes only a candidate
        /// whose recorded evidence names that exact commit and whose target has not moved. Without it the
        /// queue runs only its configured test command and logs a warning on every entry.
        /// </summary>
        /// <param name="validator">Shared integration-candidate validator.</param>
        public void SetIntegrationValidator(IntegrationCandidateValidator validator)
        {
            _IntegrationValidator = validator ?? throw new ArgumentNullException(nameof(validator));
        }

        /// <summary>Wire the authenticated checkout provider used by Harbor-owned mission docks.</summary>
        /// <param name="checkouts">The shared checkout provider.</param>
        public void SetHarborCheckouts(HarborCheckoutService? checkouts)
        {
            _HarborCheckouts = checkouts;
        }

        #endregion

        #region Public-Methods

        /// <inheritdoc />
        public async Task<MergeEntry> EnqueueAsync(MergeEntry entry, CancellationToken token = default)
        {
            BranchEnqueueResult result = await EnqueueOrAttachAsync(entry, token).ConfigureAwait(false);
            return result.Entry;
        }

        /// <summary>
        /// Enqueue a branch, or attach the request to the branch's active entry. A branch has at most one
        /// unfinished entry per vessel and target: every stage of a pipeline commits to one branch, and the
        /// entry merges the branch tip, so a second entry could only land the same work again or be
        /// cancelled as already landed.
        /// </summary>
        private async Task<BranchEnqueueResult> EnqueueOrAttachAsync(MergeEntry entry, CancellationToken token)
        {
            if (entry == null) throw new ArgumentNullException(nameof(entry));

            Mission? mission = null;
            if (!String.IsNullOrEmpty(entry.MissionId))
            {
                mission = await _Database.Missions.ReadAsync(entry.MissionId, token).ConfigureAwait(false);
                string? stageRefusal = await RescueStageContract.DescribeRefusalAsync(_Database, mission?.VoyageId, token).ConfigureAwait(false);
                if (stageRefusal != null) throw new InvalidOperationException(stageRefusal);
                string? pinRefusal = await SiblingPinOverride.EvaluateLandingAsync(_Database, _Git, mission, token).ConfigureAwait(false);
                if (pinRefusal != null) throw new InvalidOperationException(pinRefusal);
                string? noLanding = MissionLandingEligibility.RefusalReason(mission);
                if (noLanding != null)
                {
                    _Logging.Warn(_Header + "refusing to enqueue branch " + entry.BranchName + " for mission " + entry.MissionId + ": " + noLanding);
                    throw new InvalidOperationException("Mission " + entry.MissionId + " cannot be enqueued: " + noLanding + ".");
                }
            }

            await _EnqueueLock.WaitAsync(token).ConfigureAwait(false);
            try
            {
                MergeEntry? active = await FindActiveEntryForBranchAsync(entry.VesselId, entry.BranchName, entry.TargetBranch, token).ConfigureAwait(false);
                if (active != null)
                {
                    await AttachToActiveEntryAsync(active, mission, token).ConfigureAwait(false);
                    return new BranchEnqueueResult(active, true);
                }

                entry.Status = MergeStatusEnum.Queued;
                entry.CreatedUtc = DateTime.UtcNow;
                entry.LastUpdateUtc = DateTime.UtcNow;
                await _Database.MergeEntries.CreateAsync(entry, token).ConfigureAwait(false);
            }
            finally
            {
                _EnqueueLock.Release();
            }

            await EnsureLandingJobAsync(entry, token).ConfigureAwait(false);
            try
            {
                await _JudgeFollowUps.AssociateForMergeEntryAsync(entry, token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not associate Judge follow-ups for entry " + entry.Id + ": " + ex.Message);
            }

            _Logging.Info(_Header + "enqueued " + entry.Id + " branch " + entry.BranchName + " -> " + entry.TargetBranch);
            return new BranchEnqueueResult(entry, false);
        }

        /// <summary>
        /// Tenant a merge entry may carry. Processing reads the entry's vessel and mission in the entry's tenant, so a
        /// tenant is returned only when both are known and equal; otherwise null keeps every processing read unscoped.
        /// </summary>
        /// <param name="missionTenantId">Mission tenant.</param>
        /// <param name="vesselTenantId">Vessel tenant.</param>
        /// <returns>The shared tenant, or null.</returns>
        public static string? ResolveSharedEntryTenant(string? missionTenantId, string? vesselTenantId)
        {
            if (String.IsNullOrEmpty(missionTenantId) || String.IsNullOrEmpty(vesselTenantId)) return null;
            return String.Equals(missionTenantId, vesselTenantId, StringComparison.Ordinal) ? missionTenantId : null;
        }

        /// <inheritdoc />
        public async Task<bool> HasActiveMergeEntryForMissionAsync(string missionId, CancellationToken token = default)
        {
            if (String.IsNullOrWhiteSpace(missionId)) return false;

            MergeEntry? entry = await ReadMostRecentMergeEntryAsync(missionId, token).ConfigureAwait(false);
            if (entry == null) return false;

            return !IsTerminalMergeStatus(entry.Status);
        }

        /// <inheritdoc />
        public async Task<SafetyNetEnqueueResult> TrySafetyNetEnqueueAsync(
            Mission mission,
            Vessel vessel,
            string? unifiedDiff,
            IAutoLandEvaluator autoLandEvaluator,
            IConventionChecker conventionChecker,
            ICriticalTriggerEvaluator criticalTriggerEvaluator,
            CancellationToken token = default)
        {
            if (mission == null) throw new ArgumentNullException(nameof(mission));
            if (vessel == null) throw new ArgumentNullException(nameof(vessel));
            if (autoLandEvaluator == null) throw new ArgumentNullException(nameof(autoLandEvaluator));
            if (conventionChecker == null) throw new ArgumentNullException(nameof(conventionChecker));
            if (criticalTriggerEvaluator == null) throw new ArgumentNullException(nameof(criticalTriggerEvaluator));

            if (String.IsNullOrWhiteSpace(mission.BranchName))
            {
                return new SafetyNetEnqueueResult(SafetyNetEnqueueOutcomeEnum.SkippedNoBranch, null, "mission has no branch name");
            }

            string? noLanding = MissionLandingEligibility.RefusalReason(mission);
            if (noLanding != null)
            {
                return new SafetyNetEnqueueResult(SafetyNetEnqueueOutcomeEnum.SkippedNotLandable, null, noLanding);
            }

            Mission? currentGeneratedMission = await _Database.Missions.ReadAsync(mission.Id, token).ConfigureAwait(false);
            Mission? generatedJudge = currentGeneratedMission == null ? null
                : await GeneratedArtifactReviewResolver.ResolveJudgeAsync(_Database, currentGeneratedMission, token).ConfigureAwait(false);
            if (generatedJudge != null && (generatedJudge.HeldForOperatorReview || GeneratedArtifactReviewRule.IsAwaitingApproval(generatedJudge)))
                return new SafetyNetEnqueueResult(SafetyNetEnqueueOutcomeEnum.SkippedNotLandable, null,
                    generatedJudge.HeldForOperatorReview ? "generated_candidate_operator_hold" : "generated_candidate_review_pending");

            if (await HasActiveMergeEntryForMissionAsync(mission.Id, token).ConfigureAwait(false))
            {
                MergeEntry? existing = await ReadMostRecentMergeEntryAsync(mission.Id, token).ConfigureAwait(false);
                return new SafetyNetEnqueueResult(SafetyNetEnqueueOutcomeEnum.AlreadyEnqueued, existing, "active merge entry already exists");
            }

            string targetBranch = vessel.DefaultBranch ?? "main";
            string entryVesselId = mission.VesselId ?? vessel.Id;

            // An earlier stage whose branch already has an entry for a later stage is covered by it: the entry
            // lands the branch tip, which holds this stage's commit. Skip it without another attach record.
            MergeEntry? branchEntry = await FindActiveEntryForBranchAsync(entryVesselId, mission.BranchName, targetBranch, token).ConfigureAwait(false);
            if (branchEntry != null && branchEntry.MissionId != null && branchEntry.MissionId != mission.Id)
            {
                Mission? entryMission = await _Database.Missions.ReadAsync(branchEntry.MissionId, token).ConfigureAwait(false);
                if (entryMission != null && await IsLaterStageAsync(entryMission, mission.Id, token).ConfigureAwait(false))
                {
                    return new SafetyNetEnqueueResult(SafetyNetEnqueueOutcomeEnum.AlreadyEnqueued, branchEntry,
                        "branch already has active merge entry " + branchEntry.Id + " for later stage " + branchEntry.MissionId);
                }
            }

            MergeEntry entry = new MergeEntry(mission.BranchName, targetBranch);
            entry.MissionId = mission.Id;
            entry.VesselId = entryVesselId;
            entry.TenantId = ResolveSharedEntryTenant(mission.TenantId, vessel.TenantId);
            entry.UserId = mission.UserId ?? vessel.UserId;
            BranchEnqueueResult enqueued = await EnqueueOrAttachAsync(entry, token).ConfigureAwait(false);
            if (enqueued.Attached)
            {
                return new SafetyNetEnqueueResult(SafetyNetEnqueueOutcomeEnum.AlreadyEnqueued, enqueued.Entry,
                    "attached to active merge entry " + enqueued.Entry.Id + " for branch " + mission.BranchName);
            }
            entry = enqueued.Entry;

            AutoLandPredicate? autoLandPredicate = vessel.GetAutoLandPredicate();
            bool flaggedForReview = false;
            string? flagReason = null;

            if (autoLandPredicate is { Enabled: true })
            {
                string diff = unifiedDiff ?? String.Empty;
                if (String.IsNullOrWhiteSpace(diff))
                {
                    flaggedForReview = true;
                    flagReason = "diff unavailable for auto-land predicate";
                }
                else
                {
                    EvaluationResult autoLandResult = autoLandEvaluator.Evaluate(diff, autoLandPredicate);
                    if (autoLandResult is EvaluationResult.Fail autoLandFail)
                    {
                        flaggedForReview = true;
                        flagReason = autoLandFail.Reason;
                    }
                    else if (autoLandResult is EvaluationResult.Pass)
                    {
                        ConventionCheckResult conventionResult = conventionChecker.Check(diff);
                        CriticalTriggerResult triggerResult = criticalTriggerEvaluator.Evaluate(diff, conventionResult);

                        bool calibrationActive = (vessel.AutoLandCalibrationLandedCount) < 50;
                        bool needsDeepReview = calibrationActive || triggerResult.Fired;

                        entry.AuditLane = needsDeepReview ? "Deferred" : "Fast";
                        entry.AuditConventionPassed = conventionResult.Passed;
                        entry.AuditConventionNotes = conventionResult.Passed
                            ? null
                            : JsonSerializer.Serialize(conventionResult.Violations);
                        entry.AuditCriticalTrigger = String.Join(",", triggerResult.TriggeredCriteria);
                        entry.AuditDeepPicked = needsDeepReview;
                        entry.AuditDeepVerdict = needsDeepReview ? "Pending" : null;
                        entry.LastUpdateUtc = DateTime.UtcNow;
                        await _Database.MergeEntries.UpdateAsync(entry, token).ConfigureAwait(false);

                        if (needsDeepReview)
                        {
                            flaggedForReview = true;
                            flagReason = calibrationActive ? "calibration period" : "critical trigger";
                        }
                        else
                        {
                            string capturedEntryId = entry.Id;
                            _ = Task.Run(async () =>
                            {
                                try
                                {
                                    await ProcessEntryByIdAsync(capturedEntryId, CancellationToken.None).ConfigureAwait(false);
                                }
                                catch (Exception bgEx)
                                {
                                    _Logging.Warn(_Header + "safety-net auto-land processing failed for entry " + capturedEntryId + ": " + bgEx.Message);
                                }
                            }, CancellationToken.None);

                            await EmitSafetyNetMergeEventAsync(
                                "merge_queue.auto_land_triggered",
                                mission,
                                entry,
                                "Auto-land triggered by landing-drain safety net for mission " + mission.Id,
                                JsonSerializer.Serialize(new { entryId = entry.Id, missionId = mission.Id, vesselId = entry.VesselId, predicate = autoLandPredicate }),
                                token).ConfigureAwait(false);
                        }
                    }
                }

                if (flaggedForReview)
                {
                    entry.AuditDeepPicked = true;
                    entry.AuditDeepVerdict = "Pending";
                    entry.AuditLane = "Deferred";
                    entry.LastUpdateUtc = DateTime.UtcNow;
                    await _Database.MergeEntries.UpdateAsync(entry, token).ConfigureAwait(false);

                    await EmitSafetyNetMergeEventAsync(
                        "merge_queue.auto_land_skipped",
                        mission,
                        entry,
                        "Auto-land skipped by landing-drain safety net for mission " + mission.Id + ": " + flagReason,
                        JsonSerializer.Serialize(new { entryId = entry.Id, missionId = mission.Id, vesselId = entry.VesselId, reason = flagReason, predicate = autoLandPredicate }),
                        token).ConfigureAwait(false);
                }
            }

            await EmitSafetyNetMergeEventAsync(
                "merge_queue.enqueued",
                mission,
                entry,
                "Mission " + mission.Id + " enqueued by landing-drain safety net: " + entry.BranchName + " -> " + targetBranch,
                null,
                token).ConfigureAwait(false);

            SafetyNetEnqueueOutcomeEnum outcome = flaggedForReview
                ? SafetyNetEnqueueOutcomeEnum.EnqueuedFlaggedForReview
                : SafetyNetEnqueueOutcomeEnum.Enqueued;
            return new SafetyNetEnqueueResult(outcome, entry, flagReason);
        }

        /// <inheritdoc />
        public async Task ProcessQueueAsync(CancellationToken token = default)
        {
            // ProcessQueueAsync is a background/system method (called from Admiral loop).
            // It processes all tenants' entries, so unscoped calls are appropriate here.
            lock (_ProcessLock)
            {
                if (_Processing) return;
                _Processing = true;
            }

            try
            {
                // Get all queued entries ordered by priority then created_utc
                List<MergeEntry> queued = await _Database.MergeEntries.EnumerateByStatusAsync(MergeStatusEnum.Queued, token).ConfigureAwait(false);

                if (queued.Count == 0) return;

                // Group by vessel + target branch (independent repos can process independently)
                IEnumerable<IGrouping<string, MergeEntry>> groups = queued.GroupBy(
                    e => (e.VesselId ?? "default") + ":" + e.TargetBranch);

                List<Task> groupTasks = new List<Task>();

                foreach (IGrouping<string, MergeEntry> group in groups)
                {
                    // Order by priority (lower = higher priority) then by creation time ascending
                    List<MergeEntry> entries = group
                        .OrderBy(e => e.Priority)
                        .ThenBy(e => e.CreatedUtc)
                        .ToList();

                    groupTasks.Add(ProcessGroupSafeAsync(entries, token));
                }

                await Task.WhenAll(groupTasks).ConfigureAwait(false);
            }
            finally
            {
                lock (_ProcessLock) { _Processing = false; }
            }
        }

        /// <inheritdoc />
        public async Task CancelAsync(string entryId, string? tenantId = null, CancellationToken token = default)
        {
            if (String.IsNullOrEmpty(entryId)) throw new ArgumentNullException(nameof(entryId));

            MergeEntry? entry = !String.IsNullOrEmpty(tenantId)
                ? await _Database.MergeEntries.ReadAsync(tenantId, entryId, token).ConfigureAwait(false)
                : await _Database.MergeEntries.ReadAsync(entryId, token).ConfigureAwait(false);
            if (entry != null && MergeStatusRules.IsTerminal(entry.Status))
            {
                // A finished entry keeps its recorded outcome; a Landed entry must never read Cancelled.
                _Logging.Info(_Header + "not cancelling " + entryId + ": it already finished as " + entry.Status);
                return;
            }
            if (entry != null)
            {
                entry.Status = MergeStatusEnum.Cancelled;
                if (String.IsNullOrWhiteSpace(entry.TestOutput)) entry.TestOutput = "Cancelled by operator";
                entry.LastUpdateUtc = DateTime.UtcNow;
                entry.CompletedUtc = DateTime.UtcNow;
                await _Database.MergeEntries.UpdateAsync(entry, token).ConfigureAwait(false);
                await UpdateLandingJobFromEntryAsync(entry, "Cancelled by operator", token).ConfigureAwait(false);
                _Logging.Info(_Header + "cancelled " + entryId);
            }
        }

        /// <inheritdoc />
        public async Task<List<MergeEntry>> ListAsync(string? tenantId = null, CancellationToken token = default)
        {
            List<MergeEntry> results = !String.IsNullOrEmpty(tenantId)
                ? await _Database.MergeEntries.EnumerateAsync(tenantId, token).ConfigureAwait(false)
                : await _Database.MergeEntries.EnumerateAsync(token).ConfigureAwait(false);
            return results;
        }

        /// <inheritdoc />
        public async Task<MergeEntry?> ProcessSingleAsync(string entryId, string? tenantId = null, CancellationToken token = default)
        {
            if (String.IsNullOrEmpty(entryId)) throw new ArgumentNullException(nameof(entryId));

            MergeEntry? entry = !String.IsNullOrEmpty(tenantId)
                ? await _Database.MergeEntries.ReadAsync(tenantId, entryId, token).ConfigureAwait(false)
                : await _Database.MergeEntries.ReadAsync(entryId, token).ConfigureAwait(false);
            if (entry == null) return null;
            if (!IsLandingState(entry.Status)) return null;

            _Logging.Info(_Header + "processing single entry " + entryId);
            await ProcessEntryAsync(entry, token).ConfigureAwait(false);

            // Re-read from DB to get updated state
            return !String.IsNullOrEmpty(tenantId)
                ? await _Database.MergeEntries.ReadAsync(tenantId, entryId, token).ConfigureAwait(false)
                : await _Database.MergeEntries.ReadAsync(entryId, token).ConfigureAwait(false);
        }

        /// <inheritdoc />
        public async Task<MergeEntry?> GetAsync(string entryId, string? tenantId = null, CancellationToken token = default)
        {
            MergeEntry? entry = !String.IsNullOrEmpty(tenantId)
                ? await _Database.MergeEntries.ReadAsync(tenantId, entryId, token).ConfigureAwait(false)
                : await _Database.MergeEntries.ReadAsync(entryId, token).ConfigureAwait(false);
            return entry;
        }

        /// <inheritdoc />
        public async Task<bool> DeleteAsync(string entryId, string? tenantId = null, CancellationToken token = default)
        {
            if (String.IsNullOrEmpty(entryId)) throw new ArgumentNullException(nameof(entryId));

            MergeEntry? entry = !String.IsNullOrEmpty(tenantId)
                ? await _Database.MergeEntries.ReadAsync(tenantId, entryId, token).ConfigureAwait(false)
                : await _Database.MergeEntries.ReadAsync(entryId, token).ConfigureAwait(false);
            if (entry == null) return false;

            // Only allow deletion of terminal entries
            if (entry.Status != MergeStatusEnum.Cancelled &&
                entry.Status != MergeStatusEnum.Landed &&
                entry.Status != MergeStatusEnum.Failed)
            {
                _Logging.Warn(_Header + "cannot delete " + entryId + " in non-terminal status " + entry.Status);
                return false;
            }

            // Clean up git branches associated with this entry
            if (!String.IsNullOrEmpty(entry.BranchName))
            {
                HarborQueueContext? harbor = await ReadHarborQueueContextAsync(entry, token).ConfigureAwait(false);
                if (harbor != null)
                {
                    await CleanupDeletedHarborEntryAsync(entry, harbor, token).ConfigureAwait(false);
                }
                else
                {
                    string? repoPath = await GetRepoPathAsync(entry, token).ConfigureAwait(false);
                    if (!String.IsNullOrEmpty(repoPath))
                    {
                        // Delete remote branch
                        try
                        {
                            await RunGitAsync(repoPath, token, "push", "origin", "--delete", entry.BranchName).ConfigureAwait(false);
                            _Logging.Info(_Header + "deleted remote branch " + entry.BranchName);
                        }
                        catch (Exception ex) when (GitRemoteRefRule.IsRemoteRefAbsent(ex.Message))
                        {
                            _Logging.Debug(_Header + "remote branch " + entry.BranchName + " already absent from origin; nothing to delete");
                        }
                        catch (Exception ex)
                        {
                            _Logging.Warn(_Header + "remote branch delete for " + entry.BranchName + " failed: " + ex.Message);
                        }

                        // Delete local branch
                        try
                        {
                            await _Git.DeleteLocalBranchAsync(repoPath, entry.BranchName, token).ConfigureAwait(false);
                            _Logging.Info(_Header + "deleted local branch " + entry.BranchName);
                        }
                        catch (Exception ex)
                        {
                            _Logging.Debug(_Header + "local branch delete for " + entry.BranchName + " skipped: " + ex.Message);
                        }
                    }
                }
            }

            if (!String.IsNullOrEmpty(tenantId))
            {
                await _Database.LandingJobs.DeleteByMergeEntryAsync(entryId, token).ConfigureAwait(false);
                await _Database.MergeEntries.DeleteAsync(tenantId, entryId, token).ConfigureAwait(false);
            }
            else
            {
                await _Database.LandingJobs.DeleteByMergeEntryAsync(entryId, token).ConfigureAwait(false);
                await _Database.MergeEntries.DeleteAsync(entryId, token).ConfigureAwait(false);
            }

            _Logging.Info(_Header + "deleted " + entryId);
            return true;
        }

        /// <inheritdoc />
        public async Task<MergeQueuePurgeResult> DeleteMultipleAsync(List<string> entryIds, string? tenantId = null, CancellationToken token = default)
        {
            if (entryIds == null) throw new ArgumentNullException(nameof(entryIds));
            CollectionLimits.RequireRequestItems(entryIds, "EntryIds");

            MergeQueuePurgeResult result = new MergeQueuePurgeResult();

            foreach (string entryId in entryIds)
            {
                if (String.IsNullOrEmpty(entryId))
                {
                    result.Skipped.Add(new MergeQueuePurgeSkipped(entryId ?? "", "Empty entry ID"));
                    continue;
                }

                MergeEntry? entry = !String.IsNullOrEmpty(tenantId)
                    ? await _Database.MergeEntries.ReadAsync(tenantId, entryId, token).ConfigureAwait(false)
                    : await _Database.MergeEntries.ReadAsync(entryId, token).ConfigureAwait(false);
                if (entry == null)
                {
                    result.Skipped.Add(new MergeQueuePurgeSkipped(entryId, "Not found"));
                    continue;
                }

                bool deleted = await DeleteAsync(entryId, tenantId, token).ConfigureAwait(false);
                if (deleted)
                {
                    result.EntriesPurged++;
                }
                else
                {
                    result.Skipped.Add(new MergeQueuePurgeSkipped(entryId, "Not in terminal state (status: " + entry.Status + ")"));
                }
            }

            _Logging.Info(_Header + "batch purge: " + result.EntriesPurged + " purged, " + result.Skipped.Count + " skipped");
            return result;
        }

        /// <inheritdoc />
        public async Task<int> PurgeTerminalAsync(string? vesselId = null, MergeStatusEnum? status = null, string? tenantId = null, CancellationToken token = default)
        {
            List<MergeStatusEnum> terminalStatuses = new List<MergeStatusEnum>
            {
                MergeStatusEnum.Landed,
                MergeStatusEnum.Failed,
                MergeStatusEnum.Cancelled
            };

            if (status != null && !terminalStatuses.Contains(status.Value))
            {
                _Logging.Warn(_Header + "purge requested for non-terminal status " + status.Value);
                return 0;
            }

            List<MergeStatusEnum> statusesToPurge = status != null
                ? new List<MergeStatusEnum> { status.Value }
                : terminalStatuses;

            List<MergeEntry> candidates = new List<MergeEntry>();
            foreach (MergeStatusEnum s in statusesToPurge)
            {
                // PurgeTerminalAsync enumerates by status (no tenant-scoped overload for EnumerateByStatusAsync).
                // Use unscoped enumeration and filter by tenantId in-memory if needed.
                List<MergeEntry> entries = await _Database.MergeEntries.EnumerateByStatusAsync(s, token).ConfigureAwait(false);
                candidates.AddRange(entries);
            }

            if (!String.IsNullOrEmpty(vesselId))
            {
                candidates = candidates.Where(e => e.VesselId == vesselId).ToList();
            }

            int deleted = 0;
            foreach (MergeEntry entry in candidates)
            {
                bool result = await DeleteAsync(entry.Id, tenantId, token).ConfigureAwait(false);
                if (result) deleted++;
            }

            _Logging.Info(_Header + "purged " + deleted + " terminal entries");
            return deleted;
        }

        #endregion

        #region Private-Methods

        /// <summary>
        /// Wraps <see cref="ProcessGroupAsync"/> in a try-catch so that an
        /// unexpected exception in one group does not cancel other groups.
        /// </summary>
        private async Task ProcessGroupSafeAsync(List<MergeEntry> entries, CancellationToken token)
        {
            try
            {
                await ProcessGroupAsync(entries, token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "group processing error: " + ex.Message);
            }
        }

        /// <summary>
        /// Process a group of entries that share the same vessel and target branch.
        /// Entries are processed one at a time in priority/creation order.  Each
        /// successful merge is landed immediately so the next entry merges against
        /// the updated target.
        /// </summary>
        private async Task ProcessGroupAsync(List<MergeEntry> entries, CancellationToken token)
        {
            if (entries.Count == 0) return;

            MergeEntry first = entries[0];
            string? repoPath = await GetRepoPathAsync(first, token).ConfigureAwait(false);

            if (repoPath == null)
            {
                _Logging.Warn(_Header + "unable to resolve repo path for vessel " + first.VesselId + " -- failing all entries");
                foreach (MergeEntry entry in entries)
                {
                    entry.Status = MergeStatusEnum.Failed;
                    entry.TestOutput = "Unable to resolve repository path for vessel " + first.VesselId;
                    entry.CompletedUtc = DateTime.UtcNow;
                    entry.LastUpdateUtc = DateTime.UtcNow;
                    await _Database.MergeEntries.UpdateAsync(entry, token).ConfigureAwait(false);
                    await UpdateLandingJobFromEntryAsync(entry, entry.TestOutput, token).ConfigureAwait(false);
                    ArmadaMetrics.RecordMergeEntryProcessed(ArmadaMetrics.OutcomeFailed);
                }
                return;
            }

            _Logging.Info(_Header + "processing " + entries.Count + " entries for " + first.TargetBranch + " on vessel " + (first.VesselId ?? "default"));

            foreach (MergeEntry entry in entries)
            {
                await ProcessEntryAsync(entry, repoPath, token).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Process a single merge entry: fetch, merge, test, land.
        /// If any step fails the entry is marked Failed and processing continues
        /// to the next entry in the group.
        /// </summary>
        private async Task ProcessEntryAsync(MergeEntry entry, CancellationToken token)
        {
            string? repoPath = await GetRepoPathAsync(entry, token).ConfigureAwait(false);
            if (repoPath == null)
            {
                entry.Status = MergeStatusEnum.Failed;
                entry.TestOutput = "Unable to resolve repository path for vessel " + entry.VesselId;
                entry.CompletedUtc = DateTime.UtcNow;
                entry.LastUpdateUtc = DateTime.UtcNow;
                await _Database.MergeEntries.UpdateAsync(entry, token).ConfigureAwait(false);
                await UpdateLandingJobFromEntryAsync(entry, entry.TestOutput, token).ConfigureAwait(false);
                ArmadaMetrics.RecordMergeEntryProcessed(ArmadaMetrics.OutcomeFailed);
                return;
            }

            await ProcessEntryAsync(entry, repoPath, token).ConfigureAwait(false);
        }

        /// <inheritdoc />
        public async Task ProcessEntryByIdAsync(string entryId, CancellationToken token = default)
        {
            if (string.IsNullOrEmpty(entryId)) throw new ArgumentNullException(nameof(entryId));

            MergeEntry? entry = await _Database.MergeEntries.ReadAsync(entryId, token).ConfigureAwait(false);
            if (entry is null)
            {
                _Logging.Warn(_Header + "ProcessEntryByIdAsync: entry " + entryId + " not found");
                return;
            }

            if (!IsLandingState(entry.Status))
            {
                _Logging.Warn(_Header + "ProcessEntryByIdAsync: entry " + entryId + " is in status " + entry.Status + " -- skipping");
                return;
            }

            string? repoPath = await GetRepoPathAsync(entry, token).ConfigureAwait(false);
            if (repoPath is null)
            {
                _Logging.Warn(_Header + "ProcessEntryByIdAsync: cannot resolve repo path for entry " + entryId);
                return;
            }

            await ProcessEntryAsync(entry, repoPath, token).ConfigureAwait(false);
        }

        /// <inheritdoc />
        public async Task<int> ReconcileLandingStateMachineAsync(CancellationToken token = default)
        {
            List<LandingJobStateEnum> states = new List<LandingJobStateEnum>
            {
                LandingJobStateEnum.Rebasing,
                LandingJobStateEnum.Merging,
                LandingJobStateEnum.Testing,
                LandingJobStateEnum.Passed,
                LandingJobStateEnum.Pushing,
                LandingJobStateEnum.CreatingPR,
                LandingJobStateEnum.Queued
            };

            await EnsureLandingJobsForStatesAsync(states, token).ConfigureAwait(false);

            List<LandingJob> candidates = new List<LandingJob>();
            foreach (LandingJobStateEnum state in states)
            {
                List<LandingJob> jobs = await _Database.LandingJobs.EnumerateByStateAsync(state, token).ConfigureAwait(false);
                candidates.AddRange(jobs);
            }

            if (candidates.Count == 0) return 0;

            List<LandingJob> ordered = candidates
                .OrderBy(j => LandingStateRank(j.State))
                .ThenBy(j => j.CreatedUtc)
                .ToList();

            HashSet<string> activeKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int advanced = 0;

            foreach (LandingJob job in ordered)
            {
                if (advanced >= 10) break;

                string key = (job.VesselId ?? "default") + ":" + job.TargetBranch;
                if (activeKeys.Contains(key)) continue;
                activeKeys.Add(key);

                MergeEntry? entry = await LoadEntryFromLandingJobAsync(job, token).ConfigureAwait(false);
                if (entry == null)
                {
                    advanced++;
                    continue;
                }

                string? repoPath = await GetRepoPathAsync(entry, token).ConfigureAwait(false);
                if (repoPath == null)
                {
                    await TransitionEntryToFailureAsync(entry, "Unable to resolve repository path for vessel " + entry.VesselId, token).ConfigureAwait(false);
                    advanced++;
                    continue;
                }

                // Entry processing advances the same state machine while it holds the vessel's slot. A sweep
                // step taken beside it repeats that step, for example a second test run of an entry in
                // Testing that outlives the landing, holds the host build slot and then fails the landed
                // entry. So the sweep takes the vessel's slot too, skips a vessel another pass holds, and
                // re-reads the entry once it holds the slot.
                IDisposable? vesselSlot = VesselRepositoryLock.TryAcquire(entry.VesselId);
                if (vesselSlot == null)
                {
                    _Logging.Debug(_Header + "landing sweep skipped " + entry.Id + ": another pass holds vessel " + (entry.VesselId ?? "unknown"));
                    continue;
                }

                using (vesselSlot)
                {
                    MergeEntry? current = await _Database.MergeEntries.ReadAsync(entry.Id, token).ConfigureAwait(false);
                    if (current == null || !IsLandingState(current.Status)) continue;
                    entry = current;

                    try
                    {
                        bool didAdvance = await AdvanceLandingStateMachineOneStepAsync(entry, repoPath, token).ConfigureAwait(false);
                        if (didAdvance) advanced++;
                    }
                    catch (Exception ex)
                    {
                        _Logging.Warn(_Header + "landing state-machine error for " + entry.Id + ": " + ex.Message);
                        await TransitionEntryToFailureAsync(entry, "Landing state-machine error: " + ex.Message, token).ConfigureAwait(false);
                        advanced++;
                    }
                }
            }

            if (advanced > 0)
            {
                _Logging.Info(_Header + "advanced " + advanced + " landing state-machine entr" + (advanced == 1 ? "y" : "ies"));
            }

            return advanced;
        }

        /// <inheritdoc />
        public async Task<int> RecoverInFlightLandingsAsync(CancellationToken token = default)
        {
            List<LandingJobStateEnum> states = new List<LandingJobStateEnum>
            {
                LandingJobStateEnum.Rebasing,
                LandingJobStateEnum.Merging,
                LandingJobStateEnum.Testing,
                LandingJobStateEnum.Passed,
                LandingJobStateEnum.Pushing,
                LandingJobStateEnum.CreatingPR
            };

            await EnsureLandingJobsForStatesAsync(states, token).ConfigureAwait(false);

            List<LandingJob> candidates = new List<LandingJob>();
            foreach (LandingJobStateEnum state in states)
            {
                List<LandingJob> jobs = await _Database.LandingJobs.EnumerateByStateAsync(state, token).ConfigureAwait(false);
                candidates.AddRange(jobs);
            }

            if (candidates.Count == 0) return 0;

            List<LandingJob> ordered = candidates
                .OrderBy(j => LandingStateRank(j.State))
                .ThenBy(j => j.CreatedUtc)
                .ToList();

            HashSet<string> activeKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int recovered = 0;

            foreach (LandingJob job in ordered)
            {
                if (token.IsCancellationRequested) break;

                string key = (job.VesselId ?? "default") + ":" + job.TargetBranch;
                if (!activeKeys.Add(key)) continue;

                _Logging.Info(_Header + "recovering landing job " + job.Id + " for entry " + job.MergeEntryId + " from state " + job.State);

                MergeEntry? entry = await LoadEntryFromLandingJobAsync(job, token).ConfigureAwait(false);
                if (entry == null)
                {
                    recovered++;
                    continue;
                }

                string? repoPath = await GetRepoPathAsync(entry, token).ConfigureAwait(false);
                if (repoPath == null)
                {
                    await TransitionEntryToFailureAsync(entry, "Unable to resolve repository path for vessel " + entry.VesselId + " during startup landing recovery", token).ConfigureAwait(false);
                    recovered++;
                    continue;
                }

                try
                {
                    await ProcessEntryAsync(entry, repoPath, token).ConfigureAwait(false);
                    recovered++;
                }
                catch (Exception ex)
                {
                    _Logging.Warn(_Header + "startup landing recovery error for " + entry.Id + ": " + ex.Message);
                    await TransitionEntryToFailureAsync(entry, "Startup landing recovery error: " + ex.Message, token).ConfigureAwait(false);
                    recovered++;
                }
            }

            if (recovered > 0)
            {
                _Logging.Info(_Header + "recovered " + recovered + " in-flight landing entr" + (recovered == 1 ? "y" : "ies") + " on startup");
            }

            return recovered;
        }

        /// <summary>
        /// Core single-entry processing with a known repo path. The whole entry holds the vessel's
        /// repository slot so a landing and an operator branch write never interleave on one target.
        /// </summary>
        private async Task ProcessEntryAsync(MergeEntry entry, string repoPath, CancellationToken token)
        {
            using (await VesselRepositoryLock.AcquireAsync(entry.VesselId, token).ConfigureAwait(false))
            {
                await ProcessEntryHoldingVesselAsync(entry, repoPath, token).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Drive one entry through the landing state machine. A pass over an entry still in a landing state is
        /// recorded in <see cref="ArmadaMetrics.LandingDuration"/>: its outcome is the terminal state it reached,
        /// or incomplete when the pass stopped first, and it counts as retried when it resumed an entry already
        /// past Queued or sent the entry back to Rebasing. An entry that reaches a terminal state is counted in
        /// <see cref="ArmadaMetrics.MergeEntriesProcessed"/>.
        /// </summary>
        private async Task ProcessEntryHoldingVesselAsync(MergeEntry entry, string repoPath, CancellationToken token)
        {
            LandingJob job = await EnsureLandingJobAsync(entry, token).ConfigureAwait(false);
            entry = await SyncEntryToLandingJobAsync(entry, job, token).ConfigureAwait(false);
            if (!IsLandingState(entry.Status)) return;

            _Logging.Info(_Header + "processing " + entry.Id + " branch " + entry.BranchName);

            Stopwatch elapsed = Stopwatch.StartNew();
            bool retried = entry.Status != MergeStatusEnum.Queued;
            MergeStatusEnum lastStatus = entry.Status;
            bool canceled = false;
            try
            {
                for (int i = 0; i < 10; i++)
                {
                    if (!IsLandingState(entry.Status)) return;

                    MergeStatusEnum before = entry.Status;
                    bool advanced = await AdvanceLandingStateMachineOneStepAsync(entry, repoPath, token).ConfigureAwait(false);
                    lastStatus = entry.Status;
                    if (!advanced) return;

                    MergeEntry? refreshed = await _Database.MergeEntries.ReadAsync(entry.Id, token).ConfigureAwait(false);
                    if (refreshed == null) return;
                    if (refreshed.Status == MergeStatusEnum.Rebasing
                        && before != MergeStatusEnum.Queued
                        && before != MergeStatusEnum.Rebasing)
                    {
                        retried = true;
                    }

                    entry = refreshed;
                    lastStatus = entry.Status;
                }
            }
            catch (OperationCanceledException)
            {
                canceled = true;
                throw;
            }
            finally
            {
                RecordLandingPass(lastStatus, elapsed.Elapsed, retried, canceled);
            }
        }

        private static void RecordLandingPass(MergeStatusEnum status, TimeSpan elapsed, bool retried, bool canceled)
        {
            if (canceled)
            {
                ArmadaMetrics.RecordLanding(ArmadaMetrics.LandingMergeQueue, elapsed, ArmadaMetrics.OutcomeCanceled, retried);
                return;
            }

            if (IsLandingState(status))
            {
                ArmadaMetrics.RecordLanding(ArmadaMetrics.LandingMergeQueue, elapsed, ArmadaMetrics.OutcomeIncomplete, retried);
                return;
            }

            string outcome = TerminalOutcome(status);
            ArmadaMetrics.RecordLanding(ArmadaMetrics.LandingMergeQueue, elapsed, outcome, retried);
            ArmadaMetrics.RecordMergeEntryProcessed(outcome);
        }

        private static string TerminalOutcome(MergeStatusEnum status)
        {
            if (status == MergeStatusEnum.Landed) return ArmadaMetrics.OutcomeLanded;
            if (status == MergeStatusEnum.Cancelled) return ArmadaMetrics.OutcomeCanceled;
            if (status == MergeStatusEnum.PullRequestOpen) return ArmadaMetrics.OutcomePullRequestOpen;
            return ArmadaMetrics.OutcomeFailed;
        }

        private async Task<bool> AdvanceLandingStateMachineOneStepAsync(MergeEntry entry, string repoPath, CancellationToken token)
        {
            if (!String.IsNullOrWhiteSpace(entry.MissionId))
            {
                Mission? landingMission = await _Database.Missions.ReadAsync(entry.MissionId, token).ConfigureAwait(false);
                string? stageRefusal = await RescueStageContract.DescribeRefusalAsync(_Database, landingMission?.VoyageId, token).ConfigureAwait(false);
                if (stageRefusal != null)
                {
                    await TransitionEntryToFailureAsync(entry, stageRefusal, token).ConfigureAwait(false);
                    return false;
                }
                if (landingMission != null && await ParkUnapprovedGeneratedCandidateAsync(entry, landingMission, repoPath, token).ConfigureAwait(false))
                    return false;
                string? pinRefusal = await SiblingPinOverride.EvaluateLandingAsync(_Database, _Git, landingMission, token).ConfigureAwait(false);
                if (pinRefusal != null)
                {
                    await TransitionEntryToFailureAsync(entry, pinRefusal, token).ConfigureAwait(false);
                    return false;
                }
            }
            HarborQueueContext? harbor = await ReadHarborQueueContextAsync(entry, token).ConfigureAwait(false);
            if (harbor != null)
                return await AdvanceHarborLandingStateMachineOneStepAsync(entry, harbor, token).ConfigureAwait(false);

            if (entry.Status == MergeStatusEnum.Queued || entry.Status == MergeStatusEnum.Rebasing)
            {
                await PersistStatusAsync(entry, MergeStatusEnum.Rebasing, token).ConfigureAwait(false);
                try
                {
                    await PrepareIntegrationWorktreeAsync(entry, repoPath, token).ConfigureAwait(false);
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    // An error here once escaped to the group handler, which only logged it, and left the
                    // entry in Rebasing with its mission waiting. Fail the entry by name so the mission and
                    // recovery see it.
                    _Logging.Warn(_Header + "integration setup failed for " + entry.Id + ": " + ex.Message);
                    await TransitionEntryToFailureAsync(entry, "integration_setup_failed: " + ex.Message, token).ConfigureAwait(false);
                    return false;
                }
                await PersistStatusAsync(entry, MergeStatusEnum.Merging, token).ConfigureAwait(false);
                return true;
            }

            if (entry.Status == MergeStatusEnum.Merging)
            {
                if (!Directory.Exists(GetIntegrationPath(entry)))
                {
                    await PersistStatusAsync(entry, MergeStatusEnum.Rebasing, token).ConfigureAwait(false);
                    return true;
                }

                await MergeIntegrationWorktreeAsync(entry, token).ConfigureAwait(false);
                if (entry.Status == MergeStatusEnum.Failed || entry.Status == MergeStatusEnum.Cancelled
                    || entry.Status == MergeStatusEnum.Queued) return false;
                if (entry.Status == MergeStatusEnum.Rebasing) return true;
                await PersistStatusAsync(entry, MergeStatusEnum.Testing, token, startedTests: true).ConfigureAwait(false);
                return true;
            }

            if (entry.Status == MergeStatusEnum.Testing)
            {
                if (!Directory.Exists(GetIntegrationPath(entry)))
                {
                    await PersistStatusAsync(entry, MergeStatusEnum.Rebasing, token).ConfigureAwait(false);
                    return true;
                }

                await TestIntegrationWorktreeAsync(entry, token).ConfigureAwait(false);
                if (entry.Status == MergeStatusEnum.Failed) return false;
                await PersistStatusAsync(entry, MergeStatusEnum.Passed, token).ConfigureAwait(false);
                return true;
            }

            if (entry.Status == MergeStatusEnum.Passed)
            {
                MergeStatusEnum nextStatus = _PullRequestServiceFactory != null && !String.IsNullOrEmpty(entry.AuditCriticalTrigger)
                    ? MergeStatusEnum.CreatingPR
                    : MergeStatusEnum.Pushing;
                await PersistStatusAsync(entry, nextStatus, token).ConfigureAwait(false);
                return true;
            }

            if (entry.Status == MergeStatusEnum.Pushing)
            {
                if (!Directory.Exists(GetIntegrationPath(entry)))
                {
                    await PersistStatusAsync(entry, MergeStatusEnum.Rebasing, token).ConfigureAwait(false);
                    return true;
                }

                if (_IntegrationValidator != null)
                {
                    string? stale = await DescribeUnpublishableCandidateAsync(entry, repoPath, token).ConfigureAwait(false);
                    if (stale != null)
                        return await RebuildStaleCandidateAsync(entry, stale, token).ConfigureAwait(false);
                }

                await LandEntryAsync(entry, repoPath, GetIntegrationBranch(entry), token).ConfigureAwait(false);
                await CleanupWorktreeAsync(entry, GetIntegrationPath(entry), token).ConfigureAwait(false);

                if (entry.Status == MergeStatusEnum.Landed)
                {
                    await CleanupLandedBranchesAsync(entry, repoPath, GetIntegrationBranch(entry), token).ConfigureAwait(false);
                }

                return true;
            }

            if (entry.Status == MergeStatusEnum.CreatingPR)
            {
                if (!String.IsNullOrEmpty(entry.PrUrl))
                {
                    await MarkExistingPullRequestOpenAsync(entry, token).ConfigureAwait(false);
                    await CleanupWorktreeAsync(entry, GetIntegrationPath(entry), token).ConfigureAwait(false);
                    return true;
                }

                bool routedToPr = await TryOpenPullRequestAsync(entry, repoPath, forceChainedBase: false, token).ConfigureAwait(false);
                if (!routedToPr && entry.Status != MergeStatusEnum.Failed)
                {
                    await PersistStatusAsync(entry, MergeStatusEnum.Pushing, token).ConfigureAwait(false);
                }
                else if (routedToPr)
                {
                    await CleanupWorktreeAsync(entry, GetIntegrationPath(entry), token).ConfigureAwait(false);
                }

                return true;
            }

            return false;
        }

        private async Task PrepareIntegrationWorktreeAsync(MergeEntry entry, string repoPath, CancellationToken token)
        {
            string integrationPath = GetIntegrationPath(entry);
            string integrationBranch = GetIntegrationBranch(entry);
            string? parent = Path.GetDirectoryName(integrationPath);
            if (!String.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }

            try { await CleanupWorktreeAsync(entry, integrationPath, token).ConfigureAwait(false); }
            catch { }

            // CleanupWorktreeAsync is best-effort and swallows failures: a locked worktree, an
            // interrupted merge, or a partially completed prior removal can leave the disposable
            // integration directory on disk in a dirty state (for example uncommitted tracked
            // deletions from a crashed checkout). CreateWorktreeAsync below would then either fail
            // to add over the existing path or trip its tracked-files-clean guard, and the whole
            // landing fails with "contains tracked modifications" on a scratch worktree. The
            // integration worktree is disposable and is always rebuilt from the target branch, so
            // if it survived cleanup, delete the directory outright and prune the stale worktree
            // registration to guarantee CreateWorktreeAsync starts from a clean, non-existent path.
            if (Directory.Exists(integrationPath))
            {
                try
                {
                    Directory.Delete(integrationPath, true);
                }
                catch (Exception ex)
                {
                    _Logging.Warn(_Header + "could not delete stale integration worktree " + integrationPath + ": " + ex.Message);
                }

                try
                {
                    await _Git.PruneWorktreesAsync(repoPath, token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _Logging.Warn(_Header + "worktree prune failed for " + repoPath + " after stale integration removal: " + ex.Message);
                }
            }

            try { await _Git.DeleteLocalBranchAsync(repoPath, integrationBranch, token).ConfigureAwait(false); }
            catch (Exception ex) { _Logging.Debug(_Header + "integration branch cleanup skipped for " + integrationBranch + ": " + ex.Message); }

            await _Git.FetchAsync(repoPath, token).ConfigureAwait(false);
            await SyncLocalTargetToRemoteAsync(entry, repoPath, entry.TargetBranch, token).ConfigureAwait(false);
            await _Git.CreateWorktreeAsync(repoPath, integrationPath, integrationBranch, entry.TargetBranch, token: token).ConfigureAwait(false);
        }

        /// <summary>
        /// Reset the local target branch to its remote counterpart before an integration worktree
        /// is cut from it.
        /// </summary>
        /// <remarks>
        /// A landing that advances the local target but then fails to push leaves the local ref
        /// permanently ahead of origin. Every later attempt cuts its integration worktree from that
        /// stale-ahead local ref, finds the branch already contained, reports "does not advance
        /// target branch", and fails as a no-op. The work can then NEVER reach the remote: the
        /// first failed push poisons every subsequent attempt for that vessel.
        ///
        /// Resetting the local ref lets the next queue run land the work unchanged.
        ///
        /// The repair applies only where every landing pushes. A vessel whose effective landing mode
        /// is LocalMerge merges into the local target and pushes nothing, so its local target is
        /// legitimately ahead of origin: the local-only commits ARE the landed work. There the
        /// local target is kept, the integration is cut from it, and a warning names the kept
        /// commits. See <see cref="ResetLocalTargetToRemoteAsync"/>.
        /// </remarks>
        private async Task SyncLocalTargetToRemoteAsync(MergeEntry entry, string repoPath, string targetBranch, CancellationToken token)
        {
            if (String.IsNullOrWhiteSpace(targetBranch)) return;

            try
            {
                GitProcessResult remote = await RunGitCapturingAsync(
                    repoPath, token, "rev-parse", "--verify", "--quiet", "refs/remotes/origin/" + targetBranch).ConfigureAwait(false);
                if (remote.ExitCode != 0) return;

                GitProcessResult local = await RunGitCapturingAsync(
                    repoPath, token, "rev-parse", "--verify", "--quiet", "refs/heads/" + targetBranch).ConfigureAwait(false);
                if (local.ExitCode != 0) return;

                string remoteHead = remote.StandardOutput.Trim();
                string localHead = local.StandardOutput.Trim();
                if (String.Equals(remoteHead, localHead, StringComparison.OrdinalIgnoreCase)) return;

                // Only correct a local ref that is AHEAD of the remote. Behind is normal and the
                // fetch plus worktree creation handle it.
                GitProcessResult ahead = await RunGitCapturingAsync(
                    repoPath, token, "merge-base", "--is-ancestor", remoteHead, localHead).ConfigureAwait(false);
                if (ahead.ExitCode != 0) return;

                if (await IsBranchCheckedOutInWorktreeAsync(repoPath, targetBranch, token).ConfigureAwait(false))
                {
                    _Logging.Warn(_Header + "local " + targetBranch + " is ahead of origin at " + localHead +
                        " but is checked out in a worktree, so it was not reset; landings may report a false no-op");
                    return;
                }

                if (await ResetLocalTargetToRemoteAsync(entry, repoPath, targetBranch, "integration setup", token).ConfigureAwait(false))
                {
                    _Logging.Warn(_Header + "reset local " + targetBranch + " from " + localHead + " to origin at " + remoteHead +
                        "; a previous landing advanced the local ref without pushing");
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not reconcile local " + targetBranch + " with origin: " + ex.Message);
            }
        }

        /// <summary>
        /// Point the local target branch at <c>origin/&lt;target&gt;</c>, unless that would drop
        /// landed work. Returns true when the ref was moved and false when it was kept.
        /// </summary>
        /// <remarks>
        /// A move that only fast-forwards (the local head is already contained in the remote head)
        /// discards nothing and always proceeds. A move that drops local-only commits proceeds only
        /// when the entry's vessel lands by pushing. A vessel that lands without pushing
        /// (LocalMerge) keeps its landed work only on the local target, so there the ref is kept
        /// and a warning names the local-only commits. Never silently: a kept ref is logged.
        /// </remarks>
        private async Task<bool> ResetLocalTargetToRemoteAsync(MergeEntry entry, string repoPath, string targetBranch, string purpose, CancellationToken token)
        {
            string remoteRef = "refs/remotes/origin/" + targetBranch;
            GitProcessResult local = await RunGitCapturingAsync(
                repoPath, token, "rev-parse", "--verify", "--quiet", "refs/heads/" + targetBranch).ConfigureAwait(false);
            if (local.ExitCode == 0)
            {
                string localHead = local.StandardOutput.Trim();
                GitProcessResult contained = await RunGitCapturingAsync(
                    repoPath, token, "merge-base", "--is-ancestor", localHead, remoteRef).ConfigureAwait(false);
                if (contained.ExitCode != 0 &&
                    await TargetHoldsUnpushedLandingsAsync(entry, token).ConfigureAwait(false))
                {
                    string kept = await DescribeLocalOnlyCommitsAsync(repoPath, remoteRef, localHead, token).ConfigureAwait(false);
                    _Logging.Warn(_Header + "kept local " + targetBranch + " at " + localHead + " instead of resetting it to origin during " +
                        purpose + " for " + entry.Id + ": the vessel lands without pushing, so its local-only commits are landed work (" + kept + ")");
                    return false;
                }
            }

            await RunGitAsync(repoPath, token, "branch", "-f", targetBranch, remoteRef).ConfigureAwait(false);
            return true;
        }

        /// <summary>
        /// Whether the entry's target branch may legitimately hold landed commits that were never
        /// pushed: true when the effective landing mode is LocalMerge, resolved the same way the
        /// landing path resolves it (voyage, then vessel, then global). The vessel-level mode is
        /// checked as well, because the target branch is shared by every mission of the vessel.
        /// When the mode cannot be read, the answer is true, so an unreadable record never causes
        /// commits to be discarded.
        /// </summary>
        private async Task<bool> TargetHoldsUnpushedLandingsAsync(MergeEntry entry, CancellationToken token)
        {
            try
            {
                Vessel? vessel = null;
                if (!String.IsNullOrEmpty(entry.VesselId))
                {
                    vessel = !String.IsNullOrEmpty(entry.TenantId)
                        ? await _Database.Vessels.ReadAsync(entry.TenantId, entry.VesselId, token).ConfigureAwait(false)
                        : await _Database.Vessels.ReadAsync(entry.VesselId, token).ConfigureAwait(false);
                }

                Voyage? voyage = null;
                if (!String.IsNullOrEmpty(entry.MissionId))
                {
                    Mission? mission = !String.IsNullOrEmpty(entry.TenantId)
                        ? await _Database.Missions.ReadAsync(entry.TenantId, entry.MissionId, token).ConfigureAwait(false)
                        : await _Database.Missions.ReadAsync(entry.MissionId, token).ConfigureAwait(false);
                    if (mission != null && !String.IsNullOrEmpty(mission.VoyageId))
                    {
                        voyage = !String.IsNullOrEmpty(entry.TenantId)
                            ? await _Database.Voyages.ReadAsync(entry.TenantId, mission.VoyageId, token).ConfigureAwait(false)
                            : await _Database.Voyages.ReadAsync(mission.VoyageId, token).ConfigureAwait(false);
                    }
                }

                LandingConfiguration entryConfiguration = LandingConfigurationResolver.Resolve(_Settings, vessel, voyage);
                LandingConfiguration vesselConfiguration = LandingConfigurationResolver.Resolve(_Settings, vessel, null);
                return entryConfiguration.LandingMode == LandingModeEnum.LocalMerge
                    || vesselConfiguration.LandingMode == LandingModeEnum.LocalMerge;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not resolve the landing mode for " + entry.Id +
                    "; treating local-only target commits as landed work: " + ex.Message);
                return true;
            }
        }

        /// <summary>
        /// Summarize the commits reachable from <paramref name="localHead"/> but not from
        /// <paramref name="remoteRef"/>: their count and the first few ids.
        /// </summary>
        private async Task<string> DescribeLocalOnlyCommitsAsync(string repoPath, string remoteRef, string localHead, CancellationToken token)
        {
            GitProcessResult count = await RunGitCapturingAsync(
                repoPath, token, "rev-list", "--count", remoteRef + ".." + localHead).ConfigureAwait(false);
            GitProcessResult list = await RunGitCapturingAsync(
                repoPath, token, "rev-list", "--max-count=10", remoteRef + ".." + localHead).ConfigureAwait(false);
            string total = count.ExitCode == 0 ? count.StandardOutput.Trim() : "unknown";
            List<string> ids = new List<string>();
            if (list.ExitCode == 0)
            {
                foreach (string line in list.StandardOutput.Split('\n'))
                {
                    string id = line.Trim();
                    if (id.Length > 0) ids.Add(id);
                }
            }

            return total + " local-only commit(s)" + (ids.Count > 0 ? ": " + String.Join(", ", ids) : "");
        }

        private async Task MergeIntegrationWorktreeAsync(MergeEntry entry, CancellationToken token)
        {
            string integrationPath = GetIntegrationPath(entry);
            string entryTag = entry.Id + " branch " + entry.BranchName;
            string headBeforeMerge = await ResolveCommitAsync(integrationPath, "HEAD", token).ConfigureAwait(false);
            entry.TestOutput = null;
            List<string> resolvedMarkdown = new List<string>();

            // The integration worktree is cut from a bare repo where a mission branch usually exists
            // only as a remote-tracking ref. Git exits 1 for an unresolvable ref ("not something we
            // can merge"), which is indistinguishable by exit code alone from a real content
            // conflict, so an unmergeable name used to be reported as "Merge conflict with <target>"
            // with an empty conflicted-file list. Resolve the name to a real ref up front instead.
            string? mergeRef = await ResolveMergeRefAsync(integrationPath, entry.BranchName, token).ConfigureAwait(false);
            if (String.IsNullOrEmpty(mergeRef))
            {
                // A branch deleted by branch cleanup after its work already landed is not a failure:
                // a drain that raced the landing can queue it again. When the mission's recorded
                // commit is already in the target, the entry has nothing to do and is cancelled with
                // that reason instead of raising a failed merge.
                string? landedCommit = await ResolveAlreadyLandedCommitAsync(entry, integrationPath, token).ConfigureAwait(false);
                if (!String.IsNullOrEmpty(landedCommit))
                {
                    _Logging.Info(_Header + "branch not found but work already landed for " + entryTag + " (commit " + landedCommit + ")");
                    entry.Status = MergeStatusEnum.Cancelled;
                    entry.TestOutput = "Branch " + entry.BranchName + " no longer exists and its mission commit " + landedCommit
                        + " is already in " + entry.TargetBranch + "; the work landed through another entry, so there is nothing to merge.";
                    entry.CompletedUtc = DateTime.UtcNow;
                    entry.LastUpdateUtc = DateTime.UtcNow;
                    await _Database.MergeEntries.UpdateAsync(entry, token).ConfigureAwait(false);
                    await UpdateLandingJobFromEntryAsync(entry, entry.TestOutput, token).ConfigureAwait(false);
                    await ReconcileLandedBranchMissionsAsync(entry, "Work already landed; merge queue entry " + entry.Id + " cancelled", token).ConfigureAwait(false);
                    await CleanupWorktreeAsync(entry, integrationPath, token).ConfigureAwait(false);
                    return;
                }

                _Logging.Warn(_Header + "merge failed (branch not found) for " + entryTag);

                MergeFailureContext missingContext = new MergeFailureContext
                {
                    GitExitCode = 1,
                    GitStandardOutput = String.Empty,
                    GitStandardError = "branch " + entry.BranchName + " resolves to no local or remote-tracking ref",
                    ConflictedFiles = new List<string>(),
                    DiffLineCount = 0
                };
                ApplyClassification(entry, missingContext);

                entry.Status = MergeStatusEnum.Failed;
                entry.TestOutput = "Branch " + entry.BranchName + " was not found in the repository as a local branch or as origin/" +
                    entry.BranchName + ", so there was nothing to merge into " + entry.TargetBranch + ".";
                entry.CompletedUtc = DateTime.UtcNow;
                entry.LastUpdateUtc = DateTime.UtcNow;
                await _Database.MergeEntries.UpdateAsync(entry, token).ConfigureAwait(false);
                await UpdateLandingJobFromEntryAsync(entry, entry.TestOutput, token).ConfigureAwait(false);
                await CleanupWorktreeAsync(entry, integrationPath, token).ConfigureAwait(false);
                FireRecoveryHandlerForEntry(entry.Id);
                return;
            }

            Vessel? generatedVessel = await _Database.Vessels.ReadAsync(entry.VesselId, token).ConfigureAwait(false);
            if (generatedVessel?.GeneratedArtifacts != null)
            {
                Mission? generatedMission = String.IsNullOrWhiteSpace(entry.MissionId) ? null
                    : await _Database.Missions.ReadAsync(entry.MissionId, token).ConfigureAwait(false);
                if (generatedMission == null || GeneratedArtifactPreparer == null)
                {
                    await TransitionEntryToFailureAsync(entry, "generated_artifacts_preparer_unavailable", token, fireRecovery: false).ConfigureAwait(false);
                    await CleanupWorktreeAsync(entry, integrationPath, token).ConfigureAwait(false);
                    return;
                }
                GeneratedArtifactLandingResult generated = await GeneratedArtifactPreparer(generatedMission, entry.TargetBranch, token).ConfigureAwait(false);
                if (generated.Outcome == "ReviewRequired")
                {
                    await ParkGeneratedCandidateAsync(entry, generatedMission, generated.Reason ?? "generated_candidate_review_pending", token).ConfigureAwait(false);
                    await CleanupWorktreeAsync(entry, integrationPath, token).ConfigureAwait(false);
                    return;
                }
                if (generated.Outcome == "Failed")
                {
                    if (GeneratedArtifactReviewRule.IsTemporaryPreparationWait(generated.Reason))
                    {
                        await ParkGeneratedCandidateAsync(entry, generatedMission, generated.Reason!, token).ConfigureAwait(false);
                        await CleanupWorktreeAsync(entry, integrationPath, token).ConfigureAwait(false);
                        return;
                    }
                    await TransitionEntryToFailureAsync(entry, generated.Reason ?? "generated_preparation_failed", token, fireRecovery: false).ConfigureAwait(false);
                    await CleanupWorktreeAsync(entry, integrationPath, token).ConfigureAwait(false);
                    return;
                }
                if (generated.Outcome == "Regenerated")
                {
                    string baseCommit = await ResolveCommitAsync(integrationPath, "HEAD", token).ConfigureAwait(false);
                    if (generated.TargetBaseCommit != baseCommit)
                    {
                        await PersistStatusAsync(entry, MergeStatusEnum.Rebasing, token).ConfigureAwait(false);
                        await CleanupWorktreeAsync(entry, integrationPath, token).ConfigureAwait(false);
                        return;
                    }
                    mergeRef = generated.CandidateCommit!;
                }
            }

            if (await RefuseMissingCapturedCommitAsync(entry, integrationPath, mergeRef, token).ConfigureAwait(false))
            {
                await CleanupWorktreeAsync(entry, integrationPath, token).ConfigureAwait(false);
                return;
            }

            bool alreadyMerged = await IsAncestorAsync(integrationPath, mergeRef, "HEAD", token).ConfigureAwait(false);

            if (!alreadyMerged)
            {
                // A branch that has the integration HEAD as an ancestor is a strict descendant, so it
                // lands as a fast-forward: a pure ref update with no merge commit and no tree work.
                // Forcing --no-ff there only manufactures a commit that can fail for reasons that are
                // not conflicts at all (absent committer identity, signing), which the caller below
                // then reported as a merge conflict on a branch that had nothing to conflict with.
                bool canFastForward = await IsAncestorAsync(integrationPath, "HEAD", mergeRef, token).ConfigureAwait(false);
                MergeAttemptResult mergeAttempt = canFastForward
                    ? await FastForwardBranchAsync(integrationPath, mergeRef, token, generatedVessel?.AutoResolveAddOnlyMarkdown ?? true, resolvedMarkdown.Add).ConfigureAwait(false)
                    : await MergeBranchAsync(integrationPath, mergeRef, token, generatedVessel?.AutoResolveAddOnlyMarkdown ?? true, resolvedMarkdown.Add).ConfigureAwait(false);
                if (!mergeAttempt.Ok)
                {
                    // git exits 1 when the merge stopped on conflicting content and 128 for fatal
                    // errors (bad identity, signing, corrupt ref). Only the former is a conflict.
                    // git also exits 1 when it cannot resolve the ref at all, so exclude that
                    // message explicitly rather than calling it a conflict. The conflicted-file
                    // list was read before `merge --abort` reset the worktree.
                    bool unmergeableRef =
                        (mergeAttempt.StandardError ?? String.Empty).Contains("not something we can merge", StringComparison.OrdinalIgnoreCase) ||
                        (mergeAttempt.StandardOutput ?? String.Empty).Contains("not something we can merge", StringComparison.OrdinalIgnoreCase);
                    bool isContentConflict = mergeAttempt.GitExitCode == 1 && !unmergeableRef;
                    _Logging.Warn(_Header + (isContentConflict ? "merge conflict for " : "merge failed (not a conflict) for ") +
                        entryTag + " gitExitCode=" + mergeAttempt.GitExitCode);

                    List<string> conflictedFiles = mergeAttempt.ConflictedFiles;
                    int diffLineCount = await ComputeDiffLineCountAsync(integrationPath, entry.TargetBranch, entry.BranchName, token).ConfigureAwait(false);
                    MergeFailureContext mergeContext = new MergeFailureContext
                    {
                        GitExitCode = mergeAttempt.GitExitCode,
                        GitStandardOutput = mergeAttempt.StandardOutput,
                        GitStandardError = mergeAttempt.StandardError,
                        ConflictedFiles = conflictedFiles,
                        DiffLineCount = diffLineCount
                    };
                    ApplyClassification(entry, mergeContext);

                    entry.Status = MergeStatusEnum.Failed;
                    entry.TestOutput = isContentConflict
                        ? "integration_merge_failed: Merge conflict with " + entry.TargetBranch
                        : "Merge of " + entry.BranchName + " into " + entry.TargetBranch +
                          " failed without conflicting content (git exit " + mergeAttempt.GitExitCode + "): " +
                          SummarizeGitFailure(mergeAttempt);
                    entry.CompletedUtc = DateTime.UtcNow;
                    entry.LastUpdateUtc = DateTime.UtcNow;
                    await _Database.MergeEntries.UpdateAsync(entry, token).ConfigureAwait(false);
                    await UpdateLandingJobFromEntryAsync(entry, entry.TestOutput, token).ConfigureAwait(false);
                    await CleanupWorktreeAsync(entry, integrationPath, token).ConfigureAwait(false);
                    // A parallel slice gets one bounded rework round for a content conflict before the
                    // recovery handler sees the failure. The rework closes the entry itself.
                    if (await TryLandingConflictReworkAsync(entry, isContentConflict, conflictedFiles, token).ConfigureAwait(false))
                        return;
                    FireRecoveryHandlerForEntry(entry.Id);
                    return;
                }
            }

            string markdownResolution = await LandingMarkdownResolution.RecordAsync(_Database, _Settings,
                entry.MissionId, entry.VesselId, entry.Id, resolvedMarkdown, token, message => _Logging.Warn(_Header + message)).ConfigureAwait(false);
            if (!String.IsNullOrEmpty(markdownResolution))
            {
                entry.TestOutput = CombineTestOutput(markdownResolution, entry.TestOutput ?? String.Empty);
                entry.LastUpdateUtc = DateTime.UtcNow;
                await _Database.MergeEntries.UpdateAsync(entry, token).ConfigureAwait(false);
            }

            string integrationHeadAfterMerge = await ResolveCommitAsync(integrationPath, "HEAD", token).ConfigureAwait(false);
            string targetHead = await ResolveCommitAsync(integrationPath, entry.TargetBranch, token).ConfigureAwait(false);
            if (String.Equals(targetHead, integrationHeadAfterMerge, StringComparison.OrdinalIgnoreCase) ||
                (!alreadyMerged && String.Equals(headBeforeMerge, integrationHeadAfterMerge, StringComparison.OrdinalIgnoreCase)))
            {
                // A branch already contained in the target whose mission commit is also there
                // landed before this entry ran, for example through a direct LocalMerge landing
                // of the same mission. That is resolved as already landed, not failed as a no-op.
                // A mission without a recorded commit keeps the no-op failure: an empty branch
                // proves no work, while a recorded commit on the target proves landed work. On a
                // vessel that lands by pushing, the commit must also be on origin: a local target
                // that could not be reset may be stale-ahead, and its content is not landed.
                if (alreadyMerged)
                {
                    string? landedCommit = await ResolveAlreadyLandedCommitAsync(entry, integrationPath, token).ConfigureAwait(false);
                    if (!String.IsNullOrEmpty(landedCommit) &&
                        (await IsAncestorAsync(integrationPath, landedCommit!, "refs/remotes/origin/" + entry.TargetBranch, token).ConfigureAwait(false) ||
                         await TargetHoldsUnpushedLandingsAsync(entry, token).ConfigureAwait(false)))
                    {
                        _Logging.Info(_Header + "work already landed for " + entryTag + " (commit " + landedCommit + ")");
                        entry.Status = MergeStatusEnum.Cancelled;
                        entry.TestOutput = "Branch " + entry.BranchName + " and its mission commit " + landedCommit
                            + " are already in " + entry.TargetBranch + "; the work landed before this entry ran, so there is nothing to merge.";
                        entry.CompletedUtc = DateTime.UtcNow;
                        entry.LastUpdateUtc = DateTime.UtcNow;
                        await _Database.MergeEntries.UpdateAsync(entry, token).ConfigureAwait(false);
                        await UpdateLandingJobFromEntryAsync(entry, entry.TestOutput, token).ConfigureAwait(false);
                        await ReconcileLandedBranchMissionsAsync(entry, "Work already landed; merge queue entry " + entry.Id + " cancelled", token).ConfigureAwait(false);
                        await CleanupWorktreeAsync(entry, integrationPath, token).ConfigureAwait(false);
                        return;
                    }
                }

                string failureReason = "No-op merge queue entry: branch " + entry.BranchName +
                    " does not advance target branch " + entry.TargetBranch +
                    " (HEAD remains " + integrationHeadAfterMerge + ")";
                _Logging.Warn(_Header + failureReason + " for " + entryTag);
                await TransitionEntryToFailureAsync(entry, failureReason, token, fireRecovery: false).ConfigureAwait(false);
                await CleanupWorktreeAsync(entry, integrationPath, token).ConfigureAwait(false);
            }
        }

        private async Task TestIntegrationWorktreeAsync(MergeEntry entry, CancellationToken token)
        {
            string integrationPath = GetIntegrationPath(entry);
            string entryTag = entry.Id + " branch " + entry.BranchName;
            LandingEvidence evidence = await _LandingEvidence.CollectAsync(
                entry.VesselId,
                entry.TenantId,
                integrationPath,
                entry.TargetBranch,
                token).ConfigureAwait(false);
            if (!evidence.Available)
            {
                string refusal = evidence.FormatRefusal();
                _Logging.Warn(_Header + "landing refused for " + entryTag + ": " + refusal);
                await TransitionEntryToFailureAsync(entry, refusal, token, fireRecovery: false).ConfigureAwait(false);
                await CleanupWorktreeAsync(entry, integrationPath, token).ConfigureAwait(false);
                return;
            }

            DockBoundaryScanResult boundaryResult = await ScanDockBoundaryAsync(entry, evidence, token).ConfigureAwait(false);
            if (!boundaryResult.Passed)
            {
                string failureReason = FormatDockBoundaryFailureReason(
                    boundaryResult,
                    evidence.Vessel?.Name ?? entry.VesselId ?? "unknown",
                    !String.IsNullOrEmpty(entry.MissionId));
                _Logging.Warn(_Header + "dock-boundary violation for " + entryTag + ": " + failureReason);
                await TransitionEntryToFailureAsync(entry, failureReason, token, fireRecovery: false).ConfigureAwait(false);
                await CleanupWorktreeAsync(entry, integrationPath, token).ConfigureAwait(false);
                return;
            }

            if (_IntegrationValidator != null)
            {
                IntegrationValidationResult validation = await ValidateQueueCandidateAsync(entry, evidence.Vessel, integrationPath, token).ConfigureAwait(false);
                if (!validation.AllowsPublication)
                {
                    _Logging.Warn(_Header + "integration candidate refused for " + entryTag + ": " + validation.Reason);
                    bool codeFailure = validation.Outcome == IntegrationValidationOutcomeEnum.Failed;
                    if (codeFailure)
                    {
                        int refusedDiffLineCount = await ComputeDiffLineCountAsync(integrationPath, entry.TargetBranch, entry.BranchName, token).ConfigureAwait(false);
                        ApplyClassification(entry, new MergeFailureContext
                        {
                            TestExitCode = 1,
                            TestOutput = validation.Reason,
                            ConflictedFiles = new List<string>(),
                            DiffLineCount = refusedDiffLineCount
                        });
                    }

                    // A failing combined tree is a code problem recovery can act on; a missing command or an
                    // unrunnable check is configuration, which a rescue cannot fix.
                    await TransitionEntryToFailureAsync(entry, TruncateOutput(validation.Reason), token, fireRecovery: codeFailure).ConfigureAwait(false);
                    await CleanupWorktreeAsync(entry, integrationPath, token).ConfigureAwait(false);
                    return;
                }
            }
            else
            {
                _Logging.Warn(_Header + "no integration validator is wired; " + entryTag + " is measured only by the configured merge-queue test command");
            }

            // An explicitly configured queue test command still runs in the integration worktree after the
            // shared validation: it is an extra gate the operator asked for, not a substitute for it.
            string testCommand = entry.TestCommand ?? _Settings.MergeQueueTestCommand ?? "";
            if (String.IsNullOrEmpty(testCommand)) return;

            TestResult testResult;
            using (await HostWideCommandLock.AcquireAsync(entry.Id, "merge-queue test for " + entryTag, entry.VesselId, token).ConfigureAwait(false))
            {
                testResult = await RunTestsAsync(integrationPath, testCommand, token).ConfigureAwait(false);
            }
            if (testResult.ExitCode != 0)
            {
                _Logging.Warn(_Header + "tests FAILED for " + entryTag + " (exit " + testResult.ExitCode + ")");

                int diffLineCount = await ComputeDiffLineCountAsync(integrationPath, entry.TargetBranch, entry.BranchName, token).ConfigureAwait(false);
                MergeFailureContext testContext = new MergeFailureContext
                {
                    TestExitCode = testResult.ExitCode,
                    TestOutput = testResult.Output,
                    ConflictedFiles = new List<string>(),
                    DiffLineCount = diffLineCount
                };
                ApplyClassification(entry, testContext);

                entry.Status = MergeStatusEnum.Failed;
                entry.TestExitCode = testResult.ExitCode;
                entry.TestOutput = CombineTestOutput(entry.TestOutput, testResult.Output);
                entry.CompletedUtc = DateTime.UtcNow;
                entry.LastUpdateUtc = DateTime.UtcNow;
                await _Database.MergeEntries.UpdateAsync(entry, token).ConfigureAwait(false);
                await UpdateLandingJobFromEntryAsync(entry, entry.TestOutput, token).ConfigureAwait(false);
                await CleanupWorktreeAsync(entry, integrationPath, token).ConfigureAwait(false);
                FireRecoveryHandlerForEntry(entry.Id);
                return;
            }

            _Logging.Info(_Header + "tests PASSED for " + entryTag);
        }

        /// <summary>
        /// Validate the integration commit this entry built through the shared validator.
        /// </summary>
        private async Task<IntegrationValidationResult> ValidateQueueCandidateAsync(MergeEntry entry, Vessel? vessel, string integrationPath, CancellationToken token)
        {
            if (vessel == null && !String.IsNullOrWhiteSpace(entry.VesselId))
                vessel = await _Database.Vessels.ReadAsync(entry.VesselId, token).ConfigureAwait(false);
            if (vessel == null)
            {
                return new IntegrationValidationResult
                {
                    Outcome = IntegrationValidationOutcomeEnum.Unavailable,
                    Reason = "integration_validation_unavailable: vessel " + (entry.VesselId ?? "(none)") + " could not be read, so the integration commit cannot be measured"
                };
            }

            string integrationCommit = await ResolveCommitAsync(integrationPath, "HEAD", token).ConfigureAwait(false);
            string? mergeRef = await ResolveMergeRefAsync(integrationPath, entry.BranchName, token).ConfigureAwait(false);
            string? sourceCommit = String.IsNullOrEmpty(mergeRef) ? null : await TryResolveCommitAsync(integrationPath, mergeRef!, token).ConfigureAwait(false);

            // A merge commit records the target it was built on as its first parent. A fast-forward has no
            // merge commit, so the base is where the target and the candidate meet.
            string? targetBase;
            if (await TryResolveCommitAsync(integrationPath, "HEAD^2", token).ConfigureAwait(false) != null)
            {
                targetBase = await TryResolveCommitAsync(integrationPath, "HEAD^1", token).ConfigureAwait(false);
            }
            else
            {
                GitProcessResult meet = await RunGitCapturingAsync(integrationPath, token, "merge-base", "refs/heads/" + entry.TargetBranch, "HEAD").ConfigureAwait(false);
                targetBase = meet.ExitCode == 0 && !String.IsNullOrWhiteSpace(meet.StandardOutput) ? meet.StandardOutput.Trim() : null;
            }

            IntegrationCandidate candidate = new IntegrationCandidate
            {
                MissionId = entry.MissionId,
                MergeEntryId = entry.Id,
                LandingPath = "MergeQueue",
                TargetBranch = entry.TargetBranch,
                SourceBranch = entry.BranchName,
                SourceCommit = sourceCommit,
                TargetBaseCommit = targetBase,
                IntegrationCommit = integrationCommit,
                TenantId = entry.TenantId,
                UserId = entry.UserId
            };
            return await _IntegrationValidator!.ValidateAsync(vessel, candidate, token).ConfigureAwait(false);
        }

        /// <summary>
        /// Why the entry's integration commit may not be published now, or null when it may.
        /// </summary>
        /// <remarks>
        /// Publication pushes the integration commit itself, so the published tree is the validated tree
        /// only when the latest recorded evidence for this entry allows publication and names exactly that
        /// commit, and neither the remote nor the local target holds work the commit does not contain.
        /// Evidence for a different commit, unreadable evidence, and a moved target all refuse, so a restart
        /// between validation and publication never publishes on evidence for another candidate. Git's own
        /// refusal of a non-fast-forward push covers a move after this read.
        /// </remarks>
        private async Task<string?> DescribeUnpublishableCandidateAsync(MergeEntry entry, string repoPath, CancellationToken token)
        {
            string integrationBranch = GetIntegrationBranch(entry);
            string? integrationHead = await TryResolveCommitAsync(repoPath, "refs/heads/" + integrationBranch, token).ConfigureAwait(false);
            if (String.IsNullOrWhiteSpace(integrationHead))
                return "the integration branch " + integrationBranch + " does not resolve";

            IntegrationValidationResult? evidence = await _IntegrationValidator!.ReadLatestMergeEntryEvidenceAsync(entry.Id, token).ConfigureAwait(false);
            if (evidence == null)
                return "no readable integration evidence names candidate " + integrationHead;
            if (!evidence.AllowsPublication)
                return "the latest integration evidence refused publication (" + evidence.Outcome + ")";
            if (!String.Equals(evidence.Candidate.IntegrationCommit, integrationHead, StringComparison.OrdinalIgnoreCase))
                return "the integration evidence names candidate " + evidence.Candidate.IntegrationCommit + ", not " + integrationHead;

            try
            {
                await TargetBranchFetch.FetchAsync(_Git, repoPath, entry.TargetBranch, _Logging, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return "the remote target could not be fetched to confirm it has not moved: " + ex.Message;
            }

            string? originHead = await TryResolveCommitAsync(repoPath, "refs/remotes/origin/" + entry.TargetBranch, token).ConfigureAwait(false);
            if (!String.IsNullOrWhiteSpace(originHead) && !await IsAncestorAsync(repoPath, originHead!, integrationHead!, token).ConfigureAwait(false))
                return "origin/" + entry.TargetBranch + " moved to " + originHead + ", which candidate " + integrationHead + " does not contain";

            string? localHead = await TryResolveCommitAsync(repoPath, "refs/heads/" + entry.TargetBranch, token).ConfigureAwait(false);
            if (!String.IsNullOrWhiteSpace(localHead) && !await IsAncestorAsync(repoPath, localHead!, integrationHead!, token).ConfigureAwait(false))
                return entry.TargetBranch + " moved to " + localHead + ", which candidate " + integrationHead + " does not contain";

            return null;
        }

        /// <summary>
        /// Send an entry whose candidate may not be published back to Rebasing, so it is rebuilt on the
        /// current target and validated again. Bounded by <see cref="ArmadaSettings.MaxLandingRetries"/>
        /// through the landing job's retry count; past the bound the entry fails with the reason.
        /// </summary>
        private async Task<bool> RebuildStaleCandidateAsync(MergeEntry entry, string stale, CancellationToken token)
        {
            LandingJob job = await EnsureLandingJobAsync(entry, token).ConfigureAwait(false);
            int maxRetries = _Settings.MaxLandingRetries;
            if (job.RetryCount >= maxRetries)
            {
                string reason = "target_branch_drift_retry_exhausted: maxLandingRetries=" + maxRetries + "; the candidate was not published: " + stale;
                _Logging.Warn(_Header + reason + " for " + entry.Id);
                await TransitionEntryToFailureAsync(entry, reason, token, fireRecovery: false).ConfigureAwait(false);
                await CleanupWorktreeAsync(entry, GetIntegrationPath(entry), token).ConfigureAwait(false);
                return false;
            }

            job.RetryCount++;
            job.LastUpdateUtc = DateTime.UtcNow;
            await _Database.LandingJobs.UpdateAsync(job, token).ConfigureAwait(false);
            _Logging.Warn(_Header + "integration candidate for " + entry.Id + " may not be published: " + stale
                + "; rebuilding and validating again (retry " + job.RetryCount + " of " + maxRetries + ")");
            await PersistStatusAsync(entry, MergeStatusEnum.Rebasing, token).ConfigureAwait(false);
            return true;
        }

        private async Task PersistStatusAsync(MergeEntry entry, MergeStatusEnum status, CancellationToken token, bool startedTests = false)
        {
            entry.Status = status;
            entry.LastUpdateUtc = DateTime.UtcNow;
            if (startedTests && !entry.TestStartedUtc.HasValue)
            {
                entry.TestStartedUtc = entry.LastUpdateUtc;
            }
            await _Database.MergeEntries.UpdateAsync(entry, token).ConfigureAwait(false);
            await UpdateLandingJobFromEntryAsync(entry, null, token).ConfigureAwait(false);
        }

        private async Task<LandingJob> EnsureLandingJobAsync(MergeEntry entry, CancellationToken token)
        {
            LandingJob? job = await _Database.LandingJobs.ReadByMergeEntryAsync(entry.Id, token).ConfigureAwait(false);
            if (job != null) return job;

            job = new LandingJob();
            job.TenantId = entry.TenantId;
            job.UserId = entry.UserId;
            job.MergeEntryId = entry.Id;
            job.MissionId = entry.MissionId;
            job.VesselId = entry.VesselId;
            job.BranchName = entry.BranchName;
            job.TargetBranch = entry.TargetBranch;
            job.State = ToLandingJobState(entry.Status);
            job.CreatedUtc = entry.CreatedUtc;
            job.LastUpdateUtc = entry.LastUpdateUtc;
            job.StartedUtc = IsStartedLandingState(job.State) ? entry.LastUpdateUtc : null;
            job.CompletedUtc = IsTerminalLandingState(job.State) ? entry.CompletedUtc ?? entry.LastUpdateUtc : null;
            job.LastError = entry.Status == MergeStatusEnum.Failed ? entry.TestOutput : null;
            return await _Database.LandingJobs.CreateAsync(job, token).ConfigureAwait(false);
        }

        private async Task EnsureLandingJobsForStatesAsync(List<LandingJobStateEnum> states, CancellationToken token)
        {
            foreach (LandingJobStateEnum state in states)
            {
                MergeStatusEnum status = ToMergeStatus(state);
                List<MergeEntry> entries = await _Database.MergeEntries.EnumerateByStatusAsync(status, token).ConfigureAwait(false);
                foreach (MergeEntry entry in entries)
                {
                    await EnsureLandingJobAsync(entry, token).ConfigureAwait(false);
                }
            }
        }

        private async Task<MergeEntry?> LoadEntryFromLandingJobAsync(LandingJob job, CancellationToken token)
        {
            MergeEntry? entry = await _Database.MergeEntries.ReadAsync(job.MergeEntryId, token).ConfigureAwait(false);
            if (entry == null)
            {
                job.State = LandingJobStateEnum.Failed;
                job.CompletedUtc = DateTime.UtcNow;
                job.LastError = "Merge entry " + job.MergeEntryId + " is missing during landing recovery";
                await _Database.LandingJobs.UpdateAsync(job, token).ConfigureAwait(false);
                return null;
            }

            return await SyncEntryToLandingJobAsync(entry, job, token).ConfigureAwait(false);
        }

        private async Task<MergeEntry> SyncEntryToLandingJobAsync(MergeEntry entry, LandingJob job, CancellationToken token)
        {
            MergeStatusEnum jobStatus = ToMergeStatus(job.State);
            if (entry.Status != jobStatus)
            {
                entry.Status = jobStatus;
                entry.LastUpdateUtc = DateTime.UtcNow;
                await _Database.MergeEntries.UpdateAsync(entry, token).ConfigureAwait(false);
            }

            return entry;
        }

        private async Task UpdateLandingJobFromEntryAsync(MergeEntry entry, string? lastError, CancellationToken token)
        {
            LandingJob job = await EnsureLandingJobAsync(entry, token).ConfigureAwait(false);
            LandingJobStateEnum state = ToLandingJobState(entry.Status);

            job.TenantId = entry.TenantId;
            job.UserId = entry.UserId;
            job.MissionId = entry.MissionId;
            job.VesselId = entry.VesselId;
            job.BranchName = entry.BranchName;
            job.TargetBranch = entry.TargetBranch;
            job.State = state;
            if (IsStartedLandingState(state) && !job.StartedUtc.HasValue)
            {
                job.StartedUtc = entry.LastUpdateUtc;
            }
            if (IsTerminalLandingState(state))
            {
                job.CompletedUtc = entry.CompletedUtc ?? entry.LastUpdateUtc;
            }
            if (!String.IsNullOrEmpty(lastError))
            {
                job.LastError = lastError;
            }
            else if (state != LandingJobStateEnum.Failed)
            {
                job.LastError = null;
            }

            await _Database.LandingJobs.UpdateAsync(job, token).ConfigureAwait(false);
        }

        private static bool IsLandingState(MergeStatusEnum status)
        {
            return status == MergeStatusEnum.Queued
                || status == MergeStatusEnum.Rebasing
                || status == MergeStatusEnum.Merging
                || status == MergeStatusEnum.Testing
                || status == MergeStatusEnum.Passed
                || status == MergeStatusEnum.Pushing
                || status == MergeStatusEnum.CreatingPR;
        }

        private static int LandingStateRank(MergeStatusEnum status)
        {
            if (status == MergeStatusEnum.Queued) return 1;
            return 0;
        }

        private static int LandingStateRank(LandingJobStateEnum state)
        {
            if (state == LandingJobStateEnum.Queued) return 1;
            return 0;
        }

        private static LandingJobStateEnum ToLandingJobState(MergeStatusEnum status)
        {
            return status switch
            {
                MergeStatusEnum.Queued => LandingJobStateEnum.Queued,
                MergeStatusEnum.Rebasing => LandingJobStateEnum.Rebasing,
                MergeStatusEnum.Merging => LandingJobStateEnum.Merging,
                MergeStatusEnum.Testing => LandingJobStateEnum.Testing,
                MergeStatusEnum.Passed => LandingJobStateEnum.Passed,
                MergeStatusEnum.Pushing => LandingJobStateEnum.Pushing,
                MergeStatusEnum.CreatingPR => LandingJobStateEnum.CreatingPR,
                MergeStatusEnum.Landed => LandingJobStateEnum.Landed,
                MergeStatusEnum.Failed => LandingJobStateEnum.Failed,
                MergeStatusEnum.PullRequestOpen => LandingJobStateEnum.PullRequestOpen,
                MergeStatusEnum.Cancelled => LandingJobStateEnum.Cancelled,
                _ => LandingJobStateEnum.Failed
            };
        }

        private static MergeStatusEnum ToMergeStatus(LandingJobStateEnum state)
        {
            return state switch
            {
                LandingJobStateEnum.Queued => MergeStatusEnum.Queued,
                LandingJobStateEnum.Rebasing => MergeStatusEnum.Rebasing,
                LandingJobStateEnum.Merging => MergeStatusEnum.Merging,
                LandingJobStateEnum.Testing => MergeStatusEnum.Testing,
                LandingJobStateEnum.Passed => MergeStatusEnum.Passed,
                LandingJobStateEnum.Pushing => MergeStatusEnum.Pushing,
                LandingJobStateEnum.CreatingPR => MergeStatusEnum.CreatingPR,
                LandingJobStateEnum.Landed => MergeStatusEnum.Landed,
                LandingJobStateEnum.Failed => MergeStatusEnum.Failed,
                LandingJobStateEnum.PullRequestOpen => MergeStatusEnum.PullRequestOpen,
                LandingJobStateEnum.Cancelled => MergeStatusEnum.Cancelled,
                _ => MergeStatusEnum.Failed
            };
        }

        private static bool IsStartedLandingState(LandingJobStateEnum state)
        {
            return state != LandingJobStateEnum.Queued;
        }

        private static bool IsTerminalLandingState(LandingJobStateEnum state)
        {
            return state == LandingJobStateEnum.Landed
                || state == LandingJobStateEnum.Failed
                || state == LandingJobStateEnum.PullRequestOpen
                || state == LandingJobStateEnum.Cancelled;
        }

        private string GetIntegrationBranch(MergeEntry entry)
        {
            return "armada/merge-queue/" + entry.Id;
        }

        private string GetIntegrationPath(MergeEntry entry)
        {
            return Path.Combine(_Settings.DocksDirectory, "_merge-queue", entry.Id);
        }

        /// <inheritdoc />
        public async Task<bool> TryOpenPullRequestForRecoveryAsync(string mergeEntryId, CancellationToken token = default)
        {
            if (String.IsNullOrEmpty(mergeEntryId)) throw new ArgumentNullException(nameof(mergeEntryId));

            MergeEntry? entry = await _Database.MergeEntries.ReadAsync(mergeEntryId, token).ConfigureAwait(false);
            if (entry == null)
            {
                _Logging.Warn(_Header + "PR-fallback recovery: entry not found " + mergeEntryId);
                return false;
            }

            string? repoPath = await GetRepoPathAsync(entry, token).ConfigureAwait(false);
            if (String.IsNullOrEmpty(repoPath))
            {
                _Logging.Warn(_Header + "PR-fallback recovery: repo path missing for " + mergeEntryId);
                return false;
            }

            HarborQueueContext? harbor = await ReadHarborQueueContextAsync(entry, token).ConfigureAwait(false);
            if (harbor != null)
            {
                if (String.IsNullOrEmpty(entry.AuditCriticalTrigger))
                {
                    entry.AuditCriticalTrigger = "recovery_exhausted";
                    entry.LastUpdateUtc = DateTime.UtcNow;
                    await _Database.MergeEntries.UpdateAsync(entry, token).ConfigureAwait(false);
                }
                Dock? integration = await ReadHarborIntegrationAsync(entry, token).ConfigureAwait(false);
                if (integration == null)
                {
                    await PrepareHarborIntegrationAsync(entry, harbor, token).ConfigureAwait(false);
                    integration = await ReadHarborIntegrationAsync(entry, token).ConfigureAwait(false);
                }
                if (integration == null) return false;
                entry.Status = MergeStatusEnum.CreatingPR;
                return await OpenHarborPullRequestAsync(entry, integration, token).ConfigureAwait(false);
            }

            // Force the trigger so TryOpenPullRequestAsync's internal callers and the
            // outbound PR body both reflect the recovery reason. This is idempotent --
            // the existing trigger is preserved if it is already set to a recovery
            // marker.
            if (String.IsNullOrEmpty(entry.AuditCriticalTrigger))
            {
                entry.AuditCriticalTrigger = "recovery_exhausted";
                entry.LastUpdateUtc = DateTime.UtcNow;
                try
                {
                    await _Database.MergeEntries.UpdateAsync(entry, token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _Logging.Warn(_Header + "PR-fallback recovery: stamp-trigger failed for " + mergeEntryId + ": " + ex.Message);
                }
            }

            return await TryOpenPullRequestAsync(entry, repoPath, forceChainedBase: false, token).ConfigureAwait(false);
        }

        /// <summary>
        /// PR-fallback path. Push the captain branch to origin and open a platform PR
        /// targeting either the vessel default branch or, when forceChainedBase is true OR
        /// the upstream dep is itself in PullRequestOpen, the upstream captain branch.
        /// On success the entry transitions to <see cref="MergeStatusEnum.PullRequestOpen"/>
        /// and the linked mission to <see cref="MissionStatusEnum.PullRequestOpen"/>.
        /// On failure the entry transitions to Failed and the mission to LandingFailed.
        /// Returns true when the entry was routed to PR (caller skips LandEntryAsync).
        /// </summary>
        private async Task<bool> TryOpenPullRequestAsync(MergeEntry entry, string repoPath, bool forceChainedBase, CancellationToken token)
        {
            if (_PullRequestServiceFactory == null) return false;

            if (!String.IsNullOrEmpty(entry.PrUrl))
            {
                await MarkExistingPullRequestOpenAsync(entry, token).ConfigureAwait(false);
                return true;
            }

            Vessel? vessel = !String.IsNullOrEmpty(entry.VesselId)
                ? await _Database.Vessels.ReadAsync(entry.VesselId, token).ConfigureAwait(false)
                : null;
            Mission? mission = !String.IsNullOrEmpty(entry.MissionId)
                ? await _Database.Missions.ReadAsync(entry.MissionId, token).ConfigureAwait(false)
                : null;

            if (vessel == null || mission == null)
            {
                _Logging.Warn(_Header + "PR-fallback skipped for " + entry.Id + ": vessel or mission missing");
                return false;
            }

            // Determine PR base. Force-chained takes priority. Otherwise consult the upstream
            // dep's most recent merge entry: if it's still in PullRequestOpen, base on the
            // upstream captain branch (chained PR) so reviewers see only THIS mission's diff.
            string baseBranch = entry.TargetBranch;
            if (forceChainedBase || !String.IsNullOrEmpty(mission.DependsOnMissionId))
            {
                MergeEntry? upstreamEntry = await ReadMostRecentMergeEntryAsync(mission.DependsOnMissionId, token).ConfigureAwait(false);
                if (forceChainedBase && upstreamEntry != null)
                    baseBranch = upstreamEntry.BranchName;
                else if (upstreamEntry != null && upstreamEntry.Status == MergeStatusEnum.PullRequestOpen)
                    baseBranch = upstreamEntry.BranchName;
            }

            // Detect platform from the vessel's repo URL (parsed once at PR-fallback time so
            // the hosted-git platform CLI choice mirrors `git remote get-url origin`).
            PullRequestPlatform platform;
            try
            {
                platform = OriginUrlParser.GetPlatform(vessel.RepoUrl ?? "");
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "PR-fallback platform detection failed for " + entry.Id + ": " + ex.Message);
                await TransitionEntryToFailureAsync(entry, "PR-fallback failed: " + ex.Message, token).ConfigureAwait(false);
                return false;
            }

            if (await RefuseMissingCapturedCommitAsync(entry, repoPath, entry.BranchName, token).ConfigureAwait(false))
                return false;

            // Push captain branch to origin so the PR has a remote head to target.
            try
            {
                await _Git.PushRefSpecAsync(repoPath, entry.BranchName, entry.BranchName, token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "PR-fallback push failed for " + entry.Id + ": " + ex.Message);
                await TransitionEntryToFailureAsync(entry, "PR-fallback push failed: " + ex.Message, token).ConfigureAwait(false);
                return false;
            }

            // Resolve the platform-specific service. Working directory = vessel's normal
            // working tree (where `gh` / `glab` find the repo + auth context).
            string workingDirectory = vessel.WorkingDirectory ?? repoPath;
            IPullRequestService prService = _PullRequestServiceFactory(platform, workingDirectory);

            string title = mission.Title;
            string body = "Auto-routed to PR review by Armada merge queue.\n\n"
                + "Critical trigger: " + entry.AuditCriticalTrigger + "\n"
                + "Mission: " + mission.Id + "\n"
                + "Vessel: " + vessel.Name;

            string prUrl;
            try
            {
                prUrl = await prService.CreateAsync(entry.BranchName, baseBranch, title, body, token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "PR-fallback create failed for " + entry.Id + ": " + ex.Message);
                await TransitionEntryToFailureAsync(entry, "PR-fallback create failed: " + ex.Message, token).ConfigureAwait(false);
                return false;
            }

            entry.Status = MergeStatusEnum.PullRequestOpen;
            entry.PrUrl = prUrl;
            entry.PrBaseBranch = baseBranch;
            entry.LastUpdateUtc = DateTime.UtcNow;
            await _Database.MergeEntries.UpdateAsync(entry, token).ConfigureAwait(false);
            await UpdateLandingJobFromEntryAsync(entry, null, token).ConfigureAwait(false);
            _Logging.Info(_Header + "opened PR for " + entry.Id + " (" + platform + ", base=" + baseBranch + "): " + prUrl);

            // Also stamp the URL on the mission record so the existing
            // HandleReconcilePullRequestAsync health-check loop (which scans for
            // PullRequestOpen missions with PrUrl != null) picks this up and flips
            // the mission to Complete once the PR merges.
            mission.Status = MissionStatusEnum.PullRequestOpen;
            mission.PrUrl = prUrl;
            mission.LastUpdateUtc = DateTime.UtcNow;
            await MissionStatusWrites.WriteAsync(_Database.Missions, mission, _Logging, token).ConfigureAwait(false);

            return true;
        }

        /// <summary>
        /// PR-merge reconciliation pass for entries currently in PullRequestOpen. Walks
        /// every such entry, checks whether the linked mission has reached Complete (the
        /// existing PR-mode reconciler in MissionLandingHandler flips the mission as soon
        /// as <c>gh pr view --json state</c> reports merged), and flips the merge entry
        /// to Landed when the mission has caught up. The captain branch then becomes
        /// eligible for cleanup on the next merge-queue tick that touches the entry.
        /// </summary>
        /// <remarks>
        /// Idempotent: entries already Landed or Cancelled are skipped. Safe to call
        /// from the admiral health-check loop alongside
        /// <see cref="IAdmiralService.HealthCheckAsync"/>.
        /// </remarks>
        public async Task<int> ReconcilePullRequestEntriesAsync(CancellationToken token = default)
        {
            int reconciledCount = 0;
            List<MergeEntry> open;
            try
            {
                open = await _Database.MergeEntries.EnumerateByStatusAsync(MergeStatusEnum.PullRequestOpen, token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "PR reconciler: enumeration failed: " + ex.Message);
                return 0;
            }

            foreach (MergeEntry entry in open)
            {
                if (String.IsNullOrEmpty(entry.MissionId)) continue;
                Mission? mission = null;
                try
                {
                    mission = await _Database.Missions.ReadAsync(entry.MissionId, token).ConfigureAwait(false);
                }
                catch { /* best-effort; skip on read errors */ }
                if (mission == null) continue;
                if (mission.Status != MissionStatusEnum.Complete) continue;

                entry.Status = MergeStatusEnum.Landed;
                entry.CompletedUtc = DateTime.UtcNow;
                entry.LastUpdateUtc = DateTime.UtcNow;
                try
                {
                    await _Database.MergeEntries.UpdateAsync(entry, token).ConfigureAwait(false);
                    await UpdateLandingJobFromEntryAsync(entry, null, token).ConfigureAwait(false);
                    reconciledCount++;
                    _Logging.Info(_Header + "PR reconciler: entry " + entry.Id + " landed (linked mission " + mission.Id + " merged)");
                    FireIndexRefreshForVessel(entry.VesselId);
                }
                catch (Exception ex)
                {
                    _Logging.Warn(_Header + "PR reconciler: failed to land entry " + entry.Id + ": " + ex.Message);
                }
            }

            return reconciledCount;
        }

        /// <summary>
        /// Look up the most recent merge entry for an upstream mission. Used by the
        /// PR-fallback gate (chained-PR base resolution) and by the on-land rebase check.
        /// Returns null when the mission has no merge entries yet. The implementation
        /// scans all entries -- typical volume is one entry per mission so the cost is
        /// negligible; revisit if merge_queue grows large.
        /// </summary>
        private async Task<MergeEntry?> ReadMostRecentMergeEntryAsync(string? missionId, CancellationToken token)
        {
            if (String.IsNullOrEmpty(missionId)) return null;
            try
            {
                List<MergeEntry> entries = await _Database.MergeEntries.EnumerateAsync(token).ConfigureAwait(false);
                MergeEntry? mostRecent = null;
                foreach (MergeEntry entry in entries)
                {
                    if (!String.Equals(entry.MissionId, missionId, StringComparison.Ordinal)) continue;
                    if (mostRecent == null || entry.CreatedUtc > mostRecent.CreatedUtc) mostRecent = entry;
                }
                return mostRecent;
            }
            catch
            {
                return null;
            }
        }

        private async Task<MergeEntry?> FindActiveEntryForBranchAsync(string? vesselId, string? branchName, string? targetBranch, CancellationToken token)
        {
            if (String.IsNullOrWhiteSpace(branchName)) return null;
            List<MergeEntry> entries = await _Database.MergeEntries.EnumerateAsync(token).ConfigureAwait(false);
            MergeEntry? oldest = null;
            foreach (MergeEntry candidate in entries)
            {
                if (IsTerminalMergeStatus(candidate.Status)) continue;
                if (!String.Equals(candidate.VesselId ?? String.Empty, vesselId ?? String.Empty, StringComparison.Ordinal)) continue;
                if (!String.Equals(candidate.BranchName, branchName, StringComparison.Ordinal)) continue;
                if (!String.Equals(candidate.TargetBranch, targetBranch, StringComparison.Ordinal)) continue;
                if (oldest == null || candidate.CreatedUtc < oldest.CreatedUtc) oldest = candidate;
            }
            return oldest;
        }

        /// <summary>
        /// Attach a mission's enqueue request to the branch's active entry. The entry follows the latest stage:
        /// while it is still Queued and the attaching mission is a later stage of the entry's mission (it depends
        /// on it, directly or through other stages), the entry is retargeted to that mission, whose work is the
        /// branch tip. Every attach is recorded as a <c>merge_queue.enqueue_attached</c> event naming both missions.
        /// </summary>
        private async Task AttachToActiveEntryAsync(MergeEntry active, Mission? mission, CancellationToken token)
        {
            if (mission == null || String.Equals(active.MissionId, mission.Id, StringComparison.Ordinal))
            {
                _Logging.Info(_Header + "branch " + active.BranchName + " -> " + active.TargetBranch + " already has active entry " + active.Id
                    + " for the same request; nothing new enqueued");
                return;
            }

            string? previousMissionId = active.MissionId;
            bool retargeted = false;
            if (active.Status == MergeStatusEnum.Queued && await IsLaterStageAsync(mission, previousMissionId, token).ConfigureAwait(false))
            {
                active.MissionId = mission.Id;
                active.LastUpdateUtc = DateTime.UtcNow;
                await _Database.MergeEntries.UpdateAsync(active, token).ConfigureAwait(false);
                await UpdateLandingJobFromEntryAsync(active, null, token).ConfigureAwait(false);
                retargeted = true;
                try
                {
                    await _JudgeFollowUps.AssociateForMergeEntryAsync(active, token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _Logging.Warn(_Header + "could not associate Judge follow-ups for entry " + active.Id + ": " + ex.Message);
                }
            }

            string message = "Mission " + mission.Id + " attached to active merge entry " + active.Id + " for branch " + active.BranchName
                + " -> " + active.TargetBranch + (retargeted
                    ? "; the entry now lands this mission, the later stage (was " + (previousMissionId ?? "none") + ")"
                    : "; the entry still lands mission " + (active.MissionId ?? "none"));
            _Logging.Info(_Header + message);

            try
            {
                ArmadaEvent evt = new ArmadaEvent("merge_queue.enqueue_attached", message);
                EventOwnerScope.ApplyFromMission(evt, mission);
                evt.EntityType = "merge_entry";
                evt.EntityId = active.Id;
                evt.MissionId = mission.Id;
                evt.VesselId = active.VesselId ?? mission.VesselId;
                evt.VoyageId = mission.VoyageId;
                evt.CaptainId = mission.CaptainId;
                evt.Payload = JsonSerializer.Serialize(new
                {
                    entryId = active.Id,
                    branchName = active.BranchName,
                    targetBranch = active.TargetBranch,
                    attachedMissionId = mission.Id,
                    entryMissionId = active.MissionId,
                    previousEntryMissionId = previousMissionId,
                    retargeted = retargeted
                });
                await _Database.Events.CreateAsync(evt, token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "error emitting merge_queue.enqueue_attached for entry " + active.Id + ": " + ex.Message);
            }
        }

        /// <summary>
        /// Whether <paramref name="candidate"/> is a later pipeline stage than <paramref name="currentMissionId"/>:
        /// it reaches that mission by following <c>DependsOnMissionId</c>. An entry with no mission takes any mission.
        /// </summary>
        private async Task<bool> IsLaterStageAsync(Mission candidate, string? currentMissionId, CancellationToken token)
        {
            if (String.IsNullOrEmpty(currentMissionId)) return true;
            HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
            string? predecessorId = candidate.DependsOnMissionId;
            while (!String.IsNullOrEmpty(predecessorId) && seen.Add(predecessorId))
            {
                if (String.Equals(predecessorId, currentMissionId, StringComparison.Ordinal)) return true;
                Mission? predecessor = await _Database.Missions.ReadAsync(predecessorId, token).ConfigureAwait(false);
                predecessorId = predecessor?.DependsOnMissionId;
            }
            return false;
        }

        /// <summary>
        /// Mark the missions whose work an entry proved landed as Complete: the entry's mission and every earlier
        /// stage on the same branch that still reads WorkProduced. An earlier stage's commit is an ancestor of the
        /// later stage's commit on that branch, so it landed too; left WorkProduced, the landing drain would enqueue
        /// it again on every sweep and each new entry would be cancelled as already landed.
        /// </summary>
        private async Task ReconcileLandedBranchMissionsAsync(MergeEntry entry, string reason, CancellationToken token, string? verifiedLandedCommit = null)
        {
            await ReconcileMissionStatusAsync(entry.MissionId, MissionStatusEnum.Complete, reason, token, entry.TenantId).ConfigureAwait(false);
            if (String.IsNullOrEmpty(entry.MissionId)) return;

            try
            {
                Mission? current = await _Database.Missions.ReadAsync(entry.MissionId, token).ConfigureAwait(false);
                if (entry.Status == MergeStatusEnum.Landed && current != null)
                {
                    string? target = verifiedLandedCommit;
                    if (String.IsNullOrWhiteSpace(target))
                    {
                        Vessel? vessel = await _Database.Vessels.ReadAsync(entry.VesselId!, token).ConfigureAwait(false);
                        if (!String.IsNullOrWhiteSpace(vessel?.LocalPath))
                        {
                            string? tip = await _Git.GetRevisionCommitShaAsync(vessel.LocalPath, entry.TargetBranch, token).ConfigureAwait(false);
                            if (!String.IsNullOrWhiteSpace(tip) && !String.IsNullOrWhiteSpace(current.CommitHash)
                                && await _Git.TryIsAncestorAsync(vessel.LocalPath, current.CommitHash, tip, token).ConfigureAwait(false) == true)
                                target = tip;
                        }
                    }
                    if (!String.IsNullOrWhiteSpace(target))
                        await MissionAttemptFactRecorder.RecordLandedAsync(_Database, current, target, entry.TargetBranch, _Logging, token).ConfigureAwait(false);
                    else _Logging.Warn(_Header + "landing fact unavailable for entry " + entry.Id + ": target commit is not verified");
                }
                HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
                string? predecessorId = current?.DependsOnMissionId;
                while (!String.IsNullOrEmpty(predecessorId) && seen.Add(predecessorId))
                {
                    Mission? predecessor = await _Database.Missions.ReadAsync(predecessorId, token).ConfigureAwait(false);
                    if (predecessor == null) break;
                    if (predecessor.Status == MissionStatusEnum.WorkProduced
                        && String.Equals(predecessor.BranchName, entry.BranchName, StringComparison.Ordinal))
                    {
                        await ReconcileMissionStatusAsync(predecessor.Id, MissionStatusEnum.Complete,
                            reason + " (earlier stage on the same branch)", token).ConfigureAwait(false);
                    }
                    predecessorId = predecessor.DependsOnMissionId;
                }
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not reconcile earlier stages for entry " + entry.Id + ": " + ex.Message);
            }
        }

        private static bool IsTerminalMergeStatus(MergeStatusEnum status)
        {
            return MergeStatusRules.IsTerminal(status);
        }

        private async Task EmitSafetyNetMergeEventAsync(
            string eventType,
            Mission mission,
            MergeEntry entry,
            string message,
            string? payload,
            CancellationToken token)
        {
            try
            {
                ArmadaEvent evt = new ArmadaEvent(eventType, message);
                evt.TenantId = mission.TenantId ?? entry.TenantId;
                evt.UserId = mission.UserId ?? entry.UserId;
                evt.EntityType = "merge_entry";
                evt.EntityId = entry.Id;
                evt.MissionId = mission.Id;
                evt.VesselId = mission.VesselId;
                evt.VoyageId = mission.VoyageId;
                evt.CaptainId = mission.CaptainId;
                evt.Payload = payload;
                await _Database.Events.CreateAsync(evt, token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "error emitting " + eventType + " for safety-net mission " + mission.Id + ": " + ex.Message);
            }
        }

        private async Task<DockBoundaryScanResult> ScanDockBoundaryAsync(MergeEntry entry, LandingEvidence evidence, CancellationToken token)
        {
            if (entry == null) throw new ArgumentNullException(nameof(entry));
            if (evidence == null) throw new ArgumentNullException(nameof(evidence));

            Vessel? vessel = evidence.Vessel;
            string unifiedDiff = evidence.UnifiedDiff;
            List<string> changedFiles = evidence.ChangedFiles;

            // The deterministic scan runs first and unconditionally, and decides the block on its own.
            DockBoundaryScanResult result = new DockBoundaryScanner().Scan(
                unifiedDiff,
                changedFiles,
                vessel?.Id ?? entry.VesselId,
                vessel?.Name,
                vessel?.RepoUrl,
                vessel?.ProtectedPaths,
                _Settings.DockBoundary);

            // The D7 advisory pass reads the same added text afterwards. It can only append advisory
            // flags: the pass verdict and the findings above are never changed, so a flagged entry that
            // passed the deterministic scan still lands and a deterministic finding still fails it.
            await AttachLeakHunkFlagsAsync(result, unifiedDiff, vessel?.Name, entry.MissionId, vessel?.Id ?? entry.VesselId, entry.Id, token).ConfigureAwait(false);
            return result;
        }

        private async Task AttachLeakHunkFlagsAsync(
            DockBoundaryScanResult result,
            string? unifiedDiff,
            string? vesselName,
            string? missionId,
            string? vesselId,
            string? mergeEntryId,
            CancellationToken token)
        {
            LeakHunkAdapter? adapter = _LeakHunkAdapter;
            if (adapter == null) return;

            IReadOnlyList<DockBoundaryAdvisoryFlag> flags = await adapter
                .EvaluateAsync(unifiedDiff, vesselName, null, result, token, missionId, vesselId, mergeEntryId)
                .ConfigureAwait(false);

            foreach (DockBoundaryAdvisoryFlag flag in flags)
            {
                _Logging.Warn(_Header + "advisory leak flag (" + flag.Kind + ") on '" + flag.Path
                    + "'; the landing is not held, review the hunk");
            }
        }

        private async Task<bool> RefuseMissingCapturedCommitAsync(MergeEntry entry, string repository,
            string candidate, CancellationToken token)
        {
            Mission? mission = String.IsNullOrWhiteSpace(entry.MissionId) ? null
                : await _Database.Missions.ReadAsync(entry.MissionId, token).ConfigureAwait(false);
            if (mission == null) return false;
            string? refusal = await CapturedCommitLandingRule.DescribeRefusalAsync(
                _Git, repository, mission, candidate, token).ConfigureAwait(false);
            if (refusal == null) return false;
            _Logging.Warn(_Header + "publication refused for " + entry.Id + ": " + refusal);
            await TransitionEntryToFailureAsync(entry, refusal, token, fireRecovery: false).ConfigureAwait(false);
            return true;
        }

        private async Task TransitionEntryToFailureAsync(MergeEntry entry, string reason, CancellationToken token, bool fireRecovery = true)
        {
            entry.Status = MergeStatusEnum.Failed;
            entry.TestOutput = reason;
            entry.CompletedUtc = DateTime.UtcNow;
            entry.LastUpdateUtc = DateTime.UtcNow;
            await _Database.MergeEntries.UpdateAsync(entry, token).ConfigureAwait(false);
            await UpdateLandingJobFromEntryAsync(entry, reason, token).ConfigureAwait(false);
            await ReconcileMissionStatusAsync(entry.MissionId, MissionStatusEnum.LandingFailed, reason, token, entry.TenantId).ConfigureAwait(false);
            if (fireRecovery)
            {
                FireRecoveryHandlerForEntry(entry.Id);
            }
        }

        private static string FormatDockBoundaryFailureReason(DockBoundaryScanResult result, string vesselName, bool hasMission)
        {
            if (result == null || result.Findings.Count == 0)
            {
                return "Dock-boundary gate failed for vessel '" + (vesselName ?? "") + "'.";
            }

            DockBoundaryFinding first = result.Findings[0];
            if (first.Kind == DockBoundaryFindingKindEnum.ProtectedPath)
            {
                return hasMission
                    ? ProtectedPathsValidator.FormatFailureReason(first.Path ?? first.FindingLabel, vesselName)
                    : ProtectedPathsValidator.FormatNoMissionFailureReason(first.Path ?? first.FindingLabel, vesselName);
            }

            return "Dock-boundary gate failed for vessel '" + (vesselName ?? "") + "': " + first.Message;
        }

        /// <summary>
        /// Fire-and-forget invocation of the recovery handler for a freshly Failed entry.
        /// The recovery loop runs on a background task so the merge-queue tick is not
        /// blocked by classification, redispatch persistence, or PR-fallback I/O.
        /// </summary>
        private void FireRecoveryHandlerForEntry(string entryId)
        {
            IMergeRecoveryHandler? handler = _RecoveryHandler;
            if (handler == null) return;
            if (String.IsNullOrEmpty(entryId)) return;

            string capturedEntryId = entryId;
            _ = Task.Run(async () =>
            {
                try
                {
                    await handler.OnMergeFailedAsync(capturedEntryId).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _Logging.Warn(_Header + "recovery handler raised for entry " + capturedEntryId + ": " + ex.Message);
                }
            });
        }

        /// <summary>
        /// Fire-and-forget code index refresh for a vessel after a successful land.
        /// Does not block the merge-queue tick.
        /// </summary>
        private void FireIndexRefreshForVessel(string? vesselId)
        {
            CodeIndexRefreshScheduler.Schedule(
                _CodeIndexService,
                _Settings.CodeIndex,
                _Logging,
                _Header,
                vesselId,
                "merge queue landed entry");
        }

        /// <summary>
        /// Fire-and-forget self-deploy scheduling when the self-hosted vessel lands
        /// to its default branch.
        /// </summary>
        private void FireSelfDeployAfterLand(MergeEntry entry, Vessel? vessel)
        {
            if (_SelfDeployService == null) return;
            if (String.IsNullOrWhiteSpace(entry.VesselId)) return;

            string defaultBranch = !String.IsNullOrEmpty(vessel?.DefaultBranch) ? vessel!.DefaultBranch : entry.TargetBranch;
            if (!String.Equals(entry.TargetBranch, defaultBranch, StringComparison.OrdinalIgnoreCase)) return;

            _SelfDeployService.ScheduleAfterLand(entry.VesselId, entry.Id, "merge queue landed entry " + entry.Id);
        }

        /// <summary>
        /// Land a single entry by pushing the integration branch to the target.
        /// </summary>
        private async Task LandEntryAsync(MergeEntry entry, string repoPath, string integrationBranch, CancellationToken token)
        {
            if (!String.IsNullOrWhiteSpace(entry.MissionId))
            {
                Mission? mission = await _Database.Missions.ReadAsync(entry.MissionId, token).ConfigureAwait(false);
                if (mission != null && await ParkUnapprovedGeneratedCandidateAsync(entry, mission, repoPath, token).ConfigureAwait(false)) return;
            }
            if (await RefuseMissingCapturedCommitAsync(entry, repoPath, integrationBranch, token).ConfigureAwait(false))
                return;
            string preLandRemoteTargetHead = "";
            string integrationHead = "";
            try
            {
                preLandRemoteTargetHead = await CaptureRemoteTargetHeadAsync(repoPath, entry.TargetBranch, token).ConfigureAwait(false);
                integrationHead = await ResolveCommitAsync(repoPath, integrationBranch, token).ConfigureAwait(false);
                bool alreadyPushed = String.Equals(preLandRemoteTargetHead, integrationHead, StringComparison.OrdinalIgnoreCase);
                if (!alreadyPushed)
                {
                    await _Git.PushRefSpecAsync(repoPath, integrationBranch, entry.TargetBranch, token).ConfigureAwait(false);
                }
                else
                {
                    _Logging.Info(_Header + "push already reflected on origin/" + entry.TargetBranch + " for " + entry.Id);
                }

                await SynchronizeTargetBranchAfterPushAsync(entry, repoPath, entry.TargetBranch, integrationHead, token).ConfigureAwait(false);

                entry.Status = MergeStatusEnum.Landed;
                entry.CompletedUtc = DateTime.UtcNow;
                entry.LastUpdateUtc = DateTime.UtcNow;
                await _Database.MergeEntries.UpdateAsync(entry, token).ConfigureAwait(false);
                await UpdateLandingJobFromEntryAsync(entry, null, token).ConfigureAwait(false);
                _Logging.Info(_Header + "landed " + entry.Id + " branch " + entry.BranchName);
                FireIndexRefreshForVessel(entry.VesselId);

                if (entry.AuditDeepPicked.HasValue && !string.IsNullOrEmpty(entry.VesselId))
                {
                    string vesselIdForCalibration = entry.VesselId;
                    try
                    {
                        await _Database.Vessels.IncrementCalibrationCounterAsync(vesselIdForCalibration, token).ConfigureAwait(false);
                    }
                    catch (Exception incEx)
                    {
                        _Logging.Warn(_Header + "calibration counter increment failed for vessel " + vesselIdForCalibration + ": " + incEx.Message);
                    }
                }

                // Reconcile linked mission to Complete
                await ReconcileLandedBranchMissionsAsync(entry, "Landed via merge queue entry " + entry.Id, token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "failed to land " + entry.Id + ": " + ex.Message);

                // The push is a compare-and-swap against the head captured before the attempt. On a
                // retry that captured value is stale, so a landing that already succeeded is pushed
                // a second time and the remote rejects it with "incorrect old value provided". The
                // catch below then recorded a successful landing as Failed and, worse,
                // RollbackTargetIfAdvancedAsync force-pushed the target back to the pre-land head --
                // discarding the very commit that had just landed. Only branch protection stopped
                // that in practice. Re-read the remote first: if it already holds the integration
                // head, the landing did succeed and there is nothing to undo.
                if (!String.IsNullOrWhiteSpace(integrationHead) &&
                    await RemoteTargetMatchesAsync(repoPath, entry.TargetBranch, integrationHead, token).ConfigureAwait(false))
                {
                    _Logging.Info(_Header + "landing for " + entry.Id + " already reflected on origin/" + entry.TargetBranch +
                        " at " + integrationHead + "; treating as landed and skipping rollback");

                    entry.Status = MergeStatusEnum.Landed;
                    entry.CompletedUtc = DateTime.UtcNow;
                    entry.LastUpdateUtc = DateTime.UtcNow;
                    await _Database.MergeEntries.UpdateAsync(entry, token).ConfigureAwait(false);
                    await UpdateLandingJobFromEntryAsync(entry, null, token).ConfigureAwait(false);
                    FireIndexRefreshForVessel(entry.VesselId);
                    await ReconcileLandedBranchMissionsAsync(entry, "Landed via merge queue entry " + entry.Id, token).ConfigureAwait(false);
                    return;
                }

                await RollbackTargetIfAdvancedAsync(entry, repoPath, preLandRemoteTargetHead, integrationHead, ex.Message, token).ConfigureAwait(false);
                entry.Status = MergeStatusEnum.Failed;
                entry.TestOutput = "Landing failed: " + ex.Message;
                entry.CompletedUtc = DateTime.UtcNow;
                entry.LastUpdateUtc = DateTime.UtcNow;
                await _Database.MergeEntries.UpdateAsync(entry, token).ConfigureAwait(false);
                await UpdateLandingJobFromEntryAsync(entry, entry.TestOutput, token).ConfigureAwait(false);

                // Reconcile linked mission to LandingFailed
                await ReconcileMissionStatusAsync(entry.MissionId, MissionStatusEnum.LandingFailed,
                    "Merge queue landing failed: " + ex.Message, token, entry.TenantId).ConfigureAwait(false);

                await RaiseOriginPushFailedAsync(entry, repoPath, integrationBranch, preLandRemoteTargetHead, integrationHead, ex.Message, token).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Make a landing that did not reach origin loud: one event and one open incident per vessel
        /// and target, naming the branch, the git error, and the bare, origin and integration heads.
        /// A rejected push otherwise ends as a failed entry and a log line, and a bare target that
        /// holds commits origin lacks is found only by comparing the two by hand.
        /// </summary>
        private async Task RaiseOriginPushFailedAsync(
            MergeEntry entry,
            string repoPath,
            string integrationBranch,
            string preLandOriginHead,
            string integrationHead,
            string error,
            CancellationToken token)
        {
            string bareTargetHead = await TryResolveCommitAsync(repoPath, "refs/heads/" + entry.TargetBranch, token).ConfigureAwait(false) ?? "unknown";
            string originTargetHead = await TryResolveCommitAsync(repoPath, "refs/remotes/origin/" + entry.TargetBranch, token).ConfigureAwait(false)
                ?? (String.IsNullOrWhiteSpace(preLandOriginHead) ? "unknown" : preLandOriginHead);
            string integration = String.IsNullOrWhiteSpace(integrationHead) ? "unknown" : integrationHead;
            string vesselLabel = entry.VesselId ?? "unknown vessel";
            Vessel? vessel = null;
            if (!String.IsNullOrWhiteSpace(entry.VesselId))
            {
                try
                {
                    vessel = await _Database.Vessels.ReadAsync(entry.VesselId, token).ConfigureAwait(false);
                    if (vessel != null) vesselLabel = vessel.Name + " (" + vessel.Id + ")";
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    _Logging.Warn(_Header + "could not read vessel " + entry.VesselId + " for push-failure incident: " + ex.Message);
                }
            }

            string summary = "Merge queue entry " + entry.Id + " for branch " + entry.BranchName + " did not reach origin/" + entry.TargetBranch
                + " on vessel " + vesselLabel + ". Bare " + entry.TargetBranch + " is " + bareTargetHead
                + ", origin/" + entry.TargetBranch + " is " + originTargetHead + ", integration head is " + integration
                + ". Git error: " + error;

            try
            {
                ArmadaEvent evt = new ArmadaEvent();
                evt.TenantId = entry.TenantId;
                evt.UserId = entry.UserId;
                evt.EventType = "merge_queue.origin_push_failed";
                evt.EntityType = "merge_entry";
                evt.EntityId = entry.Id;
                evt.MissionId = entry.MissionId;
                evt.VesselId = entry.VesselId;
                evt.Message = summary;
                evt.Payload = JsonSerializer.Serialize(new
                {
                    entryId = entry.Id,
                    missionId = entry.MissionId,
                    branch = entry.BranchName,
                    integrationBranch,
                    targetBranch = entry.TargetBranch,
                    bareTargetHead,
                    originTargetHead,
                    integrationHead = integration,
                    error
                });
                await _Database.Events.CreateAsync(evt, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                _Logging.Warn(_Header + "could not record origin push failure event for " + entry.Id + ": " + ex.Message);
            }

            AuthContext auth = AuthContext.Authenticated(
                entry.TenantId ?? Constants.DefaultTenantId,
                entry.UserId ?? Constants.DefaultUserId,
                isAdmin: false,
                isTenantAdmin: true,
                authMethod: "System",
                principalDisplay: "MergeQueue");
            string title = "Merge queue push to origin failed: " + (vessel?.Name ?? vesselLabel) + " " + entry.TargetBranch;
            try
            {
                IncidentQuery query = new IncidentQuery
                {
                    VesselId = entry.VesselId,
                    Search = title,
                    ExcludeTerminal = true,
                    PageSize = 1
                };
                EnumerationResult<Incident> existing = await _Incidents.EnumerateAsync(auth, query, token).ConfigureAwait(false);
                if (existing.TotalRecords > 0) return;

                await _Incidents.CreateAutomaticallyAsync(auth, new IncidentUpsertRequest
                {
                    Title = title,
                    Summary = summary,
                    Status = IncidentStatusEnum.Open,
                    Severity = IncidentSeverityEnum.High,
                    VesselId = entry.VesselId,
                    MissionId = entry.MissionId,
                    Impact = "The mission's work is not on origin. Later landings on this target fail the same way until bare and origin agree.",
                    RecoveryNotes = "Compare the bare " + entry.TargetBranch + " with origin/" + entry.TargetBranch
                        + ". If origin holds commits the bare lacks, fetch and merge them into the bare target; if the bare holds landed commits origin lacks, push them with a fast-forward. Never reset the bare target to origin while it holds landed commits. Then retry the landing."
                }, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                _Logging.Warn(_Header + "could not open origin push failure incident for " + entry.Id + ": " + ex.Message);
            }
        }

        private async Task<string?> TryResolveCommitAsync(string repoPath, string refName, CancellationToken token)
        {
            try
            {
                GitProcessResult result = await RunGitCapturingAsync(repoPath, token, "rev-parse", "--verify", "--quiet", refName).ConfigureAwait(false);
                string commit = result.StandardOutput.Trim();
                return String.IsNullOrWhiteSpace(commit) ? null : commit;
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                _Logging.Warn(_Header + "could not resolve " + refName + " in " + repoPath + ": " + ex.Message);
                return null;
            }
        }

        /// <summary>
        /// Capture the remote target head before landing so a later failed land
        /// can restore the branch to its original commit.
        /// </summary>
        private async Task<string> CaptureRemoteTargetHeadAsync(string repoPath, string targetBranch, CancellationToken token)
        {
            await TargetBranchFetch.FetchAsync(_Git, repoPath, targetBranch, _Logging, token).ConfigureAwait(false);

            GitProcessResult result = await RunGitCapturingAsync(repoPath, token, "rev-parse", "--verify", "refs/remotes/origin/" + targetBranch).ConfigureAwait(false);
            return result.StandardOutput.Trim();
        }

        /// <summary>
        /// Restore the target branch if a failed landing attempt already pushed
        /// the integration head to origin.
        /// </summary>
        /// <summary>
        /// Re-read origin/&lt;target&gt; and report whether it already points at the expected commit.
        /// Used to tell a landing that genuinely failed from one whose push already succeeded.
        /// Returns false when the remote cannot be inspected, so the caller stays on the safe path.
        /// </summary>
        internal async Task<bool> RemoteTargetMatchesAsync(string repoPath, string targetBranch, string expectedHead, CancellationToken token)
        {
            try
            {
                await TargetBranchFetch.FetchAsync(_Git, repoPath, targetBranch, _Logging, token).ConfigureAwait(false);
                GitProcessResult result = await RunGitCapturingAsync(
                    repoPath, token, "rev-parse", "--verify", "refs/remotes/origin/" + targetBranch).ConfigureAwait(false);
                if (result.ExitCode != 0) return false;

                return String.Equals(result.StandardOutput.Trim(), expectedHead, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private async Task RollbackTargetIfAdvancedAsync(MergeEntry entry, string repoPath, string preLandRemoteTargetHead, string integrationHead, string reason, CancellationToken token)
        {
            if (String.IsNullOrWhiteSpace(preLandRemoteTargetHead))
            {
                _Logging.Warn(_Header + "skipping target rollback for " + entry.Id + " because origin/" + entry.TargetBranch + " had no captured pre-land head");
                return;
            }

            if (String.IsNullOrWhiteSpace(integrationHead))
            {
                _Logging.Warn(_Header + "skipping target rollback for " + entry.Id + " because integration head was not captured");
                return;
            }

            string currentHead = "";
            try
            {
                await TargetBranchFetch.FetchAsync(_Git, repoPath, entry.TargetBranch, _Logging, token).ConfigureAwait(false);
                GitProcessResult currentResult = await RunGitCapturingAsync(repoPath, token, "rev-parse", "--verify", "refs/remotes/origin/" + entry.TargetBranch).ConfigureAwait(false);
                currentHead = currentResult.StandardOutput.Trim();
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not inspect origin/" + entry.TargetBranch + " for failed landing rollback on " + entry.Id + ": " + ex.Message);
                return;
            }

            if (String.IsNullOrWhiteSpace(currentHead) ||
                String.Equals(currentHead, preLandRemoteTargetHead, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (!String.Equals(currentHead, integrationHead, StringComparison.OrdinalIgnoreCase))
            {
                _Logging.Warn(_Header + "skipping target rollback for " + entry.Id + " because origin/" + entry.TargetBranch + " advanced to " + currentHead + " instead of integration head " + integrationHead);
                return;
            }

            string summary = "failed landing advanced origin/" + entry.TargetBranch + " for " + entry.Id +
                " from " + preLandRemoteTargetHead + " to " + currentHead + "; rolling back target";

            _Logging.Warn(_Header + summary + ": " + reason);

            string rollbackResult = "";
            try
            {
                // Conditional update: the remote moves back only while it still holds the head this
                // rollback inspected. A writer that advanced the branch after the inspection makes
                // the push fail instead of having its commit overwritten.
                await RunGitAsync(
                    repoPath,
                    token,
                    "push",
                    "origin",
                    "--force-with-lease=refs/heads/" + entry.TargetBranch + ":" + currentHead,
                    preLandRemoteTargetHead + ":refs/heads/" + entry.TargetBranch).ConfigureAwait(false);
                await TargetBranchFetch.FetchAsync(_Git, repoPath, entry.TargetBranch, _Logging, token).ConfigureAwait(false);

                if (!await IsBranchCheckedOutInWorktreeAsync(repoPath, entry.TargetBranch, token).ConfigureAwait(false))
                {
                    await ResetLocalTargetToRemoteAsync(entry, repoPath, entry.TargetBranch, "failed-landing rollback", token).ConfigureAwait(false);
                }

                string remoteHead = await ResolveCommitAsync(repoPath, "refs/remotes/origin/" + entry.TargetBranch, token).ConfigureAwait(false);
                if (!String.Equals(remoteHead, preLandRemoteTargetHead, StringComparison.OrdinalIgnoreCase))
                {
                    rollbackResult = "rollback_failed: remote target remains at " + remoteHead;
                }
                else
                {
                    string localHead = await ResolveCommitAsync(repoPath, "refs/heads/" + entry.TargetBranch, token).ConfigureAwait(false);
                    if (!String.Equals(localHead, preLandRemoteTargetHead, StringComparison.OrdinalIgnoreCase))
                    {
                        rollbackResult = "partial_rollback: local target remains at " + localHead;
                    }
                    else
                    {
                        rollbackResult = "rolled_back";
                    }
                }
            }
            catch (Exception ex)
            {
                rollbackResult = "rollback_failed: " + ex.Message;
                _Logging.Warn(_Header + "target rollback failed for " + entry.Id + " on " + entry.TargetBranch + ": " + ex.Message);
            }

            await EmitFailedTargetAdvancedEventAsync(entry, preLandRemoteTargetHead, currentHead, integrationHead, rollbackResult, reason, summary, token).ConfigureAwait(false);
        }

        /// <summary>
        /// Emit an audit event when a failed merge-queue land already advanced
        /// the target branch before the failure was observed.
        /// </summary>
        private async Task EmitFailedTargetAdvancedEventAsync(MergeEntry entry, string preLandRemoteTargetHead, string advancedHead, string integrationHead, string rollbackResult, string reason, string summary, CancellationToken token)
        {
            try
            {
                ArmadaEvent evt = new ArmadaEvent();
                evt.TenantId = entry.TenantId;
                evt.UserId = entry.UserId;
                evt.EventType = "merge_queue.failed_target_advanced";
                evt.EntityType = "merge_entry";
                evt.EntityId = entry.Id;
                evt.MissionId = entry.MissionId;
                evt.VesselId = entry.VesselId;
                evt.Message = summary;
                evt.Payload = JsonSerializer.Serialize(new
                {
                    entryId = entry.Id,
                    missionId = entry.MissionId,
                    vesselId = entry.VesselId,
                    targetBranch = entry.TargetBranch,
                    previousTargetHead = preLandRemoteTargetHead,
                    advancedTargetHead = advancedHead,
                    integrationHead,
                    rollbackResult,
                    reason
                });
                await _Database.Events.CreateAsync(evt, token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "failed to record target-advanced audit event for " + entry.Id + ": " + ex.Message);
            }
        }

        /// <summary>
        /// After a push attempt, fetch origin and verify the target branch actually resolves
        /// to the expected integration commit before advertising the merge as landed. A stale
        /// or ineffective push is rejected here rather than treated as a successful delivery.
        /// Once verified, make the bare repository's local target branch match the fetched
        /// remote target. When the target branch is checked out in a worktree, or when the move
        /// would drop local-only landed commits of a vessel that lands without pushing, the local
        /// update is skipped and a structured event is emitted rather than failing the land.
        /// </summary>
        private async Task SynchronizeTargetBranchAfterPushAsync(MergeEntry entry, string repoPath, string targetBranch, string expectedIntegrationCommit, CancellationToken token)
        {
            if (String.IsNullOrWhiteSpace(repoPath)) throw new ArgumentNullException(nameof(repoPath));
            if (String.IsNullOrWhiteSpace(targetBranch)) throw new ArgumentNullException(nameof(targetBranch));
            if (String.IsNullOrWhiteSpace(expectedIntegrationCommit)) throw new ArgumentNullException(nameof(expectedIntegrationCommit));

            await TargetBranchFetch.FetchAsync(_Git, repoPath, targetBranch, _Logging, token).ConfigureAwait(false);

            string remoteRef = "refs/remotes/origin/" + targetBranch;
            string localRef = "refs/heads/" + targetBranch;
            string remoteHead = (await RunGitCapturingAsync(repoPath, token, "rev-parse", "--verify", remoteRef).ConfigureAwait(false)).StandardOutput.Trim();
            if (String.IsNullOrWhiteSpace(remoteHead))
            {
                throw new InvalidOperationException("Unable to verify remote target branch " + remoteRef + " after push");
            }

            if (!String.Equals(remoteHead, expectedIntegrationCommit, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Origin target branch " + remoteRef + " resolved to " + remoteHead +
                    " instead of expected integration commit " + expectedIntegrationCommit + "; push did not deliver the landed commit");
            }

            if (await IsBranchCheckedOutInWorktreeAsync(repoPath, targetBranch, token).ConfigureAwait(false))
            {
                _Logging.Warn(_Header + "skipping local target ref sync for " + targetBranch + " because it is checked out in a worktree");
                await EmitTargetRefSyncSkippedAsync(entry, targetBranch, "branch_checked_out_in_worktree", token).ConfigureAwait(false);
                return;
            }

            if (!await ResetLocalTargetToRemoteAsync(entry, repoPath, targetBranch, "post-push sync", token).ConfigureAwait(false))
            {
                await EmitTargetRefSyncSkippedAsync(entry, targetBranch, "local_only_landed_commits_kept", token).ConfigureAwait(false);
                return;
            }

            string localHead = (await RunGitCapturingAsync(repoPath, token, "rev-parse", "--verify", localRef).ConfigureAwait(false)).StandardOutput.Trim();
            if (!String.Equals(localHead, remoteHead, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Post-push target sync failed for " + targetBranch + ": local " + localHead + " != origin " + remoteHead);
            }

            _Logging.Info(_Header + "synced local target branch " + targetBranch + " to origin/" + targetBranch + " at " + localHead);
        }

        private async Task<string> ResolveCommitAsync(string workingDir, string refName, CancellationToken token)
        {
            GitProcessResult result = await RunGitCapturingAsync(workingDir, token, "rev-parse", "--verify", refName).ConfigureAwait(false);
            string commit = result.StandardOutput.Trim();
            if (String.IsNullOrWhiteSpace(commit))
            {
                throw new InvalidOperationException("Unable to resolve git ref " + refName + " in " + workingDir);
            }

            return commit;
        }

        /// <summary>
        /// The entry's mission commit when it is already contained in the integration HEAD (the target
        /// branch); otherwise null. Any read failure returns null so the caller keeps its failure path.
        /// </summary>
        private async Task<string?> ResolveAlreadyLandedCommitAsync(MergeEntry entry, string integrationPath, CancellationToken token)
        {
            if (String.IsNullOrWhiteSpace(entry.MissionId)) return null;
            try
            {
                Mission? mission = await _Database.Missions.ReadAsync(entry.MissionId, token).ConfigureAwait(false);
                string? commit = mission?.CommitHash;
                if (String.IsNullOrWhiteSpace(commit)) return null;
                return await IsAncestorAsync(integrationPath, commit!, "HEAD", token).ConfigureAwait(false) ? commit : null;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not check whether entry " + entry.Id + " already landed: " + ex.Message);
                return null;
            }
        }

        private async Task<bool> IsAncestorAsync(string workingDir, string ancestorRef, string descendantRef, CancellationToken token)
        {
            GitProcessResult result = await RunGitCapturingAsync(workingDir, token, "merge-base", "--is-ancestor", ancestorRef, descendantRef).ConfigureAwait(false);
            return result.ExitCode == 0;
        }

        private async Task MarkExistingPullRequestOpenAsync(MergeEntry entry, CancellationToken token)
        {
            entry.Status = MergeStatusEnum.PullRequestOpen;
            entry.LastUpdateUtc = DateTime.UtcNow;
            await _Database.MergeEntries.UpdateAsync(entry, token).ConfigureAwait(false);
            await UpdateLandingJobFromEntryAsync(entry, null, token).ConfigureAwait(false);

            if (String.IsNullOrEmpty(entry.MissionId)) return;

            Mission? mission = !String.IsNullOrEmpty(entry.TenantId)
                ? await _Database.Missions.ReadAsync(entry.TenantId, entry.MissionId, token).ConfigureAwait(false)
                : await _Database.Missions.ReadAsync(entry.MissionId, token).ConfigureAwait(false);
            if (mission == null) return;

            mission.Status = MissionStatusEnum.PullRequestOpen;
            mission.PrUrl = entry.PrUrl;
            mission.LastUpdateUtc = DateTime.UtcNow;
            await MissionStatusWrites.WriteAsync(_Database.Missions, mission, _Logging, token).ConfigureAwait(false);
        }

        /// <summary>
        /// Delete the captain branch (per vessel BranchCleanupPolicy) and the integration branch (always)
        /// after a successful merge-queue land. The bare repo HEAD is pointed at the default branch BEFORE
        /// any branch deletion so that a captain branch that is currently HEAD can still be removed.
        /// Post-success cleanup failures are surfaced as warnings and retriable audit events rather than
        /// swallowed at debug level, because a successful land should not leave hidden cleanup debt.
        /// </summary>
        private async Task CleanupLandedBranchesAsync(MergeEntry entry, string repoPath, string integrationBranch, CancellationToken token)
        {
            Vessel? vessel = null;
            if (!String.IsNullOrEmpty(entry.VesselId))
            {
                try
                {
                    vessel = !String.IsNullOrEmpty(entry.TenantId)
                        ? await _Database.Vessels.ReadAsync(entry.TenantId, entry.VesselId, token).ConfigureAwait(false)
                        : await _Database.Vessels.ReadAsync(entry.VesselId, token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _Logging.Warn(_Header + "could not read vessel " + entry.VesselId + " for branch cleanup: " + ex.Message);
                }
            }

            BranchCleanupPolicyEnum cleanupPolicy = vessel?.BranchCleanupPolicy ?? _Settings.BranchCleanupPolicy;

            // Point the bare repo HEAD at the default branch BEFORE deleting the captain or integration
            // branch. In a bare repo git refuses to delete the branch that HEAD currently references, so
            // restoring HEAD first makes the subsequent deletes reliable.
            await EnsureBareHeadOnDefaultBranchAsync(entry, vessel, repoPath, token).ConfigureAwait(false);

            if (!String.IsNullOrEmpty(entry.BranchName))
            {
                if (cleanupPolicy == BranchCleanupPolicyEnum.None)
                {
                    _Logging.Info(_Header + "branch cleanup policy is None - retaining captain branch " + entry.BranchName);
                }
                else
                {
                    try
                    {
                        await _Git.DeleteLocalBranchAsync(repoPath, entry.BranchName, token).ConfigureAwait(false);
                        _Logging.Info(_Header + "deleted captain branch " + entry.BranchName + " from bare repo after land");
                    }
                    catch (Exception ex)
                    {
                        _Logging.Warn(_Header + "could not delete captain branch " + entry.BranchName + " from bare repo after successful land: " + ex.Message);
                        await EmitBranchCleanupFailedAsync(entry, entry.BranchName, repoPath, ex.Message, token).ConfigureAwait(false);
                    }

                    if (cleanupPolicy == BranchCleanupPolicyEnum.LocalAndRemote && !String.IsNullOrEmpty(vessel?.WorkingDirectory))
                    {
                        try
                        {
                            await _Git.DeleteRemoteBranchAsync(vessel.WorkingDirectory, entry.BranchName, token).ConfigureAwait(false);
                            _Logging.Info(_Header + "deleted remote captain branch " + entry.BranchName + " after land");
                        }
                        catch (Exception ex)
                        {
                            _Logging.Warn(_Header + "could not delete remote captain branch " + entry.BranchName + " after successful land: " + ex.Message);
                            await EmitBranchCleanupFailedAsync(entry, entry.BranchName, vessel.WorkingDirectory, ex.Message, token).ConfigureAwait(false);
                        }
                    }
                }
            }

            // Integration branch is admiral-internal scaffolding; always remove from bare repo (never pushed to remote).
            if (!String.IsNullOrEmpty(integrationBranch))
            {
                try
                {
                    await _Git.DeleteLocalBranchAsync(repoPath, integrationBranch, token).ConfigureAwait(false);
                    _Logging.Info(_Header + "deleted integration branch " + integrationBranch + " from bare repo");
                }
                catch (Exception ex)
                {
                    _Logging.Warn(_Header + "could not delete integration branch " + integrationBranch + " from bare repo after successful land: " + ex.Message);
                    await EmitBranchCleanupFailedAsync(entry, integrationBranch, repoPath, ex.Message, token).ConfigureAwait(false);
                }
            }

            await SyncWorkingDirectoryAfterLandAsync(entry, vessel, token).ConfigureAwait(false);
            FireSelfDeployAfterLand(entry, vessel);
            await RestoreBareHeadAsync(entry, vessel, repoPath, token).ConfigureAwait(false);
        }

        /// <summary>
        /// Reconcile the linked mission status after a merge queue entry reaches a terminal state.
        /// </summary>
        private async Task ReconcileMissionStatusAsync(string? missionId, MissionStatusEnum targetStatus, string reason, CancellationToken token, string? tenantId = null)
        {
            if (String.IsNullOrEmpty(missionId)) return;

            try
            {
                Mission? mission = !String.IsNullOrEmpty(tenantId)
                    ? await _Database.Missions.ReadAsync(tenantId, missionId, token).ConfigureAwait(false)
                    : await _Database.Missions.ReadAsync(missionId, token).ConfigureAwait(false);
                if (mission == null) return;

                // Only update if the mission is not already in a terminal state
                if (mission.Status == MissionStatusEnum.Complete ||
                    mission.Status == MissionStatusEnum.Failed ||
                    mission.Status == MissionStatusEnum.Cancelled)
                {
                    return;
                }

                mission.Status = targetStatus;
                mission.LastUpdateUtc = DateTime.UtcNow;
                if (targetStatus == MissionStatusEnum.Complete)
                    mission.CompletedUtc = DateTime.UtcNow;
                await MissionStatusWrites.WriteAsync(_Database.Missions, mission, _Logging, token).ConfigureAwait(false);
                _Logging.Info(_Header + "reconciled mission " + missionId + " to " + targetStatus + ": " + reason);
                if (targetStatus == MissionStatusEnum.Complete)
                    await TerminalLandingContinuationEvents.RecordLandedAsync(_Database, mission, _Logging, token).ConfigureAwait(false);
                else if (targetStatus == MissionStatusEnum.LandingFailed)
                    await MissionAttemptFactRecorder.RecordAsync(_Database, mission, MissionAttemptFactTypeEnum.Failed,
                        "landing_merge_failed", _Logging, token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "failed to reconcile mission " + missionId + " to " + targetStatus + ": " + ex.Message);
            }
        }

        /// <summary>
        /// Land a branch that is a strict descendant of the integration HEAD by fast-forwarding.
        /// Uses --ff-only so git refuses rather than silently creating a merge commit if the
        /// ancestry check and the actual repository state ever disagree.
        /// </summary>
        /// <summary>
        /// Resolve a merge-queue branch name to a ref that exists in the integration worktree.
        /// Prefers a local branch, then the remote-tracking copy. Returns null when neither exists,
        /// so the caller can report a missing branch rather than a merge conflict.
        /// </summary>
        /// <summary>
        /// Build the ordered list of ref names to probe when resolving a merge entry's branch.
        ///
        /// A stored branch name may already carry a remote prefix. Blindly prepending "origin/"
        /// then asks git for "origin/origin/&lt;branch&gt;", which cannot resolve, and the entry is
        /// reported as a branch that was never found. The integration worktree is cut from a bare
        /// repository where mission branches live under refs/heads, so the prefixed form is
        /// frequently the one that does not exist and the bare form is the one that does.
        ///
        /// Both spellings are therefore probed for either input, and no candidate is ever produced
        /// by stacking a second remote prefix on top of an existing one.
        /// </summary>
        /// <param name="branchName">Branch name as recorded on the merge entry.</param>
        /// <returns>Ordered, de-duplicated candidate ref names.</returns>
        public static IReadOnlyList<string> BuildMergeRefCandidates(string branchName)
        {
            List<string> candidates = new List<string>();
            if (String.IsNullOrWhiteSpace(branchName)) return candidates;

            string trimmed = branchName.Trim();
            candidates.Add(trimmed);

            if (trimmed.StartsWith(_ORIGIN_PREFIX, StringComparison.Ordinal))
            {
                string stripped = trimmed.Substring(_ORIGIN_PREFIX.Length);
                if (!String.IsNullOrWhiteSpace(stripped) && !candidates.Contains(stripped, StringComparer.Ordinal))
                    candidates.Add(stripped);
            }
            else
            {
                string prefixed = _ORIGIN_PREFIX + trimmed;
                if (!candidates.Contains(prefixed, StringComparer.Ordinal))
                    candidates.Add(prefixed);
            }

            return candidates;
        }

        private async Task<string?> ResolveMergeRefAsync(string worktreePath, string branchName, CancellationToken token)
        {
            if (String.IsNullOrWhiteSpace(branchName)) return null;

            foreach (string candidate in BuildMergeRefCandidates(branchName))
            {
                GitProcessResult probe = await RunGitCapturingAsync(
                    worktreePath, token, "rev-parse", "--verify", "--quiet", candidate + "^{commit}").ConfigureAwait(false);
                if (probe.ExitCode == 0) return candidate;
            }

            return null;
        }

        private async Task<MergeAttemptResult> FastForwardBranchAsync(string worktreePath, string branchName, CancellationToken token, bool autoResolveAddOnlyMarkdown, Action<string>? resolved)
        {
            GitProcessResult result = await RunGitCapturingAsync(worktreePath, token, "merge", "--ff-only", branchName).ConfigureAwait(false);
            if (result.ExitCode == 0)
            {
                return new MergeAttemptResult(true, result.ExitCode, result.StandardOutput, result.StandardError);
            }

            // A refused fast-forward means the branch was not actually a descendant; fall back to a
            // real merge so genuine divergence is still surfaced through the normal conflict path.
            return await MergeBranchAsync(worktreePath, branchName, token, autoResolveAddOnlyMarkdown, resolved).ConfigureAwait(false);
        }

        /// <summary>
        /// Build a single-line summary of a non-conflict git merge failure for the entry record.
        /// </summary>
        private static string SummarizeGitFailure(MergeAttemptResult attempt)
        {
            string text = !String.IsNullOrWhiteSpace(attempt.StandardError)
                ? attempt.StandardError
                : attempt.StandardOutput ?? String.Empty;
            string[] lines = text.Split(new char[] { '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length == 0) return "(no git output)";
            return lines[0].Trim();
        }

        private async Task<MergeAttemptResult> MergeBranchAsync(string worktreePath, string branchName, CancellationToken token, bool autoResolveAddOnlyMarkdown, Action<string>? resolved)
        {
            GitProcessResult mergeResult = await RunGitCapturingAsync(worktreePath, token, "merge", "--no-ff", branchName).ConfigureAwait(false);
            if (mergeResult.ExitCode == 0)
            {
                return new MergeAttemptResult(true, mergeResult.ExitCode, mergeResult.StandardOutput, mergeResult.StandardError);
            }

            List<string> conflictedFiles = await CollectConflictedFilesAsync(worktreePath, token).ConfigureAwait(false);
            // Keep the conflict evidence before a resolver can stage files or fail its commit.
            // Resolve only when every conflict is an add-only Markdown path admitted by the vessel policy.
            if (autoResolveAddOnlyMarkdown && await TryResolveChangelogConflictAsync(worktreePath, branchName, resolved, token).ConfigureAwait(false))
            {
                return new MergeAttemptResult(true, 0, mergeResult.StandardOutput, mergeResult.StandardError);
            }

            // Abort the failed integration with its original conflict evidence retained above.
            try { await RunGitCapturingAsync(worktreePath, token, "merge", "--abort").ConfigureAwait(false); }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "merge --abort failed in " + worktreePath + ": " + ex.Message);
            }

            return new MergeAttemptResult(false, mergeResult.ExitCode, mergeResult.StandardOutput, mergeResult.StandardError)
            {
                ConflictedFiles = conflictedFiles
            };
        }

        /// <summary>
        /// Finish a stopped merge whose conflicts are all add-only Markdown. A resolver failure reads as
        /// "not resolved" so the caller reports the original conflict.
        /// </summary>
        private async Task<bool> TryResolveChangelogConflictAsync(string worktreePath, string branchName, Action<string>? resolved, CancellationToken token)
        {
            try
            {
                return await ChangelogLandingConflict.TryResolveAsync(worktreePath, async (args, ct) =>
                {
                    GitProcessResult result = await RunGitCapturingAsync(worktreePath, ct, args).ConfigureAwait(false);
                    return new ChangelogGitOutput(result.ExitCode, result.StandardOutput);
                }, token, message => _Logging.Warn(_Header + message), resolved).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _Logging.Warn(_Header + "could not resolve a " + ChangelogLandingConflict.ChangelogPath + " conflict while merging " + branchName + " in " + worktreePath + ": " + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// Read the unmerged paths of an in-progress merge. Names are read NUL-separated so a
        /// name Git would C-quote is reported as its real text. Returns an empty list when git
        /// reports nothing; a failed read is logged and also yields an empty list, which the
        /// classifier treats as "no file evidence".
        /// </summary>
        private async Task<List<string>> CollectConflictedFilesAsync(string worktreePath, CancellationToken token)
        {
            try
            {
                GitProcessResult diff = await RunGitCapturingAsync(worktreePath, token, "diff", "--name-only", "-z", "--diff-filter=U").ConfigureAwait(false);
                if (diff.ExitCode != 0)
                {
                    _Logging.Warn(_Header + "conflicted-file read failed in " + worktreePath + " (git exit " + diff.ExitCode + ")");
                    return new List<string>();
                }

                return new List<string>(GitDiffPaths.SplitNulSeparated(diff.StandardOutput));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _Logging.Warn(_Header + "conflicted-file read failed in " + worktreePath + ": " + ex.Message);
                return new List<string>();
            }
        }

        /// <summary>
        /// Compute the total changed line count in the captain branch's diff against the
        /// target branch, parsed from <c>git diff --shortstat</c> output. Returns 0 on
        /// any failure -- the router's triviality heuristic treats 0 as "unknown size".
        /// </summary>
        private async Task<int> ComputeDiffLineCountAsync(string worktreePath, string targetBranch, string captainBranch, CancellationToken token)
        {
            try
            {
                GitProcessResult shortstat = await RunGitCapturingAsync(worktreePath, token, "diff", "--shortstat", targetBranch + "..." + captainBranch).ConfigureAwait(false);
                return ParseShortstatLineCount(shortstat.StandardOutput);
            }
            catch
            {
                return 0;
            }
        }

        private static int ParseShortstatLineCount(string? shortstat)
        {
            if (String.IsNullOrEmpty(shortstat)) return 0;
            int total = 0;
            int idx = 0;
            while (idx < shortstat.Length)
            {
                int digitStart = -1;
                while (idx < shortstat.Length && !Char.IsDigit(shortstat[idx])) idx++;
                if (idx >= shortstat.Length) break;
                digitStart = idx;
                while (idx < shortstat.Length && Char.IsDigit(shortstat[idx])) idx++;
                if (digitStart >= 0 && idx > digitStart)
                {
                    int n;
                    if (Int32.TryParse(shortstat.Substring(digitStart, idx - digitStart), out n))
                    {
                        // Skip whitespace, then peek the unit token.
                        int after = idx;
                        while (after < shortstat.Length && shortstat[after] == ' ') after++;
                        if (after < shortstat.Length)
                        {
                            char tag = shortstat[after];
                            if (tag == 'i' || tag == 'd') total += n;
                        }
                    }
                }
            }
            return total;
        }

        /// <summary>
        /// Run the classifier on <paramref name="context"/> and write its result onto
        /// the merge entry. MUST be called BEFORE setting <c>entry.Status = Failed</c>
        /// so the auto-recovery handler can read a populated classification when the
        /// status-change event fires. Best-effort: a classifier exception leaves the
        /// merge entry's classification fields null and lets the failure persist.
        /// </summary>
        private void ApplyClassification(MergeEntry entry, MergeFailureContext context)
        {
            try
            {
                MergeFailureClassification classification = _Classifier.Classify(context);
                entry.MergeFailureClass = classification.FailureClass;
                entry.ConflictedFiles = JsonSerializer.Serialize(classification.ConflictedFiles);
                entry.MergeFailureSummary = classification.Summary;
                entry.DiffLineCount = context.DiffLineCount;
                _Logging.Info(_Header + "classified " + entry.Id + " as " + classification.FailureClass + ": " + classification.Summary);
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "classifier threw for " + entry.Id + ": " + ex.Message);
            }
        }

        private async Task<TestResult> RunTestsAsync(string workingDir, string testCommand, CancellationToken token)
        {
            _Logging.Info(_Header + "running tests: " + testCommand + " in " + workingDir);

            string shell = GetShell();
            ProcessStartInfo startInfo = new ProcessStartInfo(shell) { WorkingDirectory = workingDir };
            BuildServerEnvironment.Apply(startInfo);
            if (OperatingSystem.IsWindows())
            {
                startInfo.Arguments = "/c " + testCommand;
            }
            else
            {
                startInfo.ArgumentList.Add("-c");
                startInfo.ArgumentList.Add(testCommand);
            }

            // A test command owns its process group, so a timeout also stops what it left running in the
            // background. 1 MiB per stream keeps a suite's first failures and its closing totals.
            TimeSpan timeout = TimeSpan.FromSeconds(_Settings.MergeQueueTestTimeoutSeconds);
            BoundedProcessResult result = await RunBoundedProcessAsync(startInfo, timeout, _TestOutputLimitBytes, true, token).ConfigureAwait(false);
            ArmadaMetrics.RecordValidation(ArmadaMetrics.ValidationMergeQueueTest, result);
            if (result.TimedOut)
            {
                string message = shell + " did not finish within " + ((int)timeout.TotalSeconds) + " seconds and was stopped with its process tree";
                _Logging.Warn(_Header + "tests TIMED OUT in " + workingDir + ": " + message);
                return new TestResult(-1, "merge_queue_test_timeout: " + message);
            }

            string output = result.StandardOutput;
            if (!String.IsNullOrEmpty(result.StandardError))
                output += "\n--- STDERR ---\n" + result.StandardError;

            return new TestResult(result.ExitCode ?? -1, output);
        }

        private async Task RunGitAsync(string workingDir, CancellationToken token, params string[] args)
        {
            GitProcessResult result = await RunGitCapturingAsync(workingDir, token, args).ConfigureAwait(false);
            if (result.ExitCode != 0)
            {
                throw new InvalidOperationException("git " + String.Join(" ", args) + " failed: " + result.StandardError);
            }
        }

        /// <summary>
        /// Run git and capture exit code, stdout, and stderr without throwing on
        /// non-zero exit. Used by the merge-attempt path so the classifier sees
        /// the raw failure signal instead of a wrapped exception message.
        /// </summary>
        private async Task<GitProcessResult> RunGitCapturingAsync(string workingDir, CancellationToken token, params string[] args)
        {
            // A command that writes refs every dock of the clone shares (push, fetch, update-ref, branch and worktree
            // changes) holds the shared clone lock for its run, like every GitService command.
            using (SharedCloneLockHandle? held = await SharedCloneLock.Default.AcquireForGitAsync(workingDir, args, token).ConfigureAwait(false))
            {
                return await RunGitCapturingCoreAsync(workingDir, token, args).ConfigureAwait(false);
            }
        }

        private async Task<GitProcessResult> RunGitCapturingCoreAsync(string workingDir, CancellationToken token, params string[] args)
        {
            // Fail fast on credential prompts instead of waiting on a terminal nobody answers.
            ProcessStartInfo startInfo = GitProcessStartInfo.Create(workingDir, args);
            TimeSpan timeout = GitProcessTimeouts.Resolve();
            BoundedProcessResult result = await RunBoundedProcessAsync(startInfo, timeout, _GitOutputLimitBytes, false, token).ConfigureAwait(false);
            if (result.TimedOut)
            {
                throw new TimeoutException(
                    startInfo.FileName + " did not finish within " + ((int)timeout.TotalSeconds) + " seconds and was stopped with its process tree");
            }

            return new GitProcessResult(result.ExitCode ?? -1, result.StandardOutput, result.StandardError);
        }

        /// <summary>
        /// Run one merge-queue process through the shared bounded runner. A caller cancellation throws
        /// <see cref="OperationCanceledException"/>; a timeout is returned for the caller to word.
        /// </summary>
        private async Task<BoundedProcessResult> RunBoundedProcessAsync(ProcessStartInfo startInfo, TimeSpan timeout, int outputLimitBytes, bool ownProcessGroup, CancellationToken token)
        {
            BoundedProcessRequest request = new BoundedProcessRequest(startInfo, timeout)
            {
                OutputLimitBytes = outputLimitBytes,
                OwnProcessGroup = ownProcessGroup
            };
            string fileName = startInfo.FileName;
            BoundedProcessResult result = await BoundedProcessRunner.RunAsync(request, token).ConfigureAwait(false);
            if (result.KillError != null)
                _Logging.Warn(_Header + "could not kill " + fileName + " process tree; it may still be running: " + result.KillError);
            if (result.Cancelled)
            {
                token.ThrowIfCancellationRequested();
                throw new OperationCanceledException(token);
            }

            string anomalies = BoundedProcessRunner.DescribeAnomalies(result);
            if (anomalies.Length > 0 && !result.TimedOut)
                _Logging.Warn(_Header + fileName + ": " + anomalies);
            return result;
        }

        private async Task<bool> IsBranchCheckedOutInWorktreeAsync(string repoPath, string branchName, CancellationToken token)
        {
            GitProcessResult result = await RunGitCapturingAsync(repoPath, token, "worktree", "list", "--porcelain").ConfigureAwait(false);
            if (result.ExitCode != 0)
            {
                throw new InvalidOperationException("git worktree list failed: " + result.StandardError.Trim());
            }

            string targetRef = "branch refs/heads/" + branchName;
            foreach (string line in result.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                if (String.Equals(line.Trim(), targetRef, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        private sealed record GitProcessResult(int ExitCode, string StandardOutput, string StandardError);

        private sealed record MergeAttemptResult(bool Ok, int GitExitCode, string StandardOutput, string StandardError)
        {
            /// <summary>Unmerged paths read before the failed merge was aborted; empty otherwise.</summary>
            public List<string> ConflictedFiles { get; init; } = new List<string>();
        }

        private async Task CleanupWorktreeAsync(MergeEntry entry, string worktreePath, CancellationToken token)
        {
            HarborQueueContext? harbor = await ReadHarborQueueContextAsync(entry, token).ConfigureAwait(false);
            if (harbor != null)
            {
                Dock? integration = await ReadHarborIntegrationAsync(entry, token).ConfigureAwait(false);
                if (integration != null) await RemoveHarborIntegrationAsync(entry, integration, token).ConfigureAwait(false);
                return;
            }
            try
            {
                await _Git.RemoveWorktreeAsync(worktreePath, token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "cleanup error for " + worktreePath + ": " + ex.Message);
            }

            if (!Directory.Exists(worktreePath))
            {
                // The worktree directory is already gone (removed out-of-band or by a partial
                // cleanup), so RemoveWorktreeAsync was a no-op and the stale registration still
                // points at the vanished path. Drop it now from the owning repo so the merge-queue
                // does not leave orphaned worktree registrations behind.
                string? repoPath = await GetRepoPathAsync(entry, token).ConfigureAwait(false);
                if (!String.IsNullOrEmpty(repoPath))
                {
                    try
                    {
                        await _Git.PruneWorktreesAsync(repoPath, token).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _Logging.Warn(_Header + "worktree prune failed for " + repoPath + ": " + ex.Message);
                    }
                }
            }
        }

        private async Task<string?> GetRepoPathAsync(MergeEntry entry, CancellationToken token)
        {
            HarborQueueContext? harbor = await ReadHarborQueueContextAsync(entry, token).ConfigureAwait(false);
            if (harbor != null) return HarborCheckoutAddress.ForDock(harbor.SourceDock.Id) + "/repository";

            if (!String.IsNullOrEmpty(entry.VesselId))
            {
                Vessel? vessel = !String.IsNullOrEmpty(entry.TenantId)
                    ? await _Database.Vessels.ReadAsync(entry.TenantId, entry.VesselId, token).ConfigureAwait(false)
                    : await _Database.Vessels.ReadAsync(entry.VesselId, token).ConfigureAwait(false);
                if (vessel == null)
                {
                    _Logging.Warn(_Header + "vessel not found for vessel ID " + entry.VesselId);
                    return null;
                }
                if (!String.IsNullOrEmpty(vessel.LocalPath))
                    return vessel.LocalPath;

                // Fallback to default path, same as DockService
                string defaultPath = Path.Combine(_Settings.ReposDirectory, vessel.Name + ".git");
                _Logging.Warn(_Header + "vessel LocalPath is empty for vessel " + vessel.Name + ", falling back to default: " + defaultPath);
                return defaultPath;
            }
            return _Settings.ReposDirectory;
        }

        private string GetShell()
        {
            if (OperatingSystem.IsWindows()) return "cmd.exe";
            // Use /bin/sh (POSIX-guaranteed) instead of /bin/bash which may
            // not exist on Alpine, minimal containers, or some Linux distros.
            return "/bin/sh";
        }

        private string CombineTestOutput(string? previous, string output)
        {
            return TruncateOutput(String.IsNullOrEmpty(previous) ? output
                : String.IsNullOrEmpty(output) ? previous : previous + Environment.NewLine + output);
        }

        private string TruncateOutput(string output)
        {
            if (String.IsNullOrEmpty(output)) return "";
            if (output.Length > 4096) return output.Substring(0, 4096) + "\n... (truncated)";
            return output;
        }

        /// <summary>
        /// Fast-forward the vessel WorkingDirectory to the landed commit when it is
        /// clean and checked out on the configured default branch.
        /// Emits merge_queue.workdir_synced on success or merge_queue.workdir_sync_skipped
        /// with a structured reason when any precondition is not met.
        /// </summary>
        private async Task SyncWorkingDirectoryAfterLandAsync(MergeEntry entry, Vessel? vessel, CancellationToken token)
        {
            string? workingDirectory = vessel?.WorkingDirectory;
            if (String.IsNullOrEmpty(workingDirectory))
            {
                return;
            }

            if (!Directory.Exists(workingDirectory))
            {
                await EmitWorkdirSyncSkippedAsync(entry, workingDirectory, "directory_missing", token).ConfigureAwait(false);
                return;
            }

            if (!await _Git.IsRepositoryAsync(workingDirectory, token).ConfigureAwait(false))
            {
                await EmitWorkdirSyncSkippedAsync(entry, workingDirectory, "not_a_repository", token).ConfigureAwait(false);
                return;
            }

            string expectedBranch = !String.IsNullOrEmpty(vessel?.DefaultBranch) ? vessel!.DefaultBranch : entry.TargetBranch;
            string? currentBranch = null;
            try
            {
                currentBranch = await _Git.GetCurrentBranchAsync(workingDirectory, token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not determine current branch of WorkingDirectory " + workingDirectory + ": " + ex.Message);
                await EmitWorkdirSyncSkippedAsync(entry, workingDirectory, "branch_check_failed", token).ConfigureAwait(false);
                return;
            }

            if (!String.Equals(currentBranch, expectedBranch, StringComparison.OrdinalIgnoreCase))
            {
                _Logging.Warn(_Header + "skipping WorkingDirectory sync for " + workingDirectory + ": on branch " + currentBranch + " not " + expectedBranch);
                await EmitWorkdirSyncSkippedAsync(entry, workingDirectory, "on_non_default_branch", token).ConfigureAwait(false);
                return;
            }

            bool isClean = false;
            try
            {
                isClean = await _Git.IsWorkingDirectoryCleanAsync(workingDirectory, token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not check cleanliness of WorkingDirectory " + workingDirectory + ": " + ex.Message);
                await EmitWorkdirSyncSkippedAsync(entry, workingDirectory, "clean_check_failed", token).ConfigureAwait(false);
                return;
            }

            if (!isClean)
            {
                _Logging.Warn(_Header + "skipping WorkingDirectory sync for " + workingDirectory + ": uncommitted changes present");
                await EmitWorkdirSyncSkippedAsync(entry, workingDirectory, "dirty_working_directory", token).ConfigureAwait(false);
                return;
            }

            try
            {
                await _Git.PullFastForwardOnlyAsync(workingDirectory, token).ConfigureAwait(false);
                _Logging.Info(_Header + "fast-forwarded WorkingDirectory " + workingDirectory + " to " + expectedBranch + " after land of " + entry.Id);
                await EmitWorkdirSyncedAsync(entry, workingDirectory, token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "WorkingDirectory fast-forward failed for " + workingDirectory + ": " + ex.Message);
                await EmitWorkdirSyncSkippedAsync(entry, workingDirectory, "fast_forward_failed", token).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Restore the bare repository HEAD symbolic-ref to the default branch after
        /// captain and integration branches are cleaned up. Emits merge_queue.bare_head_restored
        /// on success or merge_queue.bare_head_restore_skipped when the operation cannot run.
        /// </summary>
        private async Task RestoreBareHeadAsync(MergeEntry entry, Vessel? vessel, string repoPath, CancellationToken token)
        {
            string defaultBranch = !String.IsNullOrEmpty(vessel?.DefaultBranch) ? vessel!.DefaultBranch : entry.TargetBranch;
            if (String.IsNullOrEmpty(defaultBranch) || String.IsNullOrEmpty(repoPath))
            {
                return;
            }

            try
            {
                await RunGitAsync(repoPath, token, "symbolic-ref", "HEAD", "refs/heads/" + defaultBranch).ConfigureAwait(false);
                _Logging.Info(_Header + "restored bare repo HEAD to refs/heads/" + defaultBranch + " after land of " + entry.Id);
                await EmitBareHeadRestoredAsync(entry, repoPath, defaultBranch, token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "bare repo HEAD restore failed for " + repoPath + " after land of " + entry.Id + ": " + ex.Message);
                await EmitBareHeadRestoreSkippedAsync(entry, repoPath, defaultBranch, ex.Message, token).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Point the bare repository HEAD at the default branch before deleting the captain
        /// or integration branch. This is idempotent: if HEAD already points at the default
        /// branch the method is a no-op. Uses the IGitService symbolic-ref primitives so the
        /// operation is testable through the service interface.
        /// </summary>
        private async Task EnsureBareHeadOnDefaultBranchAsync(MergeEntry entry, Vessel? vessel, string repoPath, CancellationToken token)
        {
            string defaultBranch = !String.IsNullOrEmpty(vessel?.DefaultBranch) ? vessel!.DefaultBranch : entry.TargetBranch;
            if (String.IsNullOrEmpty(defaultBranch) || String.IsNullOrEmpty(repoPath))
            {
                return;
            }

            string targetRef = "refs/heads/" + defaultBranch;
            try
            {
                string? currentHead = null;
                try
                {
                    currentHead = await _Git.GetRepositoryHeadRefAsync(repoPath, token).ConfigureAwait(false);
                }
                catch
                {
                    // If we cannot read HEAD, fall through and attempt to set it anyway.
                }

                if (!String.Equals(currentHead, targetRef, StringComparison.Ordinal))
                {
                    await _Git.SetHeadSymbolicRefAsync(repoPath, targetRef, token).ConfigureAwait(false);
                    _Logging.Info(_Header + "pointed bare repo HEAD at " + targetRef + " before branch cleanup for " + entry.Id);
                }
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not point bare repo HEAD at " + targetRef + " before branch cleanup for " + entry.Id + ": " + ex.Message);
            }
        }

        /// <summary>
        /// Emit a structured event when branch cleanup fails after a successful land.
        /// The event is retriable and scoped to the merge entry, mission, and vessel.
        /// </summary>
        private async Task EmitBranchCleanupFailedAsync(MergeEntry entry, string branchName, string repoPath, string reason, CancellationToken token)
        {
            try
            {
                ArmadaEvent evt = new ArmadaEvent();
                evt.TenantId = entry.TenantId;
                evt.UserId = entry.UserId;
                evt.EventType = "merge_queue.branch_cleanup_failed";
                evt.EntityType = "merge_entry";
                evt.EntityId = entry.Id;
                evt.MissionId = entry.MissionId;
                evt.VesselId = entry.VesselId;
                evt.Message = "Branch cleanup failed after successful land of " + entry.Id + ": " + branchName;
                evt.Payload = JsonSerializer.Serialize(new
                {
                    entryId = entry.Id,
                    missionId = entry.MissionId,
                    vesselId = entry.VesselId,
                    branchName,
                    repoPath,
                    reason
                });
                await _Database.Events.CreateAsync(evt, token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "failed to record branch-cleanup-failed event for " + entry.Id + ": " + ex.Message);
            }
        }

        /// <summary>
        /// Emit a structured event when the local target ref sync is skipped, naming the reason
        /// (the branch is checked out in a worktree, or the local ref holds landed commits).
        /// </summary>
        private async Task EmitTargetRefSyncSkippedAsync(MergeEntry entry, string targetBranch, string reason, CancellationToken token)
        {
            try
            {
                ArmadaEvent evt = new ArmadaEvent();
                evt.TenantId = entry.TenantId;
                evt.UserId = entry.UserId;
                evt.EventType = "merge_queue.target_ref_sync_skipped";
                evt.EntityType = "merge_entry";
                evt.EntityId = entry.Id;
                evt.MissionId = entry.MissionId;
                evt.VesselId = entry.VesselId;
                evt.Message = "Local target ref sync skipped for " + targetBranch + ": " + reason;
                evt.Payload = JsonSerializer.Serialize(new
                {
                    entryId = entry.Id,
                    missionId = entry.MissionId,
                    vesselId = entry.VesselId,
                    targetBranch,
                    reason
                });
                await _Database.Events.CreateAsync(evt, token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "failed to record target-ref-sync-skipped event for " + entry.Id + ": " + ex.Message);
            }
        }

        /// <summary>
        /// Emit a structured event when the WorkingDirectory is successfully fast-forwarded
        /// after a successful land.
        /// </summary>
        private async Task EmitWorkdirSyncedAsync(MergeEntry entry, string workingDirectory, CancellationToken token)
        {
            try
            {
                ArmadaEvent evt = new ArmadaEvent();
                evt.TenantId = entry.TenantId;
                evt.UserId = entry.UserId;
                evt.EventType = "merge_queue.workdir_synced";
                evt.EntityType = "merge_entry";
                evt.EntityId = entry.Id;
                evt.MissionId = entry.MissionId;
                evt.VesselId = entry.VesselId;
                evt.Message = "WorkingDirectory fast-forwarded after land of " + entry.Id;
                evt.Payload = JsonSerializer.Serialize(new
                {
                    entryId = entry.Id,
                    missionId = entry.MissionId,
                    vesselId = entry.VesselId,
                    targetBranch = entry.TargetBranch,
                    workingDirectory
                });
                await _Database.Events.CreateAsync(evt, token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "failed to record workdir-synced event for " + entry.Id + ": " + ex.Message);
            }
        }

        /// <summary>
        /// Emit a structured event when the WorkingDirectory sync is skipped due to
        /// a precondition not being met (missing, dirty, wrong branch, or ff failure).
        /// </summary>
        private async Task EmitWorkdirSyncSkippedAsync(MergeEntry entry, string workingDirectory, string reason, CancellationToken token)
        {
            try
            {
                ArmadaEvent evt = new ArmadaEvent();
                evt.TenantId = entry.TenantId;
                evt.UserId = entry.UserId;
                evt.EventType = "merge_queue.workdir_sync_skipped";
                evt.EntityType = "merge_entry";
                evt.EntityId = entry.Id;
                evt.MissionId = entry.MissionId;
                evt.VesselId = entry.VesselId;
                evt.Message = "WorkingDirectory sync skipped for " + entry.Id + ": " + reason;
                evt.Payload = JsonSerializer.Serialize(new
                {
                    entryId = entry.Id,
                    missionId = entry.MissionId,
                    vesselId = entry.VesselId,
                    targetBranch = entry.TargetBranch,
                    workingDirectory,
                    reason
                });
                await _Database.Events.CreateAsync(evt, token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "failed to record workdir-sync-skipped event for " + entry.Id + ": " + ex.Message);
            }
        }

        /// <summary>
        /// Emit a structured event when the bare repo HEAD is restored to the default branch
        /// after branch cleanup.
        /// </summary>
        private async Task EmitBareHeadRestoredAsync(MergeEntry entry, string repoPath, string defaultBranch, CancellationToken token)
        {
            try
            {
                ArmadaEvent evt = new ArmadaEvent();
                evt.TenantId = entry.TenantId;
                evt.UserId = entry.UserId;
                evt.EventType = "merge_queue.bare_head_restored";
                evt.EntityType = "merge_entry";
                evt.EntityId = entry.Id;
                evt.MissionId = entry.MissionId;
                evt.VesselId = entry.VesselId;
                evt.Message = "Bare repo HEAD restored to refs/heads/" + defaultBranch + " after land of " + entry.Id;
                evt.Payload = JsonSerializer.Serialize(new
                {
                    entryId = entry.Id,
                    missionId = entry.MissionId,
                    vesselId = entry.VesselId,
                    targetBranch = entry.TargetBranch,
                    defaultBranch,
                    repoPath
                });
                await _Database.Events.CreateAsync(evt, token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "failed to record bare-head-restored event for " + entry.Id + ": " + ex.Message);
            }
        }

        /// <summary>
        /// Emit a structured event when the bare repo HEAD restore fails or is skipped.
        /// </summary>
        private async Task EmitBareHeadRestoreSkippedAsync(MergeEntry entry, string repoPath, string defaultBranch, string reason, CancellationToken token)
        {
            try
            {
                ArmadaEvent evt = new ArmadaEvent();
                evt.TenantId = entry.TenantId;
                evt.UserId = entry.UserId;
                evt.EventType = "merge_queue.bare_head_restore_skipped";
                evt.EntityType = "merge_entry";
                evt.EntityId = entry.Id;
                evt.MissionId = entry.MissionId;
                evt.VesselId = entry.VesselId;
                evt.Message = "Bare repo HEAD restore skipped for " + entry.Id + ": " + reason;
                evt.Payload = JsonSerializer.Serialize(new
                {
                    entryId = entry.Id,
                    missionId = entry.MissionId,
                    vesselId = entry.VesselId,
                    targetBranch = entry.TargetBranch,
                    defaultBranch,
                    repoPath,
                    reason
                });
                await _Database.Events.CreateAsync(evt, token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "failed to record bare-head-restore-skipped event for " + entry.Id + ": " + ex.Message);
            }
        }

        #endregion
    }
}
