namespace Armada.Core.Services
{
    using System.Diagnostics;
    using System.Runtime.CompilerServices;
    using System.Text.Json;
    using System.Text.RegularExpressions;
    using SyslogLogging;
    using Armada.Core.Database;
    using Armada.Core.Enums;
    using Armada.Core.Harbor;
    using Armada.Core.Models;
    using Armada.Core.Settings;
    using Armada.Core.Services.Interfaces;

    /// <summary>
    /// Service for dock (worktree) lifecycle management.
    /// </summary>
    public partial class DockService : IDockService
    {
        #region Private-Members

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> _RepoProvisionLocks =
            new System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim>(StringComparer.OrdinalIgnoreCase);

        private string _Header = "[DockService] ";
        private LoggingModule _Logging;
        private DatabaseDriver _Database;
        private ArmadaSettings _Settings;
        private IGitService _Git;
        private SiblingLeaseRegistry _Leases;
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
        /// <param name="harborCheckouts">Optional authenticated checkout owner provider.</param>
        public DockService(LoggingModule logging, DatabaseDriver database, ArmadaSettings settings, IGitService git, HarborCheckoutService? harborCheckouts = null)
        {
            _Logging = logging ?? throw new ArgumentNullException(nameof(logging));
            _Database = database ?? throw new ArgumentNullException(nameof(database));
            _Settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _Git = git ?? throw new ArgumentNullException(nameof(git));
            _HarborCheckouts = harborCheckouts;
            _Leases = new SiblingLeaseRegistry(_Logging, _Database, _Settings);
        }

        #endregion

        #region Public-Methods

        /// <inheritdoc />
        public async Task<string?> PrepareBranchFromRefAsync(Vessel vessel, string branchName, string startFromRef, CancellationToken token = default)
        {
            if (vessel == null) throw new ArgumentNullException(nameof(vessel));
            if (String.IsNullOrEmpty(branchName)) throw new ArgumentNullException(nameof(branchName));
            if (String.IsNullOrEmpty(startFromRef)) throw new ArgumentNullException(nameof(startFromRef));

            string repoPath = vessel.LocalPath ?? Path.Combine(_Settings.ReposDirectory, vessel.Name + ".git");
            string? commit = await _Git.GetRevisionCommitShaAsync(repoPath, startFromRef, token).ConfigureAwait(false);
            if (String.IsNullOrEmpty(commit))
            {
                _Logging.Warn(_Header + "start ref " + startFromRef + " does not resolve in " + repoPath + "; branch " + branchName + " not created");
                return null;
            }

            if (await _Git.BranchExistsAsync(repoPath, branchName, token).ConfigureAwait(false))
            {
                _Logging.Info(_Header + "branch " + branchName + " already exists in " + repoPath + "; leaving it where it is (start ref " + startFromRef + " = " + commit + ")");
                return commit;
            }

            _Logging.Info(_Header + "cutting branch " + branchName + " from start ref " + startFromRef + " (" + commit + ") in " + repoPath);
            await _Git.ForceUpdateBranchRefAsync(repoPath, branchName, commit, token).ConfigureAwait(false);
            return commit;
        }

        /// <inheritdoc />
        public async Task<Dock?> ProvisionAsync(Vessel vessel, Captain captain, string branchName, string? missionId = null, bool detachedWorktree = false, CancellationToken token = default)
        {
            if (vessel == null) throw new ArgumentNullException(nameof(vessel));
            if (captain == null) throw new ArgumentNullException(nameof(captain));
            if (String.IsNullOrEmpty(branchName)) throw new ArgumentNullException(nameof(branchName));

            if (!String.IsNullOrWhiteSpace(missionId))
            {
                List<HarborJobRecord> unconfirmedJobs;
                try
                {
                    unconfirmedJobs = await _Database.HarborJobs.EnumerateAsync(new HarborJobQuery
                    {
                        MissionId = missionId,
                        RecoveryOnly = true,
                        Limit = 1
                    }, token).ConfigureAwait(false);
                }
                catch (Exception exception) when (!(exception is OperationCanceledException && token.IsCancellationRequested))
                {
                    throw new InvalidOperationException("dock_worktree_held: Harbor stop state is unavailable for mission " + missionId, exception);
                }
                if (unconfirmedJobs.Count > 0)
                    throw new InvalidOperationException("dock_worktree_held: Harbor job " + unconfirmedJobs[0].JobId
                        + " has no confirmed stop for mission " + missionId);
            }

            Dock? harborDock = await TryProvisionHarborOwnedAsync(vessel, captain, branchName, missionId, detachedWorktree, token).ConfigureAwait(false);
            if (harborDock != null) return harborDock;

            string repoPath = vessel.LocalPath ?? Path.Combine(_Settings.ReposDirectory, vessel.Name + ".git");

            // Use per-mission dock path when missionId is provided (eliminates path-reuse races).
            // Falls back to per-captain path for backward compatibility.
            string dockDirName = !String.IsNullOrEmpty(missionId) ? missionId : captain.Name;
            // Each dock owns a directory of its own and its checkout sits one level below it, so a
            // sibling declared as ../<Sibling> resolves BESIDE THIS DOCK'S CHECKOUT and is never
            // shared with another dock. A shared sibling could not move while any dock leased it,
            // so a dock created after a sibling landing read the older tree.
            string dockRoot = Path.Combine(_Settings.DocksDirectory, vessel.Name, dockDirName);
            string worktreePath = Path.Combine(dockRoot, vessel.Name);
            string normalizedRepoPath = Path.GetFullPath(repoPath);
            SemaphoreSlim repoLock = _RepoProvisionLocks.GetOrAdd(normalizedRepoPath, _ => new SemaphoreSlim(1, 1));
            bool repoLockAcquired = false;

            try
            {
                await ArmadaMetrics.WaitForLockAsync(repoLock, ArmadaMetrics.LockDockProvision, token).ConfigureAwait(false);
                repoLockAcquired = true;

                // Ensure bare clone exists. If the directory exists but isn't a valid repo
                // (e.g. leftover from a failed clone/seed), remove it and re-clone.
                if (Directory.Exists(repoPath) && !await _Git.IsRepositoryAsync(repoPath, token).ConfigureAwait(false))
                {
                    _Logging.Warn(_Header + "removing corrupt/incomplete repo directory: " + repoPath);
                    await ForceRemoveDirectoryAsync(repoPath, token).ConfigureAwait(false);
                }

                if (!await _Git.IsRepositoryAsync(repoPath, token).ConfigureAwait(false))
                {
                    if (String.IsNullOrEmpty(vessel.RepoUrl))
                        throw new InvalidOperationException("Vessel " + vessel.Name + " has no remote URL configured");
                    await _Git.CloneBareAsync(vessel.RepoUrl, repoPath, token).ConfigureAwait(false);
                    vessel.LocalPath = repoPath;
                    await _Database.Vessels.UpdateAsync(vessel, token).ConfigureAwait(false);
                }

                // Ensure the configured default branch exists locally. Missing configured branches
                // in non-empty repos should be created from the remote/default history rather than
                // being treated as an empty repository.
                bool hasDefaultBranch = await _Git.EnsureLocalBranchAsync(repoPath, vessel.DefaultBranch, token).ConfigureAwait(false);
                if (!hasDefaultBranch)
                {
                    _Logging.Info(_Header + "bare repo for " + vessel.Name + " has no usable branch history for " + vessel.DefaultBranch + " -- seeding initial commit");
                    await SeedEmptyRepoAsync(vessel, repoPath, token).ConfigureAwait(false);
                }
                else if (String.IsNullOrEmpty(vessel.LocalPath))
                {
                    _Logging.Info(_Header + "bare repo exists but vessel LocalPath is empty for " + vessel.Name + ", updating to " + repoPath);
                    vessel.LocalPath = repoPath;
                    await _Database.Vessels.UpdateAsync(vessel, token).ConfigureAwait(false);
                }

                // Fetch latest from remote to ensure worktrees branch from current main
                if (!String.IsNullOrEmpty(vessel.RepoUrl))
                {
                    try
                    {
                        await _Git.FetchAsync(repoPath, token).ConfigureAwait(false);
                    }
                    catch (Exception fetchEx)
                    {
                        _Logging.Warn(_Header + "fetch failed for " + vessel.Name + ", continuing with local state: " + fetchEx.Message);
                    }
                }

                // Prune stale worktree registrations (handles "missing but registered" entries)
                try
                {
                    await _Git.PruneWorktreesAsync(repoPath, token).ConfigureAwait(false);
                }
                catch (Exception pruneEx)
                {
                    _Logging.Warn(_Header + "worktree prune failed for " + repoPath + "; stale registrations may block provisioning: " + pruneEx.Message);
                }

                // Clean up stale worktree directories under this vessel's dock directory.
                // Only removes directories that are NOT associated with any active dock record.
                string vesselDockDir = Path.Combine(_Settings.DocksDirectory, vessel.Name);
                if (Directory.Exists(vesselDockDir))
                {
                    // Query active docks for this vessel to avoid deleting in-use worktrees
                    List<Dock> vesselDocks = await _Database.Docks.EnumerateByVesselAsync(vessel.Id, token).ConfigureAwait(false);
                    HashSet<string> activeDockPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (Dock existingDock in vesselDocks)
                    {
                        if (!existingDock.Active || String.IsNullOrEmpty(existingDock.WorktreePath)) continue;
                        if (await IsDockInLiveUseAsync(existingDock, token).ConfigureAwait(false)
                            || !await HasFinishedMissionOnDockAsync(existingDock, token).ConfigureAwait(false))
                        {
                            activeDockPaths.Add(existingDock.WorktreePath!);
                            continue;
                        }

                        // Active leftover after its mission finished: reclaim so an orphaned child
                        // cannot keep the mission branch registered. An Active dock with no mission
                        // row is treated as live — provision writes the dock before mission.DockId.
                        _Logging.Warn(_Header + "reclaiming stale active dock " + existingDock.Id +
                            " at " + existingDock.WorktreePath + " because its mission has finished");
                        try
                        {
                            await ReclaimAsync(existingDock.Id, existingDock.TenantId, token).ConfigureAwait(false);
                        }
                        catch (Exception staleEx)
                        {
                            _Logging.Warn(_Header + "stale-dock reclaim failed for " + existingDock.Id + ": " + staleEx.Message);
                        }
                    }

                    // Sibling worktrees (e.g. docks/<Vessel>/<Sibling>) live alongside the
                    // per-mission dock directories and are SHARED by every concurrent dock on the
                    // vessel. They are owned by ProvisionSiblingReposAsync, which reuses a healthy
                    // checkout and rebuilds only a stale one, so the generic stale-worktree sweep
                    // below must never remove them: doing so mid-run erases the cross-repo source
                    // view a sibling-reading captain in another dock is actively using.
                    HashSet<string> siblingDirPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (SiblingRepo siblingRepo in vessel.GetSiblingRepos())
                    {
                        if (siblingRepo == null || String.IsNullOrWhiteSpace(siblingRepo.RelativePath)) continue;
                        siblingDirPaths.Add(Path.GetFullPath(Path.Combine(worktreePath, siblingRepo.RelativePath)));
                        // The earlier layout shared one sibling checkout per vessel directly under
                        // the vessel's dock directory; a dock from before the change may still lease it.
                        siblingDirPaths.Add(Path.GetFullPath(Path.Combine(vesselDockDir, "dock", siblingRepo.RelativePath)));
                    }

                    foreach (string existingDir in Directory.GetDirectories(vesselDockDir))
                    {
                        string dirName = Path.GetFileName(existingDir);

                        // Skip this dock's own directory -- handled below
                        if (dirName == dockDirName || dirName == captain.Name) continue;

                        // A nested dock keeps its checkout at <dir>/<VesselName>; a flat dock from
                        // the earlier layout IS the checkout. Judge each by its checkout and remove
                        // the whole directory.
                        string nestedCheckout = Path.Combine(existingDir, vessel.Name);
                        bool nested = Directory.Exists(Path.Combine(nestedCheckout, ".git")) || File.Exists(Path.Combine(nestedCheckout, ".git"));
                        string checkoutDir = nested ? nestedCheckout : existingDir;

                        // Skip directories belonging to active docks
                        if (activeDockPaths.Contains(existingDir) || activeDockPaths.Contains(checkoutDir))
                        {
                            _Logging.Info(_Header + "skipping cleanup of " + existingDir + ": still in use by an active dock");
                            continue;
                        }

                        // Skip shared sibling worktrees -- managed by ProvisionSiblingReposAsync
                        if (siblingDirPaths.Contains(Path.GetFullPath(existingDir)))
                        {
                            _Logging.Debug(_Header + "skipping cleanup of sibling worktree " + existingDir + ": managed by sibling provisioning");
                            continue;
                        }

                        // Only clean up directories that look like git worktrees or repos
                        // and are not associated with any active dock.
                        string dotGitPath = Path.Combine(checkoutDir, ".git");
                        if (File.Exists(dotGitPath) || Directory.Exists(dotGitPath))
                        {
                            UncommittedWorkPreservation leftover = await PreserveLeftoverCheckoutAsync(checkoutDir, dirName, vessel, "stale-worktree cleanup", token).ConfigureAwait(false);
                            if (!leftover.Safe) continue;

                            // Only attempt git worktree remove if the path is actually registered
                            bool isRegistered = await _Git.IsWorktreeRegisteredAsync(repoPath, checkoutDir, token).ConfigureAwait(false);
                            if (isRegistered)
                            {
                                _Logging.Info(_Header + "cleaning up stale worktree from previous captain: " + checkoutDir);
                                ReleaseDockOccupants(checkoutDir);
                                try
                                {
                                    await _Git.RemoveWorktreeAsync(checkoutDir, token).ConfigureAwait(false);
                                }
                                catch (Exception removeEx)
                                {
                                    _Logging.Warn(_Header + "git worktree remove failed for stale " + checkoutDir + "; removing the directory directly: " + removeEx.Message);
                                }
                            }
                            else
                            {
                                _Logging.Debug(_Header + "removing unregistered worktree directory: " + checkoutDir);
                            }

                            if (nested)
                            {
                                await RemoveNestedSiblingWorktreesAsync(vessel, checkoutDir, token).ConfigureAwait(false);
                            }

                            if (Directory.Exists(existingDir))
                            {
                                await ForceRemoveDirectoryAsync(existingDir, token).ConfigureAwait(false);
                            }

                            // Re-prune after removing stale worktrees
                            try
                            {
                                await _Git.PruneWorktreesAsync(repoPath, token).ConfigureAwait(false);
                            }
                            catch (Exception repruneEx)
                            {
                                _Logging.Warn(_Header + "worktree re-prune failed for " + repoPath + " after removing " + checkoutDir + ": " + repruneEx.Message);
                            }
                        }
                    }
                }

                // A flat dock from the earlier layout can sit where this dock's root goes (the same
                // mission re-provisioned across the layout change). Remove it before nesting.
                if (Directory.Exists(dockRoot)
                    && (File.Exists(Path.Combine(dockRoot, ".git")) || Directory.Exists(Path.Combine(dockRoot, ".git"))))
                {
                    UncommittedWorkPreservation flat = await PreserveLeftoverCheckoutAsync(dockRoot, dockDirName, vessel, "flat-layout cleanup", token).ConfigureAwait(false);
                    if (!flat.Safe) throw new InvalidOperationException(_DockWorkUnsavedPrefix + flat.Reason);
                    _Logging.Info(_Header + "removing flat-layout dock directory at " + dockRoot);
                    try
                    {
                        await _Git.RemoveWorktreeAsync(dockRoot, token).ConfigureAwait(false);
                    }
                    catch (Exception flatEx)
                    {
                        _Logging.Warn(_Header + "git worktree remove failed for " + dockRoot + ": " + flatEx.Message);
                    }
                    await ForceRemoveDirectoryAsync(dockRoot, token).ConfigureAwait(false);
                }

                // Clean up stale worktree directory if it exists from a previous run
                if (Directory.Exists(worktreePath))
                {
                    UncommittedWorkPreservation previous = await PreserveLeftoverCheckoutAsync(worktreePath, dockDirName, vessel, "stale dock cleanup", token).ConfigureAwait(false);
                    if (!previous.Safe) throw new InvalidOperationException(_DockWorkUnsavedPrefix + previous.Reason);

                    bool isRegistered = await _Git.IsWorktreeRegisteredAsync(repoPath, worktreePath, token).ConfigureAwait(false);
                    if (isRegistered)
                    {
                        _Logging.Info(_Header + "removing stale dock directory: " + worktreePath);
                        try
                        {
                            await _Git.RemoveWorktreeAsync(worktreePath, token).ConfigureAwait(false);
                        }
                        catch (Exception rmEx)
                        {
                            _Logging.Warn(_Header + "git worktree remove failed for " + worktreePath + ": " + rmEx.Message);
                        }
                    }
                    else
                    {
                        _Logging.Debug(_Header + "removing unregistered dock directory: " + worktreePath);
                    }

                    await ForceRemoveDirectoryAsync(worktreePath, token).ConfigureAwait(false);
                }

                // Create worktree. If the branch already exists, GitService will attach to it
                // instead of recreating it so downstream pipeline stages and retries preserve work.
                // A detached checkout is used for personas that never commit, so they can share the
                // mission branch's commit with a stage that still holds the branch attached.
                await CreateWorktreeReleasingHolderAsync(vessel, repoPath, worktreePath, branchName, vessel.DefaultBranch, detachedWorktree, token).ConfigureAwait(false);
                await SeedDockMcpConfigAsync(vessel, worktreePath, missionId, token).ConfigureAwait(false);
                await InstallBoundaryHooksAsync(repoPath, vessel, token).ConfigureAwait(false);
                try
                {
                    await GitRefAuditService.InstallAsync(repoPath, token).ConfigureAwait(false);
                    await GitRefAuditService.SetContextAsync(worktreePath, missionId, captain.Id, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    _Logging.Warn(_Header + "ref_audit_unavailable: " + ex.Message);
                }
                await WriteBoundaryConfigAsync(vessel, worktreePath, token).ConfigureAwait(false);

                string? headCommit = await _Git.GetHeadCommitHashAsync(worktreePath, token).ConfigureAwait(false);
                if (String.IsNullOrEmpty(headCommit))
                {
                    throw new InvalidOperationException("Provisioned worktree " + worktreePath +
                        " for branch " + branchName + " without a valid HEAD commit");
                }

                // Create the dock record before provisioning siblings so the sibling lease is keyed
                // by a real dock id. A provisioning failure after this point leaves an Active dock
                // row with no worktree, which the orphan-dock reclaimer heals after its grace period.
                Dock dock = new Dock(vessel.Id);
                dock.TenantId = vessel.TenantId;
                dock.UserId = vessel.UserId;
                dock.CaptainId = captain.Id;
                dock.WorktreePath = worktreePath;
                dock.BranchName = branchName;
                if (!String.IsNullOrEmpty(missionId) && DockGitAnchorPersistence.IsCommit(headCommit))
                {
                    dock.GitAnchorsSnapshot = new DockGitAnchorSnapshot
                    {
                        DockId = dock.Id,
                        MissionId = missionId,
                        VesselId = vessel.Id,
                        ProvisionedCommit = headCommit,
                        ProvisionedUtc = DateTime.UtcNow,
                        Anchors = new GitAnchors { BaseCommit = headCommit }
                    };
                }
                dock = await _Database.Docks.CreateAsync(dock, token).ConfigureAwait(false);
                await RetireSupersededDocksAsync(vessel, dock, missionId, token).ConfigureAwait(false);

                // The repository lock guards this vessel's bare repository and its own worktree, which
                // now exist. Sibling provisioning takes each sibling repository's lock, so holding this
                // one across it deadlocks two vessels that declare each other as siblings and provision
                // at the same time: each holds its own lock and waits for the other's.
                repoLock.Release();
                repoLockAcquired = false;

                // Provision declared sibling repositories alongside this dock so consumer repos
                // that resolve cross-repo sources via parent-probe paths can build inside the dock.
                // No-op for vessels that declare no siblings (single-repo vessels are unaffected).
                Objective? siblingObjective = await ReadSiblingObjectiveAsync(vessel, missionId, token).ConfigureAwait(false);
                await ProvisionSiblingReposAsync(vessel, worktreePath, branchName, dock.Id, siblingObjective, token).ConfigureAwait(false);

                try
                {
                    await PersistDockStartCommitAsync(dock.Id, headCommit, token).ConfigureAwait(false);
                }
                catch (Exception metadataEx)
                {
                    _Logging.Warn(_Header + "unable to persist dock start commit for " + dock.Id + ": " + metadataEx.Message);
                }

                _Logging.Info(_Header + "provisioned dock " + dock.Id + " at " + worktreePath);
                ArmadaMetrics.RecordDockProvisioned();
                return dock;
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "provisioning failed for vessel " + vessel.Id + " captain " + captain.Id + " repo " + (vessel.RepoUrl ?? "unknown") + ": " + ex.Message);

                // Clean up partial state -- remove worktree directory if it was partially created. A
                // leftover checkout kept because its work could not be saved is never partial state.
                if (Directory.Exists(worktreePath) && !ex.Message.StartsWith(_DockWorkUnsavedPrefix, StringComparison.Ordinal))
                {
                    await ForceRemoveDirectoryAsync(worktreePath, CancellationToken.None).ConfigureAwait(false);
                }

                if (ex.Message.StartsWith("dock_worktree_held:", StringComparison.Ordinal))
                    throw;

                return null;
            }
            finally
            {
                if (repoLockAcquired)
                    repoLock.Release();
            }
        }

        /// <inheritdoc />
        public async Task ReclaimAsync(string dockId, string? tenantId = null, CancellationToken token = default,
            [CallerMemberName] string? caller = null, [CallerFilePath] string? callerFile = null)
        {
            if (String.IsNullOrEmpty(dockId)) throw new ArgumentNullException(nameof(dockId));

            Dock? dock = !String.IsNullOrEmpty(tenantId)
                ? await _Database.Docks.ReadAsync(tenantId, dockId, token).ConfigureAwait(false)
                : await _Database.Docks.ReadAsync(dockId, token).ConfigureAwait(false);
            if (dock == null) return;

            List<HarborJobRecord> unconfirmedHarborJobs;
            try
            {
                unconfirmedHarborJobs = await _Database.HarborJobs.EnumerateAsync(new HarborJobQuery
                {
                    DockId = dockId,
                    UnconfirmedOnly = true,
                    Limit = 1
                }, token).ConfigureAwait(false);
                if (unconfirmedHarborJobs.Count == 0)
                {
                    // A legacy mission job with no dock identity cannot prove which checkout it still writes.
                    unconfirmedHarborJobs = await _Database.HarborJobs.EnumerateAsync(new HarborJobQuery
                    {
                        TenantId = dock.TenantId,
                        UnboundMissionOnly = true,
                        UnconfirmedOnly = true,
                        Limit = 1
                    }, token).ConfigureAwait(false);
                }
            }
            catch (Exception exception) when (!(exception is OperationCanceledException && token.IsCancellationRequested))
            {
                _Logging.Warn(_Header + "cannot confirm Harbor stop state for dock " + dockId + "; reclamation remains held: " + exception.Message);
                return;
            }
            if (unconfirmedHarborJobs.Count > 0)
            {
                _Logging.Warn(_Header + "deferring reclamation of dock " + dockId + " while Harbor job "
                    + unconfirmedHarborJobs[0].JobId + " has no confirmed stop");
                return;
            }

            // Idempotency guard: if the dock is already inactive, it was already reclaimed.
            // This prevents duplicate worktree removal when both MissionService (background finalizer)
            // and ArmadaServer (HandleMissionCompleteAsync) both call ReclaimAsync for the same dock.
            if (!dock.Active)
            {
                _Logging.Debug(_Header + "dock " + dockId + " already reclaimed (Active=false) -- skipping");
                return;
            }

            // A definition-of-done gate (including its host-wide queue wait) holds a lease on the dock
            // so a queued gate cannot lose its worktree to reclamation before it executes.
            // The gate releases the lease before the completion handler reclaims normally, so this only
            // defers reclamation while the gate genuinely still needs the worktree.
            if (DockLeaseRegistry.IsHeld(dockId))
            {
                _Logging.Warn(_Header + "deferring reclamation of dock " + dockId +
                    " while a definition-of-done gate holds its lease");
                return;
            }

            // The caller, mission and mission status are read before the reclaim clears the dock's captain.
            ReclaimAuditRecord audit = await ReadReclaimAuditAsync(dock, caller, callerFile, token).ConfigureAwait(false);

            if (dock.HostCheckout != null)
            {
                try
                {
                    if (await ReclaimHarborDockAsync(dock, token).ConfigureAwait(false))
                        await RecordReclaimedAsync(dock, audit, token).ConfigureAwait(false);
                    else
                        _Logging.Warn(_Header + "Harbor checkout for dock " + dockId + " remains held because its work was not saved");
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    _Logging.Warn(_Header + "Harbor checkout reclaim for dock " + dockId + " remains held: " + exception.Message);
                }
                return;
            }

            // One ownership answer guards every removal below. A dock's siblings live INSIDE its
            // worktree path and the dock root is its parent, so guarding only the worktree still let a
            // superseded record delete the live attempt's cross-repo source view.
            bool pathOwnedByAnotherDock = await IsWorktreeOwnedByAnotherActiveDockAsync(dock, token).ConfigureAwait(false);

            if (!String.IsNullOrEmpty(dock.WorktreePath))
            {
                if (pathOwnedByAnotherDock)
                {
                    _Logging.Warn(_Header + "skipping worktree removal for dock " + dockId +
                        " because another active dock now owns path " + dock.WorktreePath);
                }
                else
                {
                    UncommittedWorkPreservation preservation = await PreserveUncommittedWorkAsync(dock, "reclaim", token).ConfigureAwait(false);
                    if (!preservation.Safe) return;

                    try
                    {
                        Vessel? vessel = await _Database.Vessels.ReadAsync(dock.VesselId, token).ConfigureAwait(false);

                        // Preserve commits before the worktree is destroyed. A failed gate can still
                        // leave useful committed work that would otherwise become unreachable.
                        await PreserveDockBranchAsync(vessel, dock, token).ConfigureAwait(false);

                        bool isRegistered = !String.IsNullOrEmpty(vessel?.LocalPath) &&
                            await _Git.IsWorktreeRegisteredAsync(vessel.LocalPath, dock.WorktreePath, token).ConfigureAwait(false);

                        if (isRegistered)
                        {
                            ReleaseDockOccupants(dock.WorktreePath);
                            await _Git.RemoveWorktreeAsync(dock.WorktreePath, token).ConfigureAwait(false);
                            _Logging.Info(_Header + "reclaimed dock " + dockId + " at " + dock.WorktreePath + preservation.LogSuffix);
                        }
                        else
                        {
                            _Logging.Debug(_Header + "dock " + dockId + " worktree " + dock.WorktreePath +
                                " is not registered -- removing directory directly");
                        }
                    }
                    catch (Exception ex)
                    {
                        _Logging.Warn(_Header + "error removing worktree for dock " + dockId + ": " + ex.Message);
                    }

                    // Ensure the directory is actually removed -- on Windows, file handles
                    // from the just-exited agent process can linger and block deletion.
                    await ForceRemoveDirectoryAsync(dock.WorktreePath, token).ConfigureAwait(false);
                }
            }

            if (!pathOwnedByAnotherDock)
            {
                await RemoveSiblingReposForDockAsync(dock, token).ConfigureAwait(false);
                TryRemoveEmptyDockRoot(dock.WorktreePath);
            }
            else
            {
                // The live dock that owns the path keeps the siblings, but this dock no longer needs
                // them. Its leases must go now; a lease left behind makes the live dock's reclaim
                // keep the siblings on disk after every user of them is gone.
                await ReleaseSiblingLeasesForDockAsync(dock, token).ConfigureAwait(false);
            }

            TryDeleteDockStartCommitFile(dock.Id);

            // Update the dock record so DataExpiryService can purge it
            dock.Active = false;
            dock.CaptainId = null;
            dock.LastUpdateUtc = DateTime.UtcNow;
            await _Database.Docks.UpdateAsync(dock, token).ConfigureAwait(false);
            ArmadaMetrics.RecordDockReclaimed();
            await RecordReclaimedAsync(dock, audit, token).ConfigureAwait(false);
        }

        /// <inheritdoc />
        public async Task RepairAsync(string dockId, string? tenantId = null, CancellationToken token = default)
        {
            if (String.IsNullOrEmpty(dockId)) throw new ArgumentNullException(nameof(dockId));

            Dock? dock = !String.IsNullOrEmpty(tenantId)
                ? await _Database.Docks.ReadAsync(tenantId, dockId, token).ConfigureAwait(false)
                : await _Database.Docks.ReadAsync(dockId, token).ConfigureAwait(false);
            if (dock == null) throw new InvalidOperationException("Dock not found: " + dockId);

            if (dock.HostCheckout != null)
            {
                await RequireHarborStopsConfirmedAsync(dock, token).ConfigureAwait(false);
                HarborCheckoutBinding binding = RequireHarborCheckout(dock);
                string head = await ReadHarborHeadAsync(dock, token).ConfigureAwait(false);
                HarborWorkspaceOperationRequest request = HarborCheckoutService.CreateRequest(dock, HarborWorkspaceOperationEnum.Git);
                request.Git = new HarborGitOperationRequest { Operation = HarborGitOperationEnum.RepairWorktree };
                using (HarborCheckoutOperationScope scope = new HarborCheckoutOperationScope("dock:" + dock.Id + ":repair:" + binding.Revision, head))
                    await RequireHarborCheckouts().ExecuteAsync(dock, request, token).ConfigureAwait(false);
                _Logging.Info(_Header + "repaired Harbor checkout for dock " + dockId);
                return;
            }

            if (!String.IsNullOrEmpty(dock.WorktreePath))
            {
                bool wasMissing = !Directory.Exists(dock.WorktreePath);
                Vessel? vessel = await _Database.Vessels.ReadAsync(dock.VesselId, token).ConfigureAwait(false);
                if (vessel == null || !Armada.Core.Authorization.OwnershipPolicy.SameTenant(vessel.TenantId, dock.TenantId)
                    || !String.Equals(Armada.Core.Authorization.OwnershipPolicy.UserOfRecord(vessel.UserId), Armada.Core.Authorization.OwnershipPolicy.UserOfRecord(dock.UserId), StringComparison.Ordinal))
                    throw new InvalidOperationException("dock_repair_owner_mismatch");
                string repoPath = vessel.LocalPath ?? Path.Combine(_Settings.ReposDirectory, vessel.Name + ".git");
                SemaphoreSlim repoLock = _RepoProvisionLocks.GetOrAdd(Path.GetFullPath(repoPath), _ => new SemaphoreSlim(1, 1));
                await ArmadaMetrics.WaitForLockAsync(repoLock, ArmadaMetrics.LockDockProvision, token).ConfigureAwait(false);
                try
                {
                    Dock? current = await _Database.Docks.ReadAsync(dock.Id, token).ConfigureAwait(false);
                    if (current == null || current.HostCheckout != null || current.WorktreePath != dock.WorktreePath
                        || current.BranchName != dock.BranchName || current.VesselId != dock.VesselId
                        || current.TenantId != dock.TenantId || current.UserId != dock.UserId
                        || await IsWorktreeOwnedByAnotherActiveDockAsync(current, token).ConfigureAwait(false))
                        throw new InvalidOperationException("dock_repair_ownership_changed");
                    if (wasMissing)
                    {
                        string root = Path.GetFullPath(_Settings.DocksDirectory);
                        string relative = Path.GetRelativePath(root, Path.GetFullPath(dock.WorktreePath));
                        string[] parts = relative.Split(Path.DirectorySeparatorChar);
                        if (parts.Length != 3 || parts[0] != vessel.Name || parts[2] != vessel.Name
                            || parts.Any(part => part == ".." || part == ".") || String.IsNullOrWhiteSpace(dock.BranchName))
                            throw new InvalidOperationException("dock_repair_path_outside_managed_root");
                        string component = root;
                        foreach (string part in new[] { "" }.Concat(parts))
                        {
                            component = Path.Combine(component, part);
                            if (new DirectoryInfo(component).LinkTarget != null || new FileInfo(component).LinkTarget != null)
                                throw new InvalidOperationException("dock_repair_symlink_refused");
                        }
                        await _Git.RecreateMissingWorktreeAsync(repoPath, dock.WorktreePath, dock.BranchName!, token).ConfigureAwait(false);
                    }
                    else await _Git.RepairWorktreeAsync(dock.WorktreePath, token).ConfigureAwait(false);
                }
                finally { repoLock.Release(); }
                _Logging.Info(_Header + "repaired dock " + dockId);
            }
        }

        /// <inheritdoc />
        public async Task UnstickAsync(string dockId, string? tenantId = null, CancellationToken token = default)
        {
            if (String.IsNullOrEmpty(dockId)) throw new ArgumentNullException(nameof(dockId));

            Dock? dock = !String.IsNullOrEmpty(tenantId)
                ? await _Database.Docks.ReadAsync(tenantId, dockId, token).ConfigureAwait(false)
                : await _Database.Docks.ReadAsync(dockId, token).ConfigureAwait(false);
            if (dock == null) throw new InvalidOperationException("Dock not found: " + dockId);

            if (dock.HostCheckout != null)
            {
                await ReclaimAsync(dockId, tenantId, token).ConfigureAwait(false);
                Dock? afterReclaim = !String.IsNullOrEmpty(tenantId)
                    ? await _Database.Docks.ReadAsync(tenantId, dockId, token).ConfigureAwait(false)
                    : await _Database.Docks.ReadAsync(dockId, token).ConfigureAwait(false);
                if (afterReclaim?.Active == true)
                {
                    _Logging.Warn(_Header + "Harbor dock " + dockId + " remains active; captain ownership was not cleared");
                    return;
                }
                _Logging.Info(_Header + "unstuck Harbor dock " + dockId);
                return;
            }

            if (!String.IsNullOrEmpty(dock.CaptainId))
            {
                Captain? captain = await _Database.Captains.ReadAsync(dock.CaptainId, token).ConfigureAwait(false);
                if (captain != null && captain.CurrentDockId == dock.Id)
                {
                    _Logging.Warn(_Header + "unstick: releasing captain " + captain.Id + " holding dock " + dockId);
                    captain.State = CaptainStateEnum.Idle;
                    captain.CurrentMissionId = null;
                    captain.CurrentDockId = null;
                    captain.ProcessId = null;
                    captain.LastUpdateUtc = DateTime.UtcNow;
                    await _Database.Captains.UpdateAsync(captain, token).ConfigureAwait(false);
                }
            }

            await ReclaimAsync(dockId, tenantId, token).ConfigureAwait(false);
            _Logging.Info(_Header + "unstuck dock " + dockId);
        }

        /// <inheritdoc />
        public async Task<bool> DeleteAsync(string dockId, string? tenantId = null, CancellationToken token = default)
        {
            if (String.IsNullOrEmpty(dockId)) throw new ArgumentNullException(nameof(dockId));

            Dock? dock = !String.IsNullOrEmpty(tenantId)
                ? await _Database.Docks.ReadAsync(tenantId, dockId, token).ConfigureAwait(false)
                : await _Database.Docks.ReadAsync(dockId, token).ConfigureAwait(false);
            if (dock == null) throw new InvalidOperationException("Dock not found: " + dockId);

            // Block deletion if an active mission is using this dock
            if (dock.Active && !String.IsNullOrEmpty(dock.CaptainId))
            {
                _Logging.Warn(_Header + "cannot delete dock " + dockId + " -- it is active with captain " + dock.CaptainId);
                return false;
            }

            if (dock.HostCheckout != null && await HarborDockHasPendingLandingAsync(dock, token).ConfigureAwait(false))
                throw new InvalidOperationException("dock_harbor_queue_identity_required");

            if (!await CleanupWorktreeAsync(dock, "delete", token).ConfigureAwait(false))
                return false;

            // Delete the captain branch per vessel policy before removing the dock record.
            // Branch may already be gone if the merge-queue land ran first -- git failures are swallowed.
            // See also: MissionLandingHandler.CleanupMissionBranchAsync which applies the same policy for the landing path.
            await CleanupDockBranchAsync(dock, token).ConfigureAwait(false);

            if (!String.IsNullOrEmpty(tenantId))
                await _Database.Docks.DeleteAsync(tenantId, dockId, token).ConfigureAwait(false);
            else
                await _Database.Docks.DeleteAsync(dockId, token).ConfigureAwait(false);

            _Logging.Info(_Header + "deleted dock " + dockId);
            return true;
        }

        /// <inheritdoc />
        public async Task PurgeAsync(string dockId, string? tenantId = null, CancellationToken token = default)
        {
            if (String.IsNullOrEmpty(dockId)) throw new ArgumentNullException(nameof(dockId));

            Dock? dock = !String.IsNullOrEmpty(tenantId)
                ? await _Database.Docks.ReadAsync(tenantId, dockId, token).ConfigureAwait(false)
                : await _Database.Docks.ReadAsync(dockId, token).ConfigureAwait(false);
            if (dock == null) throw new InvalidOperationException("Dock not found: " + dockId);

            if (dock.HostCheckout != null && await HarborDockHasPendingLandingAsync(dock, token).ConfigureAwait(false))
                throw new InvalidOperationException("dock_harbor_queue_identity_required");

            if (!await CleanupWorktreeAsync(dock, "purge", token).ConfigureAwait(false))
                throw new InvalidOperationException("Dock " + dockId + " was not purged: its uncommitted work could not be preserved. "
                    + "Copy the work out of " + dock.WorktreePath + " or commit it, then purge again.");

            if (!String.IsNullOrEmpty(tenantId))
                await _Database.Docks.DeleteAsync(tenantId, dockId, token).ConfigureAwait(false);
            else
                await _Database.Docks.DeleteAsync(dockId, token).ConfigureAwait(false);

            _Logging.Info(_Header + "purged dock " + dockId + " (force)");
        }

        #endregion

        #region Private-Methods

        /// <summary>
        /// Clean up a dock's worktree by removing the git worktree and directory.
        /// </summary>
        /// <remarks>
        /// A worktree path is keyed by mission, so every re-dispatched attempt of one mission yields a
        /// new dock record pointing at the same directory. Tearing down a superseded record must not
        /// delete the directory a live attempt is working in, so this consults the same ownership
        /// predicate the reclaim path uses. The dock's own start-commit metadata is keyed by dock id
        /// and is removed either way. Uncommitted work is preserved first; when it cannot be, nothing
        /// is removed and false is returned.
        /// </remarks>
        private async Task<bool> CleanupWorktreeAsync(Dock dock, string operation, CancellationToken token)
        {
            if (dock.HostCheckout != null)
                return await CleanupHarborCheckoutAsync(dock, operation, token).ConfigureAwait(false);

            if (await IsWorktreeOwnedByAnotherActiveDockAsync(dock, token).ConfigureAwait(false))
            {
                _Logging.Warn(_Header + "skipping worktree cleanup for dock " + dock.Id +
                    " because another active dock now owns path " + dock.WorktreePath);
                TryDeleteDockStartCommitFile(dock.Id);
                return true;
            }

            if (!String.IsNullOrEmpty(dock.WorktreePath))
            {
                UncommittedWorkPreservation preservation = await PreserveUncommittedWorkAsync(dock, operation, token).ConfigureAwait(false);
                if (!preservation.Safe) return false;

                try
                {
                    await _Git.RemoveWorktreeAsync(dock.WorktreePath, token).ConfigureAwait(false);
                    _Logging.Info(_Header + "removed worktree for dock " + dock.Id + " at " + dock.WorktreePath + preservation.LogSuffix);
                }
                catch (Exception ex)
                {
                    _Logging.Warn(_Header + "error removing worktree for dock " + dock.Id + ": " + ex.Message);
                }

                await ForceRemoveDirectoryAsync(dock.WorktreePath, token).ConfigureAwait(false);
            }

            await RemoveSiblingReposForDockAsync(dock, token).ConfigureAwait(false);
            TryRemoveEmptyDockRoot(dock.WorktreePath);

            TryDeleteDockStartCommitFile(dock.Id);
            return true;
        }

        private sealed class UncommittedWorkPreservation
        {
            public bool Safe { get; init; }
            public string LogSuffix { get; init; } = "";
            public string? Reason { get; init; }
        }

        private const string _DockWorkUnsavedPrefix = "dock_work_unsaved: ";

        private static readonly Regex _SnapshotKeyPattern = new Regex("^[A-Za-z0-9_-]+$", RegexOptions.CultureInvariant);

        /// <summary>
        /// Saves a dock's uncommitted work -- tracked edits and untracked non-ignored files -- with the shared
        /// dock work snapshot (a <c>recover/{missionId}-{n}</c> branch in the vessel repository) before its
        /// worktree is removed. Every dock removal path calls this first: a captain stopped mid-task often
        /// holds edits it had not yet committed, and the worktree is the only copy of them.
        /// </summary>
        /// <remarks>
        /// Safe is false only when the dock holds a git checkout whose work could not be saved: the caller
        /// then keeps the dock on disk, and a <c>mission.work_snapshot_failed</c> event names the reason so the
        /// work is copied out by hand rather than lost. A clean tree, a missing directory, or a directory with
        /// no git checkout in it is safe to remove.
        /// </remarks>
        private async Task<UncommittedWorkPreservation> PreserveUncommittedWorkAsync(Dock dock, string operation, CancellationToken token)
        {
            if (String.IsNullOrEmpty(dock.WorktreePath) || !Directory.Exists(dock.WorktreePath))
                return new UncommittedWorkPreservation { Safe = true };

            string? missionId = null;
            try
            {
                missionId = await ResolveDockMissionIdAsync(dock, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not resolve the mission of dock " + dock.Id + "; naming its snapshot from the dock path: " + ex.Message);
            }

            // A dock directory is named by its mission, so the path names the mission when the captain no longer does.
            string? fromPath = Path.GetFileName(Path.GetDirectoryName(Path.GetFullPath(dock.WorktreePath).TrimEnd(Path.DirectorySeparatorChar)));
            string key = !String.IsNullOrWhiteSpace(missionId) ? missionId!
                : !String.IsNullOrWhiteSpace(fromPath) && _SnapshotKeyPattern.IsMatch(fromPath!) ? fromPath!
                : dock.Id;
            return await PreserveUncommittedWorkAsync(dock.WorktreePath, key, operation,
                new UncommittedWorkOwner { DockId = dock.Id, MissionId = missionId ?? key, TenantId = dock.TenantId, UserId = dock.UserId, VesselId = dock.VesselId, CaptainId = dock.CaptainId },
                token).ConfigureAwait(false);
        }

        /// <summary>
        /// Path-level form for a leftover checkout that no dock record describes, such as a previous attempt's
        /// directory found while provisioning. Its directory name is the mission id that names the snapshot.
        /// </summary>
        private Task<UncommittedWorkPreservation> PreserveLeftoverCheckoutAsync(string checkoutPath, string missionKey, Vessel vessel, string operation, CancellationToken token)
        {
            if (!Directory.Exists(checkoutPath))
                return Task.FromResult(new UncommittedWorkPreservation { Safe = true });

            return PreserveUncommittedWorkAsync(checkoutPath, missionKey, operation,
                new UncommittedWorkOwner { MissionId = missionKey, TenantId = vessel.TenantId, UserId = vessel.UserId, VesselId = vessel.Id },
                token);
        }

        private sealed class UncommittedWorkOwner
        {
            public string? DockId { get; init; }
            public string? MissionId { get; init; }
            public string? TenantId { get; init; }
            public string? UserId { get; init; }
            public string? VesselId { get; init; }
            public string? CaptainId { get; init; }
        }

        private async Task<UncommittedWorkPreservation> PreserveUncommittedWorkAsync(string checkoutPath, string key, string operation, UncommittedWorkOwner owner, CancellationToken token)
        {
            string gitMarker = Path.Combine(checkoutPath, ".git");
            if (!File.Exists(gitMarker) && !Directory.Exists(gitMarker))
            {
                _Logging.Debug(_Header + checkoutPath + " holds no git checkout; nothing to snapshot before the " + operation);
                return new UncommittedWorkPreservation { Safe = true };
            }

            string subject = owner.DockId != null ? "dock " + owner.DockId : "checkout";
            DockWorkSnapshot snapshot;
            try
            {
                snapshot = await _Git.SnapshotDockWorkAsync(checkoutPath, key,
                    "Armada snapshot of " + subject + " before the " + operation, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                snapshot = DockWorkSnapshot.Failed(ex.Message);
            }

            if (snapshot.Status == DockWorkSnapshotStatusEnum.NoChanges)
                return new UncommittedWorkPreservation { Safe = true };

            if (!snapshot.HasRef)
            {
                string reason = "The " + subject + " at " + checkoutPath + " was kept on disk instead of the " + operation
                    + " because its uncommitted work was not saved: " + snapshot.Message + ". Copy or commit the work, then remove the checkout.";
                _Logging.Warn(_Header + "work_snapshot_failed: " + reason);
                await RecordSnapshotEventAsync(owner, checkoutPath, "mission.work_snapshot_failed", reason, null, null, token).ConfigureAwait(false);
                return new UncommittedWorkPreservation { Safe = false, Reason = reason };
            }

            string message = "Uncommitted work of " + subject + " at " + checkoutPath + " saved to " + snapshot.RefName
                + " (" + snapshot.CommitSha + ") before the " + operation;
            if (snapshot.Status == DockWorkSnapshotStatusEnum.Saved)
                await RecordSnapshotEventAsync(owner, checkoutPath, "mission.work_snapshot_saved", message, snapshot.RefName, snapshot.CommitSha, token).ConfigureAwait(false);
            return new UncommittedWorkPreservation { Safe = true, LogSuffix = "; uncommitted work saved to " + snapshot.RefName + " at " + snapshot.CommitSha };
        }

        private async Task RecordSnapshotEventAsync(UncommittedWorkOwner owner, string checkoutPath, string eventType, string message, string? refName, string? sha, CancellationToken token)
        {
            try
            {
                ArmadaEvent evt = new ArmadaEvent(eventType, message);
                evt.TenantId = owner.TenantId;
                evt.UserId = owner.UserId;
                evt.EntityType = owner.DockId != null ? "dock" : "mission";
                evt.EntityId = owner.DockId ?? owner.MissionId;
                evt.VesselId = owner.VesselId;
                evt.CaptainId = owner.CaptainId;
                evt.MissionId = owner.MissionId;
                evt.Payload = JsonSerializer.Serialize(new
                {
                    DockId = owner.DockId,
                    MissionId = owner.MissionId,
                    WorktreePath = checkoutPath,
                    RefName = refName,
                    Sha = sha
                });
                await _Database.Events.CreateAsync(evt, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not record " + eventType + " for " + checkoutPath + ": " + ex.Message);
            }
        }

        /// <summary>
        /// Delete the dock's captain branch per the parent vessel's BranchCleanupPolicy.
        /// Git failures are swallowed -- the branch may already be gone if the merge-queue
        /// landing path ran first.
        /// </summary>
        private async Task CleanupDockBranchAsync(Dock dock, CancellationToken token)
        {
            if (String.IsNullOrEmpty(dock.BranchName)) return;

            if (dock.HostCheckout != null)
                return; // Harbor cleanup runs while the exact checkout and its pinned HEAD still exist.

            Vessel? vessel = null;
            try
            {
                vessel = !String.IsNullOrEmpty(dock.TenantId)
                    ? await _Database.Vessels.ReadAsync(dock.TenantId, dock.VesselId, token).ConfigureAwait(false)
                    : await _Database.Vessels.ReadAsync(dock.VesselId, token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not read vessel " + dock.VesselId + " for branch cleanup: " + ex.Message);
            }

            BranchCleanupPolicyEnum cleanupPolicy = vessel?.BranchCleanupPolicy ?? _Settings.BranchCleanupPolicy;

            if (cleanupPolicy == BranchCleanupPolicyEnum.None)
            {
                _Logging.Info(_Header + "branch cleanup policy is None - retaining branch " + dock.BranchName + " for dock " + dock.Id);
                return;
            }

            string repoPath = vessel?.LocalPath ?? (vessel != null ? Path.Combine(_Settings.ReposDirectory, vessel.Name + ".git") : "");
            if (String.IsNullOrEmpty(repoPath)) return;

            try
            {
                await _Git.DeleteLocalBranchAsync(repoPath, dock.BranchName, token).ConfigureAwait(false);
                _Logging.Info(_Header + "deleted branch " + dock.BranchName + " from bare repo for dock " + dock.Id);
            }
            catch (Exception ex)
            {
                _Logging.Debug(_Header + "could not delete branch " + dock.BranchName + " from bare repo for dock " + dock.Id + ": " + ex.Message);
            }

            if (cleanupPolicy == BranchCleanupPolicyEnum.LocalAndRemote && !String.IsNullOrEmpty(vessel?.WorkingDirectory))
            {
                try
                {
                    await _Git.DeleteRemoteBranchAsync(vessel.WorkingDirectory, dock.BranchName, token).ConfigureAwait(false);
                    _Logging.Info(_Header + "deleted remote branch " + dock.BranchName + " for dock " + dock.Id);
                }
                catch (Exception ex)
                {
                    _Logging.Warn(_Header + "could not delete remote branch " + dock.BranchName + " for dock " + dock.Id + ": " + ex.Message);
                }
            }

            // Restore bare repo HEAD so subsequent git operations do not see a dangling ref.
            string defaultBranch = !String.IsNullOrEmpty(vessel?.DefaultBranch) ? vessel!.DefaultBranch : "main";
            try
            {
                await _Git.SetHeadSymbolicRefAsync(repoPath, "refs/heads/" + defaultBranch, token).ConfigureAwait(false);
                _Logging.Info(_Header + "restored bare repo HEAD to refs/heads/" + defaultBranch + " for dock " + dock.Id);
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "bare repo HEAD restore failed for " + repoPath + " after dock " + dock.Id + " branch cleanup: " + ex.Message);
            }
        }

        private async Task PersistDockStartCommitAsync(string dockId, string headCommit, CancellationToken token)
        {
            string metadataDirectory = Path.Combine(_Settings.LogDirectory, "docks");
            Directory.CreateDirectory(metadataDirectory);
            await File.WriteAllTextAsync(Path.Combine(metadataDirectory, dockId + ".start"), headCommit + "\n", token).ConfigureAwait(false);
        }

        private void TryDeleteDockStartCommitFile(string dockId)
        {
            if (String.IsNullOrEmpty(dockId))
            {
                return;
            }

            try
            {
                string metadataPath = Path.Combine(_Settings.LogDirectory, "docks", dockId + ".start");
                if (File.Exists(metadataPath))
                {
                    File.Delete(metadataPath);
                }
            }
            catch (Exception ex)
            {
                _Logging.Debug(_Header + "could not remove dock start commit metadata for " + dockId + ": " + ex.Message);
            }
        }

        private async Task<bool> IsWorktreeOwnedByAnotherActiveDockAsync(Dock dock, CancellationToken token)
        {
            if (String.IsNullOrWhiteSpace(dock.WorktreePath)) return false;

            string dockPath = NormalizePath(dock.WorktreePath);
            List<Dock> vesselDocks = await _Database.Docks.EnumerateByVesselAsync(dock.VesselId, token).ConfigureAwait(false);
            return vesselDocks.Any(other =>
                other.Active &&
                !String.Equals(other.Id, dock.Id, StringComparison.OrdinalIgnoreCase) &&
                !String.IsNullOrWhiteSpace(other.WorktreePath) &&
                String.Equals(NormalizePath(other.WorktreePath!), dockPath, StringComparison.OrdinalIgnoreCase));
        }

        private static string NormalizePath(string path)
        {
            return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        /// <summary>
        /// Provision each sibling repository declared by the vessel into the dock at its declared
        /// relative checkout path. Returns immediately when the vessel declares no siblings, leaving
        /// single-repo dock behavior unchanged. Each sibling source is resolved from a known Armada
        /// vessel (by ID then name) or a raw git URL, cloned bare once into the repos directory, and
        /// checked out as a worktree at the path the consumer's parent-probe arithmetic expects.
        /// </summary>
        /// <summary>
        /// Anchors a dock's HEAD under refs/armada/docks/&lt;dockId&gt;, and under
        /// refs/armada/missions/&lt;missionId&gt; when the owning mission can be resolved, so a
        /// produced commit is recoverable by lookup rather than by knowing its SHA.
        /// </summary>
        /// <remarks>
        /// Keyed by identity rather than by branch: a dock id is always present and always unique,
        /// where a branch name is neither. The dock is a worktree of the vessel bare, so a local
        /// ref update lands in the bare; a push would go to the bare's origin, the hosted remote.
        /// Best-effort -- never throws, never blocks reclaim.
        /// </remarks>
        private async Task AnchorDockCommitAsync(Dock dock, CancellationToken token)
        {
            try
            {
                await _Git.CopyRefAsync(
                    dock.WorktreePath!, "HEAD", "refs/armada/docks/" + dock.Id, token).ConfigureAwait(false);

                string? missionId = await ResolveDockMissionIdAsync(dock, token).ConfigureAwait(false);
                if (!String.IsNullOrWhiteSpace(missionId))
                {
                    await _Git.CopyRefAsync(
                        dock.WorktreePath!, "HEAD", "refs/armada/missions/" + missionId, token).ConfigureAwait(false);
                }

                _Logging.Info(_Header + "anchored dock " + dock.Id + " HEAD"
                    + (String.IsNullOrWhiteSpace(missionId) ? "" : " and mission " + missionId)
                    + " before reclaim");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not anchor dock " + dock.Id + " HEAD: " + ex.Message);
            }
        }

        private sealed class ReclaimAuditRecord
        {
            public string Caller { get; init; } = "unknown";
            public string? MissionId { get; init; }
            public string? MissionStatus { get; init; }
        }

        // Names the caller as "<file>.<member>"; the file contributes its name only, never its path.
        private async Task<ReclaimAuditRecord> ReadReclaimAuditAsync(Dock dock, string? caller, string? callerFile, CancellationToken token)
        {
            string callerName = String.IsNullOrWhiteSpace(callerFile)
                ? (String.IsNullOrWhiteSpace(caller) ? "unknown" : caller!)
                : Path.GetFileNameWithoutExtension(callerFile) + (String.IsNullOrWhiteSpace(caller) ? "" : "." + caller);

            string? missionId = null;
            string? missionStatus = null;
            try
            {
                missionId = await ResolveDockMissionIdAsync(dock, token).ConfigureAwait(false);
                if (!String.IsNullOrWhiteSpace(missionId))
                {
                    Mission? mission = await _Database.Missions.ReadSummaryAsync(missionId!, token).ConfigureAwait(false);
                    missionStatus = mission?.Status.ToString();
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not read the mission of dock " + dock.Id + " for its reclaim record: " + ex.Message);
            }

            return new ReclaimAuditRecord { Caller = callerName, MissionId = missionId, MissionStatus = missionStatus };
        }

        private async Task RecordReclaimedAsync(Dock dock, ReclaimAuditRecord audit, CancellationToken token)
        {
            try
            {
                ArmadaEvent evt = new ArmadaEvent("dock.reclaimed",
                    "Dock " + dock.Id + " reclaimed by " + audit.Caller
                    + (audit.MissionId == null ? "" : " (mission " + audit.MissionId + ", status " + (audit.MissionStatus ?? "unknown") + ")"));
                evt.TenantId = dock.TenantId;
                evt.UserId = dock.UserId;
                evt.EntityType = "dock";
                evt.EntityId = dock.Id;
                evt.VesselId = dock.VesselId;
                evt.CaptainId = audit.MissionId == null ? null : dock.CaptainId;
                evt.MissionId = audit.MissionId;
                evt.Payload = JsonSerializer.Serialize(new
                {
                    DockId = dock.Id,
                    Caller = audit.Caller,
                    MissionId = audit.MissionId,
                    MissionStatus = audit.MissionStatus
                });
                await _Database.Events.CreateAsync(evt, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not record the reclaim of dock " + dock.Id + ": " + ex.Message);
            }
        }

        private async Task<string?> ResolveDockMissionIdAsync(Dock dock, CancellationToken token)
        {
            if (String.IsNullOrWhiteSpace(dock.CaptainId)) return null;

            List<Mission> missions = await _Database.Missions
                .EnumerateByCaptainAsync(dock.CaptainId, token).ConfigureAwait(false);

            foreach (Mission mission in missions)
            {
                if (mission != null && String.Equals(mission.DockId, dock.Id, StringComparison.Ordinal))
                    return mission.Id;
            }

            return null;
        }

        /// <summary>
        /// Mirrors a dock's branch into the vessel bare under refs/armada-preserved/&lt;branch&gt; before
        /// the dock is torn down, so a captain's committed work is recoverable even when the mission
        /// failed and the working tree is deleted. Best-effort: never throws, never blocks reclaim.
        /// </summary>
        private async Task PreserveDockBranchAsync(Vessel? vessel, Dock dock, CancellationToken token)
        {
            if (vessel == null || String.IsNullOrEmpty(vessel.LocalPath)) return;
            if (String.IsNullOrEmpty(dock.WorktreePath) || !Directory.Exists(dock.WorktreePath)) return;

            // Anchor the dock HEAD under a ref keyed by identity BEFORE considering the branch. A
            // branch-keyed anchor preserves nothing for the stage most likely to strand a commit:
            // an architect fan-out worker is spawned BRANCHLESS by design, so the early return below
            // used to skip it entirely. Two stages sharing one branch also overwrite each other's
            // anchor. A commit that no ref names survives only as a dangling object, and recovering
            // one requires already knowing its SHA -- which is archaeology, not recovery.
            await AnchorDockCommitAsync(dock, token).ConfigureAwait(false);

            if (String.IsNullOrWhiteSpace(dock.BranchName)) return;

            try
            {
                string destRef = "refs/armada-preserved/" + dock.BranchName;
                await _Git.CopyRefAsync(dock.WorktreePath, "HEAD", destRef, token).ConfigureAwait(false);
                _Logging.Info(_Header + "preserved dock branch " + dock.BranchName +
                    " as " + destRef + " for dock " + dock.Id);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Preservation is a safety net; losing it must not prevent the dock being reclaimed.
                _Logging.Warn(_Header + "could not preserve dock branch " + dock.BranchName +
                    " for dock " + dock.Id + ": " + ex.Message);
            }
        }

        private static bool SiblingWorktreeHasContent(string siblingWorktreePath)
        {
            if (!Directory.Exists(siblingWorktreePath)) return false;
            foreach (string unused in Directory.EnumerateFileSystemEntries(siblingWorktreePath))
            {
                return true;
            }
            return false;
        }

        /// <summary>
        /// A sibling declared with <c>BuildParticipant = true</c> is a consumer that builds the
        /// sibling through a project reference, so its absence or an empty checkout does not
        /// degrade gracefully -- it breaks the build or silently skips a whole verification stage,
        /// and the failure then reads as the captain's defect. When such a sibling cannot be
        /// provisioned, fail the dock loudly with a <c>dock.sibling_provision_failed</c> event
        /// rather than swallowing the error and letting a broken dock proceed. Non-build-participant
        /// siblings (read-only artifact trees whose absence is a known, tolerated skip boundary)
        /// keep the warn-and-continue path.
        /// </summary>
        private async Task FailBuildParticipantSiblingAsync(Vessel vessel, string dockId, SiblingRepo sibling, string? siblingWorktreePath, string reason, CancellationToken token)
        {
            string message = "Dock " + dockId + " could not provision required "
                + (sibling.BuildParticipant ? "build-participant " : "pinned ") + "sibling '"
                + sibling.RelativePath + "' for vessel " + vessel.Id + ": " + reason;
            _Logging.Warn(_Header + message);

            try
            {
                ArmadaEvent failedEvent = new ArmadaEvent("dock.sibling_provision_failed", message);
                failedEvent.TenantId = vessel.TenantId;
                failedEvent.UserId = vessel.UserId;
                failedEvent.EntityType = "dock";
                failedEvent.EntityId = dockId;
                failedEvent.VesselId = vessel.Id;
                failedEvent.Payload = JsonSerializer.Serialize(new
                {
                    DockId = dockId,
                    VesselId = vessel.Id,
                    SiblingRelativePath = sibling.RelativePath,
                    SiblingWorktreePath = siblingWorktreePath,
                    BuildParticipant = sibling.BuildParticipant,
                    Reason = reason
                });
                await _Database.Events.CreateAsync(failedEvent, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not record dock.sibling_provision_failed for dock " + dockId + ": " + ex.Message);
            }

            throw new InvalidOperationException(message);
        }

        /// <summary>
        /// The objective linked to a mission's voyage, read only when the vessel declares siblings, so a sibling
        /// pin override can be applied. A mission without a voyage or objective reads as null.
        /// </summary>
        private async Task<Objective?> ReadSiblingObjectiveAsync(Vessel vessel, string? missionId, CancellationToken token)
        {
            if (String.IsNullOrWhiteSpace(missionId) || vessel.GetSiblingRepos().Count == 0) return null;
            Mission? mission = await _Database.Missions.ReadAsync(missionId, token).ConfigureAwait(false);
            return await VoyageObjectiveResolver.ResolveAsync(_Database, mission?.VoyageId, token).ConfigureAwait(false);
        }

        private async Task ProvisionSiblingReposAsync(Vessel vessel, string worktreePath, string dockBranchName, string dockId, Objective? objective, CancellationToken token)
        {
            List<SiblingRepo> siblings = vessel.GetSiblingRepos();
            if (siblings.Count == 0) return;

            List<string> artifactSkips = new List<string>();
            foreach (SiblingRepo sibling in siblings)
            {
                if (sibling == null || String.IsNullOrWhiteSpace(sibling.RelativePath))
                {
                    _Logging.Warn(_Header + "skipping sibling repo with empty relative path for vessel " + vessel.Id);
                    continue;
                }

                // A sibling checkout is timed from the resolved sibling repository (its fetch is recorded on
                // its own) through its worktree and artifact copy.
                Stopwatch? siblingElapsed = null;
                string siblingOutcome = ArmadaMetrics.OutcomeFailure;
                string? pinnedCommit = SiblingPinOverride.PinFor(objective, sibling);
                try
                {
                    string? siblingRepoPath = await ResolveSiblingRepoPathAsync(sibling, token).ConfigureAwait(false);
                    if (String.IsNullOrEmpty(siblingRepoPath))
                    {
                        if (sibling.BuildParticipant || pinnedCommit != null)
                        {
                            throw new InvalidOperationException("could not resolve source for build-participant sibling repo (relativePath=" + sibling.RelativePath + ")");
                        }

                        _Logging.Warn(_Header + "could not resolve source for sibling repo (relativePath=" + sibling.RelativePath + ") on vessel " + vessel.Id);
                        continue;
                    }

                    string siblingWorktreePath = Path.GetFullPath(Path.Combine(worktreePath, sibling.RelativePath));
                    siblingElapsed = Stopwatch.StartNew();

                    if (pinnedCommit != null)
                    {
                        await ProvisionPinnedSiblingAsync(vessel, worktreePath, dockId, sibling, siblingRepoPath, siblingWorktreePath, pinnedCommit, objective!, artifactSkips, token).ConfigureAwait(false);
                        siblingOutcome = ArmadaMetrics.OutcomeSuccess;
                        continue;
                    }

                    // Branch-compat rule: when the strategy is MatchBranchElseDefault and the dock branch
                    // already exists in the sibling repo, check out that same-named branch so the sibling
                    // tracks the dock's work. Otherwise fall back to the sibling's declared default branch
                    // (or "main"). DefaultOnly always uses the fallback.
                    string fallbackBranch = !String.IsNullOrWhiteSpace(sibling.DefaultBranch) ? sibling.DefaultBranch! : "main";
                    string siblingBranch = fallbackBranch;
                    if (sibling.BranchStrategy == SiblingBranchStrategyEnum.MatchBranchElseDefault
                        && await _Git.BranchExistsAsync(siblingRepoPath, dockBranchName, token).ConfigureAwait(false))
                    {
                        siblingBranch = dockBranchName;
                    }

            // A sibling path can be shared by concurrent docks. Reuse a healthy registered
            // worktree so provisioning does not interrupt another dock's build.
            if (Directory.Exists(siblingWorktreePath))
            {
                bool isRegistered = await _Git.IsWorktreeRegisteredAsync(siblingRepoPath, siblingWorktreePath, token).ConfigureAwait(false);

                // Registration alone is not enough to call this a live checkout: earlier
                // provisioning steps (OpenCode permission seeding) pre-create the sibling
                // directory empty. Only a populated checkout can be one another dock is
                // building against, so only that is reused; an empty shell is rebuilt.
                bool hasContent = false;
                foreach (string unused in Directory.EnumerateFileSystemEntries(siblingWorktreePath))
                {
                    hasContent = true;
                    break;
                }

                if (isRegistered && hasContent)
                {
                    if (!String.Equals(siblingBranch, fallbackBranch, StringComparison.Ordinal))
                    {
                        // Another dock owns this shared checkout. Re-pointing it at a
                        // dock-specific branch would corrupt that dock's build, so keep
                        // what is there and make the compromise visible.
                        _Logging.Warn(_Header + "sibling " + siblingWorktreePath
                            + " is shared and already provisioned; not re-pointing it at branch "
                            + siblingBranch + " for vessel " + vessel.Id);
                    }
                    else
                    {
                        _Logging.Info(_Header + "reusing existing sibling worktree " + siblingWorktreePath + " for vessel " + vessel.Id);
                    }

                    await ReportStaleSharedSiblingAsync(vessel, dockId, sibling, siblingRepoPath, siblingWorktreePath, siblingBranch, token).ConfigureAwait(false);
                    await ProvisionSiblingArtifactsAsync(sibling, siblingWorktreePath, artifactSkips, token).ConfigureAwait(false);
                    await TakeSiblingLeaseAsync(dockId, vessel.Id, siblingWorktreePath, token).ConfigureAwait(false);
                    siblingOutcome = ArmadaMetrics.OutcomeReused;
                    continue;
                }

                // Not a registered worktree -- a stale or foreign leftover, safe to clear.
                await ForceRemoveDirectoryAsync(siblingWorktreePath, token).ConfigureAwait(false);
            }

            // Use a detached worktree for siblings so that when another worktree already has
            // the same branch checked out (e.g. a parallel dock on the same vessel), git does
            // not reject the add with "already checked out".
            await _Git.CreateWorktreeAsync(siblingRepoPath, siblingWorktreePath, siblingBranch, fallbackBranch, detached: true, token: token).ConfigureAwait(false);
            _Logging.Info(_Header + "provisioned sibling repo at " + siblingWorktreePath + " (branch " + siblingBranch + ") for vessel " + vessel.Id);

            // A build-participant sibling that came out of provisioning empty (a checkout that
            // silently produced no files) will break the consumer build or skip a verification
            // stage; surface it as a provisioning failure rather than proceeding with a hollow dock.
            if (sibling.BuildParticipant && !SiblingWorktreeHasContent(siblingWorktreePath))
            {
                throw new InvalidOperationException("build-participant sibling provisioned empty (0 files) at " + siblingWorktreePath);
            }

            await ProvisionSiblingArtifactsAsync(sibling, siblingWorktreePath, artifactSkips, token).ConfigureAwait(false);
            await TakeSiblingLeaseAsync(dockId, vessel.Id, siblingWorktreePath, token).ConfigureAwait(false);
            siblingOutcome = ArmadaMetrics.OutcomeSuccess;
                }
                catch (OperationCanceledException)
                {
                    siblingOutcome = ArmadaMetrics.OutcomeCanceled;
                    throw;
                }
                catch (Exception ex)
                {
                    // The objective's tree is measured against a pinned sibling, so a dock without it is as
                    // broken as one missing a build-participant sibling.
                    if (sibling.BuildParticipant || pinnedCommit != null)
                    {
                        // A required build-participant sibling failed to provision. Record a loud
                        // event and fail the dock so the operator sees a provisioning fault instead
                        // of a captain "defect" when the consumer build later measures a missing tree.
                        string failedSiblingPath = Path.GetFullPath(Path.Combine(worktreePath, sibling.RelativePath));
                        await FailBuildParticipantSiblingAsync(vessel, dockId, sibling, failedSiblingPath, ex.Message, token).ConfigureAwait(false);
                    }

                    _Logging.Warn(_Header + "failed to provision sibling repo (relativePath=" + sibling.RelativePath + ") for vessel " + vessel.Id + ": " + ex.Message);
                }
                finally
                {
                    if (siblingElapsed != null)
                        ArmadaMetrics.RecordCheckout(ArmadaMetrics.CheckoutSibling, siblingElapsed.Elapsed, siblingOutcome, false);
                }
            }
            if (artifactSkips.Count > 0)
            {
                string message = "Dock " + dockId + " skipped sibling artifacts: " + String.Join("; ", artifactSkips);
                try
                {
                    ArmadaEvent skipped = new ArmadaEvent("dock.sibling_artifact_skipped", message)
                    {
                        TenantId = vessel.TenantId,
                        UserId = vessel.UserId,
                        EntityType = "dock",
                        EntityId = dockId,
                        VesselId = vessel.Id,
                        Payload = JsonSerializer.Serialize(new { DockId = dockId, Reasons = artifactSkips })
                    };
                    await _Database.Events.CreateAsync(skipped, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    _Logging.Warn(_Header + "could not record dock.sibling_artifact_skipped for " + dockId + ": " + ex.Message);
                }
            }
        }

        /// <summary>
        /// Check out an objective's pinned sibling commit in this dock's own sibling checkout. The commit is
        /// resolved in the sibling repository from any ref that holds it and is checked out detached, so no
        /// sibling ref is created, landed or moved. The override is refused where the checkout would not belong
        /// to this dock alone. A checkout already at the pin is reused; one at another commit is this dock's own
        /// and is rebuilt. Each provisioning records <c>dock.sibling_pin_override</c>.
        /// </summary>
        private async Task ProvisionPinnedSiblingAsync(
            Vessel vessel,
            string worktreePath,
            string dockId,
            SiblingRepo sibling,
            string siblingRepoPath,
            string siblingWorktreePath,
            string pinnedCommit,
            Objective objective,
            List<string> artifactSkips,
            CancellationToken token)
        {
            string dockRoot = Path.GetFullPath(Path.GetDirectoryName(Path.GetFullPath(worktreePath)) ?? worktreePath);
            string dockRootPrefix = dockRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!IsNestedDock(vessel, worktreePath) || !siblingWorktreePath.StartsWith(dockRootPrefix, StringComparison.Ordinal))
                throw new InvalidOperationException("sibling_pin_override_not_isolated: sibling " + sibling.RelativePath
                    + " does not resolve inside this dock's own directory " + dockRoot);

            string? commit = await _Git.GetRevisionCommitShaAsync(siblingRepoPath, pinnedCommit, token).ConfigureAwait(false);
            if (String.IsNullOrWhiteSpace(commit))
                throw new InvalidOperationException("sibling_pin_override_unresolved: pinned commit " + pinnedCommit
                    + " does not exist in the repository of sibling " + sibling.RelativePath);

            if (Directory.Exists(siblingWorktreePath))
            {
                string? head = SiblingWorktreeHasContent(siblingWorktreePath)
                    ? await _Git.GetHeadCommitHashAsync(siblingWorktreePath, token).ConfigureAwait(false)
                    : null;
                if (!String.Equals(head, commit, StringComparison.OrdinalIgnoreCase))
                {
                    if (await _Git.IsWorktreeRegisteredAsync(siblingRepoPath, siblingWorktreePath, token).ConfigureAwait(false))
                    {
                        try { await _Git.RemoveWorktreeAsync(siblingWorktreePath, token).ConfigureAwait(false); }
                        catch (Exception removeEx) when (!(removeEx is OperationCanceledException))
                        {
                            _Logging.Warn(_Header + "git worktree remove failed for pinned sibling " + siblingWorktreePath + "; removing the directory directly: " + removeEx.Message);
                        }
                    }
                    await ForceRemoveDirectoryAsync(siblingWorktreePath, token).ConfigureAwait(false);
                    await _Git.PruneWorktreesAsync(siblingRepoPath, token).ConfigureAwait(false);
                }
            }

            if (!Directory.Exists(siblingWorktreePath))
                await _Git.CreateDetachedWorktreeAtCommitAsync(siblingRepoPath, siblingWorktreePath, commit!, token).ConfigureAwait(false);

            string? provisioned = await _Git.GetHeadCommitHashAsync(siblingWorktreePath, token).ConfigureAwait(false);
            if (!String.Equals(provisioned, commit, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("sibling_pin_override_head_mismatch: sibling " + sibling.RelativePath
                    + " HEAD is " + (provisioned ?? "unknown") + ", not pinned commit " + commit);

            _Logging.Info(_Header + "provisioned sibling repo at " + siblingWorktreePath + " (pinned commit " + commit + ") for vessel " + vessel.Id);
            await ProvisionSiblingArtifactsAsync(sibling, siblingWorktreePath, artifactSkips, token).ConfigureAwait(false);
            await TakeSiblingLeaseAsync(dockId, vessel.Id, siblingWorktreePath, token).ConfigureAwait(false);

            try
            {
                ArmadaEvent overrideEvent = new ArmadaEvent("dock.sibling_pin_override",
                    "Dock " + dockId + " provisioned sibling " + sibling.RelativePath + " at pinned commit " + commit
                    + " for objective " + objective.Id + ".");
                overrideEvent.TenantId = vessel.TenantId;
                overrideEvent.UserId = vessel.UserId;
                overrideEvent.EntityType = "dock";
                overrideEvent.EntityId = dockId;
                overrideEvent.VesselId = vessel.Id;
                overrideEvent.Payload = JsonSerializer.Serialize(new
                {
                    DockId = dockId,
                    VesselId = vessel.Id,
                    ObjectiveId = objective.Id,
                    SiblingRelativePath = sibling.RelativePath,
                    SiblingWorktreePath = siblingWorktreePath,
                    PinnedCommit = commit
                });
                await _Database.Events.CreateAsync(overrideEvent, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not record dock.sibling_pin_override for dock " + dockId + ": " + ex.Message);
            }
        }

        /// <summary>
        /// A shared sibling worktree that another dock still leases cannot move, so a dock created
        /// after the sibling vessel landed a commit reads the older tree. Nothing else says so: the
        /// gate measures the host checkout, the captain measures the dock, and the difference
        /// surfaces as parity failures that read as the captain's defect. Compare the reused
        /// worktree with the branch tip and make a mismatch loud: a warning naming both commits
        /// and a <c>dock.sibling_stale</c> event attached to the dock that received the stale tree.
        /// </summary>
        private async Task ReportStaleSharedSiblingAsync(Vessel vessel, string dockId, SiblingRepo sibling, string siblingRepoPath, string siblingWorktreePath, string branch, CancellationToken token)
        {
            string? worktreeHead;
            string? branchTip;
            try
            {
                worktreeHead = await _Git.GetHeadCommitHashAsync(siblingWorktreePath, token).ConfigureAwait(false);
                branchTip = await _Git.GetRevisionShaAsync(siblingRepoPath, "refs/heads/" + branch, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not compare shared sibling " + siblingWorktreePath + " with branch " + branch + " for dock " + dockId + ": " + ex.Message);
                return;
            }

            if (String.IsNullOrEmpty(worktreeHead) || String.IsNullOrEmpty(branchTip))
            {
                _Logging.Warn(_Header + "could not compare shared sibling " + siblingWorktreePath + " with branch " + branch + " for dock " + dockId
                    + " (worktree HEAD " + (worktreeHead ?? "unknown") + ", tip " + (branchTip ?? "unknown") + ")");
                return;
            }

            // One side is abbreviated; the tip is current when either hash is a prefix of the other.
            bool current = worktreeHead.StartsWith(branchTip, StringComparison.OrdinalIgnoreCase)
                || branchTip.StartsWith(worktreeHead, StringComparison.OrdinalIgnoreCase);
            if (current)
            {
                _Logging.Info(_Header + "shared sibling " + siblingWorktreePath + " is at the " + branch + " tip (" + branchTip + ") for dock " + dockId);
                return;
            }

            string message = "Dock " + dockId + " reuses shared sibling " + sibling.RelativePath + " at " + worktreeHead
                + " while " + branch + " is at " + branchTip + "; the worktree is leased by another dock and cannot move";
            _Logging.Warn(_Header + message);

            try
            {
                ArmadaEvent staleEvent = new ArmadaEvent("dock.sibling_stale", message);
                staleEvent.TenantId = vessel.TenantId;
                staleEvent.UserId = vessel.UserId;
                staleEvent.EntityType = "dock";
                staleEvent.EntityId = dockId;
                staleEvent.VesselId = vessel.Id;
                staleEvent.Payload = JsonSerializer.Serialize(new
                {
                    DockId = dockId,
                    VesselId = vessel.Id,
                    SiblingRelativePath = sibling.RelativePath,
                    SiblingWorktreePath = siblingWorktreePath,
                    WorktreeHead = worktreeHead,
                    Branch = branch,
                    BranchTip = branchTip
                });
                await _Database.Events.CreateAsync(staleEvent, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not record dock.sibling_stale for dock " + dockId + ": " + ex.Message);
            }
        }


        /// <summary>
        /// Copies git-ignored extraction artifact files and directories from the sibling vessel's host
        /// WorkingDirectory into the dock sibling worktree so consumer build probes resolve them.
        /// No-op when ExtractionArtifactPaths is empty or the sibling has no VesselRef.
        /// Records skipped paths for the dock event when a source is absent or outside its checkout.
        /// Refuses a destination that lies inside the source checkout or contains it (letter case compared
        /// the host's way), or that the worktree root or a directory on its way reaches through a link.
        /// </summary>
        private async Task ProvisionSiblingArtifactsAsync(SiblingRepo sibling, string siblingWorktreePath, List<string> artifactSkips, CancellationToken token)
        {
            if (sibling.ExtractionArtifactPaths == null || sibling.ExtractionArtifactPaths.Count == 0) return;
            if (String.IsNullOrWhiteSpace(sibling.VesselRef)) return;

            Vessel? siblingVessel = null;
            try { siblingVessel = await _Database.Vessels.ReadAsync(sibling.VesselRef, token).ConfigureAwait(false); }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "sibling vessel " + sibling.VesselRef + " could not be read by id for artifact provisioning (database error): " + ex.Message);
            }
            if (siblingVessel == null)
            {
                try { siblingVessel = await _Database.Vessels.ReadByNameAsync(sibling.VesselRef, token).ConfigureAwait(false); }
                catch (Exception ex)
                {
                    _Logging.Warn(_Header + "sibling vessel " + sibling.VesselRef + " could not be read by name for artifact provisioning (database error): " + ex.Message);
                }
            }

            if (siblingVessel == null || String.IsNullOrWhiteSpace(siblingVessel.WorkingDirectory))
            {
                _Logging.Warn(_Header + "skipping extraction artifact provisioning: vessel not found or WorkingDirectory not configured (vesselRef=" + sibling.VesselRef + ")");
                foreach (string path in sibling.ExtractionArtifactPaths.Where(item => !String.IsNullOrWhiteSpace(item)))
                {
                    artifactSkips.Add(sibling.RelativePath + "/" + path + ": source working directory unavailable");
                    ArmadaMetrics.RecordArtifactCopy(TimeSpan.Zero, "skipped", 0);
                }
                return;
            }

            foreach (string artifactPath in sibling.ExtractionArtifactPaths)
            {
                if (String.IsNullOrWhiteSpace(artifactPath)) continue;

                string? sourceDir = SiblingArtifactPath.Resolve(siblingVessel.WorkingDirectory, artifactPath);
                string? destDir = SiblingArtifactPath.Resolve(siblingWorktreePath, artifactPath);
                SiblingArtifactKindEnum kind = SiblingArtifactPath.Kind(sourceDir);
                if (kind == SiblingArtifactKindEnum.Missing || destDir == null)
                {
                    string reason = sibling.RelativePath + "/" + artifactPath + ": "
                        + (sourceDir == null || destDir == null ? "outside checkout" : "source absent");
                    artifactSkips.Add(reason);
                    _Logging.Warn(_Header + "sibling_artifact_skipped: " + reason);
                    ArmadaMetrics.RecordArtifactCopy(TimeSpan.Zero, "skipped", 0);
                    continue;
                }

                // The shared sibling worktree is populated once by the first dock and reused by every
                // concurrent dock on the vessel, so the copy must converge on the source rather than
                // stop at "something is there". A destination first filled when the source held a
                // subset would otherwise keep that subset for ever: nothing else ever refreshes it,
                // and a captain reads the stale tree while the executor reads the host's full one.
                // The comparison is a signature of the SOURCE recorded beside the copy at copy time.
                // A refresh is built in a temporary directory and swapped in by rename, so a
                // sibling-reading captain in another dock never sees a half-written tree.
                // Each tree is recorded once with what it cost: compared and current, copied, refreshed, or
                // failed. The byte count comes from the source signature the comparison already measured.
                Stopwatch copyElapsed = Stopwatch.StartNew();
                try
                {
                    if (SiblingArtifactPath.SameLocation(sourceDir!, destDir))
                        throw new IOException("sibling_artifact_source_equals_destination");
                    // The copy writes, replaces and deletes at the destination, so the destination must neither lie
                    // inside the source checkout nor contain it, and neither it, the worktree, nor a directory on its
                    // way may be a link into another tree.
                    if (SiblingArtifactPath.Overlaps(siblingVessel.WorkingDirectory, destDir))
                        throw new IOException("sibling_artifact_destination_inside_source");
                    if (SiblingArtifactPath.HasLinkedComponent(siblingWorktreePath, destDir, includePath: true))
                        throw new IOException("sibling_artifact_linked_destination");
                    if (kind == SiblingArtifactKindEnum.File)
                    {
                        FileInfo sourceFile = new FileInfo(sourceDir!);
                        FileInfo destinationFile = new FileInfo(destDir);
                        if (destinationFile.Exists && sourceFile.Length == destinationFile.Length
                            && sourceFile.LastWriteTimeUtc == destinationFile.LastWriteTimeUtc)
                        {
                            ArmadaMetrics.RecordArtifactCopy(copyElapsed.Elapsed, ArmadaMetrics.OutcomeCurrent, 0);
                            continue;
                        }
                        bool replacing = destinationFile.Exists;
                        string staging = destDir + ".refresh-" + Guid.NewGuid().ToString("N");
                        try
                        {
                            Directory.CreateDirectory(Path.GetDirectoryName(destDir)!);
                            File.Copy(sourceDir!, staging);
                            File.SetLastWriteTimeUtc(staging, sourceFile.LastWriteTimeUtc);
                            File.Move(staging, destDir, true);
                        }
                        finally
                        {
                            if (File.Exists(staging)) File.Delete(staging);
                        }
                        ArmadaMetrics.RecordArtifactCopy(copyElapsed.Elapsed,
                            replacing ? ArmadaMetrics.OutcomeRefreshed : ArmadaMetrics.OutcomeCopied, sourceFile.Length);
                        _Logging.Info(_Header + "provisioned extraction artifact file " + artifactPath);
                        continue;
                    }
                    ArtifactTreeSignature sourceSignature = ArtifactTreeSignature.Measure(sourceDir!);
                    bool populated = Directory.Exists(destDir) && Directory.EnumerateFileSystemEntries(destDir).Any();
                    if (populated)
                    {
                        ArtifactTreeSignature? recorded = ArtifactTreeSignature.ReadManifest(destDir);
                        if (recorded != null && recorded.Matches(sourceSignature))
                        {
                            _Logging.Debug(_Header + "extraction artifacts at " + destDir + " are current (" + sourceSignature.FileCount
                                + " files, " + sourceSignature.TotalBytes + " bytes); skipping re-copy (vesselRef=" + sibling.VesselRef + ", path=" + artifactPath + ")");
                            ArmadaMetrics.RecordArtifactCopy(copyElapsed.Elapsed, ArmadaMetrics.OutcomeCurrent, 0);
                            continue;
                        }

                        ArtifactTreeSignature before = ArtifactTreeSignature.Measure(destDir);
                        RefreshDirectoryAtomically(sourceDir!, destDir);
                        sourceSignature.WriteManifest(destDir);
                        _Logging.Info(_Header + "refreshed stale extraction artifacts at " + destDir + ": " + before.FileCount + " files / " + before.TotalBytes
                            + " bytes -> " + sourceSignature.FileCount + " files / " + sourceSignature.TotalBytes + " bytes"
                            + (recorded == null ? " (no manifest recorded by the previous copy)" : String.Empty)
                            + " (vesselRef=" + sibling.VesselRef + ", path=" + artifactPath + ")");
                        ArmadaMetrics.RecordArtifactCopy(copyElapsed.Elapsed, ArmadaMetrics.OutcomeRefreshed, sourceSignature.TotalBytes);
                        continue;
                    }

                    CopyDirectoryRecursive(sourceDir!, destDir);
                    sourceSignature.WriteManifest(destDir);
                    _Logging.Info(_Header + "provisioned extraction artifacts from " + sourceDir + " to " + destDir
                        + " (" + sourceSignature.FileCount + " files, " + sourceSignature.TotalBytes + " bytes)");
                    ArmadaMetrics.RecordArtifactCopy(copyElapsed.Elapsed, ArmadaMetrics.OutcomeCopied, sourceSignature.TotalBytes);
                }
                catch (Exception ex)
                {
                    ArmadaMetrics.RecordArtifactCopy(copyElapsed.Elapsed, ArmadaMetrics.OutcomeFailure, 0);
                    artifactSkips.Add(sibling.RelativePath + "/" + artifactPath + ": copy failed: " + ex.Message);
                    _Logging.Warn(_Header + "failed to copy extraction artifacts (vesselRef=" + sibling.VesselRef + ", path=" + artifactPath + "): " + ex.Message);
                }
            }
        }

        /// <summary>
        /// Replace destDir with a fresh copy of sourceDir without a reader ever seeing a partial
        /// tree: the copy is built beside the destination, the old tree is renamed out of the way,
        /// the new tree is renamed into place, and only then is the old tree deleted.
        /// </summary>
        private void RefreshDirectoryAtomically(string sourceDir, string destDir)
        {
            string parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(destDir)) ?? destDir;
            string name = Path.GetFileName(Path.TrimEndingDirectorySeparator(destDir));
            string stamp = Guid.NewGuid().ToString("N");
            string staging = Path.Combine(parent, name + ".refresh-" + stamp);
            string retired = Path.Combine(parent, name + ".stale-" + stamp);

            CopyDirectoryRecursive(sourceDir, staging);
            Directory.Move(destDir, retired);
            Directory.Move(staging, destDir);
            try { Directory.Delete(retired, true); }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "refreshed " + destDir + " but could not delete the retired copy " + retired + "; it remains on disk: " + ex.Message);
            }
        }

        /// <summary>
        /// Recursively copies all files from sourceDir into destDir, creating subdirectories as needed.
        /// </summary>
        private static void CopyDirectoryRecursive(string sourceDir, string destDir)
        {
            Directory.CreateDirectory(destDir);
            foreach (string sourceFile in Directory.GetFiles(sourceDir, "*", SearchOption.AllDirectories))
            {
                string relative = Path.GetRelativePath(sourceDir, sourceFile);
                string destFile = Path.Combine(destDir, relative);
                string? destFileDir = Path.GetDirectoryName(destFile);
                if (!String.IsNullOrEmpty(destFileDir) && !Directory.Exists(destFileDir))
                {
                    Directory.CreateDirectory(destFileDir);
                }
                File.Copy(sourceFile, destFile, overwrite: true);
            }
        }

        /// <summary>
        /// A cheap identity for an extraction-artifact tree: file count, total bytes, and the newest
        /// write time. Recorded beside a copy at copy time so a later provisioning can tell whether
        /// the source has moved since, without re-reading every file's content.
        /// </summary>
        private sealed class ArtifactTreeSignature
        {
            private const string _ManifestSuffix = ".armada-artifact-manifest";

            public long FileCount { get; set; }
            public long TotalBytes { get; set; }
            public long NewestWriteUtcTicks { get; set; }

            public static ArtifactTreeSignature Measure(string directory)
            {
                ArtifactTreeSignature signature = new ArtifactTreeSignature();
                foreach (string file in Directory.GetFiles(directory, "*", SearchOption.AllDirectories))
                {
                    FileInfo info = new FileInfo(file);
                    signature.FileCount++;
                    signature.TotalBytes += info.Length;
                    long ticks = info.LastWriteTimeUtc.Ticks;
                    if (ticks > signature.NewestWriteUtcTicks) signature.NewestWriteUtcTicks = ticks;
                }
                return signature;
            }

            public bool Matches(ArtifactTreeSignature other)
            {
                if (other == null) return false;
                return FileCount == other.FileCount
                    && TotalBytes == other.TotalBytes
                    && NewestWriteUtcTicks == other.NewestWriteUtcTicks;
            }

            public void WriteManifest(string destDir)
            {
                File.WriteAllText(ManifestPath(destDir),
                    FileCount + Environment.NewLine + TotalBytes + Environment.NewLine + NewestWriteUtcTicks + Environment.NewLine);
            }

            public static ArtifactTreeSignature? ReadManifest(string destDir)
            {
                string path = ManifestPath(destDir);
                if (!File.Exists(path)) return null;
                string[] lines = File.ReadAllLines(path);
                if (lines.Length < 3) return null;
                ArtifactTreeSignature signature = new ArtifactTreeSignature();
                if (!Int64.TryParse(lines[0], out long fileCount)) return null;
                if (!Int64.TryParse(lines[1], out long totalBytes)) return null;
                if (!Int64.TryParse(lines[2], out long newest)) return null;
                signature.FileCount = fileCount;
                signature.TotalBytes = totalBytes;
                signature.NewestWriteUtcTicks = newest;
                return signature;
            }

            // The manifest sits BESIDE the copied tree, never inside it, so a consumer that counts
            // the tree's entries measures the artifacts alone.
            private static string ManifestPath(string destDir)
            {
                string trimmed = Path.TrimEndingDirectorySeparator(destDir);
                return trimmed + _ManifestSuffix;
            }
        }

        /// <summary>
        /// Resolve and ensure the bare repository backing a sibling declaration exists locally,
        /// returning its path. Prefers a known Armada vessel referenced by ID or name; otherwise
        /// uses the declared git URL. Returns null when no source can be resolved.
        /// </summary>
        private async Task<string?> ResolveSiblingRepoPathAsync(SiblingRepo sibling, CancellationToken token)
        {
            Vessel? siblingVessel = null;
            if (!String.IsNullOrWhiteSpace(sibling.VesselRef))
            {
                try { siblingVessel = await _Database.Vessels.ReadAsync(sibling.VesselRef, token).ConfigureAwait(false); }
                catch (Exception ex)
                {
                    _Logging.Warn(_Header + "sibling vessel " + sibling.VesselRef + " could not be read by id; falling back to the declared URL (database error): " + ex.Message);
                }
                if (siblingVessel == null)
                {
                    try { siblingVessel = await _Database.Vessels.ReadByNameAsync(sibling.VesselRef, token).ConfigureAwait(false); }
                    catch (Exception ex)
                    {
                        _Logging.Warn(_Header + "sibling vessel " + sibling.VesselRef + " could not be read by name; falling back to the declared URL (database error): " + ex.Message);
                    }
                }
            }

            string? repoUrl = sibling.RepoUrl;
            string repoPath;
            if (siblingVessel != null)
            {
                repoPath = siblingVessel.LocalPath ?? Path.Combine(_Settings.ReposDirectory, siblingVessel.Name + ".git");
                if (String.IsNullOrWhiteSpace(repoUrl)) repoUrl = siblingVessel.RepoUrl;
            }
            else if (!String.IsNullOrWhiteSpace(repoUrl))
            {
                repoPath = Path.Combine(_Settings.ReposDirectory, DeriveRepoName(repoUrl) + ".git");
            }
            else
            {
                return null;
            }

            string normalizedRepoPath = Path.GetFullPath(repoPath);
            SemaphoreSlim repoLock = _RepoProvisionLocks.GetOrAdd(normalizedRepoPath, _ => new SemaphoreSlim(1, 1));
            await ArmadaMetrics.WaitForLockAsync(repoLock, ArmadaMetrics.LockSiblingProvision, token).ConfigureAwait(false);
            try
            {
                if (Directory.Exists(repoPath) && !await _Git.IsRepositoryAsync(repoPath, token).ConfigureAwait(false))
                {
                    _Logging.Warn(_Header + "removing corrupt sibling repo directory: " + repoPath);
                    await ForceRemoveDirectoryAsync(repoPath, token).ConfigureAwait(false);
                }

                if (!await _Git.IsRepositoryAsync(repoPath, token).ConfigureAwait(false))
                {
                    if (String.IsNullOrWhiteSpace(repoUrl)) return null;
                    await _Git.CloneBareAsync(repoUrl, repoPath, token).ConfigureAwait(false);
                    if (siblingVessel != null && String.IsNullOrEmpty(siblingVessel.LocalPath))
                    {
                        siblingVessel.LocalPath = repoPath;
                        try { await _Database.Vessels.UpdateAsync(siblingVessel, token).ConfigureAwait(false); }
                        catch (Exception ex) { _Logging.Warn(_Header + "could not persist LocalPath for sibling vessel " + siblingVessel.Id + ": " + ex.Message); }
                    }
                }
                else if (!String.IsNullOrWhiteSpace(repoUrl))
                {
                    try { await _Git.FetchAsync(repoPath, token).ConfigureAwait(false); }
                    catch (Exception fetchEx) { _Logging.Warn(_Header + "fetch failed for sibling repo " + repoPath + ", continuing with local state: " + fetchEx.Message); }
                }

                return repoPath;
            }
            finally
            {
                repoLock.Release();
            }
        }

        /// <summary>
        /// Tear down any sibling worktrees provisioned for a dock. Reads the parent vessel's declared
        /// siblings and removes each one at its relative path. No-op for vessels without siblings.
        /// </summary>
        /// <summary>
        /// A nested dock keeps its checkout at docks/&lt;Vessel&gt;/&lt;dock&gt;/&lt;Vessel&gt;; a flat dock from
        /// the earlier layout keeps it at docks/&lt;Vessel&gt;/&lt;dock&gt;. The last path segment tells them apart.
        /// </summary>
        private static bool IsNestedDock(Vessel vessel, string? worktreePath)
        {
            if (String.IsNullOrEmpty(worktreePath) || String.IsNullOrEmpty(vessel.Name)) return false;
            string leaf = Path.GetFileName(Path.GetFullPath(worktreePath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            return String.Equals(leaf, vessel.Name, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Remove the sibling worktrees that sit beside a stale nested checkout so the sibling
        /// repositories do not keep dangling registrations for a directory about to be deleted.
        /// </summary>
        private async Task RemoveNestedSiblingWorktreesAsync(Vessel vessel, string checkoutDir, CancellationToken token)
        {
            foreach (SiblingRepo sibling in vessel.GetSiblingRepos())
            {
                if (sibling == null || String.IsNullOrWhiteSpace(sibling.RelativePath)) continue;
                string siblingPath = Path.GetFullPath(Path.Combine(checkoutDir, sibling.RelativePath));
                if (!Directory.Exists(siblingPath)) continue;
                try
                {
                    await _Git.RemoveWorktreeAsync(siblingPath, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _Logging.Debug(_Header + "could not unregister stale sibling worktree " + siblingPath + ": " + ex.Message);
                }
            }
        }

        /// <summary>
        /// A nested dock's root (docks/&lt;Vessel&gt;/&lt;dock&gt;/) holds the checkout and its siblings. Once
        /// both are gone the root is an empty shell; remove it so the vessel's dock directory does not
        /// fill with empty folders. Only an EMPTY directory exactly two levels below the docks directory
        /// is removed, so a flat-layout dock, a populated root and the vessel directory are never touched.
        /// </summary>
        private void TryRemoveEmptyDockRoot(string? worktreePath)
        {
            if (String.IsNullOrEmpty(worktreePath)) return;
            try
            {
                string? root = Path.GetDirectoryName(Path.GetFullPath(worktreePath));
                if (root == null || !Directory.Exists(root)) return;
                string relative = Path.GetRelativePath(Path.GetFullPath(_Settings.DocksDirectory), root);
                if (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative)) return;
                string[] segments = relative.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);
                if (segments.Length != 2) return;
                if (Directory.EnumerateFileSystemEntries(root).Any()) return;
                Directory.Delete(root);
                _Logging.Debug(_Header + "removed empty dock root " + root);
            }
            catch (Exception ex)
            {
                _Logging.Debug(_Header + "could not remove dock root for " + worktreePath + ": " + ex.Message);
            }
        }

        /// <summary>
        /// Release this dock's leases on its sibling checkouts without removing them, for a dock
        /// whose path now belongs to another active dock.
        /// </summary>
        private async Task ReleaseSiblingLeasesForDockAsync(Dock dock, CancellationToken token)
        {
            if (dock == null || String.IsNullOrEmpty(dock.WorktreePath)) return;

            Vessel? vessel = null;
            try
            {
                vessel = !String.IsNullOrEmpty(dock.TenantId)
                    ? await _Database.Vessels.ReadAsync(dock.TenantId, dock.VesselId, token).ConfigureAwait(false)
                    : await _Database.Vessels.ReadAsync(dock.VesselId, token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not read vessel " + dock.VesselId + " to release sibling leases: " + ex.Message);
            }
            if (vessel == null) return;

            foreach (SiblingRepo sibling in vessel.GetSiblingRepos())
            {
                if (sibling == null || String.IsNullOrWhiteSpace(sibling.RelativePath)) continue;
                string siblingWorktreePath = Path.GetFullPath(Path.Combine(dock.WorktreePath, sibling.RelativePath));
                try
                {
                    await _Leases.ReleaseAsync(dock.Id, vessel.Id, siblingWorktreePath, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _Logging.Warn(_Header + "could not release sibling lease " + siblingWorktreePath + " for dock " + dock.Id + ": " + ex.Message);
                }
            }
        }

        private async Task RemoveSiblingReposForDockAsync(Dock dock, CancellationToken token)
        {
            if (dock == null || String.IsNullOrEmpty(dock.WorktreePath)) return;

            Vessel? vessel = null;
            try
            {
                vessel = !String.IsNullOrEmpty(dock.TenantId)
                    ? await _Database.Vessels.ReadAsync(dock.TenantId, dock.VesselId, token).ConfigureAwait(false)
                    : await _Database.Vessels.ReadAsync(dock.VesselId, token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not read vessel " + dock.VesselId + " for sibling cleanup: " + ex.Message);
            }
            if (vessel == null) return;

            List<SiblingRepo> siblings = vessel.GetSiblingRepos();
            if (siblings.Count == 0) return;

            // Sibling worktrees are SHARED by every concurrent dock on the vessel (they resolve to
            // one path such as docks/<Vessel>/<Sibling>, one level above each dock worktree).
            // Tearing them down on one dock's teardown while another dock's captain is still reading
            // them erases that captain's cross-repo source view. Belt-and-braces: skip removal when
            // any other dock row is still active, and the per-target lease then decides atomically.
            // A nested dock's siblings are its own; only a flat-layout dock shares them.
            bool sharedLayout = !IsNestedDock(vessel, dock.WorktreePath);
            try
            {
                List<Dock> vesselDocks = await _Database.Docks.EnumerateByVesselAsync(vessel.Id, token).ConfigureAwait(false);
                foreach (Dock otherDock in vesselDocks)
                {
                    if (otherDock == null) continue;
                    if (String.Equals(otherDock.Id, dock.Id, StringComparison.Ordinal)) continue;
                    if (sharedLayout && otherDock.Active)
                    {
                        _Logging.Info(_Header + "keeping shared sibling worktrees for vessel " + vessel.Id
                            + ": dock " + otherDock.Id + " is still active");
                        return;
                    }
                }
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not reference-count docks for sibling cleanup on vessel " + vessel.Id + ": " + ex.Message);
            }

            foreach (SiblingRepo sibling in siblings)
            {
                if (sibling == null || String.IsNullOrWhiteSpace(sibling.RelativePath)) continue;

                string siblingWorktreePath = Path.GetFullPath(Path.Combine(dock.WorktreePath, sibling.RelativePath));
                if (!Directory.Exists(siblingWorktreePath)) continue;

                try
                {
                    // The lease serializes this removal against a concurrent provisioning
                    // acquire on the same sibling target: the dock's own lease is released and
                    // the sibling is removed only when no other dock holds a lease.
                    bool removed = await _Leases.RemoveIfUnleasedAsync(
                        dock.Id,
                        vessel.Id,
                        siblingWorktreePath,
                        async (ct) =>
                        {
                            try
                            {
                                await _Git.RemoveWorktreeAsync(siblingWorktreePath, ct).ConfigureAwait(false);
                            }
                            catch (Exception ex)
                            {
                                _Logging.Warn(_Header + "error removing sibling worktree for dock " + dock.Id + ": " + ex.Message);
                            }
                            await ForceRemoveDirectoryAsync(siblingWorktreePath, ct).ConfigureAwait(false);
                        },
                        token).ConfigureAwait(false);

                    if (removed)
                    {
                        _Logging.Info(_Header + "removed sibling worktree for dock " + dock.Id + " at " + siblingWorktreePath);
                    }
                }
                catch (Exception ex)
                {
                    _Logging.Warn(_Header + "error in lease-guarded sibling removal for dock " + dock.Id + ": " + ex.Message);
                }
            }
        }

        /// <summary>
        /// Take a reference-counted lease on a shared sibling worktree so another dock's reclaim
        /// never removes it while this dock still needs it. Lease failures are warnings only; a
        /// provisioning dock must not fail because lease bookkeeping hiccuped.
        /// </summary>
        private async Task TakeSiblingLeaseAsync(string dockId, string vesselId, string siblingWorktreePath, CancellationToken token)
        {
            try
            {
                await _Leases.TryAcquireAsync(dockId, vesselId, siblingWorktreePath, token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not lease shared sibling " + siblingWorktreePath + " for dock " + dockId + ": " + ex.Message);
            }
        }

        /// <summary>
        /// Derive a stable repository directory name from a git URL by taking its last path segment
        /// and stripping a trailing ".git" suffix.
        /// </summary>
        private static string DeriveRepoName(string repoUrl)
        {
            string trimmed = repoUrl.Trim().TrimEnd('/');
            int lastSlash = trimmed.LastIndexOfAny(new[] { '/', ':' });
            string name = lastSlash >= 0 ? trimmed.Substring(lastSlash + 1) : trimmed;
            if (name.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
                name = name.Substring(0, name.Length - 4);
            return String.IsNullOrWhiteSpace(name) ? "sibling" : name;
        }

        /// <summary>
        /// Forcefully remove a directory with retry logic to handle locked files.
        /// On Windows, file handles from recently-exited processes can linger and
        /// cause Directory.Delete to fail. This method retries with increasing delays
        /// to give the OS time to release handles.
        /// </summary>
        /// <summary>
        /// Seed an empty bare repo with an initial commit containing a README.md.
        /// Uses a temporary clone to create the commit, then pushes to both the bare repo and the remote.
        /// </summary>
        private async Task SeedEmptyRepoAsync(Vessel vessel, string repoPath, CancellationToken token)
        {
            string tempPath = Path.Combine(Path.GetTempPath(), "armada_init_" + Guid.NewGuid().ToString("N"));
            try
            {
                // Use git init (not clone) because cloning an empty repo creates a broken state.
                Directory.CreateDirectory(tempPath);
                await RunGitInDirAsync(tempPath, token, "init").ConfigureAwait(false);
                await RunGitInDirAsync(tempPath, token, "checkout", "-b", vessel.DefaultBranch).ConfigureAwait(false);

                // Create README.md
                string readmePath = Path.Combine(tempPath, "README.md");
                await File.WriteAllTextAsync(readmePath, "# " + vessel.Name + "\n", token).ConfigureAwait(false);

                // Commit
                await RunGitInDirAsync(tempPath, token, "add", "README.md").ConfigureAwait(false);
                await RunGitInDirAsync(tempPath, token, "commit", "-m", "Initial commit").ConfigureAwait(false);

                // Push to the remote
                if (!String.IsNullOrEmpty(vessel.RepoUrl))
                {
                    await RunGitInDirAsync(tempPath, token, "remote", "add", "origin", vessel.RepoUrl).ConfigureAwait(false);
                    await RunGitInDirAsync(tempPath, token, "push", "-u", "origin", vessel.DefaultBranch).ConfigureAwait(false);
                    _Logging.Info(_Header + "pushed initial commit to remote for " + vessel.Name);
                }

                // Delete the stale bare repo (if it exists) and re-clone fresh
                if (Directory.Exists(repoPath))
                {
                    await ForceRemoveDirectoryAsync(repoPath, token).ConfigureAwait(false);
                }
                await _Git.CloneBareAsync(vessel.RepoUrl ?? tempPath, repoPath, token).ConfigureAwait(false);

                _Logging.Info(_Header + "seeded empty repo for " + vessel.Name + " with initial commit");
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "failed to seed empty repo for " + vessel.Name + ": " + ex.Message);
                // Clean up any debris
                try { if (Directory.Exists(repoPath)) await ForceRemoveDirectoryAsync(repoPath, token).ConfigureAwait(false); }
                catch (Exception cleanupEx)
                {
                    _Logging.Warn(_Header + "could not remove the partial repository " + repoPath + " after the failed seed; the next provisioning may find debris: " + cleanupEx.Message);
                }
                throw new InvalidOperationException("Repository " + vessel.Name + " is empty and could not be initialized: " + ex.Message);
            }
            finally
            {
                try { if (Directory.Exists(tempPath)) Directory.Delete(tempPath, true); }
                catch (Exception tempEx)
                {
                    _Logging.Warn(_Header + "could not delete the seed staging directory " + tempPath + "; it remains on disk: " + tempEx.Message);
                }
            }
        }

        /// <summary>
        /// Run a git command in a specific directory. The push to the remote is network git, so every command
        /// shares the admiral's git timeout, and none can wait on a credential prompt.
        /// </summary>
        private async Task RunGitInDirAsync(string workDir, CancellationToken token, params string[] arguments)
        {
            TimeSpan timeout = GitProcessTimeouts.Resolve();
            BoundedProcessRequest request = new BoundedProcessRequest(GitProcessStartInfo.Create(workDir, arguments), timeout)
            {
                OutputLimitBytes = 1024 * 1024
            };
            string commandText = "git " + String.Join(" ", arguments);
            BoundedProcessResult result = await BoundedProcessRunner.RunAsync(request, token).ConfigureAwait(false);
            if (result.KillError != null)
                _Logging.Warn(_Header + "could not kill " + commandText + "; it may still be running: " + result.KillError);
            if (result.Cancelled)
            {
                token.ThrowIfCancellationRequested();
                throw new OperationCanceledException(token);
            }
            if (result.TimedOut)
                throw new TimeoutException(commandText + " timed out after " + timeout.TotalSeconds.ToString("F0") + " seconds");
            if (result.ExitCode != 0)
                throw new InvalidOperationException(commandText + " failed (exit " + (result.ExitCode ?? -1) + "): " + result.StandardError.Trim());
        }

        private async Task SeedDockMcpConfigAsync(Vessel vessel, string worktreePath, string? missionId, CancellationToken token)
        {
            if (String.IsNullOrWhiteSpace(worktreePath) || !Directory.Exists(worktreePath)) return;

            // The endpoint refuses a request without credentials. Each file references the launch
            // credential the captain process carries in its environment, in that client's own
            // expansion syntax, so no credential value is ever written into a dock.
            string mcpUrl = "http://localhost:" + _Settings.McpPort + "/mcp";
            string projectConfig = "{\n" +
                "  \"mcpServers\": {\n" +
                "    \"armada\": {\n" +
                "      \"type\": \"http\",\n" +
                "      \"url\": \"" + mcpUrl + "\",\n" +
                "      \"headers\": { \"Authorization\": \"" + ArmadaMcpConfigBuilder.AuthorizationForDollarBraceExpansion + "\" }\n" +
                "    }\n" +
                "  }\n" +
                "}\n";

            string cursorConfig = "{\n" +
                "  \"mcpServers\": {\n" +
                "    \"armada\": {\n" +
                "      \"url\": \"" + mcpUrl + "\",\n" +
                "      \"headers\": { \"Authorization\": \"" + ArmadaMcpConfigBuilder.AuthorizationForCursorExpansion + "\" }\n" +
                "    }\n" +
                "  }\n" +
                "}\n";

            string codexConfig = "[mcp_servers.armada]\n" +
                "url = \"" + mcpUrl + "\"\n" +
                "bearer_token_env_var = \"" + McpLaunchCredential.EnvironmentVariable + "\"\n";

            string geminiConfig = "{\n" +
                "  \"mcpServers\": {\n" +
                "    \"armada\": {\n" +
                "      \"httpUrl\": \"" + mcpUrl + "\",\n" +
                "      \"headers\": { \"Authorization\": \"" + ArmadaMcpConfigBuilder.AuthorizationForDollarBraceExpansion + "\" }\n" +
                "    }\n" +
                "  }\n" +
                "}\n";

            try
            {
                // Runtime MCP delivery is all-or-nothing. When enabled, every supported captain
                // receives the same local Armada endpoint. The launch path also injects scoped
                // runtime configuration because strict clients can ignore a dock file by itself.
                //
                // The OpenCode permission document below is NOT MCP and is always written: it grants
                // reads outside the dock, which captains need for playbooks, sibling repositories,
                // and shared memory.
                if (_Settings.SeedDockRuntimeMcpConfig)
                {
                    string projectMcpPath = Path.Combine(worktreePath, ".mcp.json");
                    if (!File.Exists(projectMcpPath))
                    {
                        await File.WriteAllTextAsync(projectMcpPath, projectConfig, token).ConfigureAwait(false);
                    }

                    string cursorDir = Path.Combine(worktreePath, ".cursor");
                    Directory.CreateDirectory(cursorDir);
                    string cursorMcpPath = Path.Combine(cursorDir, "mcp.json");
                    if (!File.Exists(cursorMcpPath))
                    {
                        await File.WriteAllTextAsync(cursorMcpPath, cursorConfig, token).ConfigureAwait(false);
                    }

                    string codexDir = Path.Combine(worktreePath, ".codex");
                    Directory.CreateDirectory(codexDir);
                    string codexMcpPath = Path.Combine(codexDir, "config.toml");
                    if (!File.Exists(codexMcpPath))
                    {
                        await File.WriteAllTextAsync(codexMcpPath, codexConfig, token).ConfigureAwait(false);
                    }

                    string geminiDir = Path.Combine(worktreePath, ".gemini");
                    Directory.CreateDirectory(geminiDir);
                    string geminiMcpPath = Path.Combine(geminiDir, "settings.json");
                    if (!File.Exists(geminiMcpPath))
                    {
                        await File.WriteAllTextAsync(geminiMcpPath, geminiConfig, token).ConfigureAwait(false);
                    }

                }

                // Seed the OpenCode reasonable-trust permission document so OpenCode captains
                // are not auto-rejected on external_directory access. Written for every dock
                // (like the per-runtime MCP configs above): runtimes other than OpenCode ignore
                // opencode.json, so this is inert for them. No-clobber: a pre-existing
                // opencode.json (operator- or captain-authored) is never overwritten.
                List<string> openCodeRoots = BuildOpenCodeGrantedRoots(vessel, worktreePath, missionId);
                string openCodeConfig = OpenCodePermissionConfigBuilder.Build(
                    openCodeRoots,
                    _Settings.SeedDockRuntimeMcpConfig ? _Settings.McpPort : null);
                string openCodePath = Path.Combine(worktreePath, "opencode.json");
                if (!File.Exists(openCodePath))
                {
                    await File.WriteAllTextAsync(openCodePath, openCodeConfig, token).ConfigureAwait(false);
                }

                string? excludePath = GitInfoExclude.ResolvePath(worktreePath);
                if (!String.IsNullOrWhiteSpace(excludePath))
                {
                    if (_Settings.SeedDockRuntimeMcpConfig)
                    {
                        await GitInfoExclude.EnsureEntryAsync(excludePath, ".mcp.json", token).ConfigureAwait(false);
                        await GitInfoExclude.EnsureEntryAsync(excludePath, ".cursor/mcp.json", token).ConfigureAwait(false);
                        await GitInfoExclude.EnsureEntryAsync(excludePath, ".codex/config.toml", token).ConfigureAwait(false);
                        await GitInfoExclude.EnsureEntryAsync(excludePath, ".gemini/settings.json", token).ConfigureAwait(false);
                    }

                    await GitInfoExclude.EnsureEntryAsync(excludePath, "opencode.json", token).ConfigureAwait(false);

                    // Armada stages briefing files, instructions and playbooks into the dock before the captain
                    // starts. Excluding them here, before any of them is written, keeps a repository tool that
                    // lists or hashes untracked files from reading them as repository content.
                    foreach (string stagedPath in GitInfoExclude.ArmadaStagedDockPaths)
                        await GitInfoExclude.EnsureEntryAsync(excludePath, stagedPath, token).ConfigureAwait(false);
                    foreach (string rootInstructionFile in GitInfoExclude.ArmadaRootInstructionFiles)
                        await GitInfoExclude.EnsureEntryAsync(excludePath, rootInstructionFile, token).ConfigureAwait(false);

                    // Glob and grep tools that read git's exclude file would then hide those staged folders from the
                    // captain, so the dock also gets a search-tool ignore file that lists them again.
                    if (!await DockSearchIgnoreFile.EnsureAsync(worktreePath, excludePath, token).ConfigureAwait(false))
                        _Logging.Info(_Header + "dock checkout already holds " + DockSearchIgnoreFile.FileName
                            + "; left unchanged, so search tools may not list the staged briefing files in " + worktreePath);
                }
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not seed dock MCP config for " + worktreePath + ": " + ex.Message);
            }
        }

        /// <summary>
        /// Derive the reasonable-trust directory roots granted to an OpenCode captain in this dock,
        /// all from settings/vessel state (never hardcoded). The roots are, in order:
        /// the dock worktree (the OpenCode project root, which also covers the in-dock _briefing/
        /// context pack and .armada/playbooks/ materializations); each declared sibling vessel
        /// repository checkout (so cross-repo csproj build probes resolve); and the Admiral-staged
        /// playbooks directory for this mission (outside the dock). Whitespace/blanket roots are
        /// dropped downstream by <see cref="OpenCodePermissionConfigBuilder"/>, so a single-repo
        /// vessel with no mission id simply yields the worktree root.
        /// </summary>
        private List<string> BuildOpenCodeGrantedRoots(Vessel vessel, string worktreePath, string? missionId)
        {
            List<string> roots = new List<string>();

            if (!String.IsNullOrWhiteSpace(worktreePath))
            {
                roots.Add(Path.GetFullPath(worktreePath));
            }

            if (vessel != null)
            {
                foreach (SiblingRepo sibling in vessel.GetSiblingRepos())
                {
                    if (sibling == null || String.IsNullOrWhiteSpace(sibling.RelativePath)) continue;
                    roots.Add(Path.GetFullPath(Path.Combine(worktreePath, sibling.RelativePath)));
                }
            }

            if (!String.IsNullOrWhiteSpace(missionId) && !String.IsNullOrWhiteSpace(_Settings.LogDirectory))
            {
                roots.Add(Path.GetFullPath(Path.Combine(_Settings.LogDirectory, "playbooks", missionId)));
            }

            return roots;
        }

        // Shared awk entropy gate for the CORE_RULE_5_base64_chunk hook pattern. grep cannot
        // express entropy, so the hook extracts every quoted base64-alphabet run from the added
        // text with sed -E, then feeds each run here. The gate mirrors
        // ConventionChecker.LooksLikeBase64Secret: trailing '=' padding is stripped before measuring,
        // hex-alphabet runs never block, and a run blocks only when its case balance and class
        // fractions (structural branch) or its Shannon entropy (entropy branch) indicate genuine
        // secret material. exit 0 = high entropy.
        private const string _HookBase64EntropyGate =
            "is_high_entropy_b64() {\n" +
            "  printf '%s' \"$1\" | awk '{\n" +
            "    sub(/=+$/, \"\")\n" +
            "    n = length($0)\n" +
            "    if (n < 2) exit 1\n" +
            "    U = 0; L = 0; D = 0; hex = 1\n" +
            "    split(\"\", c)\n" +
            "    for (i = 1; i <= n; i++) {\n" +
            "      ch = substr($0, i, 1)\n" +
            "      if (ch ~ /[A-Z]/) U++\n" +
            "      if (ch ~ /[a-z]/) L++\n" +
            "      if (ch ~ /[0-9+\\/]/) D++\n" +
            "      if (ch !~ /[0-9a-fA-F]/) hex = 0\n" +
            "      c[ch]++\n" +
            "    }\n" +
            "    if (hex) exit 1\n" +
            "    bal = (U > L ? U - L : L - U) / n\n" +
            "    h = 0\n" +
            "    for (k in c) { p = c[k] / n; h -= p * log(p) / log(2) }\n" +
            "    if ((bal <= 0.40 && U / n >= 0.15 && L / n >= 0.15 && D / n >= 0.05) || (h >= 4.6 && bal <= 0.62)) exit 0\n" +
            "    exit 1\n" +
            "  }'\n" +
            "}\n" +
            "extract_b64_chunks() {\n" +
            "  printf '%s' \"$1\" | sed -E 's/" + ConventionChecker.Base64ChunkPatternString + "/\\n&\\n/g' | grep -E '^" + ConventionChecker.Base64ChunkPatternString + "$' | sed 's/^\"//;s/\"$//'\n" +
            "}\n" +
            "block_if_high_entropy_b64() {\n" +
            "  _cands=$(extract_b64_chunks \"$1\")\n" +
            "  for c in $_cands; do\n" +
            "    if is_high_entropy_b64 \"$c\"; then\n" +
            "      echo \"$2\" >&2\n" +
            "      exit 1\n" +
            "    fi\n" +
            "  done\n" +
            "}\n" +
            "b64chunk_pat='" + ConventionChecker.Base64ChunkPatternString + "'\n";

        // A secret pattern that carries ConventionChecker.CaseInsensitivePrefix is matched without case, as
        // the server gate matches it: POSIX grep has no inline option, so the prefix becomes grep -i.
        private const string _HookCaseRule =
            "_gi=''\n" +
            "case \"$pat\" in '" + ConventionChecker.CaseInsensitivePrefix + "'*) pat=${pat#'" + ConventionChecker.CaseInsensitivePrefix + "'}; _gi=i ;; esac\n";

        // Added lines of a diff: every '+' line inside a hunk. A file header runs from its "diff "
        // line to its first "@@", so a header "+++ b/..." is skipped while an added line whose
        // content starts with "++" is kept.
        private const string _HookAddedLines = "awk '/^diff /{h=1;next} /^@@/{h=0;next} !h && /^[+]/'";

        // LF-only hook scripts so Git for Windows sh.exe can execute them without CRLF errors.
        // Protected paths are read from .armada/boundary.json via extract_section (globs need no
        // unescaping). Secret and private-id patterns are read from the sibling .armada/boundary.patterns
        // file which stores raw (un-JSON-escaped) regex strings so grep -qE receives correct metacharacters.
        // Both files fall back to hard-coded built-in defaults when absent.
        // Changed names are read with -z and turned into lines, so a name Git would C-quote
        // (non-ASCII, a double quote, a backslash) reaches the protected-path match as its real
        // text. A name that itself holds a newline is still split across two lines.
        // Secret bytes and private identifier values are never printed.
        private const string _PreCommitHook =
            "#!/bin/sh\n" +
            "# Armada boundary pre-commit hook -- do not edit; regenerated on dock provision\n" +
            _HookBase64EntropyGate +
            "cfg=\".armada/boundary.json\"\n" +
            "pat_cfg=\".armada/boundary.patterns\"\n" +
            "extract_section() {\n" +
            "  sec=\"$1\"; found=0\n" +
            "  while IFS= read -r ln; do\n" +
            "    if [ $found -eq 0 ]; then\n" +
            "      case \"$ln\" in *\"\\\"$sec\\\"\"*) found=1 ;; esac; continue\n" +
            "    fi\n" +
            "    case \"$ln\" in *']'*) return ;; esac\n" +
            "    val=$(printf '%s' \"$ln\" | sed 's/^[[:space:]]*\"//;s/\"[[:space:]]*,\\{0,1\\}[[:space:]]*$//')\n" +
            "    [ -n \"$val\" ] && printf '%s\\n' \"$val\"\n" +
            "  done < \"$cfg\"\n" +
            "}\n" +
            "matches_pattern() {\n" +
            "  _mp=\"$1\"; _pat=\"$2\"\n" +
            "  [ -z \"$_mp\" ] || [ -z \"$_pat\" ] && return 1\n" +
            "  case \"$_pat\" in\n" +
            "    \"**/\"*)\n" +
            "      _suf=\"${_pat#**/}\"\n" +
            "      case \"$_suf\" in\n" +
            "        \"**/\"*)\n" +
            "          _suf2=\"${_suf#**/}\"; _pre2=\"${_suf2%/**}\"\n" +
            "          case \"$_mp\" in \"$_pre2\"|\"$_pre2/\"*|*\"/$_pre2\"|*\"/$_pre2/\"*) return 0 ;; esac ;;\n" +
            "        *\"/**\")\n" +
            "          _pre2=\"${_suf%/**}\"\n" +
            "          case \"$_mp\" in \"$_pre2\"|\"$_pre2/\"*|*\"/$_pre2\"|*\"/$_pre2/\"*) return 0 ;; esac ;;\n" +
            "        *) case \"$_mp\" in \"$_suf\"|*\"/$_suf\") return 0 ;; esac ;;\n" +
            "      esac ;;\n" +
            "    *\"/**\")\n" +
            "      _pre=\"${_pat%/**}\"\n" +
            "      case \"$_mp\" in \"$_pre\"|\"$_pre/\"*) return 0 ;; esac ;;\n" +
            "    *) case \"$_mp\" in $_pat) return 0 ;; esac ;;\n" +
            "  esac\n" +
            "  return 1\n" +
            "}\n" +
            "if [ -f \"$cfg\" ]; then\n" +
            "  protected=$(extract_section protectedPaths)\n" +
            "else\n" +
            "  protected='**/CLAUDE.md\n**/CODEX.md\n**/AGENTS.override.md\n**/CURSOR.md\n**/AGENTS.md\n.armada/instructions/**\n_briefing/**\n**/_briefing/**'\n" +
            "fi\n" +
            "if [ -f \"$pat_cfg\" ]; then\n" +
            "  secrets=''\n" +
            "  privids=''\n" +
            "  _mode=''\n" +
            "  while IFS= read -r _ln; do\n" +
            "    case \"$_ln\" in\n" +
            "      '# secretPatterns') _mode=s ;;\n" +
            "      '# privateIdentifiers') _mode=p ;;\n" +
            "      *) [ -z \"$_ln\" ] && continue\n" +
            "         if [ \"$_mode\" = \"s\" ]; then\n" +
            "           if [ -z \"$secrets\" ]; then secrets=\"$_ln\"\n" +
            "           else secrets=\"$secrets\n$_ln\"; fi\n" +
            "         elif [ \"$_mode\" = \"p\" ]; then\n" +
            "           if [ -z \"$privids\" ]; then privids=\"$_ln\"\n" +
            "           else privids=\"$privids\n$_ln\"; fi\n" +
            "         fi ;;\n" +
            "    esac\n" +
            "  done < \"$pat_cfg\"\n" +
            "else\n" +
            "  secrets='-----BEGIN.*PRIVATE KEY-----'\n" +
            "  privids=''\n" +
            "fi\n" +
            "staged_files=$(git diff --cached --name-only -z 2>/dev/null | tr '\\0' '\\n')\n" +
            "if [ -n \"$staged_files\" ] && [ -n \"$protected\" ]; then\n" +
            "  while IFS= read -r f; do\n" +
            "    [ -z \"$f\" ] && continue\n" +
            "    while IFS= read -r pat; do\n" +
            "      [ -z \"$pat\" ] && continue\n" +
            "      if matches_pattern \"$f\" \"$pat\"; then\n" +
            "        echo \"BLOCKED: commit modifies protected path '$f'. Use a [CLAUDE.MD-PROPOSAL] block to propose changes.\" >&2\n" +
            "        exit 1\n" +
            "      fi\n" +
            "    done <<PATS\n" +
            "$protected\n" +
            "PATS\n" +
            "  done <<FILES\n" +
            "$staged_files\n" +
            "FILES\n" +
            "fi\n" +
            "if [ -n \"$secrets\" ]; then\n" +
            "  added=$(git diff --cached 2>/dev/null | " + _HookAddedLines + ")\n" +
            "  if [ -n \"$added\" ]; then\n" +
            "    while IFS= read -r pat; do\n" +
            "      [ -z \"$pat\" ] && continue\n" +
            _HookCaseRule +
            "      if [ \"$pat\" = \"$b64chunk_pat\" ]; then\n" +
            "        block_if_high_entropy_b64 \"$added\" \"BLOCKED: staged changes contain secret material. Remove the sensitive content before committing.\"\n" +
            "      elif printf '%s' \"$added\" | grep -q${_gi}E -- \"$pat\" 2>/dev/null; then\n" +
            "        echo \"BLOCKED: staged changes contain secret material. Remove the sensitive content before committing.\" >&2\n" +
            "        exit 1\n" +
            "      fi\n" +
            "    done <<SPATS\n" +
            "$secrets\n" +
            "SPATS\n" +
            "  fi\n" +
            "fi\n" +
            "if [ -n \"$privids\" ]; then\n" +
            "  added=$(git diff --cached 2>/dev/null | " + _HookAddedLines + ")\n" +
            "  if [ -n \"$added\" ]; then\n" +
            "    while IFS= read -r pat; do\n" +
            "      [ -z \"$pat\" ] && continue\n" +
            "      if printf '%s' \"$added\" | grep -qE -- \"$pat\" 2>/dev/null; then\n" +
            "        echo \"BLOCKED: staged changes contain a private identifier. Remove the identifier before committing to this public repository.\" >&2\n" +
            "        exit 1\n" +
            "      fi\n" +
            "    done <<IPATS\n" +
            "$privids\n" +
            "IPATS\n" +
            "  fi\n" +
            "fi\n" +
            "exit 0\n";

        private const string _PrePushHook =
            "#!/bin/sh\n" +
            "# Armada boundary pre-push hook -- do not edit; regenerated on dock provision\n" +
            _HookBase64EntropyGate +
            "cfg=\".armada/boundary.json\"\n" +
            "pat_cfg=\".armada/boundary.patterns\"\n" +
            "extract_section() {\n" +
            "  sec=\"$1\"; found=0\n" +
            "  while IFS= read -r ln; do\n" +
            "    if [ $found -eq 0 ]; then\n" +
            "      case \"$ln\" in *\"\\\"$sec\\\"\"*) found=1 ;; esac; continue\n" +
            "    fi\n" +
            "    case \"$ln\" in *']'*) return ;; esac\n" +
            "    val=$(printf '%s' \"$ln\" | sed 's/^[[:space:]]*\"//;s/\"[[:space:]]*,\\{0,1\\}[[:space:]]*$//')\n" +
            "    [ -n \"$val\" ] && printf '%s\\n' \"$val\"\n" +
            "  done < \"$cfg\"\n" +
            "}\n" +
            "matches_pattern() {\n" +
            "  _mp=\"$1\"; _pat=\"$2\"\n" +
            "  [ -z \"$_mp\" ] || [ -z \"$_pat\" ] && return 1\n" +
            "  case \"$_pat\" in\n" +
            "    \"**/\"*)\n" +
            "      _suf=\"${_pat#**/}\"\n" +
            "      case \"$_suf\" in\n" +
            "        \"**/\"*)\n" +
            "          _suf2=\"${_suf#**/}\"; _pre2=\"${_suf2%/**}\"\n" +
            "          case \"$_mp\" in \"$_pre2\"|\"$_pre2/\"*|*\"/$_pre2\"|*\"/$_pre2/\"*) return 0 ;; esac ;;\n" +
            "        *\"/**\")\n" +
            "          _pre2=\"${_suf%/**}\"\n" +
            "          case \"$_mp\" in \"$_pre2\"|\"$_pre2/\"*|*\"/$_pre2\"|*\"/$_pre2/\"*) return 0 ;; esac ;;\n" +
            "        *) case \"$_mp\" in \"$_suf\"|*\"/$_suf\") return 0 ;; esac ;;\n" +
            "      esac ;;\n" +
            "    *\"/**\")\n" +
            "      _pre=\"${_pat%/**}\"\n" +
            "      case \"$_mp\" in \"$_pre\"|\"$_pre/\"*) return 0 ;; esac ;;\n" +
            "    *) case \"$_mp\" in $_pat) return 0 ;; esac ;;\n" +
            "  esac\n" +
            "  return 1\n" +
            "}\n" +
            "if [ -f \"$cfg\" ]; then\n" +
            "  protected=$(extract_section protectedPaths)\n" +
            "else\n" +
            "  protected='**/CLAUDE.md\n**/CODEX.md\n**/AGENTS.override.md\n**/CURSOR.md\n**/AGENTS.md\n.armada/instructions/**\n_briefing/**\n**/_briefing/**'\n" +
            "fi\n" +
            "if [ -f \"$pat_cfg\" ]; then\n" +
            "  secrets=''\n" +
            "  privids=''\n" +
            "  _mode=''\n" +
            "  while IFS= read -r _ln; do\n" +
            "    case \"$_ln\" in\n" +
            "      '# secretPatterns') _mode=s ;;\n" +
            "      '# privateIdentifiers') _mode=p ;;\n" +
            "      *) [ -z \"$_ln\" ] && continue\n" +
            "         if [ \"$_mode\" = \"s\" ]; then\n" +
            "           if [ -z \"$secrets\" ]; then secrets=\"$_ln\"\n" +
            "           else secrets=\"$secrets\n$_ln\"; fi\n" +
            "         elif [ \"$_mode\" = \"p\" ]; then\n" +
            "           if [ -z \"$privids\" ]; then privids=\"$_ln\"\n" +
            "           else privids=\"$privids\n$_ln\"; fi\n" +
            "         fi ;;\n" +
            "    esac\n" +
            "  done < \"$pat_cfg\"\n" +
            "else\n" +
            "  secrets='-----BEGIN.*PRIVATE KEY-----'\n" +
            "  privids=''\n" +
            "fi\n" +
            "while IFS=' ' read -r local_ref local_sha remote_ref remote_sha; do\n" +
            "  [ \"$local_sha\" = \"0000000000000000000000000000000000000000\" ] && continue\n" +
            "  if [ \"$remote_sha\" = \"0000000000000000000000000000000000000000\" ]; then\n" +
            "    push_files=$(git diff-tree --no-commit-id --name-only -r -z \"$local_sha\" 2>/dev/null | tr '\\0' '\\n')\n" +
            "    push_diff=$(git show --format= --no-ext-diff \"$local_sha\" 2>/dev/null)\n" +
            "  else\n" +
            "    push_files=$(git diff --name-only -z \"${remote_sha}..${local_sha}\" 2>/dev/null | tr '\\0' '\\n')\n" +
            "    push_diff=$(git diff \"${remote_sha}..${local_sha}\" 2>/dev/null)\n" +
            "  fi\n" +
            "  if [ -n \"$push_files\" ] && [ -n \"$protected\" ]; then\n" +
            "    while IFS= read -r f; do\n" +
            "      [ -z \"$f\" ] && continue\n" +
            "      while IFS= read -r pat; do\n" +
            "        [ -z \"$pat\" ] && continue\n" +
            "        if matches_pattern \"$f\" \"$pat\"; then\n" +
            "          echo \"BLOCKED: push modifies protected path '$f'. Use a [CLAUDE.MD-PROPOSAL] block to propose changes.\" >&2\n" +
            "          exit 1\n" +
            "        fi\n" +
            "      done <<PPATS\n" +
            "$protected\n" +
            "PPATS\n" +
            "    done <<PFILES\n" +
            "$push_files\n" +
            "PFILES\n" +
            "  fi\n" +
            "  if [ -n \"$secrets\" ] && [ -n \"$push_diff\" ]; then\n" +
            "    added=$(printf '%s' \"$push_diff\" | " + _HookAddedLines + ")\n" +
            "    if [ -n \"$added\" ]; then\n" +
            "      while IFS= read -r pat; do\n" +
            "        [ -z \"$pat\" ] && continue\n" +
            _HookCaseRule +
            "        if [ \"$pat\" = \"$b64chunk_pat\" ]; then\n" +
            "          block_if_high_entropy_b64 \"$added\" \"BLOCKED: pushed commits contain secret material. Rewrite history to remove the sensitive content.\"\n" +
            "        elif printf '%s' \"$added\" | grep -q${_gi}E -- \"$pat\" 2>/dev/null; then\n" +
            "          echo \"BLOCKED: pushed commits contain secret material. Rewrite history to remove the sensitive content.\" >&2\n" +
            "          exit 1\n" +
            "        fi\n" +
            "      done <<PSPATS\n" +
            "$secrets\n" +
            "PSPATS\n" +
            "    fi\n" +
            "  fi\n" +
            "  if [ -n \"$privids\" ] && [ -n \"$push_diff\" ]; then\n" +
            "    added=$(printf '%s' \"$push_diff\" | " + _HookAddedLines + ")\n" +
            "    if [ -n \"$added\" ]; then\n" +
            "      while IFS= read -r pat; do\n" +
            "        [ -z \"$pat\" ] && continue\n" +
            "        if printf '%s' \"$added\" | grep -qE -- \"$pat\" 2>/dev/null; then\n" +
            "          echo \"BLOCKED: pushed commits contain a private identifier. Rewrite history to remove the identifier from this public repository.\" >&2\n" +
            "          exit 1\n" +
            "        fi\n" +
            "      done <<PIPATS\n" +
            "$privids\n" +
            "PIPATS\n" +
            "    fi\n" +
            "  fi\n" +
            "done\n" +
            "exit 0\n";

        // Git's default merge message names the merged branches, and a mission branch name carries
        // the mission id, so a merge made in a dock or by the merge queue would publish that id in
        // history. Only the first line of a merge message is rewritten; other messages are untouched.
        private const string _PrepareCommitMsgHook =
            "#!/bin/sh\n" +
            "# Armada merge-message hook -- do not edit; regenerated on dock provision\n" +
            "[ \"$2\" = \"merge\" ] || exit 0\n" +
            "msg=\"$1\"\n" +
            "[ -f \"$msg\" ] || exit 0\n" +
            "tmp=\"$msg.armada.$$\"\n" +
            "if sed -e \"1s# into armada/[^ ]*\\$##\" \\\n" +
            "  -e \"1s#\\(remote-tracking \\)\\{0,1\\}branch '[^']*armada/[^']*'#a mission branch#g\" \\\n" +
            "  -e \"1s#'[^']*armada/[^']*'#a mission branch#g\" \"$msg\" > \"$tmp\"; then\n" +
            "  mv \"$tmp\" \"$msg\"\n" +
            "else\n" +
            "  rm -f \"$tmp\"\n" +
            "fi\n" +
            "exit 0\n";

        /// <summary>The pre-commit boundary hook script exactly as it is installed.</summary>
        internal static string PreCommitHookScript => _PreCommitHook;

        /// <summary>The pre-push boundary hook script exactly as it is installed.</summary>
        internal static string PrePushHookScript => _PrePushHook;

        /// <summary>The prepare-commit-msg hook script exactly as it is installed.</summary>
        internal static string PrepareCommitMsgHookScript => _PrepareCommitMsgHook;

        /// <summary>
        /// The <c>.armada/boundary.patterns</c> file the hooks read: raw pattern strings, one per line, under a
        /// section header each.
        /// </summary>
        /// <param name="secretPatterns">Secret patterns.</param>
        /// <param name="privateIdentifiers">Private-identifier patterns.</param>
        /// <returns>The file content.</returns>
        internal static string BoundaryPatternsFileContent(IReadOnlyCollection<string> secretPatterns, IReadOnlyCollection<string> privateIdentifiers)
        {
            return "# secretPatterns\n" +
                (secretPatterns.Count > 0 ? String.Join("\n", secretPatterns) + "\n" : "") +
                "# privateIdentifiers\n" +
                (privateIdentifiers.Count > 0 ? String.Join("\n", privateIdentifiers) + "\n" : "");
        }

        /// <summary>
        /// Resolve the git hooks directory for a bare repository by asking git directly,
        /// so that a configured <c>core.hooksPath</c> is honoured rather than assumed.
        /// Falls back to <c>&lt;repoPath&gt;/hooks</c> when git is unavailable.
        /// </summary>
        private static async Task<string> ResolveHooksDirectoryAsync(string repoPath, CancellationToken token)
        {
            try
            {
                BoundedProcessRequest request = new BoundedProcessRequest(
                    GitProcessStartInfo.Create(repoPath, new[] { "rev-parse", "--git-path", "hooks" }),
                    GitProcessTimeouts.Resolve())
                {
                    OutputLimitBytes = 64 * 1024
                };
                BoundedProcessResult result = await BoundedProcessRunner.RunAsync(request, token).ConfigureAwait(false);
                if (result.ExitCode != 0) return Path.Combine(repoPath, "hooks");
                string stdout = result.StandardOutput;

                string hooksPath = stdout.Trim();
                if (String.IsNullOrEmpty(hooksPath)) return Path.Combine(repoPath, "hooks");
                return Path.IsPathRooted(hooksPath) ? hooksPath : Path.Combine(repoPath, hooksPath);
            }
            catch
            {
                return Path.Combine(repoPath, "hooks");
            }
        }

        /// <summary>
        /// Install Armada boundary pre-commit and pre-push hooks, and the prepare-commit-msg hook
        /// that keeps mission branch names out of merge messages, into the bare repository's
        /// hooks directory. Resolves the hooks path via git to honour any configured
        /// <c>core.hooksPath</c>. Failures are logged as warnings; the server-side landing
        /// and merge-queue gates remain as a second boundary even when hooks cannot be installed.
        /// </summary>
        private async Task InstallBoundaryHooksAsync(string repoPath, Vessel vessel, CancellationToken token)
        {
            if (String.IsNullOrEmpty(repoPath)) return;

            try
            {
                string hooksDir = await ResolveHooksDirectoryAsync(repoPath, token).ConfigureAwait(false);
                Directory.CreateDirectory(hooksDir);

                await WriteHookFileAsync(Path.Combine(hooksDir, "pre-commit"), _PreCommitHook, token).ConfigureAwait(false);
                await WriteHookFileAsync(Path.Combine(hooksDir, "pre-push"), _PrePushHook, token).ConfigureAwait(false);
                await WriteHookFileAsync(Path.Combine(hooksDir, "prepare-commit-msg"), _PrepareCommitMsgHook, token).ConfigureAwait(false);

                _Logging.Debug(_Header + "installed boundary hooks in " + hooksDir);
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not install boundary hooks for " + repoPath + ": " + ex.Message);
            }
        }

        /// <summary>
        /// Write a hook script file with LF line endings and executable permissions on Unix.
        /// Overwrites an existing hook so patterns stay current on re-provision.
        /// </summary>
        private static async Task WriteHookFileAsync(string hookPath, string content, CancellationToken token)
        {
            await File.WriteAllTextAsync(hookPath, content, new System.Text.UTF8Encoding(false), token).ConfigureAwait(false);

            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(hookPath,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                    UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                    UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            }
        }

        /// <summary>
        /// Determine whether the vessel is classified as public based on the configured
        /// <see cref="DockBoundarySettings.PublicRepoPatterns"/>. Mirrors the logic in
        /// <see cref="DockBoundaryScanner"/> so the dock config and server gate agree.
        /// </summary>
        private bool IsPublicVessel(Vessel? vessel)
        {
            if (vessel == null) return false;
            List<string> patterns = _Settings.DockBoundary.PublicRepoPatterns;
            if (patterns == null || patterns.Count == 0) return false;

            foreach (string pattern in patterns)
            {
                if (String.IsNullOrWhiteSpace(pattern)) continue;
                string p = pattern.Trim();
                bool idMatch = !String.IsNullOrEmpty(vessel.Id) && vessel.Id.IndexOf(p, StringComparison.OrdinalIgnoreCase) >= 0;
                bool nameMatch = !String.IsNullOrEmpty(vessel.Name) && vessel.Name.IndexOf(p, StringComparison.OrdinalIgnoreCase) >= 0;
                bool urlMatch = !String.IsNullOrEmpty(vessel.RepoUrl) && vessel.RepoUrl.IndexOf(p, StringComparison.OrdinalIgnoreCase) >= 0;
                if (idMatch || nameMatch || urlMatch) return true;
            }
            return false;
        }

        /// <summary>
        /// Build the <see cref="DockBoundaryConfig"/> for the given vessel, merging built-in
        /// protected paths and secret patterns with vessel-specific additions.
        /// Private-identifier patterns are included only when the vessel is classified as public.
        /// </summary>
        private DockBoundaryConfig BuildBoundaryConfig(Vessel? vessel)
        {
            DockBoundaryConfig config = new DockBoundaryConfig();

            foreach (string builtIn in ProtectedPathsValidator.BuiltInProtectedPaths)
                config.ProtectedPaths.Add(builtIn);

            if (vessel?.ProtectedPaths != null)
            {
                foreach (string path in vessel.ProtectedPaths)
                    if (!String.IsNullOrWhiteSpace(path)) config.ProtectedPaths.Add(path);
            }

            foreach (string pattern in ConventionChecker.BuiltInSecretPatternStrings)
                config.SecretPatterns.Add(pattern);

            if (IsPublicVessel(vessel) && _Settings.DockBoundary.PrivateIdentifiers != null)
            {
                foreach (Settings.DockBoundaryPrivateIdentifierEntry entry in _Settings.DockBoundary.PrivateIdentifiers)
                    if (!String.IsNullOrWhiteSpace(entry.Pattern)) config.PrivateIdentifiers.Add(entry.Pattern);
            }

            return config;
        }

        /// <summary>
        /// Write the vessel's boundary configuration into the dock's .armada directory
        /// and register it in git info/exclude so it is not committed accidentally.
        /// </summary>
        private async Task WriteBoundaryConfigAsync(Vessel? vessel, string worktreePath, CancellationToken token)
        {
            if (String.IsNullOrEmpty(worktreePath) || !Directory.Exists(worktreePath)) return;

            try
            {
                string armadaDir = Path.Combine(worktreePath, ".armada");
                Directory.CreateDirectory(armadaDir);

                DockBoundaryConfig config = BuildBoundaryConfig(vessel);
                string json = JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = true });
                string configPath = Path.Combine(armadaDir, "boundary.json");
                await File.WriteAllTextAsync(configPath, json, new System.Text.UTF8Encoding(false), token).ConfigureAwait(false);

                string? excludePath = GitInfoExclude.ResolvePath(worktreePath);
                if (!String.IsNullOrWhiteSpace(excludePath))
                    await GitInfoExclude.EnsureEntryAsync(excludePath, ".armada/boundary.json", token).ConfigureAwait(false);

                // Write raw-pattern sibling file: hook reads this instead of JSON-parsing boundary.json,
                // so grep receives un-escaped metacharacters (\s, \w, \b, embedded ") verbatim.
                string patternsPath = Path.Combine(armadaDir, "boundary.patterns");
                string patternsContent = BoundaryPatternsFileContent(config.SecretPatterns, config.PrivateIdentifiers);
                await File.WriteAllTextAsync(patternsPath, patternsContent, new System.Text.UTF8Encoding(false), token).ConfigureAwait(false);
                if (!String.IsNullOrWhiteSpace(excludePath))
                    await GitInfoExclude.EnsureEntryAsync(excludePath, ".armada/boundary.patterns", token).ConfigureAwait(false);

                _Logging.Debug(_Header + "wrote boundary config to " + configPath);
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not write boundary config for " + worktreePath + ": " + ex.Message);
            }
        }

        /// <summary>
        /// Retire each older active dock on the new dock's own path: the same mission provisioned again, for example
        /// after a restart stopped its run. The mission may still point at the older dock, so it does not make that dock
        /// live. A retired row keeps no hold on the path, so the new dock's release frees the branch for the next stage.
        /// The worktree and the siblings stay with the new dock. This runs after the new row exists, so an active dock
        /// authorizes the branch throughout.
        /// </summary>
        private async Task RetireSupersededDocksAsync(Vessel vessel, Dock dock, string? missionId, CancellationToken token)
        {
            if (String.IsNullOrEmpty(missionId) || String.IsNullOrEmpty(dock.WorktreePath)) return;
            string ownPath = Path.GetFullPath(dock.WorktreePath);
            List<Dock> vesselDocks = await _Database.Docks.EnumerateByVesselAsync(vessel.Id, token).ConfigureAwait(false);
            foreach (Dock older in vesselDocks)
            {
                if (!older.Active || older.Id == dock.Id || String.IsNullOrEmpty(older.WorktreePath)) continue;
                if (!String.Equals(Path.GetFullPath(older.WorktreePath), ownPath, StringComparison.OrdinalIgnoreCase)) continue;
                if (await IsDockInLiveUseAsync(older, token, missionId).ConfigureAwait(false)) continue;

                _Logging.Warn(_Header + "retiring dock " + older.Id + " at " + older.WorktreePath +
                    " because mission " + missionId + " is provisioned again on its path as dock " + dock.Id);
                await ReleaseSiblingLeasesForDockAsync(older, token).ConfigureAwait(false);
                TryDeleteDockStartCommitFile(older.Id);
                older.Active = false;
                older.CaptainId = null;
                older.LastUpdateUtc = DateTime.UtcNow;
                await _Database.Docks.UpdateAsync(older, token).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// True when this dock still belongs to a live assignment. Captain Idle is not enough
        /// to reclaim: provision runs before the captain is claimed, so a concurrent assignment
        /// would otherwise delete an in-flight worktree. An Idle captain plus no live mission
        /// is the leftover that an orphaned child turns into a live-lock.
        /// </summary>
        private async Task<bool> IsDockInLiveUseAsync(Dock dock, CancellationToken token, string? ignoredMissionId = null)
        {
            if (DockLeaseRegistry.IsHeld(dock.Id)) return true;
            if (!String.IsNullOrEmpty(dock.CaptainId))
            {
                Captain? captain = await _Database.Captains.ReadAsync(dock.CaptainId, token).ConfigureAwait(false);
                if (captain != null
                    && captain.State != CaptainStateEnum.Idle
                    && String.Equals(captain.CurrentDockId, dock.Id, StringComparison.Ordinal))
                {
                    return true;
                }

                List<Mission> missions = await _Database.Missions.EnumerateByCaptainAsync(dock.CaptainId, token).ConfigureAwait(false);
                foreach (Mission mission in missions)
                {
                    if (!IsLiveAssignment(mission)) continue;
                    if (ignoredMissionId != null && String.Equals(mission.Id, ignoredMissionId, StringComparison.Ordinal)) continue;
                    if (String.Equals(mission.DockId, dock.Id, StringComparison.Ordinal)) return true;
                    // Provision writes the dock row before the mission.DockId; protect that window.
                    if (String.IsNullOrEmpty(mission.DockId)
                        && mission.AssignmentState == MissionAssignmentStateEnum.Provisioning)
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private async Task<bool> HasFinishedMissionOnDockAsync(Dock dock, CancellationToken token)
        {
            if (String.IsNullOrEmpty(dock.CaptainId)) return false;
            List<Mission> missions = await _Database.Missions.EnumerateByCaptainAsync(dock.CaptainId, token).ConfigureAwait(false);
            bool finished = false;
            foreach (Mission mission in missions)
            {
                if (!String.Equals(mission.DockId, dock.Id, StringComparison.Ordinal)) continue;
                if (IsLiveAssignment(mission)) return false;
                if (mission.Status == MissionStatusEnum.Complete
                    || mission.Status == MissionStatusEnum.Failed
                    || mission.Status == MissionStatusEnum.Cancelled
                    || mission.Status == MissionStatusEnum.LandingFailed)
                {
                    finished = true;
                }
            }
            return finished;
        }

        private static bool IsLiveAssignment(Mission mission)
        {
            if (mission == null) return false;
            if (mission.AssignmentState == MissionAssignmentStateEnum.Provisioning) return true;
            return mission.Status == MissionStatusEnum.Assigned
                || mission.Status == MissionStatusEnum.InProgress
                || mission.Status == MissionStatusEnum.WorkProduced
                || mission.Status == MissionStatusEnum.PullRequestOpen
                || mission.Status == MissionStatusEnum.Testing
                || mission.Status == MissionStatusEnum.Review;
        }

        private async Task<bool> IsHolderPathInLiveUseAsync(string vesselId, string holderPath, CancellationToken token)
        {
            string normalized = Path.GetFullPath(holderPath);
            List<Dock> docks = await _Database.Docks.EnumerateByVesselAsync(vesselId, token).ConfigureAwait(false);
            foreach (Dock dock in docks)
            {
                if (!dock.Active || String.IsNullOrEmpty(dock.WorktreePath)) continue;
                string dockPath;
                try { dockPath = Path.GetFullPath(dock.WorktreePath); }
                catch (Exception) { continue; }
                // Case is ignored on purpose: a near-match counts as live use, so the holder is kept.
                // An exact-case rule could treat a live dock on a case-insensitive file system as free.
                if (!dockPath.Equals(normalized, StringComparison.OrdinalIgnoreCase)
                    && !normalized.StartsWith(dockPath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                    && !dockPath.StartsWith(normalized + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (await IsDockInLiveUseAsync(dock, token).ConfigureAwait(false)) return true;
            }
            return false;
        }

        private void ReleaseDockOccupants(string path)
        {
            List<int> pids = DockPathOccupants.Release(path);
            if (pids.Count == 0) return;
            _Logging.Warn(_Header + "released " + pids.Count.ToString() + " occupant process(es) of " + path +
                ": " + String.Join(",", pids));
        }

        private async Task CreateWorktreeReleasingHolderAsync(
            Vessel vessel,
            string repoPath,
            string worktreePath,
            string branchName,
            string baseBranch,
            bool detached,
            CancellationToken token)
        {
            // The dock's primary checkout, recorded with its outcome and whether a stale holder forced a
            // second attempt.
            Stopwatch elapsed = Stopwatch.StartNew();
            string outcome = ArmadaMetrics.OutcomeFailure;
            bool retried = false;
            try
            {
                await CreateWorktreeReleasingHolderCoreAsync(vessel, repoPath, worktreePath, branchName, baseBranch, detached, () => retried = true, token).ConfigureAwait(false);
                outcome = ArmadaMetrics.OutcomeSuccess;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                outcome = ArmadaMetrics.OutcomeCanceled;
                throw;
            }
            finally
            {
                ArmadaMetrics.RecordCheckout(ArmadaMetrics.CheckoutPrimary, elapsed.Elapsed, outcome, retried);
            }
        }

        private async Task CreateWorktreeReleasingHolderCoreAsync(
            Vessel vessel,
            string repoPath,
            string worktreePath,
            string branchName,
            string baseBranch,
            bool detached,
            Action onRetry,
            CancellationToken token)
        {
            try
            {
                await _Git.CreateWorktreeAsync(repoPath, worktreePath, branchName, baseBranch, detached, token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                string? holder = DockPathOccupants.ParseHolderPath(ex.Message);
                if (String.IsNullOrEmpty(holder)) throw;

                if (await IsHolderPathInLiveUseAsync(vessel.Id, holder, token).ConfigureAwait(false))
                {
                    List<int> livePids = DockPathOccupants.ListPids(holder);
                    throw new InvalidOperationException(
                        "dock_worktree_held: branch " + branchName + " is held by a live dock at " + holder
                        + (livePids.Count > 0 ? " (pids " + String.Join(",", livePids) + ")" : " (no process occupant found)")
                        + ". Git reported: " + ex.Message,
                        ex);
                }

                List<int> first = DockPathOccupants.Release(holder);
                _Logging.Warn(_Header + "git refused branch " + branchName + " as already used at " + holder +
                    "; released " + first.Count.ToString() + " occupant(s) and retrying once");
                try { await _Git.RemoveWorktreeAsync(holder, token).ConfigureAwait(false); }
                catch (Exception removeEx) { _Logging.Warn(_Header + "holder worktree remove failed for " + holder + ": " + removeEx.Message); }
                try { await _Git.PruneWorktreesAsync(repoPath, token).ConfigureAwait(false); }
                catch (Exception pruneEx) { _Logging.Warn(_Header + "holder worktree prune failed for " + repoPath + ": " + pruneEx.Message); }

                onRetry();
                try
                {
                    await _Git.CreateWorktreeAsync(repoPath, worktreePath, branchName, baseBranch, detached, token).ConfigureAwait(false);
                }
                catch (Exception retryEx)
                {
                    string retryHolder = DockPathOccupants.ParseHolderPath(retryEx.Message) ?? holder;
                    List<int> still = DockPathOccupants.ListPids(retryHolder);
                    throw new InvalidOperationException(
                        "dock_worktree_held: branch " + branchName + " is held by worktree " + retryHolder
                        + (still.Count > 0 ? " (pids " + String.Join(",", still) + ")" : String.Empty)
                        + ". Git reported: " + retryEx.Message,
                        retryEx);
                }
            }
        }

        private async Task ForceRemoveDirectoryAsync(string path, CancellationToken token)
        {
            const int maxAttempts = 5;
            int[] delayMs = { 0, 500, 1000, 2000, 3000 };

            for (int attempt = 0; attempt < maxAttempts; attempt++)
            {
                if (!Directory.Exists(path)) return;

                if (attempt > 0)
                {
                    _Logging.Debug(_Header + "retry " + attempt + "/" + (maxAttempts - 1) + " removing directory: " + path);
                    await Task.Delay(delayMs[attempt], token).ConfigureAwait(false);
                }

                try
                {
                    // Clear read-only attributes that can block deletion on Windows.
                    // On Unix this is unnecessary (read-only attr maps to file permissions
                    // and Directory.Delete handles it), so skip the expensive enumeration.
                    if (OperatingSystem.IsWindows())
                    {
                        foreach (string file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                        {
                            try
                            {
                                FileAttributes attrs = File.GetAttributes(file);
                                if ((attrs & FileAttributes.ReadOnly) != 0)
                                    File.SetAttributes(file, attrs & ~FileAttributes.ReadOnly);
                            }
                            catch (Exception attrEx)
                            {
                                // The delete below still runs; a file left read-only makes it fail with its own reason.
                                _Logging.Warn(_Header + "could not clear the read-only attribute on " + file + " before removing " + path + ": " + attrEx.Message);
                            }
                        }
                    }

                    Directory.Delete(path, recursive: true);
                }
                catch (Exception ex) when (attempt < maxAttempts - 1)
                {
                    _Logging.Debug(_Header + "directory delete attempt " + (attempt + 1) + " failed for " + path + ": " + ex.Message);
                    ReleaseDockOccupants(path);
                    continue;
                }
                catch (Exception ex)
                {
                    _Logging.Warn(_Header + "failed to remove directory after " + maxAttempts + " attempts: " + path + ": " + ex.Message);
                    return;
                }
            }
        }

        #endregion
    }
}
