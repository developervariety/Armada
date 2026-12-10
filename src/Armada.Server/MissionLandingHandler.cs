namespace Armada.Server
{
    using System.Collections.Concurrent;
    using System.Diagnostics;
    using System.Globalization;
    using System.IO;
    using System.Text.Json;
    using SyslogLogging;
    using Armada.Core;
    using Armada.Core.Database;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Core.Services.Interfaces;
    using Armada.Core.Settings;
    using Armada.Core.Harbor;
    using Armada.Server.WebSocket;

    /// <summary>
    /// Handles mission landing orchestration: diff capture, merge/PR flows, voyage completion, and PR reconciliation.
    /// </summary>
    public partial class MissionLandingHandler
    {
        #region Private-Members

        private string _Header = "[MissionLanding] ";
        // Aliased to the shared definition so the rule has one source, not two.
        private const string _AutoRescueMarker = RescueMissionMarker.Marker;
        private const string MergeQueueHandoffLostCode = "merge_queue_handoff_lost";
        private const string MergeQueueHandoffLostPrefix = MergeQueueHandoffLostCode + ": ";
        private LoggingModule _Logging;
        private DatabaseDriver _Database;
        private ArmadaSettings _Settings;
        private IGitService _Git;
        private IMergeQueueService _MergeQueue;
        private ILandingService _LandingService;
        private IAutoLandEvaluator _AutoLandEvaluator;
        private IConventionChecker _ConventionChecker;
        private ICriticalTriggerEvaluator _CriticalTriggerEvaluator;
        private IMessageTemplateService _TemplateService;
        private IPromptTemplateService? _PromptTemplateService;
        private IDockService _Docks;
        private ArmadaWebSocketHub? _WebSocketHub;
        private IRemoteTriggerService _RemoteTriggerService;
        private ICodeIndexService? _CodeIndexService;
        private LeakHunkAdapter? _LeakHunkAdapter;
        private LandingEvidenceCollector _LandingEvidence;
        private HarborCheckoutService? _HarborCheckouts;

        #endregion

        #region Constructors-and-Factories

        /// <summary>
        /// Instantiate.
        /// </summary>
        /// <param name="logging">Logging module.</param>
        /// <param name="database">Database driver.</param>
        /// <param name="settings">Application settings.</param>
        /// <param name="git">Git service.</param>
        /// <param name="mergeQueue">Merge queue service.</param>
        /// <param name="landingService">Landing service.</param>
        /// <param name="autoLandEvaluator">Auto-land predicate evaluator.</param>
        /// <param name="conventionChecker">Convention checker for safety-net evaluation.</param>
        /// <param name="criticalTriggerEvaluator">Critical trigger evaluator for safety-net evaluation.</param>
        /// <param name="templateService">Message template service.</param>
        /// <param name="promptTemplateService">Prompt template service (optional).</param>
        /// <param name="docks">Dock service.</param>
        /// <param name="remoteTriggerService">Remote trigger service for drainer wake events.</param>
        /// <param name="webSocketHub">WebSocket hub (nullable).</param>
        /// <param name="codeIndexService">Optional code index service refreshed after successful non-queue landings.</param>
        public MissionLandingHandler(
            LoggingModule logging,
            DatabaseDriver database,
            ArmadaSettings settings,
            IGitService git,
            IMergeQueueService mergeQueue,
            ILandingService landingService,
            IAutoLandEvaluator autoLandEvaluator,
            IConventionChecker conventionChecker,
            ICriticalTriggerEvaluator criticalTriggerEvaluator,
            IMessageTemplateService templateService,
            IPromptTemplateService? promptTemplateService,
            IDockService docks,
            IRemoteTriggerService remoteTriggerService,
            ArmadaWebSocketHub? webSocketHub,
            ICodeIndexService? codeIndexService = null)
        {
            _Logging = logging ?? throw new ArgumentNullException(nameof(logging));
            _Database = database ?? throw new ArgumentNullException(nameof(database));
            _Settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _Git = git ?? throw new ArgumentNullException(nameof(git));
            _MergeQueue = mergeQueue ?? throw new ArgumentNullException(nameof(mergeQueue));
            _LandingService = landingService ?? throw new ArgumentNullException(nameof(landingService));
            _AutoLandEvaluator = autoLandEvaluator ?? throw new ArgumentNullException(nameof(autoLandEvaluator));
            _ConventionChecker = conventionChecker ?? throw new ArgumentNullException(nameof(conventionChecker));
            _CriticalTriggerEvaluator = criticalTriggerEvaluator ?? throw new ArgumentNullException(nameof(criticalTriggerEvaluator));
            _TemplateService = templateService ?? throw new ArgumentNullException(nameof(templateService));
            _PromptTemplateService = promptTemplateService;
            _Docks = docks ?? throw new ArgumentNullException(nameof(docks));
            _RemoteTriggerService = remoteTriggerService ?? throw new ArgumentNullException(nameof(remoteTriggerService));
            _WebSocketHub = webSocketHub;
            _CodeIndexService = codeIndexService;
            _LandingEvidence = new LandingEvidenceCollector(_Database, _Git);
        }

        #endregion

        #region Public-Methods

        /// <summary>
        /// Set or update the WebSocket hub reference (created after this handler).
        /// </summary>
        public void SetWebSocketHub(ArmadaWebSocketHub? hub)
        {
            _WebSocketHub = hub;
        }

        /// <summary>Wire the authenticated checkout provider used by Harbor-owned mission docks.</summary>
        /// <param name="checkouts">The shared checkout provider.</param>
        public void SetHarborCheckouts(HarborCheckoutService? checkouts)
        {
            _HarborCheckouts = checkouts;
        }

        /// <summary>
        /// Wire the D7 <c>leak_hunk</c> advisory adapter post-construction. Null leaves the landing
        /// dock-boundary gate deterministic, which is the operationally-off state. The adapter runs
        /// BEHIND the deterministic scanner and can only attach advisory flags to its result: it never
        /// changes the pass verdict, never fails a mission, and never holds a landing.
        /// </summary>
        /// <param name="adapter">The advisory per-hunk leak adapter.</param>
        public void SetLeakHunkAdapter(LeakHunkAdapter? adapter)
        {
            _LeakHunkAdapter = adapter;
        }

        /// <summary>
        /// Capture diff and commit hash for a mission before worktree reclamation.
        /// </summary>
        public Task HandleCaptureDiffAsync(Mission mission, Dock dock) => CaptureDiffCoreAsync(mission, dock, true);

        /// <summary>Prepare the completion model; its owner atomically saves the diff and advanced HEAD against its last persisted source.</summary>
        public Task PrepareCompletionDiffAsync(Mission mission, Dock dock) => CaptureDiffCoreAsync(mission, dock, false);

        private async Task CaptureDiffCoreAsync(Mission mission, Dock dock, bool persist)
        {
            if (String.IsNullOrEmpty(dock.WorktreePath) || String.IsNullOrEmpty(dock.BranchName))
                return;

            _Logging.Info(_Header + "capturing diff for mission " + mission.Id + " before worktree reclamation");

            // Capture diff and persist to database + file
            string baseBranch = "main";
            try
            {
                if (!String.IsNullOrEmpty(mission.VesselId))
                {
                    Vessel? diffVessel = await _Database.Vessels.ReadAsync(mission.VesselId).ConfigureAwait(false);
                    if (diffVessel != null) baseBranch = diffVessel.DefaultBranch;
                }

                string diff = await _Git.DiffAsync(dock.WorktreePath, baseBranch).ConfigureAwait(false);
                if (!String.IsNullOrEmpty(diff))
                {
                    // Persist to database so it survives worktree reclamation
                    mission.DiffSnapshot = diff;
                    if (persist) await _Database.Missions.UpdateAsync(mission).ConfigureAwait(false);
                    _Logging.Info(_Header + (persist ? "persisted diff snapshot to database for mission " : "prepared diff snapshot for mission ") + mission.Id + " (" + diff.Length + " chars)");

                    // Also save to file for backwards compatibility
                    string diffDir = Path.Combine(_Settings.LogDirectory, "diffs");
                    Directory.CreateDirectory(diffDir);
                    string diffPath = Path.Combine(diffDir, mission.Id + ".diff");
                    await File.WriteAllTextAsync(diffPath, diff).ConfigureAwait(false);
                }
            }
            catch (Exception diffEx)
            {
                _Logging.Warn(_Header + "could not capture diff for mission " + mission.Id + "; a no-changes landing is verified against the recorded commits: " + diffEx.Message);
            }

            // Capture the HEAD commit hash before any merge/reclaim
            try
            {
                string? commitHash = await _Git.GetHeadCommitHashAsync(dock.WorktreePath).ConfigureAwait(false);
                if (!String.IsNullOrEmpty(commitHash))
                {
                    mission.CommitHash = commitHash;
                    if (persist) await _Database.Missions.UpdateAsync(mission).ConfigureAwait(false);
                    _Logging.Info(_Header + "captured commit hash " + commitHash + " for mission " + mission.Id);
                    await RecordBranchVerificationAsync(mission, dock, commitHash!).ConfigureAwait(false);
                }
            }
            catch (Exception commitEx)
            {
                _Logging.Debug(_Header + "could not capture commit hash for mission " + mission.Id + ": " + commitEx.Message);
            }
        }

        /// <summary>
        /// Record whether the mission branch holds the captured commit, as <c>mission.branch_verified</c> or
        /// <c>mission.branch_unverified</c>. The landing merges the branch, so a branch that lags the commit
        /// lands without it. The check only reads: it never moves or pushes the branch.
        /// </summary>
        private async Task RecordBranchVerificationAsync(Mission mission, Dock dock, string commitHash)
        {
            string branchName = dock.BranchName!;
            string worktreePath = dock.WorktreePath!;
            try
            {
                bool? holdsCommit = null;
                string? lookupFailure = null;
                try
                {
                    holdsCommit = await _Git.TryIsAncestorAsync(worktreePath, commitHash, branchName).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    lookupFailure = ex.Message;
                }

                string? branchTip = null;
                if (holdsCommit != true)
                {
                    try
                    {
                        branchTip = await _Git.GetRevisionCommitShaAsync(worktreePath, branchName).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _Logging.Debug(_Header + "could not read the tip of branch " + branchName + " for mission " + mission.Id + ": " + ex.Message);
                    }
                }

                bool verified = holdsCommit == true;
                string shortCommit = commitHash.Length > 12 ? commitHash.Substring(0, 12) : commitHash;
                string message = verified
                    ? "Branch " + branchName + " holds commit " + shortCommit + " of mission " + mission.Id
                    : holdsCommit == false
                        ? "Branch " + branchName + " does not hold commit " + shortCommit + " of mission " + mission.Id
                            + "; a landing of the branch leaves that commit out"
                        : "Could not read whether branch " + branchName + " holds commit " + shortCommit + " of mission " + mission.Id
                            + (lookupFailure == null ? "" : ": " + lookupFailure);

                ArmadaEvent evt = verified
                    ? new ArmadaEvent("mission.branch_verified", message)
                    : new ArmadaEvent("mission.branch_unverified", message);
                evt.EntityType = "mission";
                evt.EntityId = mission.Id;
                evt.MissionId = mission.Id;
                evt.VesselId = mission.VesselId;
                evt.VoyageId = mission.VoyageId;
                evt.CaptainId = mission.CaptainId;
                Armada.Core.Services.EventOwnerScope.ApplyFromMission(evt, mission);
                evt.Payload = System.Text.Json.JsonSerializer.Serialize(new
                {
                    BranchName = branchName,
                    CommitHash = commitHash,
                    BranchTip = branchTip
                });
                await _Database.Events.CreateAsync(evt).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not record the branch check for mission " + mission.Id + ": " + ex.Message);
            }
        }

        /// <summary>
        /// Explains why an empty diff snapshot or a missing branch cannot be read as "nothing to land". A no-changes
        /// landing needs proof: the mission recorded a commit that differs from its start commit and that commit is not
        /// already on the target branch. Returns null when no such proof exists (no recorded commit, an unrecorded
        /// start, no commits since the start, or work already integrated), which keeps the no-op landing.
        /// </summary>
        private async Task<string?> DescribeUnprovenNoChangesAsync(Mission mission, Vessel vessel, string repositoryPath, string? branchName, bool branchExists, string? branchLookupFailure)
        {
            string? recorded = mission.CommitHash?.Trim();
            if (!MissionStageStartCommitResolver.IsFullCommitId(recorded)) return null;

            MissionStageStartCommit? start = await MissionStageStartCommitResolver.ResolveAsync(_Database, _Settings.LogDirectory, mission, _Logging).ConfigureAwait(false);
            if (start == null || String.Equals(start.Commit.Trim(), recorded, StringComparison.OrdinalIgnoreCase)) return null;

            bool? integrated = null;
            try
            {
                integrated = await _Git.TryIsAncestorAsync(repositoryPath, recorded!, vessel.DefaultBranch).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                _Logging.Warn(_Header + "could not read whether commit " + recorded + " is on " + vessel.DefaultBranch + " for mission " + mission.Id + ": " + exception.Message);
            }
            if (integrated == true) return null;

            string shortCommit = recorded!.Length > 12 ? recorded.Substring(0, 12) : recorded;
            string shortStart = start.Commit.Trim().Length > 12 ? start.Commit.Trim().Substring(0, 12) : start.Commit.Trim();
            string problem = branchExists
                ? "no diff snapshot was captured"
                : "branch " + branchName + " is not readable in the bare repository" + (branchLookupFailure == null ? "" : " (" + branchLookupFailure + ")");
            return "commit " + shortCommit + " was recorded after start commit " + shortStart + " and is not on " + vessel.DefaultBranch + ", but " + problem;
        }

        /// <summary>
        /// Handle the full mission landing orchestration: resolve landing mode, merge/PR/enqueue, transition status, broadcast, and reclaim dock.
        /// </summary>
        public async Task HandleMissionCompleteAsync(Mission mission, Dock dock)
        {
            if (mission == null) throw new ArgumentNullException(nameof(mission));
            if (dock == null) throw new ArgumentNullException(nameof(dock));

            // The landing is registered for its whole run, so the interrupted-landing resumer never runs it a second
            // time while it is still in progress here; only a landing the process died in stays unregistered.
            using (InterruptedLandingResumer.TrackLanding(mission.Id))
            {
                await HandleMissionCompleteCoreAsync(mission, dock).ConfigureAwait(false);
            }
        }

        private async Task HandleMissionCompleteCoreAsync(Mission mission, Dock dock)
        {
            using (await DirectLandingAdmission.AcquireAsync(_Database, mission.TenantId, mission.VoyageId, mission.Id).ConfigureAwait(false))
            {
                if (await DirectLandingAdmission.IsCancelledAsync(_Database, mission).ConfigureAwait(false)) return;
            }

            if (String.IsNullOrEmpty(dock.WorktreePath) || String.IsNullOrEmpty(dock.BranchName))
                return;
            if (dock.HostCheckoutLifecycle != null && dock.HostCheckout == null)
                throw new InvalidOperationException("harbor_checkout_lifecycle_incomplete");

            // A Judge PASS held for operator review never lands until an operator clears the hold.
            if (mission.HeldForOperatorReview)
            {
                _Logging.Warn(_Header + "refusing to land mission " + mission.Id + ": held for operator review ("
                    + (mission.HeldForOperatorReviewReason ?? "no reason recorded") + ")");
                return;
            }

            string? stageRefusal = await RescueStageContract.DescribeRefusalAsync(_Database, mission.VoyageId).ConfigureAwait(false);
            if (stageRefusal != null)
            {
                await RefuseLandingAsync(mission, MissionStatusEnum.LandingFailed, stageRefusal).ConfigureAwait(false);
                return;
            }

            string? pinRefusal = await SiblingPinOverride.EvaluateLandingAsync(_Database, _Git, mission).ConfigureAwait(false);
            if (pinRefusal != null)
            {
                await RefuseLandingAsync(mission, MissionStatusEnum.LandingFailed, pinRefusal).ConfigureAwait(false);
                return;
            }

            // A mission whose deliverable is a ruling or a report is never merged, pushed or enqueued.
            // Its completion records the result only.
            string? noLanding = Armada.Core.Services.MissionLandingEligibility.RefusalReason(mission);
            if (noLanding != null)
            {
                await CompleteWithoutLandingAsync(mission, noLanding).ConfigureAwait(false);
                return;
            }

            _Logging.Info(_Header + "handling landing for mission " + mission.Id);

            // Landing evidence: the change, its paths and the vessel's rules, read from the dock before
            // any merge / push / merge-queue enqueue. Evidence that cannot be read refuses the landing;
            // an unreadable change is never treated as an empty one.
            LandingEvidence evidence = await _LandingEvidence.CollectAsync(
                mission.VesselId,
                null,
                dock.WorktreePath,
                null).ConfigureAwait(false);
            if (!evidence.Available)
            {
                string refusal = evidence.FormatRefusal();
                _Logging.Warn(_Header + "mission " + mission.Id + " landing refused: " + refusal);
                await RefuseLandingAsync(mission, MissionStatusEnum.LandingFailed, refusal).ConfigureAwait(false);
                return;
            }

            Vessel? vessel = evidence.Vessel;


            // The gate scans the change read now together with the diff captured at completion, so a
            // finding in either blocks the landing.
            string boundaryDiff = evidence.UnifiedDiff;
            if (!String.IsNullOrEmpty(mission.DiffSnapshot) &&
                !String.Equals(mission.DiffSnapshot, boundaryDiff, StringComparison.Ordinal))
            {
                boundaryDiff = String.IsNullOrEmpty(boundaryDiff)
                    ? mission.DiffSnapshot
                    : boundaryDiff + "\n" + mission.DiffSnapshot;
            }

            // Dock-boundary gate: runs before any merge / push / merge-queue enqueue
            // so a violation never produces a merge entry, never opens a PR, and never
            // pushes the captain's branch.
            DockBoundaryScanResult boundaryResult = new DockBoundaryScanner().Scan(
                boundaryDiff,
                evidence.ChangedFiles,
                vessel?.Id ?? mission.VesselId,
                vessel?.Name,
                vessel?.RepoUrl,
                vessel?.ProtectedPaths,
                _Settings.DockBoundary);

            // The D7 advisory pass reads the same added text after the deterministic scan. It can only
            // append advisory flags, so the gate below still reflects the deterministic findings alone:
            // a flagged mission whose scan is clean still lands, and a finding still blocks it.
            await AttachLeakHunkFlagsAsync(mission, vessel, boundaryResult, boundaryDiff).ConfigureAwait(false);

            if (!boundaryResult.Passed)
            {
                string failureReason = FormatDockBoundaryFailureReason(boundaryResult, vessel?.Name ?? "unknown");
                _Logging.Warn(_Header + "mission " + mission.Id + " blocked by dock-boundary gate: " + failureReason);
                await RefuseLandingAsync(mission, MissionStatusEnum.Failed, failureReason).ConfigureAwait(false);
                return;
            }

            Voyage? voyage = null;
            if (!String.IsNullOrEmpty(mission.VoyageId))
            {
                voyage = await _Database.Voyages.ReadAsync(mission.VoyageId).ConfigureAwait(false);
            }

            LandingConfiguration configuration = LandingConfigurationResolver.Resolve(_Settings, vessel, voyage);
            LandingModeEnum? resolvedLandingMode = configuration.LandingMode;
            bool effectivePush = configuration.AutoPush;
            bool effectivePr = configuration.AutoCreatePullRequests;
            bool effectiveMerge = configuration.AutoMergePullRequests;
            if (effectivePr)
            {
                string? generatedPrRefusal = await DescribeGeneratedPrRefusalAsync(mission, vessel, dock).ConfigureAwait(false);
                if (generatedPrRefusal != null)
                {
                    await RefuseLandingAsync(mission, MissionStatusEnum.LandingFailed, generatedPrRefusal).ConfigureAwait(false);
                    return;
                }
            }

            bool landingModeIsNone = resolvedLandingMode == LandingModeEnum.None;
            bool landingModeIsMergeQueue = resolvedLandingMode == LandingModeEnum.MergeQueue;

            // Resolve branch cleanup policy: vessel > global setting
            BranchCleanupPolicyEnum cleanupPolicy = configuration.BranchCleanupPolicy;

            // Acquire per-vessel merge lock to prevent concurrent git operations on the same repo
            string vesselLockKey = mission.VesselId ?? dock.VesselId ?? "unknown";

            _Logging.Info(_Header + "acquiring merge lock for vessel " + vesselLockKey + " (mission " + mission.Id + ")");
            IDisposable vesselLock = await VesselRepositoryLock.AcquireAsync(vesselLockKey).ConfigureAwait(false);

            // Vessels sharing one clone and target branch publish to the same ref, so a per-vessel lock alone lets the
            // second of two concurrent landings be rejected as non-fast-forward. The landing target lock is taken inside
            // the vessel lock, in that fixed order, and the per-command clone lock stays innermost.
            string? landingTargetKey = LandingLockKey(dock, vessel?.LocalPath, vessel?.DefaultBranch);
            SharedCloneLockHandle? landingTargetLock = null;
            if (landingTargetKey != null)
            {
                try
                {
                    landingTargetLock = await SharedCloneLock.Default.AcquireLandingTargetAsync(landingTargetKey).ConfigureAwait(false);
                }
                catch
                {
                    vesselLock.Dispose();
                    throw;
                }
            }

            bool landingSucceeded = false;
            bool landingAttempted = false;
            string? landingFailureReason = null;
            string? landingFailureReasonCode = null;
            bool rescueProducedNoCommits = false;
            // A code-producing Worker mission that lands an empty diff has not done its job. It must
            // NOT be reconciled to Complete (that manufactures a false success that corrupts ranking
            // and can false-close objectives). Legitimate no-op personas (Architect emits markers;
            // reviewers approve/reject without committing) are unaffected.
            bool workerProducedNoCommits = false;

            try
            {
                _Logging.Info(_Header + "merge lock acquired for vessel " + vesselLockKey + " (mission " + mission.Id + ")");

                if (!String.IsNullOrWhiteSpace(mission.BranchName))
                {
                    string? capturedRefusal = await CapturedCommitLandingRule.DescribeRefusalAsync(
                        _Git, dock.WorktreePath!, mission, mission.BranchName).ConfigureAwait(false);
                    if (capturedRefusal != null)
                    {
                        await RefuseLandingAsync(mission, MissionStatusEnum.LandingFailed, capturedRefusal).ConfigureAwait(false);
                        return;
                    }
                }

                if (effectivePr)
                {
                    // Push + PR flow
                    landingAttempted = true;
                    await InterruptedLandingResumer.RecordLandingStartedAsync(_Database, mission, LandingModeEnum.PullRequest.ToString(), _Logging).ConfigureAwait(false);
                    try
                    {
                        await RunHarborMutationAsync(dock, "mission-pr-push:" + mission.Id,
                            () => _Git.PushBranchAsync(dock.WorktreePath)).ConfigureAwait(false);
                        _Logging.Info(_Header + "pushed branch " + dock.BranchName);

                        string prBody;
                        if (_PromptTemplateService != null)
                        {
                            Dictionary<string, string> prTemplateParams = new Dictionary<string, string>
                            {
                                ["MissionTitle"] = mission.Title,
                                ["MissionDescription"] = mission.Description ?? ""
                            };
                            string rendered = await _PromptTemplateService.RenderAsync("landing.pr_body", prTemplateParams).ConfigureAwait(false);
                            prBody = !String.IsNullOrEmpty(rendered) ? rendered : "## Mission\n**" + mission.Title + "**\n\n" + (mission.Description ?? "");
                        }
                        else
                        {
                            prBody = "## Mission\n**" + mission.Title + "**\n\n" + (mission.Description ?? "");
                        }

                        // Append PR metadata template
                        Dictionary<string, string> prContext = _TemplateService.BuildContext(mission, null, vessel, voyage, dock);
                        prBody = _TemplateService.RenderPrDescription(_Settings.MessageTemplates, prBody, prContext);

                        string prUrl = await RunHarborMutationAsync(dock, "mission-pr-create:" + mission.Id,
                            () => _Git.CreatePullRequestAsync(dock.WorktreePath, mission.Title, prBody)).ConfigureAwait(false);

                        mission.PrUrl = prUrl;
                        await _Database.Missions.UpdateAsync(mission).ConfigureAwait(false);
                        _Logging.Info(_Header + "created PR: " + prUrl);

                        // PR created — transition to PullRequestOpen (not Complete).
                        // Complete is reserved for when the PR is actually merged.
                        mission.Status = MissionStatusEnum.PullRequestOpen;
                        mission.LastUpdateUtc = DateTime.UtcNow;
                        await _Database.Missions.UpdateAsync(mission).ConfigureAwait(false);
                        _Logging.Info(_Header + "mission " + mission.Id + " PR created, status set to PullRequestOpen");

                        // Emit mission.pull_request_open event
                        try
                        {
                            ArmadaEvent prEvent = new ArmadaEvent("mission.pull_request_open", "Pull request opened: " + mission.Title);
                            Armada.Core.Services.EventOwnerScope.ApplyFromMission(prEvent, mission);
                            prEvent.EntityType = "mission";
                            prEvent.EntityId = mission.Id;
                            prEvent.CaptainId = mission.CaptainId;
                            prEvent.MissionId = mission.Id;
                            prEvent.VesselId = mission.VesselId;
                            prEvent.VoyageId = mission.VoyageId;
                            await _Database.Events.CreateAsync(prEvent).ConfigureAwait(false);
                        }
                        catch (Exception evtEx)
                        {
                            _Logging.Warn(_Header + "error emitting mission.pull_request_open event for " + mission.Id + ": " + evtEx.Message);
                        }

                        // Broadcast PullRequestOpen via WebSocket
                        if (_WebSocketHub != null)
                        {
                            WebSocketDeliveryScope pullRequestScope = WebSocketDeliveryScope.ForOwner(mission.TenantId, mission.UserId);
                            _WebSocketHub.BroadcastEvent("mission.pull_request_open", "Pull request opened: " + mission.Title, new
                            {
                                entityType = "mission",
                                entityId = mission.Id,
                                captainId = mission.CaptainId,
                                missionId = mission.Id,
                                vesselId = mission.VesselId,
                                voyageId = mission.VoyageId
                            }, pullRequestScope);
                            _WebSocketHub.BroadcastMissionChange(mission.Id, MissionStatusEnum.PullRequestOpen.ToString(), mission.Title, mission.VoyageId, pullRequestScope);
                        }

                        // PR path handles its own status — skip the generic landing result block below
                        landingSucceeded = false;
                        landingAttempted = false;

                        // Auto-merge if enabled
                        if (effectiveMerge && !String.IsNullOrEmpty(prUrl))
                        {
                            try
                            {
                                await RunHarborMutationAsync(dock, "mission-pr-automerge:" + mission.Id,
                                    () => _Git.EnableAutoMergeAsync(dock.WorktreePath, prUrl)).ConfigureAwait(false);
                                _Logging.Info(_Header + "enabled auto-merge for PR: " + prUrl);

                                // Poll for merge completion, then transition to Complete
                                if (vessel != null && !String.IsNullOrEmpty(vessel.WorkingDirectory) && !String.IsNullOrEmpty(vessel.LocalPath) && !String.IsNullOrEmpty(dock.BranchName))
                                {
                                    _ = PollAndPullAfterMergeAsync(vessel.WorkingDirectory, vessel.LocalPath, dock.BranchName, prUrl, mission.Id, cleanupPolicy);
                                }
                            }
                            catch (Exception mergeEx)
                            {
                                _Logging.Warn(_Header + "failed to enable auto-merge for " + prUrl + ": " + mergeEx.Message);
                                // PR was created, so mission stays PullRequestOpen even if auto-merge enablement fails
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        _Logging.Warn(_Header + "error pushing/creating PR for mission " + mission.Id + ": " + ex.Message);
                        landingSucceeded = false;
                        landingFailureReason = "Error pushing/creating PR: " + ex.Message;
                        landingFailureReasonCode = "landing_push_failed";
                    }
                }
                else if (effectivePush && vessel != null && (dock.HostCheckout != null
                    || (!String.IsNullOrEmpty(vessel.WorkingDirectory) && !String.IsNullOrEmpty(vessel.LocalPath))))
                {
                    // effectivePush gate: this clause is the LocalMerge / legacy-AutoPush
                    // landing path. Without the gate, vessels with WorkingDirectory set
                    // would silently bypass LandingMode=MergeQueue (the merge-queue clause
                    // below this one is unreachable once we enter here). Per the README's
                    // configuration model, LandingMode is the master selector -- MergeQueue
                    // means "do not local-merge; enqueue for staged review-then-land".
                    // Check if the mission actually produced mergeable changes.
                    // Pipeline stages like Architect may complete without code changes (they output
                    // mission markers to stdout instead). Skip merge if no changes were made.
                    // Use the DiffSnapshot (captured before handoff) and the branch existence in
                    // the bare repo as indicators -- the worktree may already be gone at this point.
                    // Recorded before anything is published, so an Admiral restart during this landing leaves a durable
                    // trace the interrupted-landing resumer can run again.
                    await InterruptedLandingResumer.RecordLandingStartedAsync(_Database, mission,
                        resolvedLandingMode?.ToString() ?? "AutoPush", _Logging).ConfigureAwait(false);

                    bool hasChanges = true;
                    bool branchExists = false;
                    string? branchLookupFailure = null;
                    string repositoryPath = dock.HostCheckout != null
                        ? HarborCheckoutAddress.ForDock(dock.Id) + "/repository"
                        : vessel.LocalPath!;
                    string workingPath = dock.HostCheckout != null
                        ? HarborCheckoutAddress.ForDock(dock.Id) + "/working"
                        : vessel.WorkingDirectory!;
                    if (!String.IsNullOrEmpty(dock.BranchName))
                    {
                        // Also check if the branch actually exists in the bare repo
                        try
                        {
                            branchExists = await _Git.BranchExistsAsync(repositoryPath, dock.BranchName).ConfigureAwait(false);
                        }
                        catch (Exception exception)
                        {
                            if (dock.HostCheckout != null)
                                throw new InvalidOperationException("harbor_landing_source_unavailable", exception);
                            branchLookupFailure = exception.Message;
                            _Logging.Warn(_Header + "could not look up branch " + dock.BranchName + " for mission " + mission.Id + "; it reads as not in the bare repo: " + exception.Message);
                        }
                    }

                    if (String.IsNullOrEmpty(mission.DiffSnapshot) || mission.DiffSnapshot.Trim().Length == 0)
                    {
                        hasChanges = false;
                        _Logging.Info(_Header + "mission " + mission.Id + " has no diff snapshot -- no code changes to merge");
                    }
                    else if (!branchExists)
                    {
                        hasChanges = false;
                        _Logging.Info(_Header + "mission " + mission.Id + " branch " + dock.BranchName + " not in bare repo -- no code changes to merge");
                    }

                    if (!hasChanges)
                    {
                        landingAttempted = true;
                        // Only Worker (the primary code producer) is REQUIRED to produce a diff.
                        // Architect emits stdout markers and reviewer personas (Judge, TestEngineer,
                        // *Analyst, *Reviewer) approve/reject without committing -- for them an empty
                        // diff is a legitimate successful no-op. A Worker that produced nothing is a
                        // hard failure routed through the same no-commits path as a rescue no-op.
                        //
                        // An Audit or Research mission is exempt whatever its persona: its deliverable is
                        // a report, so producing no commit is the success condition, not a failure. Before
                        // mission modes existed this gate marked correct read-only work Failed, because an
                        // unchanged branch is indistinguishable here from a Worker that did nothing.
                        if (PersonaMustProduceChanges(mission.Persona) && !IsDocOnlyMission(mission) && !mission.IsReadOnlyMode)
                        {
                            landingSucceeded = false;
                            workerProducedNoCommits = true;
                            landingFailureReason = "worker_produced_no_commits";
                            landingFailureReasonCode = "worker_produced_no_commits";
                            // Preserve the branch (do not clean up) for inspection/retry.
                            _Logging.Warn(_Header + "worker mission " + mission.Id + " produced no changes -- treating as failure, not a no-op landing");
                        }
                        else if (await DescribeUnprovenNoChangesAsync(mission, vessel, repositoryPath, dock.BranchName, branchExists, branchLookupFailure).ConfigureAwait(false) is string unprovenNoChanges)
                        {
                            // The mission recorded commits past its start, yet the diff snapshot is empty or the
                            // branch is not readable. Absence of evidence is not "nothing to land": keep the
                            // branch and fail the landing so the work is retried instead of dropped.
                            landingSucceeded = false;
                            landingFailureReason = "landing_source_unavailable: " + unprovenNoChanges;
                            landingFailureReasonCode = "landing_source_unavailable";
                            _Logging.Warn(_Header + "mission " + mission.Id + " has no landable changes on record but " + unprovenNoChanges + " -- landing failed, branch retained");
                        }
                        else
                        {
                            // No code changes from a legitimately code-free persona -- skip merge and
                            // mark complete. If the branch still exists, clean it up so successful
                            // no-op missions do not leak stale local or remote branches.
                            landingSucceeded = true;
                            if (mission.IsReadOnlyMode)
                            {
                                _Logging.Info(_Header + "mission " + mission.Id + " is " + mission.Mode +
                                    " mode and produced no commit, which is its success condition -- landing as a no-op");
                            }
                            if (branchExists && !String.IsNullOrEmpty(dock.BranchName))
                            {
                                await CleanupMissionBranchAsync(
                                    repositoryPath,
                                    workingPath,
                                    dock.BranchName,
                                    cleanupPolicy,
                                    "after successful no-op landing",
                                    mission.Id,
                                    dock.HostCheckout == null ? dock.WorktreePath : null,
                                    dock.HostCheckout == null ? null : dock).ConfigureAwait(false);
                            }
                        }
                    }
                    else
                    {
                    // Local merge flow: merge in a dedicated integration worktree, then optionally fast-forward the user's checkout.
                    landingAttempted = true;
                    try
                    {
                        // Render merge commit message from template
                        string? mergeMessage = null;
                        Dictionary<string, string> mergeContext = _TemplateService.BuildContext(mission, null, vessel, voyage, dock);
                        mergeMessage = _TemplateService.RenderMergeCommitMessage(_Settings.MessageTemplates, mergeContext);

                        landingSucceeded = await _LandingService.MergeInDedicatedWorktreeAsync(
                            vessel,
                            mission,
                            vessel.DefaultBranch,
                            dock.BranchName,
                            mergeMessage).ConfigureAwait(false);

                        if (!landingSucceeded)
                        {
                            Mission? currentLanding = await _Database.Missions.ReadAsync(mission.Id).ConfigureAwait(false);
                            Mission? candidateJudge = currentLanding == null ? null
                                : await GeneratedArtifactReviewResolver.ResolveJudgeAsync(_Database, currentLanding).ConfigureAwait(false);
                            if (GeneratedArtifactReviewRule.IsAwaitingApproval(candidateJudge) || candidateJudge?.HeldForOperatorReview == true
                                || GeneratedArtifactReviewRule.IsTemporaryPreparationWait(mission.FailureReason)
                                || mission.FailureReason == "generated_candidate_target_drift"
                                || mission.FailureReason == "generated_candidate_source_changed")
                            {
                                if (currentLanding != null)
                                {
                                    currentLanding.FailureReason = mission.FailureReason ?? "generated_candidate_review_pending";
                                    await _Database.Missions.UpdateAsync(currentLanding).ConfigureAwait(false);
                                }
                                _Logging.Info(_Header + "landing waits for candidate review on mission " + mission.Id + ": " + mission.FailureReason);
                                return;
                            }
                            landingFailureReasonCode = "landing_merge_failed";
                            landingFailureReason = !String.IsNullOrEmpty(mission.FailureReason)
                                ? mission.FailureReason
                                : "Integration worktree merge failed";
                        }

                        // Only clean up the mission branch after confirmed success (merge + push).
                        // Preserve branch on failure for retry.
                        if (landingSucceeded)
                        {
                            await RecordVerifiedLandingFactAsync(mission, repositoryPath, vessel.DefaultBranch).ConfigureAwait(false);
                            using IDisposable cleanupAdmission = await DirectLandingAdmission.AcquireAsync(_Database, mission.TenantId, mission.VoyageId, mission.Id).ConfigureAwait(false);
                            if (await DirectLandingAdmission.IsCancelledAsync(_Database, mission).ConfigureAwait(false)) return;
                            await CleanupMissionBranchAsync(
                                repositoryPath,
                                workingPath,
                                dock.BranchName,
                                cleanupPolicy,
                                "after successful landing",
                                mission.Id,
                                dock.HostCheckout == null ? dock.WorktreePath : null,
                                dock.HostCheckout == null ? null : dock).ConfigureAwait(false);
                        }
                        else if (!landingSucceeded)
                        {
                            _Logging.Info(_Header + "preserving branch " + dock.BranchName + " for retry (landing failed)");
                        }
                        else
                        {
                            _Logging.Info(_Header + "branch cleanup policy is None — retaining branch " + dock.BranchName + " for inspection");
                        }
                    }
                    catch (Exception ex)
                    {
                        _Logging.Warn(_Header + "error merging locally for mission " + mission.Id + ": " + ex.Message + " -- branch " + dock.BranchName + " is still available in the bare repo");
                        landingSucceeded = false;
                        landingFailureReason = "Error merging locally: " + ex.Message;
                        landingFailureReasonCode = "landing_merge_failed";
                    }
                    } // end hasChanges else
                }
                else if (landingModeIsMergeQueue)
                {
                    // MergeQueue mode: auto-enqueue the branch into the merge queue.
                    // Processing (test-and-land) remains a separate trigger via armada_process_merge_queue.
                    try
                    {
                        string targetBranch = vessel?.DefaultBranch ?? "main";
                        MergeQueueNoOpDecision? noOpDecision = await DetectMergeQueueNoOpAsync(mission, dock, vessel, targetBranch).ConfigureAwait(false);
                        if (noOpDecision != null)
                        {
                            landingAttempted = true;
                            landingSucceeded = noOpDecision.TreatAsSuccess;
                            rescueProducedNoCommits = noOpDecision.RescueProducedNoCommits;
                            landingFailureReason = noOpDecision.TreatAsSuccess
                                ? null
                                : (noOpDecision.RescueProducedNoCommits ? "rescue_produced_no_commits" : noOpDecision.Reason);
                            if (noOpDecision.TreatAsSuccess)
                            {
                                _Logging.Info(_Header + "mission " + mission.Id + " merge-queue enqueue is a no-op already integrated case: " + noOpDecision.Reason);
                                try
                                {
                                    ArmadaEvent noOpEvent = new ArmadaEvent("mission.noop_already_integrated", "no-op integration: work already at target");
                                    Armada.Core.Services.EventOwnerScope.ApplyFromMission(noOpEvent, mission);
                                    noOpEvent.EntityType = "mission";
                                    noOpEvent.EntityId = mission.Id;
                                    noOpEvent.MissionId = mission.Id;
                                    noOpEvent.VesselId = mission.VesselId;
                                    noOpEvent.VoyageId = mission.VoyageId;
                                    noOpEvent.CaptainId = mission.CaptainId;
                                    await _Database.Events.CreateAsync(noOpEvent).ConfigureAwait(false);
                                }
                                catch (Exception evtEx)
                                {
                                    _Logging.Warn(_Header + "error emitting no-op already-integrated event for " + mission.Id + ": " + evtEx.Message);
                                }
                            }
                            else
                            {
                                _Logging.Warn(_Header + "refusing merge-queue enqueue for mission " + mission.Id + ": " + noOpDecision.Reason);
                            }
                        }
                        else
                        {
                        MergeEntry entry = new MergeEntry(dock.BranchName, targetBranch);
                        entry.MissionId = mission.Id;
                        entry.VesselId = mission.VesselId;
                        // Queue processing reads both the vessel and the mission in the entry's tenant, so the
                        // entry carries a tenant only when they share it; otherwise it stays unscoped and readable.
                        entry.TenantId = MergeQueueService.ResolveSharedEntryTenant(mission.TenantId, vessel?.TenantId);
                        entry.UserId = mission.UserId ?? vessel?.UserId;
                        string requestedEntryId = entry.Id;
                        (MergeEntry? enqueuedEntry, string? handoffLostReason) = await EnqueueMergeEntryAsync(mission, entry).ConfigureAwait(false);
                        if (handoffLostReason != null)
                        {
                            // No durable entry exists, so nothing will land this work. The mission leaves
                            // WorkProduced with the reason recorded; retry-landing is the recovery.
                            landingAttempted = true;
                            landingSucceeded = false;
                            landingFailureReason = handoffLostReason;
                            landingFailureReasonCode = MergeQueueHandoffLostCode;
                        }
                        else if (enqueuedEntry == null)
                        {
                            // The enqueue call failed but the mission already has an active entry, so the
                            // handoff is durable and the queue lands it.
                        }
                        else if (!String.Equals(enqueuedEntry.Id, requestedEntryId, StringComparison.Ordinal))
                        {
                            entry = enqueuedEntry;
                            // The branch already had an active entry; the queue recorded the attach. Its auto-land
                            // evaluation and enqueued event ran when that entry was created.
                            _Logging.Info(_Header + "mission " + mission.Id + " attached to existing merge entry " + entry.Id + " (branch " + dock.BranchName + " -> " + targetBranch + ")");
                        }
                        else
                        {
                        entry = enqueuedEntry;
                        _Logging.Info(_Header + "mission " + mission.Id + " auto-enqueued as merge entry " + entry.Id + " (branch " + dock.BranchName + " -> " + targetBranch + ")");

                        // Evaluate vessel auto-land predicate
                        Armada.Core.Models.AutoLandPredicate? autoLandPredicate = vessel?.GetAutoLandPredicate();
                        if (autoLandPredicate is { Enabled: true })
                        {
                            string autoLandDiff;
                            try
                            {
                                autoLandDiff = await _Git.DiffAsync(dock.WorktreePath, targetBranch).ConfigureAwait(false);
                            }
                            catch (Exception diffEx)
                            {
                                _Logging.Warn(_Header + "auto-land diff retrieval failed for mission " + mission.Id + ": " + diffEx.Message);
                                autoLandDiff = string.Empty;
                            }

                            EvaluationResult autoLandResult = _AutoLandEvaluator.Evaluate(autoLandDiff, autoLandPredicate);
                            string capturedEntryId = entry.Id;
                            if (autoLandResult is EvaluationResult.Pass)
                            {
                                _Logging.Info(_Header + "auto-land predicate passed for mission " + mission.Id + " entry " + entry.Id + " -- triggering ProcessEntryByIdAsync");
                                try
                                {
                                    ArmadaEvent autoLandEvent = new ArmadaEvent("merge_queue.auto_land_triggered", "Auto-land triggered for mission " + mission.Id + " entry " + entry.Id);
                                    Armada.Core.Services.EventOwnerScope.ApplyFromMission(autoLandEvent, mission);
                                    autoLandEvent.EntityType = "merge_entry";
                                    autoLandEvent.EntityId = entry.Id;
                                    autoLandEvent.MissionId = mission.Id;
                                    autoLandEvent.VesselId = mission.VesselId;
                                    autoLandEvent.VoyageId = mission.VoyageId;
                                    autoLandEvent.CaptainId = mission.CaptainId;
                                    autoLandEvent.Payload = JsonSerializer.Serialize(new { entryId = entry.Id, missionId = mission.Id, vesselId = mission.VesselId, predicate = autoLandPredicate });
                                    await _Database.Events.CreateAsync(autoLandEvent).ConfigureAwait(false);
                                }
                                catch (Exception evtEx)
                                {
                                    _Logging.Warn(_Header + "error emitting merge_queue.auto_land_triggered event for " + mission.Id + ": " + evtEx.Message);
                                }

                                // Auto-land safety net (Layer 1 sync evaluation)
                                ConventionCheckResult conventionResult = _ConventionChecker.Check(autoLandDiff);
                                CriticalTriggerResult triggerResult = _CriticalTriggerEvaluator.Evaluate(autoLandDiff, conventionResult);

                                bool calibrationActive = (vessel?.AutoLandCalibrationLandedCount ?? 0) < 50;
                                bool needsDeepReview = calibrationActive || triggerResult.Fired;

                                entry.AuditLane = needsDeepReview ? "Deferred" : "Fast";
                                entry.AuditConventionPassed = conventionResult.Passed;
                                entry.AuditConventionNotes = conventionResult.Passed
                                    ? null
                                    : JsonSerializer.Serialize(conventionResult.Violations);
                                entry.AuditCriticalTrigger = string.Join(",", triggerResult.TriggeredCriteria);
                                entry.AuditDeepPicked = needsDeepReview;
                                entry.AuditDeepVerdict = needsDeepReview ? "Pending" : null;

                                await _Database.MergeEntries.UpdateAsync(entry).ConfigureAwait(false);

                                _ = Task.Run(async () =>
                                {
                                    try
                                    {
                                        await _MergeQueue.ProcessEntryByIdAsync(capturedEntryId).ConfigureAwait(false);
                                    }
                                    catch (Exception bgEx)
                                    {
                                        _Logging.Warn(_Header + "auto-land background processing failed for entry " + capturedEntryId + ": " + bgEx.Message);
                                    }
                                });
                            }
                            else if (autoLandResult is EvaluationResult.Fail autoLandFail)
                            {
                                _Logging.Info(_Header + "auto-land predicate failed for mission " + mission.Id + " entry " + entry.Id + ": " + autoLandFail.Reason);
                                try
                                {
                                    ArmadaEvent skipEvent = new ArmadaEvent("merge_queue.auto_land_skipped", "Auto-land skipped for mission " + mission.Id + " entry " + entry.Id + ": " + autoLandFail.Reason);
                                    Armada.Core.Services.EventOwnerScope.ApplyFromMission(skipEvent, mission);
                                    skipEvent.EntityType = "merge_entry";
                                    skipEvent.EntityId = entry.Id;
                                    skipEvent.MissionId = mission.Id;
                                    skipEvent.VesselId = mission.VesselId;
                                    skipEvent.VoyageId = mission.VoyageId;
                                    skipEvent.CaptainId = mission.CaptainId;
                                    skipEvent.Payload = JsonSerializer.Serialize(new { entryId = entry.Id, missionId = mission.Id, vesselId = mission.VesselId, reason = autoLandFail.Reason, predicate = autoLandPredicate });
                                    await _Database.Events.CreateAsync(skipEvent).ConfigureAwait(false);
                                }
                                catch (Exception evtEx)
                                {
                                    _Logging.Warn(_Header + "error emitting merge_queue.auto_land_skipped event for " + mission.Id + ": " + evtEx.Message);
                                }

                                try
                                {
                                    await _RemoteTriggerService.FireDrainerAsync(
                                        mission.VesselId ?? string.Empty,
                                        "auto_land_skipped: mission " + mission.Id + " entry " + entry.Id + " :: " + autoLandFail.Reason,
                                        default).ConfigureAwait(false);
                                }
                                catch (Exception firEx)
                                {
                                    _Logging.Warn(_Header + "FireDrainerAsync failed for auto_land_skipped event: " + firEx.Message);
                                }
                            }
                        }

                        // Emit merge_queue.enqueued event
                        try
                        {
                            ArmadaEvent mqEvent = new ArmadaEvent("merge_queue.enqueued", "Mission " + mission.Id + " auto-enqueued for merge queue: " + dock.BranchName + " -> " + targetBranch);
                            Armada.Core.Services.EventOwnerScope.ApplyFromMission(mqEvent, mission);
                            mqEvent.EntityType = "merge_entry";
                            mqEvent.EntityId = entry.Id;
                            mqEvent.MissionId = mission.Id;
                            mqEvent.VesselId = mission.VesselId;
                            mqEvent.VoyageId = mission.VoyageId;
                            mqEvent.CaptainId = mission.CaptainId;
                            await _Database.Events.CreateAsync(mqEvent).ConfigureAwait(false);
                        }
                        catch (Exception evtEx)
                        {
                            _Logging.Warn(_Header + "error emitting merge_queue.enqueued event for " + mission.Id + ": " + evtEx.Message);
                        }
                        }

                        try
                        {
                            await _RemoteTriggerService.FireDrainerAsync(
                                mission.VesselId ?? string.Empty,
                                "WorkProduced: mission " + mission.Id + " (" + mission.Title + ") on vessel " + (mission.VesselId ?? string.Empty),
                                default).ConfigureAwait(false);
                        }
                        catch (Exception firEx)
                        {
                            _Logging.Warn(_Header + "FireDrainerAsync failed for WorkProduced event: " + firEx.Message);
                        }
                        }
                    }
                    catch (Exception mqEx)
                    {
                        _Logging.Warn(_Header + "error auto-enqueuing merge entry for mission " + mission.Id + ": " + mqEx.Message + " — branch " + dock.BranchName + " is still available for manual enqueue");
                        if (!landingAttempted)
                        {
                            string? lostReason = await ResolveLostHandoffReasonAsync(mission, "merge-queue handoff failed: " + mqEx.Message).ConfigureAwait(false);
                            if (lostReason != null)
                            {
                                landingAttempted = true;
                                landingSucceeded = false;
                                landingFailureReason = lostReason;
                                landingFailureReasonCode = MergeQueueHandoffLostCode;
                            }
                        }
                    }
                    // With a durable entry the mission stays WorkProduced and merge queue processing lands it
                }
                else
                {
                    _Logging.Info(_Header + "mission " + mission.Id + " work produced — branch " + dock.BranchName + " available in bare repo (landing mode: " + (resolvedLandingMode?.ToString() ?? "not configured") + ")");
                    // No landing configured or LandingMode.None — mission stays as WorkProduced
                }
            }
            finally
            {
                landingTargetLock?.Dispose();
                vesselLock.Dispose();
                _Logging.Info(_Header + "merge lock released for vessel " + vesselLockKey + " (mission " + mission.Id + ")");
            }

            // Transition mission status based on landing result
            if (landingAttempted)
            {
                using IDisposable admission = await DirectLandingAdmission.AcquireAsync(_Database, mission.TenantId, mission.VoyageId, mission.Id).ConfigureAwait(false);
                if (await DirectLandingAdmission.IsCancelledAsync(_Database, mission).ConfigureAwait(false)) return;
                if (landingSucceeded)
                {
                    mission.Status = MissionStatusEnum.Complete;
                    mission.CompletedUtc = DateTime.UtcNow;
                    mission.LastUpdateUtc = DateTime.UtcNow;
                    await _Database.Missions.UpdateAsync(mission).ConfigureAwait(false);
                    _Logging.Info(_Header + "mission " + mission.Id + " landed successfully, status set to Complete");
                    FireIndexRefreshForVessel(mission.VesselId, "mission " + mission.Id + " landed successfully");
                    await Armada.Core.Services.TerminalLandingContinuationEvents.RecordLandedAsync(_Database, mission, _Logging).ConfigureAwait(false);

                    // Emit mission.completed event
                    try
                    {
                        ArmadaEvent completedEvent = new ArmadaEvent("mission.completed", "Mission completed: " + mission.Title);
                        Armada.Core.Services.EventOwnerScope.ApplyFromMission(completedEvent, mission);
                        completedEvent.EntityType = "mission";
                        completedEvent.EntityId = mission.Id;
                        completedEvent.CaptainId = mission.CaptainId;
                        completedEvent.MissionId = mission.Id;
                        completedEvent.VesselId = mission.VesselId;
                        completedEvent.VoyageId = mission.VoyageId;
                        await _Database.Events.CreateAsync(completedEvent).ConfigureAwait(false);
                    }
                    catch (Exception evtEx)
                    {
                        _Logging.Warn(_Header + "error emitting mission.completed event for " + mission.Id + ": " + evtEx.Message);
                    }
                }
                else if (rescueProducedNoCommits || workerProducedNoCommits)
                {
                    // A mission that emitted zero commits (auto-rescue with branch HEAD == target HEAD,
                    // or a Worker whose landed diff is empty) is a hard failure, not a landing retry:
                    // there is nothing to land and it must NOT be reconciled to Complete. Fail the
                    // mission so recovery orchestrators (matching by ParentMissionId) and objective
                    // reconciliation reflect the true outcome instead of a false success.
                    string noCommitsReason = rescueProducedNoCommits ? "rescue_produced_no_commits" : "worker_produced_no_commits";
                    landingFailureReasonCode = noCommitsReason;
                    mission.Status = MissionStatusEnum.Failed;
                    mission.FailureReason = noCommitsReason;
                    mission.LastUpdateUtc = DateTime.UtcNow;
                    await _Database.Missions.UpdateAsync(mission).ConfigureAwait(false);
                    _Logging.Warn(_Header + "mission " + mission.Id + " produced no commits (" + noCommitsReason + "), status set to Failed");
                    await Armada.Core.Services.MissionAttemptFactRecorder.RecordAsync(_Database, mission, MissionAttemptFactTypeEnum.Failed, noCommitsReason, _Logging).ConfigureAwait(false);

                    // Emit no-commits event
                    try
                    {
                        string noCommitsEventType = rescueProducedNoCommits ? "mission.rescue_no_commits" : "mission.worker_no_commits";
                        string noCommitsEventMsg = (rescueProducedNoCommits ? "Auto-rescue produced no commits: " : "Worker produced no changes: ") + mission.Title;
                        ArmadaEvent noCommitsEvent = new ArmadaEvent(noCommitsEventType, noCommitsEventMsg);
                        Armada.Core.Services.EventOwnerScope.ApplyFromMission(noCommitsEvent, mission);
                        noCommitsEvent.EntityType = "mission";
                        noCommitsEvent.EntityId = mission.Id;
                        noCommitsEvent.CaptainId = mission.CaptainId;
                        noCommitsEvent.MissionId = mission.Id;
                        noCommitsEvent.VesselId = mission.VesselId;
                        noCommitsEvent.VoyageId = mission.VoyageId;
                        await _Database.Events.CreateAsync(noCommitsEvent).ConfigureAwait(false);
                    }
                    catch (Exception evtEx)
                    {
                        _Logging.Warn(_Header + "error emitting no-commits event for " + mission.Id + ": " + evtEx.Message);
                    }
                }
                else
                {
                    mission.Status = MissionStatusEnum.LandingFailed;
                    mission.FailureReason = landingFailureReason;
                    mission.LastUpdateUtc = DateTime.UtcNow;
                    await _Database.Missions.UpdateAsync(mission).ConfigureAwait(false);
                    _Logging.Warn(_Header + "mission " + mission.Id + " landing failed, status set to LandingFailed");
                    await Armada.Core.Services.MissionAttemptFactRecorder.RecordAsync(_Database, mission, MissionAttemptFactTypeEnum.Failed, landingFailureReasonCode, _Logging).ConfigureAwait(false);

                    // Emit mission.landing_failed event
                    try
                    {
                        ArmadaEvent failedEvent = new ArmadaEvent("mission.landing_failed", "Landing failed: " + mission.Title);
                        Armada.Core.Services.EventOwnerScope.ApplyFromMission(failedEvent, mission);
                        failedEvent.EntityType = "mission";
                        failedEvent.EntityId = mission.Id;
                        failedEvent.CaptainId = mission.CaptainId;
                        failedEvent.MissionId = mission.Id;
                        failedEvent.VesselId = mission.VesselId;
                        failedEvent.VoyageId = mission.VoyageId;
                        await _Database.Events.CreateAsync(failedEvent).ConfigureAwait(false);
                    }
                    catch (Exception evtEx)
                    {
                        _Logging.Warn(_Header + "error emitting mission.landing_failed event for " + mission.Id + ": " + evtEx.Message);
                    }
                }
            }

            // Broadcast via WebSocket for real-time UI updates.
            // Derive event type from mission.Status (not from boolean flags) so the broadcast
            // accurately reflects the current state. This prevents the PR path from emitting
            // a misleading "mission.work_produced" broadcast when the mission is already PullRequestOpen.
            if (_WebSocketHub != null)
            {
                string eventType;
                string eventMessage;

                switch (mission.Status)
                {
                    case MissionStatusEnum.Complete:
                        eventType = "mission.completed";
                        eventMessage = "Mission completed: " + mission.Title;
                        break;
                    case MissionStatusEnum.LandingFailed:
                        eventType = "mission.landing_failed";
                        eventMessage = "Landing failed: " + mission.Title;
                        break;
                    case MissionStatusEnum.Failed:
                        eventType = "mission.failed";
                        eventMessage = "Mission failed: " + mission.Title;
                        break;
                    case MissionStatusEnum.PullRequestOpen:
                        eventType = "mission.pull_request_open";
                        eventMessage = "Pull request open: " + mission.Title;
                        break;
                    default:
                        eventType = "mission.work_produced";
                        eventMessage = "Work produced: " + mission.Title;
                        break;
                }

                _WebSocketHub.BroadcastEvent(eventType, eventMessage, new
                {
                    entityType = "mission",
                    entityId = mission.Id,
                    captainId = mission.CaptainId,
                    missionId = mission.Id,
                    vesselId = mission.VesselId,
                    voyageId = mission.VoyageId
                }, WebSocketDeliveryScope.ForOwner(mission.TenantId, mission.UserId));

                // Broadcast specific mission change for dashboard toast notifications
                _WebSocketHub.BroadcastMissionChange(mission);
            }

            // NOTE: Dock reclaim is NOT done here. MissionService.HandleCompletionAsync
            // owns the full finalization sequence (reclaim dock, release captain, dispatch next)
            // to prevent duplicate reclaim calls from racing.
        }

        private async Task CompleteWithoutLandingAsync(Mission mission, string reason)
        {
            using IDisposable admission = await DirectLandingAdmission.AcquireAsync(_Database, mission.TenantId, mission.VoyageId, mission.Id).ConfigureAwait(false);
            if (await DirectLandingAdmission.IsCancelledAsync(_Database, mission).ConfigureAwait(false)) return;
            _Logging.Info(_Header + "mission " + mission.Id + " is not landed: " + reason);
            if (mission.Status == MissionStatusEnum.WorkProduced || mission.Status == MissionStatusEnum.LandingFailed)
            {
                mission.Status = MissionStatusEnum.Complete;
                mission.FailureReason = null;
                mission.CompletedUtc = DateTime.UtcNow;
                mission.LastUpdateUtc = DateTime.UtcNow;
                await _Database.Missions.UpdateAsync(mission).ConfigureAwait(false);
            }

            try
            {
                ArmadaEvent skipped = new ArmadaEvent(Armada.Core.Services.MissionLandingEligibility.SkippedEvent,
                    "Mission not landed: " + reason);
                Armada.Core.Services.EventOwnerScope.ApplyFromMission(skipped, mission);
                skipped.EntityType = "mission";
                skipped.EntityId = mission.Id;
                skipped.CaptainId = mission.CaptainId;
                skipped.MissionId = mission.Id;
                skipped.VesselId = mission.VesselId;
                skipped.VoyageId = mission.VoyageId;
                await _Database.Events.CreateAsync(skipped).ConfigureAwait(false);
            }
            catch (Exception evtEx)
            {
                _Logging.Warn(_Header + "error emitting " + Armada.Core.Services.MissionLandingEligibility.SkippedEvent
                    + " event for " + mission.Id + ": " + evtEx.Message);
            }

            if (_WebSocketHub != null)
            {
                _WebSocketHub.BroadcastMissionChange(mission.Id, mission.Status.ToString(), mission.Title, mission.VoyageId,
                    WebSocketDeliveryScope.ForOwner(mission.TenantId, mission.UserId));
            }
        }

        /// <summary>
        /// Enqueue a mission's branch and require a durable entry. A thrown or empty enqueue still counts as a
        /// handoff when the mission already has an active entry; otherwise the handoff is lost and the reason is
        /// returned so the caller records it on the mission.
        /// </summary>
        /// <returns>The enqueued entry; or no entry and no reason when an active entry already exists; or a lost-handoff reason.</returns>
        private async Task<(MergeEntry? Entry, string? LostReason)> EnqueueMergeEntryAsync(Mission mission, MergeEntry entry)
        {
            string failure;
            try
            {
                MergeEntry? enqueued = await _MergeQueue.EnqueueAsync(entry).ConfigureAwait(false);
                if (enqueued != null && !String.IsNullOrWhiteSpace(enqueued.Id)) return (enqueued, null);
                failure = "the merge queue returned no durable entry";
            }
            catch (Exception ex)
            {
                failure = "enqueue failed: " + ex.Message;
            }

            return (null, await ResolveLostHandoffReasonAsync(mission, failure).ConfigureAwait(false));
        }

        /// <summary>
        /// Decide whether a failed merge-queue handoff left the mission without a landing path.
        /// </summary>
        /// <returns>The recorded reason when the mission has no active merge entry; null when an entry exists and the queue lands it.</returns>
        private async Task<string?> ResolveLostHandoffReasonAsync(Mission mission, string failure)
        {
            bool durable = false;
            try
            {
                durable = await _MergeQueue.HasActiveMergeEntryForMissionAsync(mission.Id).ConfigureAwait(false);
            }
            catch (Exception probeEx)
            {
                _Logging.Warn(_Header + "could not verify a merge entry for mission " + mission.Id + " after a failed handoff: " + probeEx.Message);
            }

            if (durable)
            {
                _Logging.Warn(_Header + "merge-queue handoff for mission " + mission.Id + " reported a failure (" + failure + ") but an active entry exists");
                return null;
            }

            _Logging.Warn(_Header + "merge-queue handoff lost for mission " + mission.Id + ": " + failure);
            return MergeQueueHandoffLostPrefix + failure;
        }

        private async Task RefuseLandingAsync(Mission mission, MissionStatusEnum status, string reason)
        {
            using (await DirectLandingAdmission.AcquireAsync(_Database, mission.TenantId, mission.VoyageId, mission.Id).ConfigureAwait(false))
            {
                if (await DirectLandingAdmission.IsCancelledAsync(_Database, mission).ConfigureAwait(false)) return;
                mission.Status = status;
                mission.FailureReason = reason;
                mission.CompletedUtc = DateTime.UtcNow;
                mission.LastUpdateUtc = DateTime.UtcNow;
                await _Database.Missions.UpdateAsync(mission).ConfigureAwait(false);
                await MissionAttemptFactRecorder.RecordAsync(_Database, mission, MissionAttemptFactTypeEnum.Failed,
                    "landing_refused", _Logging).ConfigureAwait(false);
            }

            try
            {
                await _RemoteTriggerService.FireDrainerAsync(
                    mission.VesselId ?? string.Empty,
                    "MissionFailed: mission " + mission.Id + " (" + mission.Title + ") :: " + (mission.FailureReason ?? "no reason"),
                    default).ConfigureAwait(false);
            }
            catch (Exception firEx)
            {
                _Logging.Warn(_Header + "FireDrainerAsync failed for MissionFailed event: " + firEx.Message);
            }

            if (_WebSocketHub != null)
            {
                _WebSocketHub.BroadcastMissionChange(mission.Id, status.ToString(), mission.Title, mission.VoyageId,
                    WebSocketDeliveryScope.ForOwner(mission.TenantId, mission.UserId));
            }
        }

        private async Task AttachLeakHunkFlagsAsync(Mission mission, Vessel? vessel, DockBoundaryScanResult boundaryResult, string? unifiedDiff)
        {
            LeakHunkAdapter? adapter = _LeakHunkAdapter;
            if (adapter == null) return;

            // The landing gate has no caller token, so the client applies its own settings timeout: a
            // slow decision returns unavailable and the deterministic verdict stands.
            IReadOnlyList<DockBoundaryAdvisoryFlag> flags = await adapter
                .EvaluateAsync(unifiedDiff, vessel?.Name, mission, boundaryResult, CancellationToken.None)
                .ConfigureAwait(false);

            foreach (DockBoundaryAdvisoryFlag flag in flags)
            {
                _Logging.Warn(_Header + "advisory leak flag (" + flag.Kind + ") on '" + flag.Path
                    + "' for mission " + mission.Id + "; the landing is not held, review the hunk");
            }
        }

        private static string FormatDockBoundaryFailureReason(DockBoundaryScanResult result, string vesselName)
        {
            if (result == null || result.Findings.Count == 0)
            {
                return LandingRefusalReasons.DockBoundaryPrefix + " for vessel '" + (vesselName ?? "") + "'.";
            }

            DockBoundaryFinding first = result.Findings[0];
            if (first.Kind == DockBoundaryFindingKindEnum.ProtectedPath)
            {
                return ProtectedPathsValidator.FormatFailureReason(first.Path ?? first.FindingLabel, vesselName);
            }

            return LandingRefusalReasons.DockBoundaryPrefix + " for vessel '" + (vesselName ?? "") + "': " + first.Message;
        }

        /// <summary>
        /// Handle voyage completion by broadcasting to the dashboard.
        /// </summary>
        public Task HandleVoyageCompleteAsync(Voyage voyage)
        {
            _Logging.Info(_Header + "voyage " + voyage.Id + " reached terminal status " + voyage.Status + ", broadcasting to dashboard");

            if (_WebSocketHub != null)
            {
                _WebSocketHub.BroadcastVoyageChange(voyage);
            }

            return Task.CompletedTask;
        }

        /// <summary>
        /// Persistent PR reconciler: checks if a PullRequestOpen mission's PR has been merged.
        /// Called from the health-check loop via delegate. Returns true if the mission was reconciled.
        /// </summary>
        public async Task<bool> HandleReconcilePullRequestAsync(Mission mission)
        {
            if (mission == null || String.IsNullOrEmpty(mission.PrUrl)) return false;
            if (mission.Status != MissionStatusEnum.PullRequestOpen) return false;

            // Find the vessel to get working directory context for gh CLI
            Vessel? vessel = null;
            if (!String.IsNullOrEmpty(mission.VesselId))
                vessel = await _Database.Vessels.ReadAsync(mission.VesselId).ConfigureAwait(false);

            Dock? missionDock = !String.IsNullOrWhiteSpace(mission.DockId)
                ? await _Database.Docks.ReadAsync(mission.DockId).ConfigureAwait(false)
                : null;
            if (missionDock?.HostCheckoutLifecycle != null && missionDock.HostCheckout == null)
            {
                _Logging.Warn(_Header + "PR reconciler: Harbor binding is incomplete for mission " + mission.Id);
                return false;
            }
            if (missionDock?.HostCheckout != null)
                return await HandleHarborReconcilePullRequestAsync(mission, vessel, missionDock).ConfigureAwait(false);

            string? workingDir = vessel?.WorkingDirectory ?? vessel?.LocalPath;
            if (String.IsNullOrEmpty(workingDir)) return false;

            try
            {
                bool merged = await _Git.IsPrMergedAsync(workingDir, mission.PrUrl).ConfigureAwait(false);
                if (merged)
                {
                    mission.Status = MissionStatusEnum.Complete;
                    mission.CompletedUtc = DateTime.UtcNow;
                    mission.LastUpdateUtc = DateTime.UtcNow;
                    await _Database.Missions.UpdateAsync(mission).ConfigureAwait(false);
                    _Logging.Info(_Header + "PR reconciler: mission " + mission.Id + " PR merged, status set to Complete");
                    FireIndexRefreshForVessel(mission.VesselId, "PR reconciler completed mission " + mission.Id);

                    // Pull latest into working directory if available
                    if (!String.IsNullOrEmpty(vessel?.WorkingDirectory))
                    {
                        try
                        {
                            await _Git.PullAsync(vessel.WorkingDirectory).ConfigureAwait(false);
                        }
                        catch (Exception pullEx)
                        {
                            _Logging.Warn(_Header + "PR reconciler: pull failed for " + vessel.WorkingDirectory + ": " + pullEx.Message);
                        }
                    }

                    if (vessel != null)
                        await RecordFreshPullRequestLandingFactAsync(mission, String.IsNullOrWhiteSpace(vessel.LocalPath) ? workingDir : vessel.LocalPath).ConfigureAwait(false);
                    return true;
                }
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "PR reconciler: error checking PR status for mission " + mission.Id + ": " + ex.Message);
            }

            return false;
        }

        /// <summary>
        /// Poll for PR merge completion, pull latest, transition mission to Complete, and clean up branches.
        /// </summary>
        public async Task PollAndPullAfterMergeAsync(string workingDirectory, string bareRepoPath, string branchName, string prUrl, string missionId, BranchCleanupPolicyEnum cleanupPolicy = BranchCleanupPolicyEnum.LocalOnly)
        {
            try
            {
                // Poll for up to 5 minutes (30 attempts, 10 seconds apart)
                // Uses the vessel working directory (not the mission dock) for gh CLI context,
                // since the dock worktree may be reclaimed before the PR merges.
                for (int i = 0; i < 30; i++)
                {
                    await Task.Delay(TimeSpan.FromSeconds(10)).ConfigureAwait(false);

                    bool merged = await _Git.IsPrMergedAsync(workingDirectory, prUrl).ConfigureAwait(false);
                    if (merged)
                    {
                        _Logging.Info(_Header + "PR " + prUrl + " merged, pulling into " + workingDirectory);
                        await _Git.PullAsync(workingDirectory).ConfigureAwait(false);
                        _Logging.Info(_Header + "pulled latest into " + workingDirectory + " after PR merge");

                        // Transition mission from PullRequestOpen to Complete
                        try
                        {
                            Mission? mission = await _Database.Missions.ReadAsync(missionId).ConfigureAwait(false);
                            if (mission != null && mission.Status == MissionStatusEnum.PullRequestOpen)
                            {
                                mission.Status = MissionStatusEnum.Complete;
                                mission.CompletedUtc = DateTime.UtcNow;
                                mission.LastUpdateUtc = DateTime.UtcNow;
                                await _Database.Missions.UpdateAsync(mission).ConfigureAwait(false);
                                _Logging.Info(_Header + "mission " + missionId + " PR merged, status set to Complete");
                                Vessel? landedVessel = String.IsNullOrEmpty(mission.VesselId) ? null
                                    : await _Database.Vessels.ReadAsync(mission.VesselId).ConfigureAwait(false);
                                if (landedVessel != null)
                                    await RecordFreshPullRequestLandingFactAsync(mission, String.IsNullOrWhiteSpace(bareRepoPath) ? workingDirectory : bareRepoPath).ConfigureAwait(false);
                                FireIndexRefreshForVessel(mission.VesselId, "PR poller completed mission " + missionId);

                                // Emit mission.completed event
                                try
                                {
                                    ArmadaEvent completedEvent = new ArmadaEvent("mission.completed", "Mission completed (PR merged): " + mission.Title);
                                    Armada.Core.Services.EventOwnerScope.ApplyFromMission(completedEvent, mission);
                                    completedEvent.EntityType = "mission";
                                    completedEvent.EntityId = mission.Id;
                                    completedEvent.CaptainId = mission.CaptainId;
                                    completedEvent.MissionId = mission.Id;
                                    completedEvent.VesselId = mission.VesselId;
                                    completedEvent.VoyageId = mission.VoyageId;
                                    await _Database.Events.CreateAsync(completedEvent).ConfigureAwait(false);
                                }
                                catch (Exception evtEx)
                                {
                                    _Logging.Warn(_Header + "error emitting mission.completed event for " + missionId + ": " + evtEx.Message);
                                }

                                // Broadcast via WebSocket
                                if (_WebSocketHub != null)
                                {
                                    WebSocketDeliveryScope completedScope = WebSocketDeliveryScope.ForOwner(mission.TenantId, mission.UserId);
                                    _WebSocketHub.BroadcastEvent("mission.completed", "Mission completed (PR merged): " + mission.Title, new
                                    {
                                        entityType = "mission",
                                        entityId = mission.Id,
                                        captainId = mission.CaptainId,
                                        missionId = mission.Id,
                                        vesselId = mission.VesselId,
                                        voyageId = mission.VoyageId
                                    }, completedScope);
                                    _WebSocketHub.BroadcastMissionChange(mission.Id, MissionStatusEnum.Complete.ToString(), mission.Title, mission.VoyageId, completedScope);
                                }
                            }
                        }
                        catch (Exception statusEx)
                        {
                            _Logging.Warn(_Header + "error transitioning mission " + missionId + " to Complete after PR merge: " + statusEx.Message);
                        }

                        // Clean up the mission branch based on cleanup policy
                        if (cleanupPolicy != BranchCleanupPolicyEnum.None)
                        {
                            try
                            {
                                await _Git.DeleteLocalBranchAsync(bareRepoPath, branchName).ConfigureAwait(false);
                                _Logging.Info(_Header + "deleted branch " + branchName + " from bare repo after PR merge");
                            }
                            catch (Exception branchEx)
                            {
                                _Logging.Warn(_Header + "failed to delete branch " + branchName + " from bare repo: " + branchEx.Message);
                                await EmitBranchCleanupFailedAsync(missionId, branchName, bareRepoPath, branchEx.Message).ConfigureAwait(false);
                            }

                            if (cleanupPolicy == BranchCleanupPolicyEnum.LocalAndRemote)
                            {
                                try
                                {
                                    await _Git.DeleteRemoteBranchAsync(workingDirectory, branchName).ConfigureAwait(false);
                                    _Logging.Info(_Header + "deleted remote branch " + branchName + " after PR merge");
                                }
                                catch (Exception remoteBranchEx)
                                {
                                    _Logging.Warn(_Header + "failed to delete remote branch " + branchName + ": " + remoteBranchEx.Message);
                                    await EmitBranchCleanupFailedAsync(missionId, branchName, workingDirectory, remoteBranchEx.Message).ConfigureAwait(false);
                                }
                            }
                        }
                        else
                        {
                            _Logging.Info(_Header + "branch cleanup policy is None — retaining branch " + branchName + " for inspection");
                        }

                        return;
                    }
                }

                _Logging.Info(_Header + "PR " + prUrl + " not merged within 5 minutes — mission " + missionId + " stays PullRequestOpen until merge is confirmed");
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "error polling/pulling after merge for mission " + missionId + ": " + ex.Message);
            }
        }

        private async Task RecordVerifiedLandingFactAsync(Mission mission, string repositoryPath, string targetBranch, bool verifySourceAncestry = true)
        {
            try
            {
                string? target = await _Git.GetRevisionCommitShaAsync(repositoryPath, targetBranch).ConfigureAwait(false);
                if (String.IsNullOrWhiteSpace(target) || String.IsNullOrWhiteSpace(mission.CommitHash)
                    || (verifySourceAncestry && await _Git.TryIsAncestorAsync(repositoryPath, mission.CommitHash, target).ConfigureAwait(false) != true))
                {
                    _Logging.Warn(_Header + "landing fact unavailable for mission " + mission.Id + ": target commit is not verified");
                    return;
                }
                // Local publication proves source ancestry; the PR callers already proved the PR was
                // merged, which also covers squash merges whose source SHA is not an ancestor.
                await MissionAttemptFactRecorder.RecordLandedAsync(_Database, mission, target, targetBranch, _Logging).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "landing fact unavailable for mission " + mission.Id + ": " + ex.Message);
            }
        }

        private async Task<MergeQueueNoOpDecision?> DetectMergeQueueNoOpAsync(Mission mission, Dock dock, Vessel? vessel, string targetBranch)
        {
            if (vessel == null || String.IsNullOrWhiteSpace(vessel.LocalPath)) return null;
            if (String.IsNullOrWhiteSpace(targetBranch)) return null;

            string? targetHead = await TryResolveGitRefAsync(vessel.LocalPath, targetBranch).ConfigureAwait(false)
                ?? await TryResolveGitRefAsync(vessel.LocalPath, "refs/heads/" + targetBranch).ConfigureAwait(false)
                ?? await TryResolveGitRefAsync(vessel.LocalPath, "refs/remotes/origin/" + targetBranch).ConfigureAwait(false);
            if (String.IsNullOrWhiteSpace(targetHead)) return null;

            string? captainHead = null;
            if (!String.IsNullOrWhiteSpace(dock.BranchName))
            {
                captainHead = await TryResolveGitRefAsync(vessel.LocalPath, dock.BranchName).ConfigureAwait(false)
                    ?? await TryResolveGitRefAsync(vessel.LocalPath, "refs/heads/" + dock.BranchName).ConfigureAwait(false);
            }

            if (String.IsNullOrWhiteSpace(captainHead) && !String.IsNullOrWhiteSpace(mission.CommitHash))
            {
                captainHead = mission.CommitHash.Trim();
            }

            if (String.IsNullOrWhiteSpace(captainHead)) return null;
            if (!String.Equals(captainHead, targetHead, StringComparison.OrdinalIgnoreCase)) return null;

            bool hasPostStartCommit = !String.IsNullOrWhiteSpace(mission.CommitHash)
                && await HasCommitsAfterStartAsync(vessel.LocalPath, captainHead, mission.StartedUtc).ConfigureAwait(false);
            // A captured dock HEAD alone does not prove a rescue produced work. Require
            // branch history after mission start before accepting an already-integrated result.
            if (IsAutoRescueMission(mission) && !hasPostStartCommit)
            {
                string rescueReason = "Auto-rescue mission " + mission.Id + " produced no commits: captain branch " +
                    (dock.BranchName ?? "(unknown)") + " is already at target branch " + targetBranch + " HEAD " + targetHead;
                return new MergeQueueNoOpDecision(false, rescueReason, true);
            }

            string persona = mission.Persona ?? "Worker";
            bool reviewOnly = persona.IndexOf("judge", StringComparison.OrdinalIgnoreCase) >= 0
                || persona.IndexOf("review", StringComparison.OrdinalIgnoreCase) >= 0;
            string reason = "No-op merge queue enqueue: captain branch " + (dock.BranchName ?? "(unknown)") +
                " is already at target branch " + targetBranch + " HEAD " + targetHead;
            bool producedCommits = !reviewOnly && hasPostStartCommit;
            if (!hasPostStartCommit)
                reason += "; no verified branch commit after mission start";
            return new MergeQueueNoOpDecision(producedCommits, reason, false);
        }

        private async Task<bool> HasCommitsAfterStartAsync(string repoPath, string revision, DateTime? startedUtc)
        {
            if (!startedUtc.HasValue) return false;

            DateTime start = startedUtc.Value.Kind == DateTimeKind.Unspecified
                ? DateTime.SpecifyKind(startedUtc.Value, DateTimeKind.Utc) : startedUtc.Value;
            // Git stores whole-second commit times and includes the since boundary. The next
            // whole second therefore selects only commits strictly after the mission start.
            long firstCommitSecond = new DateTimeOffset(start).ToUnixTimeSeconds() + 1;
            try
            {
                BoundedProcessRequest request = new BoundedProcessRequest(
                    GitProcessStartInfo.Create(repoPath, new[] { "rev-list", "--count",
                        "--since-as-filter=@" + firstCommitSecond.ToString(CultureInfo.InvariantCulture), revision, "--" }),
                    GitProcessTimeouts.Resolve())
                {
                    OutputLimitBytes = 64 * 1024
                };
                BoundedProcessResult result = await BoundedProcessRunner.RunAsync(request).ConfigureAwait(false);
                if (result.Succeeded && !result.Truncated && !result.OutputDrainTimedOut
                    && Int64.TryParse(result.StandardOutput.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out long count))
                    return count > 0;

                _Logging.Warn(_Header + "could not verify branch commits after mission start in " + repoPath);
                return false;
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not verify branch commits after mission start in " + repoPath + ": " + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// Determine whether a mission is an Armada autonomous-recovery rescue. Rescues are
        /// linked to their failed parent via <c>ParentMissionId</c> and carry the auto-rescue
        /// marker in their description.
        /// </summary>
        private static bool IsAutoRescueMission(Mission mission)
        {
            return !String.IsNullOrWhiteSpace(mission.ParentMissionId)
                || (mission.Description ?? String.Empty).Contains(_AutoRescueMarker, StringComparison.Ordinal);
        }

        private bool IsDocOnlyMission(Mission mission)
        {
            string marker = _Settings.DefinitionOfDone.DocOnlyMarker;
            return !String.IsNullOrWhiteSpace(marker)
                && (mission.Description ?? String.Empty).Contains(marker, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Whether a mission with this persona is REQUIRED to produce a code diff, so that an empty
        /// landed diff is a hard failure rather than a legitimate no-op. Only the Worker persona (the
        /// primary code producer, and the null/default per <see cref="Mission.Persona"/>) must produce
        /// changes. Architect emits stdout mission markers, and reviewer personas (Judge, TestEngineer,
        /// *Analyst, *Reviewer, etc.) approve or reject without committing, so an empty diff from them
        /// is a legitimate successful no-op. Prevents the false-success where a Worker that commits
        /// nothing is reconciled to Complete.
        /// </summary>
        internal static bool PersonaMustProduceChanges(string? persona)
        {
            // A null or blank persona defaults to Worker (see Mission.Persona), and an unknown/blank
            // persona must fail-safe as "must produce changes" so a missing persona cannot re-open the
            // false-success hole.
            if (String.IsNullOrWhiteSpace(persona)) return true;
            string normalized = persona.Trim().ToLowerInvariant().Replace(" ", "");
            return normalized == "worker";
        }

        private sealed record MergeQueueNoOpDecision(bool TreatAsSuccess, string Reason, bool RescueProducedNoCommits);

        private async Task<string?> TryResolveGitRefAsync(string repoPath, string refName)
        {
            try
            {
                BoundedProcessRequest request = new BoundedProcessRequest(
                    GitProcessStartInfo.Create(repoPath, new[] { "rev-parse", "--verify", refName }),
                    GitProcessTimeouts.Resolve())
                {
                    OutputLimitBytes = 64 * 1024
                };
                BoundedProcessResult result = await BoundedProcessRunner.RunAsync(request).ConfigureAwait(false);
                if (result.TimedOut)
                {
                    _Logging.Warn(_Header + "git rev-parse " + refName + " in " + repoPath + " timed out");
                    return null;
                }
                if (result.ExitCode != 0) return null;

                string commit = result.StandardOutput.Trim();
                return String.IsNullOrWhiteSpace(commit) ? null : commit;
            }
            catch (Exception ex)
            {
                _Logging.Debug(_Header + "could not resolve git ref " + refName + " in " + repoPath + ": " + ex.Message);
                return null;
            }
        }

        private void FireIndexRefreshForVessel(string? vesselId, string reason)
        {
            CodeIndexRefreshScheduler.Schedule(
                _CodeIndexService,
                _Settings.CodeIndex,
                _Logging,
                _Header,
                vesselId,
                reason);
        }

        private async Task CleanupMissionBranchAsync(
            string bareRepoPath,
            string workingDirectory,
            string branchName,
            BranchCleanupPolicyEnum cleanupPolicy,
            string cleanupReason,
            string missionId,
            string? activeWorktreePath = null,
            Dock? harborDock = null)
        {
            if (String.IsNullOrEmpty(branchName)) return;

            if (cleanupPolicy == BranchCleanupPolicyEnum.None)
            {
                _Logging.Info(_Header + "branch cleanup policy is None - retaining branch " + branchName + " for inspection");
                return;
            }

            if (!String.IsNullOrEmpty(activeWorktreePath))
            {
                try
                {
                    await _Git.RemoveWorktreeAsync(activeWorktreePath).ConfigureAwait(false);
                    _Logging.Info(_Header + "removed active worktree " + activeWorktreePath + " before deleting branch " + branchName);
                }
                catch (Exception worktreeEx)
                {
                    _Logging.Warn(_Header + "failed to remove active worktree " + activeWorktreePath + " before deleting branch " + branchName + ": " + worktreeEx.Message);
                }
            }

            try
            {
                await RunHarborMutationAsync(harborDock, "mission-branch-delete:" + missionId + ":" + branchName,
                    () => _Git.DeleteLocalBranchAsync(bareRepoPath, branchName)).ConfigureAwait(false);
                _Logging.Info(_Header + "deleted branch " + branchName + " from bare repo " + cleanupReason);
            }
            catch (Exception branchEx)
            {
                _Logging.Warn(_Header + "failed to delete branch " + branchName + " from bare repo: " + branchEx.Message);
                await EmitBranchCleanupFailedAsync(missionId, branchName, bareRepoPath, branchEx.Message).ConfigureAwait(false);
            }

            if (cleanupPolicy == BranchCleanupPolicyEnum.LocalAndRemote)
            {
                try
                {
                    await RunHarborMutationAsync(harborDock, "mission-remote-branch-delete:" + missionId + ":" + branchName,
                        () => _Git.DeleteRemoteBranchAsync(workingDirectory, branchName)).ConfigureAwait(false);
                    _Logging.Info(_Header + "deleted remote branch " + branchName + " " + cleanupReason);
                }
                catch (Exception remoteBranchEx)
                {
                    _Logging.Warn(_Header + "failed to delete remote branch " + branchName + ": " + remoteBranchEx.Message);
                    await EmitBranchCleanupFailedAsync(missionId, branchName, workingDirectory, remoteBranchEx.Message).ConfigureAwait(false);
                }
            }
        }

        private async Task<string?> DescribeGeneratedPrRefusalAsync(Mission mission, Vessel? vessel, Dock dock)
        {
            Mission? current = await _Database.Missions.ReadAsync(mission.Id).ConfigureAwait(false);
            Vessel? currentVessel = vessel == null ? null : await _Database.Vessels.ReadAsync(vessel.Id).ConfigureAwait(false);
            Mission? judge = current == null ? null
                : await GeneratedArtifactReviewResolver.ResolveJudgeAsync(_Database, current).ConfigureAwait(false);
            if (judge != null)
            {
                if (judge.HeldForOperatorReview) return "generated_candidate_operator_hold";
                if (GeneratedArtifactReviewRule.IsAwaitingApproval(judge)) return "generated_candidate_review_pending";
                string? repository = dock.HostCheckout == null ? currentVessel?.LocalPath
                    : HarborCheckoutAddress.ForDock(dock.Id) + "/repository";
                if (String.IsNullOrWhiteSpace(repository) || String.IsNullOrWhiteSpace(dock.BranchName)
                    || String.IsNullOrWhiteSpace(currentVessel?.DefaultBranch))
                    return "generated_candidate_source_unresolved";
                string? source = await _Git.GetRevisionCommitShaAsync(repository, "refs/heads/" + dock.BranchName).ConfigureAwait(false);
                string? target = await _Git.GetRevisionCommitShaAsync(repository, "refs/heads/" + currentVessel.DefaultBranch).ConfigureAwait(false);
                if (source == null || target == null) return "generated_candidate_source_unresolved";
                string? refusal = GeneratedArtifactReviewRule.PublicationRefusal(judge, target, source);
                if (refusal != null) return refusal;
            }
            return (currentVessel ?? vessel)?.GeneratedArtifacts != null || judge != null
                ? "generated_artifacts_pull_request_unsupported" : null;
        }

        private async Task RunHarborMutationAsync(Dock? dock, string workflowId, Func<Task> operation)
        {
            if (dock?.HostCheckout == null)
            {
                await operation().ConfigureAwait(false);
                return;
            }
            string address = HarborCheckoutAddress.ForDock(dock.Id);
            string? head = await _Git.GetHeadCommitHashAsync(address).ConfigureAwait(false);
            if (String.IsNullOrWhiteSpace(head)) throw new InvalidOperationException("harbor_checkout_head_unavailable");
            using (new HarborCheckoutOperationScope(workflowId, head!))
                await operation().ConfigureAwait(false);
        }

        private async Task<T> RunHarborMutationAsync<T>(Dock? dock, string workflowId, Func<Task<T>> operation)
        {
            if (dock?.HostCheckout == null) return await operation().ConfigureAwait(false);
            string address = HarborCheckoutAddress.ForDock(dock.Id);
            string? head = await _Git.GetHeadCommitHashAsync(address).ConfigureAwait(false);
            if (String.IsNullOrWhiteSpace(head)) throw new InvalidOperationException("harbor_checkout_head_unavailable");
            using (new HarborCheckoutOperationScope(workflowId, head!))
                return await operation().ConfigureAwait(false);
        }

        /// <summary>
        /// Emit a retriable audit event when branch cleanup fails after a successful landing.
        /// The event is scoped to the mission and vessel.
        /// </summary>
        private async Task EmitBranchCleanupFailedAsync(string missionId, string branchName, string repoPath, string reason)
        {
            try
            {
                Mission? mission = await _Database.Missions.ReadAsync(missionId).ConfigureAwait(false);
                if (mission == null) return;

                ArmadaEvent evt = new ArmadaEvent("merge_queue.branch_cleanup_failed", "Branch cleanup failed after successful landing for mission " + missionId + ": " + branchName);
                Armada.Core.Services.EventOwnerScope.ApplyFromMission(evt, mission);
                evt.EntityType = "mission";
                evt.EntityId = mission.Id;
                evt.CaptainId = mission.CaptainId;
                evt.MissionId = mission.Id;
                evt.VesselId = mission.VesselId;
                evt.VoyageId = mission.VoyageId;
                evt.Payload = JsonSerializer.Serialize(new
                {
                    missionId = mission.Id,
                    vesselId = mission.VesselId,
                    voyageId = mission.VoyageId,
                    branchName,
                    repoPath,
                    reason
                });
                await _Database.Events.CreateAsync(evt).ConfigureAwait(false);
            }
            catch (Exception evtEx)
            {
                _Logging.Warn(_Header + "failed to emit branch_cleanup_failed event for mission " + missionId + ": " + evtEx.Message);
            }
        }

        /// <summary>
        /// The landing target key: the host, the clone and the target branch the landing publishes to. Landings with one
        /// key share a ref and must not run at once, even from different vessels. Null when the clone or branch is not
        /// known, in which case the per-vessel lock alone serializes the landing.
        /// </summary>
        /// <param name="dock">The mission's dock.</param>
        /// <param name="localPath">The vessel's local clone on the admiral, or null.</param>
        /// <param name="targetBranch">The branch landing publishes to, or null.</param>
        /// <returns>The key, or null.</returns>
        internal static string? LandingLockKey(Dock dock, string? localPath, string? targetBranch)
        {
            if (dock == null) throw new ArgumentNullException(nameof(dock));
            if (String.IsNullOrWhiteSpace(targetBranch)) return null;
            if (dock.HostCheckout != null)
            {
                if (String.IsNullOrWhiteSpace(dock.HostCheckout.RunnerId) || String.IsNullOrWhiteSpace(dock.HostCheckout.RepositoryFingerprint)) return null;
                return SharedCloneLock.LandingTargetKey("harbor:" + dock.HostCheckout.RunnerId, dock.HostCheckout.RepositoryFingerprint, targetBranch);
            }

            if (String.IsNullOrWhiteSpace(localPath)) return null;
            return SharedCloneLock.LandingTargetKey("admiral", localPath!, targetBranch);
        }

        #endregion
    }
}
