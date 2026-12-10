namespace Armada.Core.Services
{
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.Linq;
    using SyslogLogging;
    using Armada.Core.Models;
    using Armada.Core.Database;
    using Armada.Core.Services.Interfaces;

    /// <summary>
    /// Git operations via the git CLI.
    /// </summary>
    public partial class GitService : IGitService, IBranchInventory, IDockWorkSnapshotApplier
    {
        #region Public-Members

        private const string _SafeFetchRefspec = "+refs/heads/*:refs/remotes/origin/*";

        /// <summary>
        /// The per-clone lock every ref-writing git command (fetch, push, pull, prune, update-ref, branch and worktree
        /// changes; see <see cref="GitRefWriteClassifier"/>) holds while it runs. Default <see cref="SharedCloneLock.Default"/>,
        /// shared by every GitService in the process, so vessels on one clone never write its refs at the same moment.
        /// </summary>
        /// <exception cref="ArgumentNullException">Thrown when set to null.</exception>
        public SharedCloneLock CloneLock
        {
            get
            {
                return _CloneLock;
            }
            set
            {
                _CloneLock = value ?? throw new ArgumentNullException(nameof(CloneLock));
            }
        }

        #endregion

        #region Private-Members

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> _RepoLocks =
            new System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim>(StringComparer.OrdinalIgnoreCase);

        private string _Header = "[GitService] ";
        private SharedCloneLock _CloneLock = SharedCloneLock.Default;

        /// <summary>
        /// Per-stream output budget for one git process: 64 MiB. Standard output carries whole diffs to review and
        /// landing callers, so the budget sits far above any real mission diff; past it the result keeps the
        /// beginning and the end with a marker naming the omitted bytes, and the run is logged as truncated.
        /// </summary>
        private const int _GitOutputLimitBytes = 64 * 1024 * 1024;
        private LoggingModule _Logging;
        private readonly DatabaseDriver? _Database;
        private readonly Func<PullRequestPlatform, string, IPullRequestService>? _PrServiceFactory;

        #endregion

        #region Constructors-and-Factories

        /// <summary>
        /// Instantiate.
        /// </summary>
        /// <param name="logging">Logging module.</param>
        /// <param name="database">Optional event store for platform ref-deletion evidence.</param>
        /// <param name="prServiceFactory">Optional factory for platform-specific PR services (gh/glab). When null, IsPrMergedAsync always returns false.</param>
        public GitService(LoggingModule logging, Func<PullRequestPlatform, string, IPullRequestService>? prServiceFactory = null, DatabaseDriver? database = null)
        {
            _Logging = logging ?? throw new ArgumentNullException(nameof(logging));
            _PrServiceFactory = prServiceFactory;
            _Database = database;
        }

        #endregion

        #region Public-Methods

        /// <summary>
        /// Clone a repository as a bare repo.
        /// </summary>
        public async Task CloneBareAsync(string repoUrl, string localPath, CancellationToken token = default)
        {
            if (String.IsNullOrEmpty(repoUrl)) throw new ArgumentNullException(nameof(repoUrl));
            if (String.IsNullOrEmpty(localPath)) throw new ArgumentNullException(nameof(localPath));

            _Logging.Info(_Header + "cloning bare: " + repoUrl + " -> " + localPath);
            await RunGitAsync(null, "clone", "--bare", repoUrl, localPath).ConfigureAwait(false);

            // Keep fetches on remote-tracking refs so active mission branches checked out
            // in worktrees are not overwritten by background refreshes.
            await EnsureSafeFetchRefspecAsync(localPath).ConfigureAwait(false);
            await RunGitAsync(localPath, token, "config", "core.logAllRefUpdates", "true").ConfigureAwait(false);
        }

        /// <summary>
        /// Create a git worktree from a bare repository.
        /// </summary>
        public async Task CreateWorktreeAsync(string repoPath, string worktreePath, string branchName, string baseBranch = "main", bool detached = false, CancellationToken token = default)
        {
            if (String.IsNullOrEmpty(repoPath)) throw new ArgumentNullException(nameof(repoPath));
            if (String.IsNullOrEmpty(worktreePath)) throw new ArgumentNullException(nameof(worktreePath));
            if (String.IsNullOrEmpty(branchName)) throw new ArgumentNullException(nameof(branchName));

            _Logging.Info(_Header + "creating worktree: " + worktreePath + " branch: " + branchName + (detached ? " (detached)" : ""));

            string normalizedRepoPath = Path.GetFullPath(repoPath);
            SemaphoreSlim repoLock = _RepoLocks.GetOrAdd(normalizedRepoPath, _ => new SemaphoreSlim(1, 1));
            await ArmadaMetrics.WaitForLockAsync(repoLock, ArmadaMetrics.LockGitWorktree, token).ConfigureAwait(false);
            bool createdBranchRef = false;

            try
            {
                bool hasBaseBranch = await EnsureLocalBranchAsync(repoPath, baseBranch, token).ConfigureAwait(false);
                if (!hasBaseBranch)
                {
                    throw new InvalidOperationException("Unable to prepare base branch " + baseBranch + " in repository " + repoPath);
                }

                if (detached)
                {
                    // Detached path: check out at the named ref without binding HEAD to a branch.
                    // This allows a second worktree to point at a branch already checked out elsewhere.
                    bool refExists = await BranchExistsAsync(repoPath, branchName, token).ConfigureAwait(false);
                    if (refExists)
                    {
                        // A pre-existing local ref may predate the latest push from a prior
                        // pipeline stage (it is created at the base commit when the first
                        // stage provisions). Sync from origin/<branch> so a downstream stage
                        // never starts behind the upstream stage's pushed commit; the sync
                        // refuses when the local ref is ahead and skips when the branch is
                        // checked out in another live worktree.
                        await SyncLocalBranchFromRemoteAsync(repoPath, branchName).ConfigureAwait(false);
                    }
                    else
                    {
                        refExists = await SyncLocalBranchFromRemoteAsync(repoPath, branchName).ConfigureAwait(false);
                    }

                    string detachRef = refExists ? branchName : baseBranch;
                    await RunGitAsync(repoPath, "worktree", "add", "--detach", worktreePath, detachRef).ConfigureAwait(false);
                }
                else
                {
                    bool branchExists = await BranchExistsAsync(repoPath, branchName, token).ConfigureAwait(false);
                    if (branchExists)
                    {
                        // Same stage-lag guard as the detached path: fast-forward the local ref
                        // from origin/<branch> when the remote is ahead, so a downstream stage
                        // attaches at the prior stage's pushed commit rather than the stale
                        // base-time ref. SyncLocalBranchFromRemoteAsync never discards local-only
                        // commits and skips branches checked out in another live worktree.
                        await SyncLocalBranchFromRemoteAsync(repoPath, branchName).ConfigureAwait(false);
                    }
                    else
                    {
                        branchExists = await SyncLocalBranchFromRemoteAsync(repoPath, branchName).ConfigureAwait(false);
                    }

                    if (branchExists)
                    {
                        _Logging.Info(_Header + "attaching worktree to existing branch: " + branchName);
                        await RunGitAsync(repoPath, "worktree", "add", worktreePath, branchName).ConfigureAwait(false);
                    }
                    else
                    {
                        string baseRef = "refs/heads/" + baseBranch;
                        string baseCommit = await ResolveCommitAsync(repoPath, baseRef).ConfigureAwait(false);

                        // Create the branch ref in the bare repo first, then attach the worktree to
                        // that branch by name. This keeps HEAD on the named branch and avoids the
                        // detach/rebind sequence that can materialize an unborn branch under load.
                        await RunGitAsync(repoPath, "branch", branchName, baseCommit).ConfigureAwait(false);
                        createdBranchRef = true;
                        await RunGitAsync(repoPath, "worktree", "add", worktreePath, branchName).ConfigureAwait(false);

                        string createdHead = await ResolveCommitAsync(worktreePath, "HEAD").ConfigureAwait(false);
                        if (!String.Equals(createdHead, baseCommit, StringComparison.OrdinalIgnoreCase))
                        {
                            throw new InvalidOperationException("New worktree branch " + branchName +
                                " was expected to start at " + baseCommit + " from " + baseRef +
                                " but HEAD resolved to " + createdHead);
                        }
                    }

                    string currentBranch = (await RunGitAsync(worktreePath, "rev-parse", "--abbrev-ref", "HEAD").ConfigureAwait(false)).Trim();
                    if (!String.Equals(currentBranch, branchName, StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException("Worktree " + worktreePath +
                            " was expected to be on branch " + branchName +
                            " but is on " + currentBranch);
                    }

                    // Agent-driven plain `git push` should publish the current branch rather than
                    // attempting to update the inherited base-branch upstream (commonly `main`).
                    await RunGitAsync(worktreePath, "config", "push.default", "current").ConfigureAwait(false);
                }

                await EnsureTrackedFilesCleanAsync(worktreePath, token).ConfigureAwait(false);
            }
            catch
            {
                try
                {
                    if (Directory.Exists(worktreePath))
                    {
                        await RunGitAsync(repoPath, "worktree", "remove", "--force", worktreePath).ConfigureAwait(false);
                    }
                }
                catch
                {
                }

                if (createdBranchRef)
                {
                    try
                    {
                        await DeleteLocalBranchAsync(repoPath, branchName, token).ConfigureAwait(false);
                    }
                    catch
                    {
                    }
                }

                throw;
            }
            finally
            {
                repoLock.Release();
            }
        }

        /// <summary>
        /// Remove a git worktree.
        /// </summary>
        public async Task RemoveWorktreeAsync(string worktreePath, CancellationToken token = default)
        {
            if (String.IsNullOrEmpty(worktreePath)) throw new ArgumentNullException(nameof(worktreePath));

            _Logging.Info(_Header + "removing worktree: " + worktreePath);

            if (!Directory.Exists(worktreePath))
            {
                // The worktree directory is already gone from disk (removed out-of-band, or a
                // prior cleanup that partially completed). There is nothing to remove, and the
                // owning repo cannot be resolved from a missing directory because
                // ResolveWorktreeRepoPathAsync shells out with the worktree as its working
                // directory. Treat this as a successful no-op; any stale worktree registration
                // is reclaimed separately via PruneWorktreesAsync / FetchAsync.
                _Logging.Warn(_Header + "worktree directory missing, skipping removal: " + worktreePath);
                return;
            }

            string repoPath = await ResolveWorktreeRepoPathAsync(worktreePath).ConfigureAwait(false);
            await RunGitAsync(repoPath, token, "worktree", "remove", "--force", worktreePath).ConfigureAwait(false);
        }

        /// <inheritdoc />
        public async Task LockWorktreeAsync(string worktreePath, string reason, CancellationToken token = default)
        {
            if (String.IsNullOrEmpty(worktreePath)) throw new ArgumentNullException(nameof(worktreePath));
            if (String.IsNullOrWhiteSpace(reason)) throw new ArgumentNullException(nameof(reason));

            string repoPath = await ResolveWorktreeRepoPathAsync(worktreePath).ConfigureAwait(false);
            await RunGitAsync(repoPath, token, "worktree", "lock", "--reason", reason, worktreePath).ConfigureAwait(false);
        }

        /// <inheritdoc />
        public async Task UnlockWorktreeAsync(string worktreePath, CancellationToken token = default)
        {
            if (String.IsNullOrEmpty(worktreePath)) throw new ArgumentNullException(nameof(worktreePath));
            if (!Directory.Exists(worktreePath)) return;

            string repoPath = await ResolveWorktreeRepoPathAsync(worktreePath).ConfigureAwait(false);
            await RunGitAsync(repoPath, token, "worktree", "unlock", worktreePath).ConfigureAwait(false);
        }

        /// <summary>
        /// Fetch latest changes from remote. The whole call, including the worktree prune before the fetch, is
        /// recorded in <see cref="ArmadaMetrics.FetchDuration"/>; a full fetch refused by a checked-out worktree
        /// that falls back to the narrower fetch is recorded as retried.
        /// </summary>
        public async Task FetchAsync(string repoPath, CancellationToken token = default)
        {
            if (String.IsNullOrEmpty(repoPath)) throw new ArgumentNullException(nameof(repoPath));

            Stopwatch elapsed = Stopwatch.StartNew();
            string outcome = ArmadaMetrics.OutcomeFailure;
            bool retried = false;
            try
            {
                // Ensure the fetch refspec is configured (bare repos cloned before the fix may lack it)
                try
                {
                    string currentRefspec = await RunGitAsync(repoPath, "config", "--get", "remote.origin.fetch").ConfigureAwait(false);
                    if (String.IsNullOrWhiteSpace(currentRefspec) || !String.Equals(currentRefspec.Trim(), _SafeFetchRefspec, StringComparison.Ordinal))
                    {
                        await EnsureSafeFetchRefspecAsync(repoPath).ConfigureAwait(false);
                    }
                }
                catch
                {
                    // Config key missing entirely — set it
                    await EnsureSafeFetchRefspecAsync(repoPath).ConfigureAwait(false);
                }

                // Prune stale worktree registrations before fetching to avoid
                // "refusing to fetch into branch checked out at ..." errors
                // from worktrees that no longer exist on disk.
                try
                {
                    await RunGitAsync(repoPath, "worktree", "prune").ConfigureAwait(false);
                }
                catch
                {
                    // Best effort — don't let prune failure block fetch
                }

                _Logging.Debug(_Header + "fetching: " + repoPath);
                bool fetched = true;
                try
                {
                    await RunGitAsync(repoPath, "fetch", "--all", "--prune").ConfigureAwait(false);
                }
                catch (InvalidOperationException ex) when (ex.Message.Contains("refusing to fetch"))
                {
                    // A checked-out worktree is blocking the full fetch.
                    // Fall back to fetching just the remote refs without updating local branches.
                    _Logging.Warn(_Header + "full fetch blocked by checked-out worktree, trying fetch origin: " + ex.Message);
                    retried = true;
                    try
                    {
                        await RunGitAsync(repoPath, "fetch", "origin").ConfigureAwait(false);
                    }
                    catch (Exception fallbackEx)
                    {
                        _Logging.Warn(_Header + "fallback fetch also failed: " + fallbackEx.Message);
                        fetched = false;
                        // Continue without fetch — worktree creation may still succeed
                        // if the base branch is already available locally.
                    }
                }

                outcome = fetched ? ArmadaMetrics.OutcomeSuccess : ArmadaMetrics.OutcomeFailure;
            }
            catch (OperationCanceledException)
            {
                outcome = ArmadaMetrics.OutcomeCanceled;
                throw;
            }
            finally
            {
                ArmadaMetrics.RecordFetch(elapsed.Elapsed, outcome, retried);
            }
        }

        /// <summary>
        /// Push a branch to the remote.
        /// </summary>
        public async Task PushBranchAsync(string worktreePath, string remoteName = "origin", CancellationToken token = default)
        {
            if (String.IsNullOrEmpty(worktreePath)) throw new ArgumentNullException(nameof(worktreePath));

            _Logging.Info(_Header + "pushing branch from: " + worktreePath);
            await RunGitAsync(worktreePath, "push", "-u", remoteName, "HEAD").ConfigureAwait(false);
        }

        /// <inheritdoc />
        public async Task PushRefSpecAsync(string repoPath, string srcRef, string destRef, CancellationToken token = default)
        {
            if (String.IsNullOrEmpty(repoPath)) throw new ArgumentNullException(nameof(repoPath));
            if (String.IsNullOrEmpty(srcRef)) throw new ArgumentNullException(nameof(srcRef));
            if (String.IsNullOrEmpty(destRef)) throw new ArgumentNullException(nameof(destRef));

            _Logging.Info(_Header + "pushing " + srcRef + ":" + destRef + " from " + repoPath);
            // Armada clones vessel repositories with --bare, which leaves remote.origin.mirror unset.
            // A vessel can instead point at an existing repository, and one cloned with --mirror has
            // remote.origin.mirror=true; git then rejects an explicit refspec, while merge-queue landing
            // must advance only the requested target branch. Override the setting for this command
            // without changing the repository's configuration.
            await RunGitAsync(
                repoPath,
                "-c",
                "remote.origin.mirror=false",
                "push",
                "origin",
                srcRef + ":" + destRef).ConfigureAwait(false);
        }

        /// <inheritdoc />
        public async Task ForceUpdateBranchRefAsync(string repoPath, string branchName, string commitSha, CancellationToken token = default)
        {
            if (String.IsNullOrEmpty(repoPath)) throw new ArgumentNullException(nameof(repoPath));
            if (String.IsNullOrEmpty(branchName)) throw new ArgumentNullException(nameof(branchName));
            if (String.IsNullOrEmpty(commitSha)) throw new ArgumentNullException(nameof(commitSha));

            _Logging.Info(_Header + "force-updating ref refs/heads/" + branchName + " to " + commitSha + " in " + repoPath);
            await RunGitAsync(repoPath, "update-ref", "refs/heads/" + branchName, commitSha).ConfigureAwait(false);
        }

        /// <inheritdoc />
        public async Task CreateDetachedWorktreeAtCommitAsync(string repoPath, string worktreePath, string commitSha, CancellationToken token = default)
        {
            if (String.IsNullOrEmpty(repoPath)) throw new ArgumentNullException(nameof(repoPath));
            if (String.IsNullOrEmpty(worktreePath)) throw new ArgumentNullException(nameof(worktreePath));
            if (String.IsNullOrEmpty(commitSha)) throw new ArgumentNullException(nameof(commitSha));

            _Logging.Info(_Header + "creating detached worktree: " + worktreePath + " at " + commitSha);

            string normalizedRepoPath = Path.GetFullPath(repoPath);
            SemaphoreSlim repoLock = _RepoLocks.GetOrAdd(normalizedRepoPath, _ => new SemaphoreSlim(1, 1));
            await ArmadaMetrics.WaitForLockAsync(repoLock, ArmadaMetrics.LockGitWorktree, token).ConfigureAwait(false);

            // A path that already holds something before this add is not this call's to remove: the add
            // will refuse it, and force-removing it on that refusal would destroy a worktree or directory
            // this call did not create and may still be in use. Only a path this add itself populates is
            // cleaned up on failure; a pre-existing one is left for its owner to recover.
            bool worktreePreExisted = Directory.Exists(worktreePath);
            try
            {
                await RunGitAsync(repoPath, token, "worktree", "add", "--detach", worktreePath, commitSha).ConfigureAwait(false);
                await EnsureTrackedFilesCleanAsync(worktreePath, token).ConfigureAwait(false);
            }
            catch
            {
                try
                {
                    if (!worktreePreExisted && Directory.Exists(worktreePath))
                        await RunGitAsync(repoPath, "worktree", "remove", "--force", worktreePath).ConfigureAwait(false);
                }
                catch
                {
                }

                throw;
            }
            finally
            {
                repoLock.Release();
            }
        }

        /// <inheritdoc />
        public async Task CompareAndSwapBranchRefAsync(string repoPath, string branchName, string newSha, string expectedOldSha, CancellationToken token = default)
        {
            if (String.IsNullOrEmpty(repoPath)) throw new ArgumentNullException(nameof(repoPath));
            if (String.IsNullOrEmpty(branchName)) throw new ArgumentNullException(nameof(branchName));
            if (String.IsNullOrEmpty(newSha)) throw new ArgumentNullException(nameof(newSha));
            if (String.IsNullOrEmpty(expectedOldSha)) throw new ArgumentNullException(nameof(expectedOldSha));

            _Logging.Info(_Header + "advancing refs/heads/" + branchName + " from " + expectedOldSha + " to " + newSha + " in " + repoPath);
            await RunGitAsync(repoPath, token, "update-ref", "refs/heads/" + branchName, newSha, expectedOldSha).ConfigureAwait(false);
        }

        /// <inheritdoc />
        public async Task PushHeadToBranchAsync(string worktreePath, string remoteName, string branchName, CancellationToken token = default)
        {
            if (String.IsNullOrEmpty(worktreePath)) throw new ArgumentNullException(nameof(worktreePath));
            if (String.IsNullOrEmpty(remoteName)) throw new ArgumentNullException(nameof(remoteName));
            if (String.IsNullOrEmpty(branchName)) throw new ArgumentNullException(nameof(branchName));

            _Logging.Info(_Header + "pushing HEAD from " + worktreePath + " to " + remoteName + " refs/heads/" + branchName);
            await RunGitAsync(worktreePath, token, "push", remoteName, "HEAD:refs/heads/" + branchName).ConfigureAwait(false);
        }

        /// <inheritdoc />
        public async Task CopyRefAsync(string repoPath, string srcRef, string destRef, CancellationToken token = default)
        {
            if (String.IsNullOrEmpty(repoPath)) throw new ArgumentNullException(nameof(repoPath));
            if (String.IsNullOrEmpty(srcRef)) throw new ArgumentNullException(nameof(srcRef));
            if (String.IsNullOrEmpty(destRef)) throw new ArgumentNullException(nameof(destRef));

            _Logging.Info(_Header + "copying ref " + srcRef + " to " + destRef + " in " + repoPath);
            await RunGitAsync(repoPath, token, "update-ref", destRef, srcRef).ConfigureAwait(false);
        }

        /// <inheritdoc />
        public async Task<string> GetRepositoryHeadRefAsync(string repoPath, CancellationToken token = default)
        {
            if (String.IsNullOrEmpty(repoPath)) throw new ArgumentNullException(nameof(repoPath));

            return (await RunGitAsync(repoPath, token, "symbolic-ref", "HEAD").ConfigureAwait(false)).Trim();
        }

        /// <inheritdoc />
        public async Task<RepositoryHeadInspection> InspectRepositoryHeadAsync(string repoPath, CancellationToken token = default)
        {
            if (String.IsNullOrWhiteSpace(repoPath)) throw new ArgumentNullException(nameof(repoPath));
            try
            {
                string headRef = (await RunGitAsync(repoPath, token, "symbolic-ref", "HEAD").ConfigureAwait(false)).Trim();
                await RunGitAsync(repoPath, token, "rev-parse", "--verify", "HEAD").ConfigureAwait(false);
                return new RepositoryHeadInspection
                {
                    HeadRef = headRef,
                    IsDetached = false
                };
            }
            catch (InvalidOperationException)
            {
                await RunGitAsync(repoPath, token, "rev-parse", "--verify", "HEAD").ConfigureAwait(false);
                return new RepositoryHeadInspection { IsDetached = true };
            }
        }

        /// <inheritdoc />
        public async Task SetRepositoryHeadAsync(string repoPath, string branchName, CancellationToken token = default)
        {
            if (String.IsNullOrEmpty(repoPath)) throw new ArgumentNullException(nameof(repoPath));
            if (String.IsNullOrEmpty(branchName)) throw new ArgumentNullException(nameof(branchName));

            await RunGitAsync(repoPath, token, "symbolic-ref", "HEAD", "refs/heads/" + branchName).ConfigureAwait(false);
        }

        /// <summary>
        /// Create a pull request using the gh CLI.
        /// </summary>
        public async Task<string> CreatePullRequestAsync(string worktreePath, string title, string body, CancellationToken token = default)
        {
            if (String.IsNullOrEmpty(worktreePath)) throw new ArgumentNullException(nameof(worktreePath));
            if (String.IsNullOrEmpty(title)) throw new ArgumentNullException(nameof(title));

            _Logging.Info(_Header + "creating PR: " + title);

            string result = await RunProcessAsync(worktreePath, "gh", "pr", "create", "--title", title, "--body", body ?? "").ConfigureAwait(false);
            string prUrl = result.Trim();

            _Logging.Info(_Header + "PR created: " + prUrl);
            return prUrl;
        }

        /// <summary>Create a pull request with an explicit base using the configured forge service.</summary>
        public async Task<string> CreatePullRequestAsync(string worktreePath, string title, string body, string baseBranch, CancellationToken token = default)
        {
            if (String.IsNullOrWhiteSpace(worktreePath)) throw new ArgumentNullException(nameof(worktreePath));
            if (String.IsNullOrWhiteSpace(title)) throw new ArgumentNullException(nameof(title));
            if (String.IsNullOrWhiteSpace(baseBranch)) throw new ArgumentNullException(nameof(baseBranch));
            string branch = (await RunGitAsync(worktreePath, token, "symbolic-ref", "--short", "HEAD").ConfigureAwait(false)).Trim();
            return await CreatePullRequestAsync(worktreePath, title, body, branch, baseBranch, token).ConfigureAwait(false);
        }

        /// <summary>Create a pull request with explicit source and target branches.</summary>
        public async Task<string> CreatePullRequestAsync(string worktreePath, string title, string body, string headBranch, string baseBranch, CancellationToken token = default)
        {
            if (String.IsNullOrWhiteSpace(worktreePath)) throw new ArgumentNullException(nameof(worktreePath));
            if (String.IsNullOrWhiteSpace(title)) throw new ArgumentNullException(nameof(title));
            if (String.IsNullOrWhiteSpace(headBranch)) throw new ArgumentNullException(nameof(headBranch));
            if (String.IsNullOrWhiteSpace(baseBranch)) throw new ArgumentNullException(nameof(baseBranch));
            if (_PrServiceFactory == null) throw new InvalidOperationException("pull_request_service_unavailable");

            string origin = (await RunGitAsync(worktreePath, token, "remote", "get-url", "origin").ConfigureAwait(false)).Trim();
            if (String.IsNullOrWhiteSpace(origin)) throw new InvalidOperationException("pull_request_repository_identity_unavailable");

            PullRequestPlatform platform = OriginUrlParser.GetPlatform(origin);
            IPullRequestService service = _PrServiceFactory(platform, worktreePath);
            return await service.CreateAsync(headBranch, baseBranch, title, body ?? "", token).ConfigureAwait(false);
        }

        /// <summary>
        /// Repair a worktree by resetting it to a clean state.
        /// </summary>
        public async Task RepairWorktreeAsync(string worktreePath, CancellationToken token = default)
        {
            if (String.IsNullOrEmpty(worktreePath)) throw new ArgumentNullException(nameof(worktreePath));

            _Logging.Info(_Header + "repairing worktree: " + worktreePath);

            // Reset any uncommitted changes
            await RunGitAsync(worktreePath, "checkout", "--", ".").ConfigureAwait(false);

            // Remove untracked files
            await RunGitAsync(worktreePath, "clean", "-fd").ConfigureAwait(false);

            _Logging.Info(_Header + "worktree repaired: " + worktreePath);
        }

        /// <inheritdoc />
        public async Task RecreateMissingWorktreeAsync(string repoPath, string worktreePath, string branchName, CancellationToken token = default)
        {
            if (String.IsNullOrWhiteSpace(repoPath)) throw new ArgumentNullException(nameof(repoPath));
            if (String.IsNullOrWhiteSpace(worktreePath)) throw new ArgumentNullException(nameof(worktreePath));
            if (String.IsNullOrWhiteSpace(branchName)) throw new ArgumentNullException(nameof(branchName));
            string repo = Path.GetFullPath(repoPath);
            string target = NormalizeWorktreePath(worktreePath);
            SemaphoreSlim repoLock = _RepoLocks.GetOrAdd(repo, _ => new SemaphoreSlim(1, 1));
            await ArmadaMetrics.WaitForLockAsync(repoLock, ArmadaMetrics.LockGitWorktree, token).ConfigureAwait(false);
            try
            {
                RequireMissingWorktreePath(worktreePath);
                await RunGitAsync(repo, token, "check-ref-format", "refs/heads/" + branchName).ConfigureAwait(false);
                string reference = "refs/heads/" + branchName;
                string head = (await RunGitAsync(repo, token, "rev-parse", "--verify", reference + "^{commit}").ConfigureAwait(false)).Trim();
                string registrations = await RunGitAsync(repo, token, "worktree", "list", "--porcelain", "-z").ConfigureAwait(false);
                bool removeRegistration = false;
                foreach (string record in registrations.Split(new[] { "\0\0" }, StringSplitOptions.RemoveEmptyEntries))
                {
                    string[] fields = record.Split('\0', StringSplitOptions.RemoveEmptyEntries);
                    string? registeredPath = fields.FirstOrDefault(field => field.StartsWith("worktree ", StringComparison.Ordinal));
                    if (registeredPath == null) throw new InvalidOperationException("worktree_registration_invalid");
                    bool samePath = String.Equals(NormalizeWorktreePath(registeredPath.Substring(9)), target, StringComparison.OrdinalIgnoreCase);
                    bool sameBranch = fields.Contains("branch " + reference, StringComparer.Ordinal);
                    if (samePath)
                    {
                        if (!sameBranch || fields.Any(field => field == "locked" || field.StartsWith("locked ", StringComparison.Ordinal)))
                            throw new InvalidOperationException("worktree_registration_owned_or_locked");
                        removeRegistration = true;
                    }
                    else if (sameBranch) throw new InvalidOperationException("worktree_branch_in_use");
                }
                RequireMissingWorktreePath(worktreePath);
                if (removeRegistration)
                    await RunGitAsync(repo, token, "worktree", "remove", "--force", "--", worktreePath).ConfigureAwait(false);
                RequireMissingWorktreePath(worktreePath);
                // Explicit worktree branch names can still guess a remote when their local ref disappears.
                // Attach with switch's no-guess contract after checking out the captured commit detached.
                await RunGitAsync(repo, token, "worktree", "add", "--detach", "--", worktreePath, head).ConfigureAwait(false);
                await RunGitAsync(worktreePath, token, "switch", "--no-guess", "--", branchName).ConfigureAwait(false);
                string attached = (await RunGitAsync(worktreePath, token, "symbolic-ref", "HEAD").ConfigureAwait(false)).Trim();
                string restored = (await RunGitAsync(worktreePath, token, "rev-parse", "HEAD").ConfigureAwait(false)).Trim();
                if (!String.Equals(attached, reference, StringComparison.Ordinal) || !String.Equals(restored, head, StringComparison.Ordinal))
                    throw new InvalidOperationException("worktree_reconstruction_ref_changed");
            }
            finally { repoLock.Release(); }
        }

        private static void RequireMissingWorktreePath(string worktreePath)
        {
            if (Directory.Exists(worktreePath) || File.Exists(worktreePath)
                || new DirectoryInfo(worktreePath).LinkTarget != null || new FileInfo(worktreePath).LinkTarget != null)
                throw new InvalidOperationException("worktree_reconstruction_path_exists");
        }

        /// <summary>
        /// Prune stale worktree registrations.
        /// </summary>
        public async Task PruneWorktreesAsync(string repoPath, CancellationToken token = default)
        {
            if (String.IsNullOrEmpty(repoPath)) throw new ArgumentNullException(nameof(repoPath));

            _Logging.Debug(_Header + "pruning stale worktrees in " + repoPath);
            await RunGitAsync(repoPath, "worktree", "prune").ConfigureAwait(false);
        }

        /// <summary>
        /// Enable auto-merge on a pull request using the gh CLI.
        /// </summary>
        public async Task EnableAutoMergeAsync(string worktreePath, string prUrl, CancellationToken token = default)
        {
            if (String.IsNullOrEmpty(worktreePath)) throw new ArgumentNullException(nameof(worktreePath));
            if (String.IsNullOrEmpty(prUrl)) throw new ArgumentNullException(nameof(prUrl));

            _Logging.Info(_Header + "enabling auto-merge for PR: " + prUrl);
            await RunProcessAsync(worktreePath, "gh", "pr", "merge", prUrl, "--merge", "--auto").ConfigureAwait(false);
        }

        /// <summary>
        /// Merge a branch from a source repository into a target branch of a working directory.
        /// </summary>
        public Task MergeBranchLocalAsync(string targetWorkDir, string sourceRepoPath, string branchName, string? targetBranch = null, string? commitMessage = null, CancellationToken token = default)
        {
            return MergeBranchLocalCoreAsync(targetWorkDir, sourceRepoPath, branchName, targetBranch, commitMessage, false, null, true, token);
        }

        /// <inheritdoc />
        public Task MergeBranchLocalWithPolicyAsync(string targetWorkDir, string sourceRepoPath, string branchName,
            string? targetBranch, string? commitMessage, bool autoResolveAddOnlyMarkdown, Action<string>? resolved = null,
            CancellationToken token = default)
        {
            return MergeBranchLocalCoreAsync(targetWorkDir, sourceRepoPath, branchName, targetBranch, commitMessage,
                autoResolveAddOnlyMarkdown, resolved, false, token);
        }

        private async Task MergeBranchLocalCoreAsync(string targetWorkDir, string sourceRepoPath, string branchName,
            string? targetBranch, string? commitMessage, bool autoResolveAddOnlyMarkdown, Action<string>? resolved,
            bool legacyChangelogOnly, CancellationToken token)
        {
            if (String.IsNullOrEmpty(targetWorkDir)) throw new ArgumentNullException(nameof(targetWorkDir));
            if (String.IsNullOrEmpty(sourceRepoPath)) throw new ArgumentNullException(nameof(sourceRepoPath));
            if (String.IsNullOrEmpty(branchName)) throw new ArgumentNullException(nameof(branchName));

            _Logging.Info(_Header + "merging branch " + branchName + " from " + sourceRepoPath + " into " + targetWorkDir);
            await EnsureTrackedFilesCleanAsync(targetWorkDir, token).ConfigureAwait(false);

            // Ensure we are on the correct target branch before merging.
            // Without this, a previous fetch/merge could leave HEAD on a different branch,
            // causing subsequent merges to target the wrong branch.
            if (!String.IsNullOrEmpty(targetBranch))
            {
                await EnsureTargetBranchCheckedOutAsync(targetWorkDir, sourceRepoPath, targetBranch, token).ConfigureAwait(false);
            }

            // Fetch the specific branch from the bare repo using explicit refspec
            // Branch names with slashes (e.g. armada/claude-code-1/msn_xxx) require
            // the full refs/heads/ prefix to resolve correctly from bare repos.
            string fetchedBranchRef = await FetchBranchIntoLocalRefAsync(targetWorkDir, sourceRepoPath, branchName, token).ConfigureAwait(false);

            // Merge the fetched local ref into the current branch.
            // Using a concrete ref avoids FETCH_HEAD resolution issues across separate git
            // invocations and keeps landing stable even when the target checkout is a worktree.
            // When the source and target branch names match, this is a checkout reconciliation
            // after a LocalMerge. It must remain a fast-forward so Armada never manufactures a
            // second merge commit in the configured working directory.
            bool fastForwardOnly = !String.IsNullOrEmpty(targetBranch)
                && String.Equals(branchName, targetBranch, StringComparison.Ordinal);
            string message = commitMessage ?? ("Merge armada mission: " + branchName);
            try
            {
                if (fastForwardOnly)
                {
                    await RunGitAsync(targetWorkDir, token, "merge", "--ff-only", fetchedBranchRef).ConfigureAwait(false);
                    _Logging.Info(_Header + "fast-forwarded " + targetBranch + " in " + targetWorkDir + " from " + sourceRepoPath);
                    return;
                }

                try
                {
                    await RunGitAsync(targetWorkDir, token, "merge", fetchedBranchRef, "--no-edit", "-m", message).ConfigureAwait(false);
                }
                catch (InvalidOperationException ex) when (ex.Message.Contains("refusing to merge unrelated histories", StringComparison.OrdinalIgnoreCase))
                {
                    _Logging.Warn(_Header + "merge reported unrelated histories for " + branchName + ", retrying with --allow-unrelated-histories");
                    await RunGitAsync(targetWorkDir, token, "merge", fetchedBranchRef, "--no-edit", "--allow-unrelated-histories", "-m", message).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if ((autoResolveAddOnlyMarkdown || legacyChangelogOnly) && await TryResolveChangelogConflictAsync(targetWorkDir, branchName, resolved, legacyChangelogOnly, token).ConfigureAwait(false))
                {
                    _Logging.Info(_Header + "merged " + branchName + " into " + targetWorkDir + (legacyChangelogOnly ? " keeping both sides of CHANGELOG.md" : " keeping both sides of add-only Markdown conflicts"));
                    return;
                }

                await RestoreAfterFailedMergeAsync(targetWorkDir, sourceRepoPath, targetBranch, token).ConfigureAwait(false);
                throw;
            }
            catch
            {
                await RestoreAfterFailedMergeAsync(targetWorkDir, sourceRepoPath, targetBranch, token).ConfigureAwait(false);
                throw;
            }

            _Logging.Info(_Header + "merged " + branchName + " into " + targetWorkDir + (String.IsNullOrEmpty(targetBranch) ? "" : " (target: " + targetBranch + ")"));
        }

        /// <summary>
        /// Pull latest changes from remote into a working directory.
        /// </summary>
        public async Task PullAsync(string workingDirectory, CancellationToken token = default)
        {
            if (String.IsNullOrEmpty(workingDirectory)) throw new ArgumentNullException(nameof(workingDirectory));

            _Logging.Info(_Header + "pulling latest in " + workingDirectory);
            await RunGitAsync(workingDirectory, "pull").ConfigureAwait(false);
        }

        /// <inheritdoc />
        public async Task PullFastForwardOnlyAsync(string workingDirectory, CancellationToken token = default)
        {
            if (String.IsNullOrEmpty(workingDirectory)) throw new ArgumentNullException(nameof(workingDirectory));

            _Logging.Info(_Header + "pulling latest with fast-forward only in " + workingDirectory);
            await RunGitAsync(workingDirectory, token, "pull", "--ff-only").ConfigureAwait(false);
        }

        /// <inheritdoc />
        public async Task<string?> GetCurrentBranchAsync(string workingDirectory, CancellationToken token = default)
        {
            if (String.IsNullOrEmpty(workingDirectory)) throw new ArgumentNullException(nameof(workingDirectory));

            string branch = (await RunGitAsync(workingDirectory, token, "rev-parse", "--abbrev-ref", "HEAD").ConfigureAwait(false)).Trim();
            return String.IsNullOrEmpty(branch) ? null : branch;
        }

        /// <inheritdoc />
        public async Task<bool> IsWorkingDirectoryCleanAsync(string workingDirectory, CancellationToken token = default)
        {
            if (String.IsNullOrEmpty(workingDirectory)) throw new ArgumentNullException(nameof(workingDirectory));

            string status = (await RunGitAsync(workingDirectory, token, "status", "--porcelain").ConfigureAwait(false)).Trim();
            return String.IsNullOrWhiteSpace(status);
        }

        /// <inheritdoc />
        public async Task<bool> HasUncommittedTrackedChangesAsync(string workingDirectory, CancellationToken token = default)
        {
            if (String.IsNullOrEmpty(workingDirectory)) throw new ArgumentNullException(nameof(workingDirectory));

            string status = (await RunGitAsync(workingDirectory, token, "status", "--porcelain", "--untracked-files=no").ConfigureAwait(false)).Trim();
            return !String.IsNullOrWhiteSpace(status);
        }

        /// <summary>
        /// Check if a pull request has been merged, routing to gh or glab based on the PR URL host.
        /// </summary>
        public async Task<bool> IsPrMergedAsync(string workingDirectory, string prUrl, CancellationToken token = default)
        {
            if (String.IsNullOrEmpty(workingDirectory)) throw new ArgumentNullException(nameof(workingDirectory));
            if (String.IsNullOrEmpty(prUrl)) throw new ArgumentNullException(nameof(prUrl));

            if (_PrServiceFactory == null)
            {
                _Logging.Warn(_Header + "IsPrMergedAsync: no PR service factory configured, returning false for " + prUrl);
                return false;
            }

            PullRequestPlatform platform;
            try
            {
                platform = OriginUrlParser.GetPlatform(prUrl);
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "IsPrMergedAsync: cannot detect platform for " + prUrl + ": " + ex.Message);
                return false;
            }

            IPullRequestService svc = _PrServiceFactory(platform, workingDirectory);
            try
            {
                return await svc.IsMergedAsync(prUrl, token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "IsPrMergedAsync: CLI check failed for " + prUrl + ": " + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// Get the committed branch diff against the base branch.
        /// </summary>
        public async Task<string> DiffAsync(string worktreePath, string baseBranch = "main", CancellationToken token = default)
        {
            if (String.IsNullOrEmpty(worktreePath)) throw new ArgumentNullException(nameof(worktreePath));

            _Logging.Debug(_Header + "diffing worktree " + worktreePath + " against " + baseBranch);

            // Diff committed changes on the current branch vs the base branch. Only a missing merge
            // base has a substitute diff; any other failure surfaces, because a different diff (the
            // working tree against HEAD) would present unrelated content as the branch's change.
            try
            {
                return await RunGitAsync(worktreePath, token, "diff", baseBranch + "...HEAD").ConfigureAwait(false);
            }
            catch (InvalidOperationException ex) when (IsNoMergeBase(ex))
            {
                // Branches with unrelated history still need a stable diff snapshot for landing.
                // Fall back to a direct tree-to-tree comparison against the base tip.
                return await RunGitAsync(worktreePath, token, "diff", baseBranch + "..HEAD").ConfigureAwait(false);
            }
        }

        /// <inheritdoc />
        public async Task<string> DiffWorkingTreeAsync(string worktreePath, string baseBranch = "main", CancellationToken token = default)
        {
            if (String.IsNullOrEmpty(worktreePath)) throw new ArgumentNullException(nameof(worktreePath));
            if (String.IsNullOrWhiteSpace(baseBranch)) throw new ArgumentNullException(nameof(baseBranch));
            // Resolve first so an invalid base stays an error and cannot become a Git option.
            string baseline = (await RunGitAsync(worktreePath, token, "rev-parse", "--verify", "--end-of-options", baseBranch + "^{commit}").ConfigureAwait(false)).Trim();
            try
            {
                return await RunGitAsync(worktreePath, token, "diff", "--no-ext-diff", "--no-textconv", "--merge-base", baseline, "--").ConfigureAwait(false);
            }
            catch (InvalidOperationException ex) when (IsNoMergeBase(ex))
            {
                // Unrelated histories have no common ancestor; compare the base tree to the live tree.
                return await RunGitAsync(worktreePath, token, "diff", "--no-ext-diff", "--no-textconv", baseline, "--").ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Get the HEAD commit hash of a worktree.
        /// </summary>
        public async Task<string?> GetHeadCommitHashAsync(string worktreePath, CancellationToken token = default)
        {
            if (String.IsNullOrEmpty(worktreePath)) return null;

            try
            {
                string result = await RunGitAsync(worktreePath, "rev-parse", "HEAD").ConfigureAwait(false);
                return result.Trim();
            }
            catch
            {
                return null;
            }
        }

        /// <inheritdoc />
        public async Task<IReadOnlyList<string>> GetConflictedFilesAsync(string worktreePath, CancellationToken token = default)
        {
            if (String.IsNullOrEmpty(worktreePath)) throw new ArgumentNullException(nameof(worktreePath));

            try
            {
                // -z emits each path as one raw field. A name that contains a newline, a quotation mark,
                // or any other character Git would C-quote stays a single path.
                string output = await RunGitAsync(worktreePath, token, "diff", "--name-only", "-z", "--diff-filter=U").ConfigureAwait(false);
                List<string> files = new List<string>();
                foreach (string path in GitDiffPaths.SplitNulSeparated(output))
                {
                    if (path.Length > 0) files.Add(path);
                }
                return files;
            }
            catch (Exception ex)
            {
                _Logging.Debug(_Header + "could not list conflicted files in " + worktreePath + ": " + ex.Message);
                return new List<string>();
            }
        }

        /// <inheritdoc />
        public async Task<IReadOnlyList<string>> GetChangedFilesSinceAsync(string worktreePath, string startCommit, CancellationToken token = default)
        {
            if (String.IsNullOrEmpty(worktreePath)) throw new ArgumentNullException(nameof(worktreePath));
            if (String.IsNullOrEmpty(startCommit)) throw new ArgumentNullException(nameof(startCommit));

            HashSet<string> changedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            string committedOutput = await RunGitAsync(worktreePath, token, "diff", "--name-only", "--no-renames", "-z", startCommit + "..HEAD").ConfigureAwait(false);
            AddChangedPaths(committedOutput, changedFiles);

            string workingTreeOutput = await RunGitAsync(worktreePath, token, "diff", "--name-only", "--no-renames", "-z", "HEAD").ConfigureAwait(false);
            AddChangedPaths(workingTreeOutput, changedFiles);

            string untrackedOutput = await RunGitAsync(worktreePath, token, "ls-files", "-z", "--others", "--exclude-standard").ConfigureAwait(false);
            HashSet<string> untrackedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            AddChangedPaths(untrackedOutput, untrackedFiles);
            foreach (string untracked in untrackedFiles)
            {
                // Untracked scratch files (editor backups, merge leftovers) are not proof of work.
                if (!ScratchFileMatcher.IsScratchFile(untracked)) changedFiles.Add(untracked);
            }

            return changedFiles
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        /// <inheritdoc />
        public async Task<ChangedPathsRead> ReadChangedPathsBetweenCommitsAsync(string repoPath, string fromCommit, string toCommit, CancellationToken token = default)
        {
            if (String.IsNullOrEmpty(repoPath)) throw new ArgumentNullException(nameof(repoPath));
            if (String.IsNullOrWhiteSpace(fromCommit)) throw new ArgumentNullException(nameof(fromCommit));
            if (String.IsNullOrWhiteSpace(toCommit)) throw new ArgumentNullException(nameof(toCommit));

            try
            {
                HashSet<string> changedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                string output = await RunGitAsync(repoPath, token, "diff", "--name-only", "--no-renames", "-z", fromCommit.Trim(), toCommit.Trim()).ConfigureAwait(false);
                AddChangedPaths(output, changedFiles);
                return ChangedPathsRead.FromPaths(changedFiles.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToList());
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                return ChangedPathsRead.Unavailable(
                    "could not read changed paths between " + fromCommit.Trim() + " and " + toCommit.Trim() + " in " + repoPath + ": " + ex.GetType().Name + ": " + ex.Message);
            }
        }

        /// <inheritdoc />
        public async Task<IReadOnlyList<string>> ReadChangedPathsAgainstBaseAsync(string worktreePath, string baseBranch = "main", CancellationToken token = default)
        {
            if (String.IsNullOrEmpty(worktreePath)) throw new ArgumentNullException(nameof(worktreePath));

            string effectiveBase = String.IsNullOrWhiteSpace(baseBranch) ? "main" : baseBranch.Trim();
            HashSet<string> changedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // The symmetric-difference form lists what the tip added over the base's merge point,
            // which is the change the mission introduced. A merge base is required; a branch with
            // unrelated history falls back to a direct comparison. Renames are split into a delete
            // and an add so both the old and the new name are reported.
            string output;
            try
            {
                output = await RunGitAsync(worktreePath, token, "diff", "--name-only", "--no-renames", "-z", effectiveBase + "...HEAD").ConfigureAwait(false);
            }
            catch (InvalidOperationException ex) when (IsNoMergeBase(ex))
            {
                output = await RunGitAsync(worktreePath, token, "diff", "--name-only", "--no-renames", "-z", effectiveBase + "..HEAD").ConfigureAwait(false);
            }

            AddChangedPaths(output, changedFiles);
            return changedFiles
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        /// <inheritdoc />
        public async Task<bool> IsPathTrackedAsync(string worktreePath, string relativePath, CancellationToken token = default)
        {
            if (String.IsNullOrEmpty(worktreePath)) throw new ArgumentNullException(nameof(worktreePath));
            if (String.IsNullOrEmpty(relativePath)) return false;

            try
            {
                string output = await RunGitAsync(worktreePath, token, "ls-files", "--error-unmatch", "--", relativePath).ConfigureAwait(false);
                return !String.IsNullOrWhiteSpace(output);
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not determine tracked status of " + relativePath +
                    " in " + worktreePath + ": " + ex.Message);
                return false;
            }
        }

        /// <inheritdoc />
        public async Task<string?> GetRevisionShaAsync(string repoPath, string revision, CancellationToken token = default)
        {
            if (String.IsNullOrEmpty(repoPath)) return null;
            if (String.IsNullOrEmpty(revision)) return null;

            try
            {
                string output = await RunGitAsync(repoPath, token, "rev-parse", "--short", revision).ConfigureAwait(false);
                string trimmed = output.Trim();
                return String.IsNullOrEmpty(trimmed) ? null : trimmed;
            }
            catch (Exception ex)
            {
                _Logging.Debug(_Header + "could not resolve revision " + revision + " in " + repoPath + ": " + ex.Message);
                return null;
            }
        }

        /// <inheritdoc />
        public async Task<string?> GetRevisionCommitShaAsync(string repoPath, string revision, CancellationToken token = default)
        {
            if (String.IsNullOrEmpty(repoPath)) return null;
            if (String.IsNullOrEmpty(revision)) return null;

            try
            {
                string output = await RunGitAsync(
                    repoPath,
                    token,
                    "rev-parse",
                    "--verify",
                    "--end-of-options",
                    revision + "^{commit}").ConfigureAwait(false);
                string trimmed = output.Trim();
                return String.IsNullOrEmpty(trimmed) ? null : trimmed;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _Logging.Debug(_Header + "could not verify commit " + revision + " in " + repoPath + ": " + ex.Message);
                return null;
            }
        }

        /// <inheritdoc />
        public async Task<DateTime?> GetCommitTimeUtcAsync(string repoPath, string revision, CancellationToken token = default)
        {
            if (String.IsNullOrEmpty(repoPath)) return null;
            if (String.IsNullOrEmpty(revision)) return null;

            try
            {
                string output = await RunGitAsync(
                    repoPath,
                    token,
                    "log",
                    "-1",
                    "--format=%ct",
                    "--end-of-options",
                    revision).ConfigureAwait(false);
                if (!Int64.TryParse(output.Trim(), out long seconds)) return null;
                return DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _Logging.Debug(_Header + "could not read the commit time of " + revision + " in " + repoPath + ": " + ex.Message);
                return null;
            }
        }

        /// <inheritdoc />
        public async Task<IReadOnlyList<GitAnchorCommit>> GetCommitsTouchingPathAsync(
            string worktreePath,
            string relativePath,
            int maxCount,
            CancellationToken token = default)
        {
            List<GitAnchorCommit> commits = new List<GitAnchorCommit>();

            if (String.IsNullOrEmpty(worktreePath)) return commits;
            if (String.IsNullOrEmpty(relativePath)) return commits;
            if (maxCount <= 0) return commits;

            // Unit separator between fields: a commit subject can hold any punctuation, so a printable
            // delimiter would split the wrong line eventually.
            string output = await RunGitAsync(
                worktreePath,
                token,
                "log",
                "-n",
                maxCount.ToString(),
                "--format=%h%x1f%s%x1f%ad",
                "--date=short",
                "--",
                relativePath).ConfigureAwait(false);

            string[] lines = output.Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string line in lines)
            {
                string[] fields = line.Split('\u001f');
                if (fields.Length < 3) continue;

                GitAnchorCommit commit = new GitAnchorCommit();
                commit.Sha = fields[0].Trim();
                commit.Subject = fields[1];
                commit.DateUtc = fields[2].Trim();
                commits.Add(commit);
            }

            return commits;
        }

        /// <inheritdoc />
        public async Task<bool> PathExistsOnRevisionAsync(
            string worktreePath,
            string revision,
            string relativePath,
            CancellationToken token = default)
        {
            if (String.IsNullOrEmpty(worktreePath)) return false;
            if (String.IsNullOrEmpty(relativePath)) return false;

            string effectiveRevision = String.IsNullOrEmpty(revision) ? "HEAD" : revision;

            try
            {
                string output = await RunGitAsync(
                    worktreePath,
                    token,
                    "ls-tree",
                    "-r",
                    "--name-only",
                    effectiveRevision,
                    "--",
                    relativePath).ConfigureAwait(false);

                return !String.IsNullOrWhiteSpace(output);
            }
            catch (Exception ex)
            {
                _Logging.Debug(_Header + "could not test path " + relativePath + " on " + effectiveRevision +
                    " in " + worktreePath + ": " + ex.Message);
                return false;
            }
        }

        /// <inheritdoc />
        public async Task<string?> ResolveTrackedPathSuffixAsync(
            string worktreePath,
            string revision,
            string relativePath,
            CancellationToken token = default)
        {
            if (String.IsNullOrEmpty(worktreePath)) return null;
            if (String.IsNullOrWhiteSpace(relativePath)) return null;

            string effectiveRevision = String.IsNullOrEmpty(revision) ? "HEAD" : revision;
            string needle = relativePath.Trim().TrimStart('/');
            if (needle.Length == 0) return null;

            try
            {
                // git ls-tree does NOT support the ':(glob)' pathspec magic ("pathspec magic not
                // supported by this command: 'glob'"), so a glob pathspec makes ls-tree throw and
                // every bare-name resolution fails -- a file present under a nested project path but
                // cited by its bare name is then reported absent, which costs the captain a
                // verification round trip. List the tracked paths at the revision and match the
                // suffix in-process instead, through the shared matcher: files and directories,
                // then ignoring case, and only a unique candidate resolves.
                string output = await RunGitAsync(
                    worktreePath,
                    token,
                    "ls-tree",
                    "-r",
                    "--name-only",
                    effectiveRevision).ConfigureAwait(false);

                string[] lines = output.Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                return TrackedPathMatcher.Match(lines, needle).Path;
            }
            catch (Exception ex)
            {
                _Logging.Debug(_Header + "could not resolve path suffix " + needle + " on " + effectiveRevision +
                    " in " + worktreePath + ": " + ex.Message);
                return null;
            }
        }

        /// <inheritdoc />
        public async Task<List<string>> ListTrackedPathCandidatesAsync(
            string worktreePath,
            string revision,
            string relativePath,
            CancellationToken token = default)
        {
            if (String.IsNullOrEmpty(worktreePath) || String.IsNullOrWhiteSpace(relativePath)) return new List<string>();
            string effectiveRevision = String.IsNullOrEmpty(revision) ? "HEAD" : revision;
            try
            {
                string output = await RunGitAsync(worktreePath, token, "ls-tree", "-r", "--name-only", effectiveRevision).ConfigureAwait(false);
                string[] lines = output.Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                return TrackedPathMatcher.FileCandidates(lines, relativePath);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _Logging.Debug(_Header + "could not list path candidates for " + relativePath + " on " + effectiveRevision +
                    " in " + worktreePath + ": " + ex.Message);
                return new List<string>();
            }
        }

        /// <inheritdoc />
        public async Task<GitAnchorPriorArt> SearchTrackedContentAsync(
            string worktreePath,
            string term,
            int maxSamples,
            CancellationToken token = default)
        {
            GitAnchorPriorArt result = new GitAnchorPriorArt();
            result.Term = term ?? "";

            if (String.IsNullOrEmpty(worktreePath)) return result;
            if (String.IsNullOrWhiteSpace(term)) return result;

            // git grep exits 1 when nothing matches, which RunGitAsync surfaces as a thrown
            // InvalidOperationException. The caller establishes that the repository answers git before
            // calling this, so a throw here means no match rather than a broken checkout. Without that
            // ordering a failed search would render as "verified absent", which is a false fact and
            // exactly the kind a captain acts on without re-checking.
            List<string> matchingFiles = new List<string>();

            try
            {
                string fileOutput = await RunGitAsync(
                    worktreePath,
                    token,
                    "grep",
                    "--files-with-matches",
                    "-I",
                    "--fixed-strings",
                    "--",
                    term).ConfigureAwait(false);

                string[] fileLines = fileOutput.Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                foreach (string fileLine in fileLines)
                {
                    string trimmed = fileLine.Trim();
                    if (!String.IsNullOrEmpty(trimmed)) matchingFiles.Add(trimmed.Replace('\\', '/'));
                }
            }
            catch (Exception)
            {
                return result;
            }

            if (matchingFiles.Count == 0) return result;

            result.Found = true;
            result.MatchingFileCount = matchingFiles.Count;

            if (maxSamples <= 0) return result;

            try
            {
                string lineOutput = await RunGitAsync(
                    worktreePath,
                    token,
                    "grep",
                    "--line-number",
                    "-I",
                    "--fixed-strings",
                    "--max-count=1",
                    "--",
                    term).ConfigureAwait(false);

                string[] hitLines = lineOutput.Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                foreach (string hitLine in hitLines)
                {
                    // "path:line:content" -- keep the location, drop the content. The content is the
                    // captain's to read from the file if the location looks relevant.
                    int firstColon = hitLine.IndexOf(':');
                    if (firstColon <= 0) continue;
                    int secondColon = hitLine.IndexOf(':', firstColon + 1);
                    if (secondColon <= firstColon) continue;

                    result.SampleLocations.Add(hitLine.Substring(0, secondColon).Replace('\\', '/'));
                    if (result.SampleLocations.Count >= maxSamples) break;
                }
            }
            catch (Exception ex)
            {
                _Logging.Debug(_Header + "could not sample match locations for '" + term +
                    "' in " + worktreePath + ": " + ex.Message);
            }

            return result;
        }

        /// <summary>
        /// Delete a local branch from a repository.
        /// </summary>
        public async Task DeleteLocalBranchAsync(string repoPath, string branchName, CancellationToken token = default, [System.Runtime.CompilerServices.CallerMemberName] string caller = "")
        {
            if (String.IsNullOrEmpty(repoPath)) throw new ArgumentNullException(nameof(repoPath));
            if (String.IsNullOrEmpty(branchName)) throw new ArgumentNullException(nameof(branchName));

            RefDeletionPolicy.RequireManaged(branchName);

            _Logging.Debug(_Header + "deleting branch " + branchName + " from " + repoPath);
            await RunGitAsync(repoPath, "branch", "-D", branchName).ConfigureAwait(false);
            await RecordRefDeletionAsync(repoPath, branchName, caller, null, token).ConfigureAwait(false);
        }

        /// <inheritdoc />
        public async Task DeleteRemoteBranchAsync(string repoPath, string branchName, CancellationToken token = default, [System.Runtime.CompilerServices.CallerMemberName] string caller = "")
        {
            if (String.IsNullOrEmpty(repoPath)) throw new ArgumentNullException(nameof(repoPath));
            if (String.IsNullOrEmpty(branchName)) throw new ArgumentNullException(nameof(branchName));

            RefDeletionPolicy.RequireManaged(branchName);

            _Logging.Debug(_Header + "deleting remote branch " + branchName + " from origin");
            try
            {
                await RunGitAsync(repoPath, "push", "origin", "--delete", branchName).ConfigureAwait(false);
                await RecordRefDeletionAsync(repoPath, branchName, caller, "origin", token).ConfigureAwait(false);
            }
            catch (Exception ex) when (GitRemoteRefRule.IsRemoteRefAbsent(ex.Message))
            {
                // A branch origin does not hold is already in the state the delete asks for. Any other
                // failure (unreachable origin, rejected push, authentication) still propagates.
                _Logging.Info(_Header + "remote branch " + branchName + " is already absent from origin; nothing to delete");
            }
        }

        /// <summary>
        /// Check if a path is a valid git repository.
        /// </summary>
        public async Task<bool> IsRepositoryAsync(string path, CancellationToken token = default)
        {
            if (String.IsNullOrEmpty(path)) return false;

            try
            {
                await RunGitAsync(path, "rev-parse", "--git-dir").ConfigureAwait(false);
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Check if a local branch exists in the repository.
        /// </summary>
        public async Task<bool> BranchExistsAsync(string repoPath, string branchName, CancellationToken token = default)
        {
            if (String.IsNullOrEmpty(repoPath)) throw new ArgumentNullException(nameof(repoPath));
            if (String.IsNullOrEmpty(branchName)) throw new ArgumentNullException(nameof(branchName));

            try
            {
                string result = await RunGitAsync(repoPath, "branch", "--list", branchName).ConfigureAwait(false);
                return !String.IsNullOrWhiteSpace(result);
            }
            catch
            {
                return false;
            }
        }

        /// <inheritdoc />
        public async Task<IReadOnlyList<GitRefTip>> EnumerateRefTipsAsync(string repoPath, string refPrefix, CancellationToken token = default)
        {
            if (String.IsNullOrEmpty(repoPath)) throw new ArgumentNullException(nameof(repoPath));
            if (String.IsNullOrEmpty(refPrefix)) throw new ArgumentNullException(nameof(refPrefix));

            string format = "%(refname)\x1f%(objectname)\x1f%(committerdate:unix)";
            string output = await RunGitAsync(repoPath, token, "for-each-ref", "--format=" + format, refPrefix).ConfigureAwait(false);

            List<GitRefTip> tips = new List<GitRefTip>();
            foreach (string line in output.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                string[] parts = line.Split('\x1f');
                if (parts.Length < 2) continue;
                string refName = parts[0].Trim();
                if (!refName.StartsWith(refPrefix, StringComparison.Ordinal)) continue;

                GitRefTip tip = new GitRefTip { RefName = refName, CommitSha = parts[1].Trim() };
                if (parts.Length > 2 && Int64.TryParse(parts[2].Trim(), out long seconds))
                {
                    tip.CommitUtc = DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime;
                }
                tips.Add(tip);
            }

            return tips;
        }

        /// <inheritdoc />
        public async Task<IReadOnlyList<GitRefTip>> EnumerateRemoteRefTipsAsync(string repoPath, string remoteName = "origin", CancellationToken token = default)
        {
            if (String.IsNullOrEmpty(repoPath)) throw new ArgumentNullException(nameof(repoPath));
            if (String.IsNullOrEmpty(remoteName)) throw new ArgumentNullException(nameof(remoteName));

            string output = await RunGitAsync(repoPath, token, "ls-remote", "--refs", remoteName).ConfigureAwait(false);

            List<GitRefTip> tips = new List<GitRefTip>();
            foreach (string line in output.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                string[] parts = line.Split('\t');
                if (parts.Length < 2) continue;
                string sha = parts[0].Trim();
                string refName = parts[1].Trim();
                if (sha.Length == 0 || !refName.StartsWith("refs/", StringComparison.Ordinal)) continue;
                tips.Add(new GitRefTip { RefName = refName, CommitSha = sha });
            }

            return tips;
        }

        /// <inheritdoc />
        public async Task<DateTime?> TryGetCommitTimeUtcAsync(string repoPath, string commitSha, CancellationToken token = default)
        {
            if (String.IsNullOrEmpty(repoPath)) throw new ArgumentNullException(nameof(repoPath));
            if (String.IsNullOrEmpty(commitSha)) throw new ArgumentNullException(nameof(commitSha));

            try
            {
                string output = await RunGitAsync(repoPath, token, "log", "-1", "--format=%ct", commitSha + "^{commit}").ConfigureAwait(false);
                if (Int64.TryParse(output.Trim(), out long seconds))
                {
                    return DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime;
                }
                _Logging.Debug(_Header + "unreadable commit time for " + commitSha + " in " + repoPath + ": '" + output.Trim() + "'");
                return null;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // A commit the repository does not hold has no readable time; callers keep such refs.
                _Logging.Debug(_Header + "no commit time for " + commitSha + " in " + repoPath + ": " + ex.Message);
                return null;
            }
        }

        private async Task RecordRefDeletionAsync(string repoPath, string reference, string caller, string? remote, CancellationToken token)
        {
            if (_Database == null) return;
            ArmadaEvent deleted = new ArmadaEvent("git.ref_deleted",
                "Deleted " + reference + " in " + repoPath + " by " + caller + (remote == null ? String.Empty : " on remote " + remote));
            string commonDirectory = (await RunGitAsync(repoPath, token, "rev-parse", "--path-format=absolute", "--git-common-dir").ConfigureAwait(false)).Trim();
            List<Vessel> vessels = await _Database.Vessels.EnumerateAsync(token).ConfigureAwait(false);
            Vessel? owner = vessels.FirstOrDefault(vessel =>
                String.Equals(vessel.LocalPath, repoPath, StringComparison.Ordinal)
                || String.Equals(vessel.LocalPath, commonDirectory, StringComparison.Ordinal)
                || String.Equals(vessel.WorkingDirectory, repoPath, StringComparison.Ordinal));
            if (owner != null)
            {
                deleted.TenantId = owner.TenantId;
                deleted.UserId = owner.UserId;
                deleted.VesselId = owner.Id;
            }
            deleted.EntityType = "git_ref";
            deleted.EntityId = reference;
            await _Database.Events.CreateAsync(deleted, token).ConfigureAwait(false);
        }

        /// <inheritdoc />
        public async Task DeleteRefIfAtAsync(string repoPath, string refName, string expectedSha, CancellationToken token = default, [System.Runtime.CompilerServices.CallerMemberName] string caller = "")
        {
            if (String.IsNullOrEmpty(repoPath)) throw new ArgumentNullException(nameof(repoPath));
            if (String.IsNullOrEmpty(refName)) throw new ArgumentNullException(nameof(refName));
            if (String.IsNullOrEmpty(expectedSha)) throw new ArgumentNullException(nameof(expectedSha));

            RefDeletionPolicy.RequireManaged(refName);

            _Logging.Debug(_Header + "deleting ref " + refName + " at " + expectedSha + " from " + repoPath);
            await RunGitAsync(repoPath, token, "update-ref", "-d", refName, expectedSha).ConfigureAwait(false);
            await RecordRefDeletionAsync(repoPath, refName, caller, null, token).ConfigureAwait(false);
        }

        /// <inheritdoc />
        public async Task DeleteRemoteRefIfAtAsync(string repoPath, string remoteName, string refName, string expectedSha, CancellationToken token = default, [System.Runtime.CompilerServices.CallerMemberName] string caller = "")
        {
            if (String.IsNullOrEmpty(repoPath)) throw new ArgumentNullException(nameof(repoPath));
            if (String.IsNullOrEmpty(remoteName)) throw new ArgumentNullException(nameof(remoteName));
            if (String.IsNullOrEmpty(refName)) throw new ArgumentNullException(nameof(refName));
            if (String.IsNullOrEmpty(expectedSha)) throw new ArgumentNullException(nameof(expectedSha));

            RefDeletionPolicy.RequireManaged(refName);

            _Logging.Debug(_Header + "deleting remote ref " + refName + " at " + expectedSha + " from " + remoteName);
            await RunGitAsync(repoPath, token, "push", "--force-with-lease=" + refName + ":" + expectedSha, remoteName, ":" + refName).ConfigureAwait(false);
            await RecordRefDeletionAsync(repoPath, refName, caller, remoteName, token).ConfigureAwait(false);
        }

        /// <inheritdoc />
        public async Task<IReadOnlyList<string>> EnumerateLocalBranchesAsync(string repoPath, string? branchPrefix = null, CancellationToken token = default)
        {
            if (String.IsNullOrEmpty(repoPath)) throw new ArgumentNullException(nameof(repoPath));

            List<string> branches = new List<string>();
            string output;
            try
            {
                output = await RunGitAsync(repoPath, "for-each-ref", "--format=%(refname)", "refs/heads/").ConfigureAwait(false);
            }
            catch
            {
                // An unreadable or non-existent repository reports nothing rather than throwing, so a
                // reporting caller can degrade to "unknown" for one vessel instead of failing overall.
                return branches;
            }

            foreach (string line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                string branch = line.Trim();
                if (!branch.StartsWith("refs/heads/", StringComparison.Ordinal)) continue;
                branch = branch.Substring("refs/heads/".Length);
                if (String.IsNullOrEmpty(branch)) continue;
                if (!String.IsNullOrEmpty(branchPrefix) && !branch.StartsWith(branchPrefix, StringComparison.Ordinal)) continue;
                branches.Add(branch);
            }

            return branches;
        }

        /// <summary>
        /// Lists local branches with tip metadata and divergence from the default branch.
        /// This method only reads refs and does not fetch or modify the repository.
        /// </summary>
        /// <param name="repoPath">Repository path.</param>
        /// <param name="defaultBranch">Configured default branch.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>Branch metadata ordered with the default branch first.</returns>
        public async Task<IReadOnlyList<BranchInfo>> ListBranchesAsync(string repoPath, string defaultBranch = "main", CancellationToken token = default)
        {
            if (String.IsNullOrWhiteSpace(repoPath)) throw new ArgumentNullException(nameof(repoPath));
            if (String.IsNullOrWhiteSpace(defaultBranch)) throw new ArgumentNullException(nameof(defaultBranch));

            string format = "%(refname)\x1f%(HEAD)\x1f%(objectname:short)\x1f%(committerdate:iso8601)\x1f%(contents:subject)";
            string raw = await RunGitAsync(repoPath, token, "for-each-ref", "--format=" + format, "refs/heads/").ConfigureAwait(false);
            List<BranchInfo> branches = new List<BranchInfo>();
            string[] lines = raw.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n', StringSplitOptions.RemoveEmptyEntries);
            foreach (string line in lines)
            {
                string[] parts = line.Split('\x1f');
                if (parts.Length < 3) continue;
                BranchInfo info = new BranchInfo();
                string fullRef = parts[0].Trim();
                if (!fullRef.StartsWith("refs/heads/", StringComparison.Ordinal)) continue;
                info.Name = fullRef.Substring("refs/heads/".Length);
                info.IsCurrent = parts.Length > 1 && parts[1].Trim() == "*";
                info.CommitHash = parts[2].Trim();
                if (parts.Length > 3 && DateTime.TryParse(parts[3].Trim(), out DateTime date)) info.CommitDate = date.ToUniversalTime();
                info.CommitSubject = parts.Length > 4 ? parts[4].Trim() : null;
                info.IsDefault = String.Equals(info.Name, defaultBranch, StringComparison.Ordinal);
                if (!info.IsDefault)
                {
                    try
                    {
                        string counts = await RunGitAsync(repoPath, token, "rev-list", "--left-right", "--count", "refs/heads/" + defaultBranch + "...refs/heads/" + info.Name).ConfigureAwait(false);
                        string[] countParts = counts.Trim().Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                        if (countParts.Length == 2 && Int32.TryParse(countParts[0], out int behind) && Int32.TryParse(countParts[1], out int ahead))
                        {
                            info.Behind = behind;
                            info.Ahead = ahead;
                        }
                        else info.DivergenceError = "Git returned an invalid divergence count.";
                    }
                    catch (InvalidOperationException)
                    {
                        info.DivergenceError = "Default branch is missing or the histories cannot be compared.";
                    }
                }
                branches.Add(info);
            }
            branches.Sort((left, right) =>
            {
                if (left.IsDefault && !right.IsDefault) return -1;
                if (!left.IsDefault && right.IsDefault) return 1;
                return String.Compare(left.Name, right.Name, StringComparison.Ordinal);
            });
            return branches;
        }

        /// <summary>
        /// Determines whether a repository is bare without changing repository state.
        /// </summary>
        /// <param name="repoPath">Repository path.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>True when the repository is bare.</returns>
        public async Task<bool> IsBareRepositoryAsync(string repoPath, CancellationToken token = default)
        {
            if (String.IsNullOrWhiteSpace(repoPath)) throw new ArgumentNullException(nameof(repoPath));
            string result = await RunGitAsync(repoPath, token, "rev-parse", "--is-bare-repository").ConfigureAwait(false);
            return String.Equals(result.Trim(), "true", StringComparison.OrdinalIgnoreCase);
        }

        /// <inheritdoc />
        /// <summary>
        /// Ancestry as a three-state answer read from the exit of <c>git merge-base --is-ancestor</c>:
        /// exit 0 is true, exit 1 with no error text is false, and every other outcome is null
        /// (unavailable). A missing ref or object, a corrupt history, a timeout, or a process that could
        /// not start is never reported as "not an ancestor". Caller cancellation reaches the git process
        /// and propagates as <see cref="OperationCanceledException"/>.
        /// </summary>
        /// <param name="repoPath">Repository or worktree path.</param>
        /// <param name="ancestorRef">The ref that should be contained.</param>
        /// <param name="descendantRef">The ref that should contain it.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>True, false, or null when ancestry could not be established.</returns>
        public async Task<bool?> TryIsAncestorAsync(string repoPath, string ancestorRef, string descendantRef, CancellationToken token = default)
        {
            if (String.IsNullOrEmpty(repoPath) || String.IsNullOrEmpty(ancestorRef) || String.IsNullOrEmpty(descendantRef)) return null;

            try
            {
                return await QueryAncestryAsync(repoPath, ancestorRef, descendantRef, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // A broken probe is not evidence that the base is wrong.
                _Logging.Warn(_Header + "ancestry of " + ancestorRef + " in " + descendantRef + " is unavailable in " + repoPath + ": " + ex.Message);
                return null;
            }
        }

        /// <inheritdoc />
        public async Task<string?> GetPatchIdAsync(string repoPath, string commit, CancellationToken token = default)
        {
            if (String.IsNullOrWhiteSpace(repoPath) || String.IsNullOrWhiteSpace(commit)) return null;
            string wanted = commit.Trim();

            try
            {
                // diff-tree is plumbing, so user diff settings do not change the patch text. A root commit has no first
                // parent and so no patch-id; that reads as "not proven", never as a match.
                BoundedProcessResult diff = await RunBoundedGitAsync(repoPath, null, token,
                    "diff-tree", "-r", "-p", "--no-color", "--no-ext-diff", "--no-textconv", "--end-of-options", wanted + "^1", wanted).ConfigureAwait(false);
                if (diff.ExitCode != 0 || diff.StandardOutputTruncated)
                {
                    _Logging.Warn(_Header + "patch of " + wanted + " is unavailable in " + repoPath + ": git diff-tree exited " + (diff.ExitCode ?? -1)
                        + (diff.StandardOutputTruncated ? " with its output over the limit" : String.Empty)
                        + (diff.StandardError.Trim().Length == 0 ? String.Empty : ": " + diff.StandardError.Trim()));
                    return null;
                }
                if (String.IsNullOrWhiteSpace(diff.StandardOutput)) return null;

                BoundedProcessResult id = await RunBoundedGitAsync(repoPath, diff.StandardOutput, token, "patch-id", "--stable").ConfigureAwait(false);
                if (id.ExitCode != 0 || id.StandardInputError != null)
                {
                    _Logging.Warn(_Header + "patch-id of " + wanted + " is unavailable in " + repoPath + ": git patch-id exited " + (id.ExitCode ?? -1)
                        + (id.StandardInputError == null ? String.Empty : ": " + id.StandardInputError));
                    return null;
                }
                string[] fields = id.StandardOutput.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                return fields.Length == 0 ? null : fields[0];
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "patch-id of " + wanted + " is unavailable in " + repoPath + ": " + ex.Message);
                return null;
            }
        }

        /// <inheritdoc />
        public async Task<bool?> TryBranchExistsAsync(string repoPath, string branchName, CancellationToken token = default)
        {
            if (String.IsNullOrWhiteSpace(repoPath) || String.IsNullOrWhiteSpace(branchName)) return null;
            string refName = "refs/heads/" + branchName.Trim();

            try
            {
                // for-each-ref exits 0 with no output for a ref that does not exist, and non-zero when the repository
                // cannot be read, so only a clean exit is an answer.
                BoundedProcessResult result = await RunBoundedGitAsync(repoPath, null, token, "for-each-ref", "--format=%(refname)", refName).ConfigureAwait(false);
                if (result.ExitCode != 0 || result.StandardOutputTruncated)
                {
                    _Logging.Warn(_Header + "presence of " + refName + " is unavailable in " + repoPath + ": git for-each-ref exited " + (result.ExitCode ?? -1)
                        + (result.StandardError.Trim().Length == 0 ? String.Empty : ": " + result.StandardError.Trim()));
                    return null;
                }
                foreach (string line in result.StandardOutput.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (String.Equals(line.Trim(), refName, StringComparison.Ordinal)) return true;
                }
                return false;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "presence of " + refName + " is unavailable in " + repoPath + ": " + ex.Message);
                return null;
            }
        }

        /// <inheritdoc />
        public async Task<IReadOnlyList<string>> FindCommitsByTrailerAsync(string repoPath, string revision, string trailerKey, string trailerValue, DateTime? sinceUtc, int maxCount, CancellationToken token = default)
        {
            return await TryFindCommitsByTrailerAsync(repoPath, revision, trailerKey, trailerValue, sinceUtc, maxCount, token).ConfigureAwait(false)
                ?? new List<string>();
        }

        /// <inheritdoc />
        public async Task RefreshRemoteTrackingBranchAsync(string repoPath, string branch, CancellationToken token = default)
        {
            if (String.IsNullOrWhiteSpace(repoPath)) throw new ArgumentException("Repository is required.", nameof(repoPath));
            if (String.IsNullOrWhiteSpace(branch) || branch.Contains(':') || branch.Any(Char.IsWhiteSpace))
                throw new ArgumentException("One branch name is required.", nameof(branch));
            await RunGitAsync(repoPath, token, "check-ref-format", "refs/heads/" + branch).ConfigureAwait(false);
            // Forced like the clone's own fetch refspec: a remote-tracking ref mirrors the remote, including a
            // rewritten branch, and only this one branch is written so other vessels on the clone are untouched.
            await RunGitAsync(repoPath, token, "fetch", "--no-tags", "origin",
                "+refs/heads/" + branch + ":refs/remotes/origin/" + branch).ConfigureAwait(false);
        }

        /// <inheritdoc />
        public async Task<IReadOnlyList<string>?> TryFindCommitsByTrailerAsync(string repoPath, string revision, string trailerKey, string trailerValue, DateTime? sinceUtc, int maxCount, CancellationToken token = default)
        {
            if (String.IsNullOrEmpty(repoPath)) throw new ArgumentNullException(nameof(repoPath));
            if (String.IsNullOrEmpty(revision)) throw new ArgumentNullException(nameof(revision));
            if (String.IsNullOrEmpty(trailerKey)) throw new ArgumentNullException(nameof(trailerKey));
            if (String.IsNullOrEmpty(trailerValue)) throw new ArgumentNullException(nameof(trailerValue));

            List<string> found = new List<string>();
            int limit = Math.Max(1, maxCount);
            if (String.IsNullOrWhiteSpace(await GetRevisionCommitShaAsync(repoPath, revision, token).ConfigureAwait(false))) return null;

            // The grep narrows the walk to messages that mention the value; the parsed trailers then decide, so a
            // message that only quotes the value in prose is not a match. The candidate window is wider than the
            // result limit for that reason.
            List<string> args = new List<string>
            {
                "log",
                revision,
                "--fixed-strings",
                "--grep=" + trailerValue,
                "--max-count=" + (limit * 4).ToString(System.Globalization.CultureInfo.InvariantCulture),
                "--format=%H%x09%(trailers:key=" + trailerKey + ",valueonly,separator=%x09)"
            };
            if (sinceUtc.HasValue)
                args.Add("--since=" + sinceUtc.Value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture));

            string output;
            try
            {
                output = await RunGitAsync(repoPath, token, args.ToArray()).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _Logging.Debug(_Header + "trailer search failed in " + repoPath + ": " + ex.Message);
                return null;
            }

            int candidates = 0;
            foreach (string rawLine in output.Replace("\r", String.Empty).Split('\n'))
            {
                if (String.IsNullOrWhiteSpace(rawLine)) continue;
                candidates++;
                string[] fields = rawLine.Split('\t');
                if (fields.Length < 2 || String.IsNullOrWhiteSpace(fields[0])) return null;
                bool matches = false;
                for (int i = 1; i < fields.Length; i++)
                {
                    if (String.Equals(fields[i].Trim(), trailerValue, StringComparison.Ordinal)) matches = true;
                }

                if (matches) found.Add(fields[0].Trim());
                if (found.Count >= limit) break;
            }

            // A full candidate window may hide an older exact trailer behind prose-only mentions.
            // In that case an empty match set is incomplete evidence, not a proved absence.
            return found.Count == 0 && candidates >= limit * 4 ? null : found;
        }

        /// <inheritdoc />
        /// <remarks>
        /// True only when git proved the ancestry. An unavailable answer reads as false here, so a caller
        /// that must tell "not an ancestor" from "could not tell" uses <see cref="TryIsAncestorAsync"/>.
        /// </remarks>
        public async Task<bool> IsAncestorAsync(string repoPath, string ancestorRef, string descendantRef, CancellationToken token = default)
        {
            if (String.IsNullOrEmpty(repoPath)) throw new ArgumentNullException(nameof(repoPath));
            if (String.IsNullOrEmpty(ancestorRef)) throw new ArgumentNullException(nameof(ancestorRef));
            if (String.IsNullOrEmpty(descendantRef)) throw new ArgumentNullException(nameof(descendantRef));

            bool? answer = await TryIsAncestorAsync(repoPath, ancestorRef, descendantRef, token).ConfigureAwait(false);
            return answer == true;
        }

        /// <summary>
        /// Ensure a local branch exists, preferring the matching remote branch and otherwise
        /// creating it from the repository's default available history.
        /// </summary>
        public async Task<bool> EnsureLocalBranchAsync(string repoPath, string branchName, CancellationToken token = default)
        {
            if (String.IsNullOrEmpty(repoPath)) throw new ArgumentNullException(nameof(repoPath));
            if (String.IsNullOrEmpty(branchName)) throw new ArgumentNullException(nameof(branchName));

            await FetchAsync(repoPath, token).ConfigureAwait(false);

            if (await SyncLocalBranchFromRemoteAsync(repoPath, branchName).ConfigureAwait(false))
            {
                return true;
            }

            if (await BranchExistsAsync(repoPath, branchName, token).ConfigureAwait(false))
            {
                return true;
            }

            string? baseRef = await ResolveFallbackBranchSourceAsync(repoPath).ConfigureAwait(false);
            if (String.IsNullOrEmpty(baseRef))
            {
                return false;
            }

            _Logging.Info(_Header + "creating local branch " + branchName + " from " + baseRef);
            await RunGitAsync(repoPath, "branch", branchName, baseRef).ConfigureAwait(false);
            return true;
        }

        /// <summary>
        /// Check if a path is registered as a git worktree.
        /// </summary>
        public async Task<bool> IsWorktreeRegisteredAsync(string repoPath, string worktreePath, CancellationToken token = default)
        {
            if (String.IsNullOrEmpty(repoPath)) throw new ArgumentNullException(nameof(repoPath));
            if (String.IsNullOrEmpty(worktreePath)) throw new ArgumentNullException(nameof(worktreePath));

            try
            {
                // Porcelain -z keeps each worktree path, including one that contains a newline, as one field.
                string result = await RunGitAsync(repoPath, token, "worktree", "list", "--porcelain", "-z").ConfigureAwait(false);
                string normalizedTarget = NormalizeWorktreePath(worktreePath);

                foreach (string record in result.Split(new[] { "\0\0" }, StringSplitOptions.RemoveEmptyEntries))
                {
                    foreach (string field in record.Split('\0'))
                    {
                        if (!field.StartsWith("worktree ", StringComparison.Ordinal)) continue;
                        string registeredPath = field.Substring("worktree ".Length);
                        string normalizedRegistered = NormalizeWorktreePath(registeredPath);
                        if (String.Equals(normalizedRegistered, normalizedTarget, StringComparison.OrdinalIgnoreCase))
                            return true;
                    }
                }

                return false;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return false;
            }
        }

        /// <summary>
        /// Canonicalize a worktree path for comparison against git's own output. git reports the
        /// real path of a worktree, so a dock root reached through a symlink (macOS
        /// /var -> /private/var, or an operator symlinking the dock root onto another volume)
        /// would never match a plain <see cref="Path.GetFullPath(string)"/> of the same location.
        /// Every path component is resolved, because the symlink is usually an ancestor
        /// directory rather than the leaf.
        /// </summary>
        private static string NormalizeWorktreePath(string path)
        {
            string full = Path.GetFullPath(path);
            string trimmed = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            try
            {
                string root = Path.GetPathRoot(full) ?? String.Empty;
                string remainder = full.Substring(root.Length);
                string current = root;

                foreach (string segment in remainder.Split(
                    new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
                    StringSplitOptions.RemoveEmptyEntries))
                {
                    current = Path.Combine(current, segment);

                    FileSystemInfo? target = null;
                    if (Directory.Exists(current)) target = new DirectoryInfo(current).ResolveLinkTarget(true);
                    else if (File.Exists(current)) target = new FileInfo(current).ResolveLinkTarget(true);

                    if (target != null) current = target.FullName;
                }

                string resolved = current.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (!String.IsNullOrEmpty(resolved)) return resolved;
            }
            catch
            {
                // A missing or inaccessible component leaves the unresolved path, which is still
                // the right answer whenever no symlink is involved.
            }

            return trimmed;
        }

        /// <inheritdoc />
        public async Task SetHeadSymbolicRefAsync(string repoPath, string targetRef, CancellationToken token = default)
        {
            if (String.IsNullOrEmpty(repoPath)) throw new ArgumentNullException(nameof(repoPath));
            if (String.IsNullOrEmpty(targetRef)) throw new ArgumentNullException(nameof(targetRef));

            await RunGitAsync(repoPath, token, "symbolic-ref", "HEAD", targetRef).ConfigureAwait(false);
        }

        /// <inheritdoc />
        public async Task<int> GetCommitCountBetweenAsync(string repoPath, string fromRef, string toRef, CancellationToken token = default)
        {
            if (String.IsNullOrEmpty(repoPath)) return 0;
            if (String.IsNullOrEmpty(fromRef)) return 0;
            if (String.IsNullOrEmpty(toRef)) return 0;

            try
            {
                string result = await RunGitAsync(repoPath, token, "rev-list", "--count", fromRef + ".." + toRef).ConfigureAwait(false);
                if (int.TryParse(result.Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int count))
                    return count;
                return 0;
            }
            catch
            {
                return 0;
            }
        }

        /// <inheritdoc />
        public async Task<int?> TryCountCommitsBetweenAsync(string repoPath, string fromRef, string toRef, CancellationToken token = default)
        {
            if (String.IsNullOrEmpty(repoPath)) throw new ArgumentNullException(nameof(repoPath));
            if (String.IsNullOrEmpty(fromRef)) throw new ArgumentNullException(nameof(fromRef));
            if (String.IsNullOrEmpty(toRef)) throw new ArgumentNullException(nameof(toRef));

            try
            {
                string result = await RunGitAsync(repoPath, token, "rev-list", "--count", fromRef + ".." + toRef).ConfigureAwait(false);
                int count = 0;
                if (int.TryParse(result.Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out count))
                    return count;

                _Logging.Warn(_Header + "rev-list --count " + fromRef + ".." + toRef + " in " + repoPath + " returned an unparseable answer: " + result.Trim());
                return null;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not count commits " + fromRef + ".." + toRef + " in " + repoPath + ": " + ex.Message);
                return null;
            }
        }

        /// <inheritdoc />
        public async Task PushHeadToRepositoryBranchAsync(string worktreePath, string repositoryPath, string branchName, CancellationToken token = default)
        {
            if (String.IsNullOrEmpty(worktreePath)) throw new ArgumentNullException(nameof(worktreePath));
            if (String.IsNullOrEmpty(repositoryPath)) throw new ArgumentNullException(nameof(repositoryPath));
            if (String.IsNullOrEmpty(branchName)) throw new ArgumentNullException(nameof(branchName));

            _Logging.Info(_Header + "pushing HEAD of " + worktreePath + " to refs/heads/" + branchName + " in " + repositoryPath);
            await RunGitAsync(worktreePath, token, "push", repositoryPath, "HEAD:refs/heads/" + branchName).ConfigureAwait(false);
        }

        #endregion

        #region Private-Methods

        // A merge stopped only on add-only Markdown paths is finished with both sides kept. A resolver
        // failure is logged and read as "not resolved" so the caller restores the worktree and reports the
        // original merge failure.
        private async Task<bool> TryResolveChangelogConflictAsync(string worktreePath, string branchName, Action<string>? resolved, bool legacyChangelogOnly, CancellationToken token)
        {
            try
            {
                return await ChangelogLandingConflict.TryResolveAsync(worktreePath, async (args, ct) =>
                {
                    try
                    {
                        return new ChangelogGitOutput(0, await RunGitAsync(worktreePath, ct, args).ConfigureAwait(false));
                    }
                    catch (InvalidOperationException)
                    {
                        return new ChangelogGitOutput(1, String.Empty);
                    }
                }, token, message => _Logging.Warn(_Header + message), resolved, legacyChangelogOnly).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _Logging.Warn(_Header + "could not resolve a " + ChangelogLandingConflict.ChangelogPath + " conflict while merging " + branchName + " in " + worktreePath + ": " + ex.Message);
                return false;
            }
        }

        private async Task<string> RunGitAsync(string? workingDirectory, params string[] args)
        {
            return await RunProcessAsync(workingDirectory, "git", args).ConfigureAwait(false);
        }

        private async Task<string> RunGitAsync(string? workingDirectory, CancellationToken token, params string[] args)
        {
            return await RunProcessAsync(workingDirectory, "git", token, args).ConfigureAwait(false);
        }

        // `merge-base --is-ancestor` answers through its exit code, so the exit is read here instead of
        // through RunGitAsync, which turns every non-zero exit into the same exception. Exit 1 is "no" only
        // with no error text: some git versions exit 1 after "could not read" an object in the history,
        // and that is a failed query, not an answer.
        private async Task<bool?> QueryAncestryAsync(string repoPath, string ancestorRef, string descendantRef, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            string[] args = new[] { "merge-base", "--is-ancestor", "--end-of-options", ancestorRef, descendantRef };
            TimeSpan processTimeout = GitProcessTimeouts.Resolve();
            BoundedProcessRequest request = new BoundedProcessRequest(GitProcessStartInfo.Create(repoPath, args), processTimeout)
            {
                OutputLimitBytes = _GitOutputLimitBytes
            };

            BoundedProcessResult result = await BoundedProcessRunner.RunAsync(request, token).ConfigureAwait(false);
            if (result.KillError != null)
                _Logging.Warn(_Header + "could not kill a timed-out or cancelled ancestry query; it may still be running: " + result.KillError);
            if (result.Cancelled)
            {
                token.ThrowIfCancellationRequested();
                throw new OperationCanceledException(token);
            }
            if (result.TimedOut)
                throw new TimeoutException("git merge-base --is-ancestor timed out after " + processTimeout.TotalSeconds.ToString("F0") + " seconds");

            int exitCode = result.ExitCode ?? -1;
            string stderr = result.StandardError.Trim();
            if (exitCode == 0) return true;
            if (exitCode == 1 && stderr.Length == 0) return false;

            _Logging.Warn(_Header + "ancestry of " + ancestorRef + " in " + descendantRef + " is unavailable in " + repoPath
                + ": git merge-base --is-ancestor exited " + exitCode + (stderr.Length == 0 ? String.Empty : ": " + stderr));
            return null;
        }

        // Runs one bounded git process whose exit code the caller reads. Cancellation and a timeout throw, so a caller
        // never reads a killed process as an answer.
        private async Task<BoundedProcessResult> RunBoundedGitAsync(string repoPath, string? standardInput, CancellationToken token, params string[] args)
        {
            token.ThrowIfCancellationRequested();
            TimeSpan processTimeout = GitProcessTimeouts.Resolve();
            BoundedProcessRequest request = new BoundedProcessRequest(GitProcessStartInfo.Create(repoPath, args), processTimeout)
            {
                OutputLimitBytes = _GitOutputLimitBytes,
                StandardInput = standardInput
            };

            BoundedProcessResult result = await BoundedProcessRunner.RunAsync(request, token).ConfigureAwait(false);
            if (result.KillError != null)
                _Logging.Warn(_Header + "could not kill a timed-out or cancelled git " + args[0] + "; it may still be running: " + result.KillError);
            if (result.Cancelled)
            {
                token.ThrowIfCancellationRequested();
                throw new OperationCanceledException(token);
            }
            if (result.TimedOut)
                throw new TimeoutException("git " + args[0] + " timed out after " + processTimeout.TotalSeconds.ToString("F0") + " seconds");
            return result;
        }

        private async Task EnsureTrackedFilesCleanAsync(string worktreePath, CancellationToken token)
        {
            string status = (await RunGitAsync(
                worktreePath,
                token,
                "status",
                "--porcelain",
                "--untracked-files=no").ConfigureAwait(false)).Trim();

            if (String.IsNullOrWhiteSpace(status))
            {
                return;
            }

            throw new InvalidOperationException(
                "Git checkout " + worktreePath + " contains tracked modifications: " + status);
        }

        private static void AddChangedPaths(string gitOutput, HashSet<string> changedFiles)
        {
            // Output comes from a -z invocation: raw names separated by NUL, never C-quoted.
            foreach (string path in GitDiffPaths.SplitNulSeparated(gitOutput))
            {
                changedFiles.Add(path.Replace('\\', '/'));
            }
        }

        private static bool IsNoMergeBase(InvalidOperationException ex)
        {
            return ex.Message.Contains("no merge base", StringComparison.OrdinalIgnoreCase);
        }

        private async Task<string> ResolveCommitAsync(string workingDirectory, string gitRef)
        {
            if (String.IsNullOrEmpty(workingDirectory)) throw new ArgumentNullException(nameof(workingDirectory));
            if (String.IsNullOrEmpty(gitRef)) throw new ArgumentNullException(nameof(gitRef));

            string result = await RunGitAsync(workingDirectory, "rev-parse", "--verify", gitRef).ConfigureAwait(false);
            return result.Trim();
        }

        private async Task<string> ResolveWorktreeRepoPathAsync(string worktreePath)
        {
            if (String.IsNullOrEmpty(worktreePath)) throw new ArgumentNullException(nameof(worktreePath));

            string commonDir = (await RunGitAsync(worktreePath, "rev-parse", "--git-common-dir").ConfigureAwait(false)).Trim();
            if (String.IsNullOrEmpty(commonDir))
            {
                throw new InvalidOperationException("Unable to resolve common git dir for worktree " + worktreePath);
            }

            if (!Path.IsPathRooted(commonDir))
            {
                commonDir = Path.GetFullPath(Path.Combine(worktreePath, commonDir));
            }

            return commonDir;
        }

        private async Task EnsureSafeFetchRefspecAsync(string repoPath)
        {
            if (String.IsNullOrEmpty(repoPath)) throw new ArgumentNullException(nameof(repoPath));
            await RunGitAsync(repoPath, "config", "--replace-all", "remote.origin.fetch", _SafeFetchRefspec).ConfigureAwait(false);
        }

        private async Task<string?> ResolveFallbackBranchSourceAsync(string repoPath)
        {
            if (String.IsNullOrEmpty(repoPath)) throw new ArgumentNullException(nameof(repoPath));

            string? remoteHeadRef = await TryResolveRemoteHeadRefAsync(repoPath).ConfigureAwait(false);
            if (!String.IsNullOrEmpty(remoteHeadRef))
            {
                return remoteHeadRef;
            }

            string[] preferredRefs =
            {
                "refs/remotes/origin/main",
                "refs/remotes/origin/master",
                "refs/heads/main",
                "refs/heads/master"
            };

            foreach (string gitRef in preferredRefs)
            {
                if (await RefExistsAsync(repoPath, gitRef).ConfigureAwait(false))
                {
                    return gitRef;
                }
            }

            string? firstRemoteRef = await GetFirstBranchRefAsync(repoPath, "refs/remotes/origin").ConfigureAwait(false);
            if (!String.IsNullOrEmpty(firstRemoteRef))
            {
                return firstRemoteRef;
            }

            return await GetFirstBranchRefAsync(repoPath, "refs/heads").ConfigureAwait(false);
        }

        private async Task<string?> TryResolveRemoteHeadRefAsync(string repoPath)
        {
            try
            {
                string remoteHead = (await RunGitAsync(repoPath, "symbolic-ref", "refs/remotes/origin/HEAD").ConfigureAwait(false)).Trim();
                if (!String.IsNullOrEmpty(remoteHead) && await RefExistsAsync(repoPath, remoteHead).ConfigureAwait(false))
                {
                    return remoteHead;
                }
            }
            catch
            {
            }

            return null;
        }

        private async Task<bool> RefExistsAsync(string repoPath, string gitRef)
        {
            if (String.IsNullOrEmpty(repoPath)) throw new ArgumentNullException(nameof(repoPath));
            if (String.IsNullOrEmpty(gitRef)) throw new ArgumentNullException(nameof(gitRef));

            try
            {
                await RunGitAsync(repoPath, "rev-parse", "--verify", gitRef).ConfigureAwait(false);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private async Task<string?> GetFirstBranchRefAsync(string repoPath, string refPrefix)
        {
            if (String.IsNullOrEmpty(repoPath)) throw new ArgumentNullException(nameof(repoPath));
            if (String.IsNullOrEmpty(refPrefix)) throw new ArgumentNullException(nameof(refPrefix));

            string refs;
            try
            {
                refs = await RunGitAsync(repoPath, "for-each-ref", "--format=%(refname)", refPrefix).ConfigureAwait(false);
            }
            catch
            {
                return null;
            }

            foreach (string line in refs.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                string gitRef = line.Trim();
                if (String.IsNullOrEmpty(gitRef)) continue;
                if (gitRef.EndsWith("/HEAD", StringComparison.Ordinal)) continue;
                return gitRef;
            }

            return null;
        }

        /// <summary>
        /// Counts commits reachable from <paramref name="tipRef"/> but not from
        /// <paramref name="baseRef"/>. Returns 0 when either ref is missing or the count cannot be
        /// parsed, so callers fail toward "not ahead" only when the comparison is meaningless.
        /// </summary>
        private async Task<int> CountCommitsAheadAsync(string repoPath, string baseRef, string tipRef)
        {
            try
            {
                string output = await RunGitAsync(
                    repoPath,
                    "rev-list",
                    "--count",
                    baseRef + ".." + tipRef).ConfigureAwait(false);

                return Int32.TryParse(output.Trim(), out int count) ? count : 0;
            }
            catch (Exception ex)
            {
                _Logging.Debug(_Header + "could not count commits ahead for " + tipRef + " in " + repoPath + ": " + ex.Message);
                return 0;
            }
        }

        private async Task<bool> SyncLocalBranchFromRemoteAsync(string repoPath, string branchName)
        {
            if (String.IsNullOrEmpty(repoPath)) throw new ArgumentNullException(nameof(repoPath));
            if (String.IsNullOrEmpty(branchName)) throw new ArgumentNullException(nameof(branchName));

            string remoteBranch = (await RunGitAsync(repoPath, "branch", "-r", "--list", "origin/" + branchName).ConfigureAwait(false)).Trim();
            if (String.IsNullOrEmpty(remoteBranch))
            {
                return false;
            }

            if (await IsBranchCheckedOutInWorktreeAsync(repoPath, branchName).ConfigureAwait(false))
            {
                _Logging.Debug(_Header + "skipping local ref sync for " + branchName + " because it is checked out in a worktree");
                return await BranchExistsAsync(repoPath, branchName).ConfigureAwait(false);
            }

            if (await BranchExistsAsync(repoPath, branchName).ConfigureAwait(false))
            {
                // NEVER discard local-only commits. "branch -f" resets the local ref to the remote
                // one, so any commit that landed locally but has not reached the upstream mirror is
                // destroyed silently. That is a real loss mode for a LocalMerge vessel, whose whole
                // model is landing locally and pushing only when the operator chooses: its bare is
                // legitimately ahead of the remote almost all the time.
                int aheadCount = await CountCommitsAheadAsync(
                    repoPath,
                    "refs/remotes/origin/" + branchName,
                    branchName).ConfigureAwait(false);

                if (aheadCount > 0)
                {
                    _Logging.Warn(_Header + "refusing to reset " + branchName + " in " + repoPath +
                        " to refs/remotes/origin/" + branchName + ": the local branch is ahead by " +
                        aheadCount + " commit(s) that are not on the remote and would be discarded");
                    return true;
                }

                await RunGitAsync(repoPath, "branch", "-f", branchName, "refs/remotes/origin/" + branchName).ConfigureAwait(false);
            }
            else
            {
                await RunGitAsync(repoPath, "branch", branchName, "refs/remotes/origin/" + branchName).ConfigureAwait(false);
            }

            return true;
        }

        private async Task<bool> IsBranchCheckedOutInWorktreeAsync(string repoPath, string branchName)
        {
            if (String.IsNullOrEmpty(repoPath)) throw new ArgumentNullException(nameof(repoPath));
            if (String.IsNullOrEmpty(branchName)) throw new ArgumentNullException(nameof(branchName));

            string worktrees = await RunGitAsync(repoPath, "worktree", "list", "--porcelain").ConfigureAwait(false);
            string targetRef = "branch refs/heads/" + branchName;

            foreach (string line in worktrees.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                if (String.Equals(line.Trim(), targetRef, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        private async Task RestoreAfterFailedMergeAsync(string targetWorkDir, string sourceRepoPath, string? targetBranch, CancellationToken token)
        {
            try
            {
                await RunGitAsync(targetWorkDir, token, "merge", "--abort").ConfigureAwait(false);
                _Logging.Warn(_Header + "aborted failed merge in " + targetWorkDir);
            }
            catch (Exception ex) when (
                ex.Message.Contains("MERGE_HEAD missing", StringComparison.OrdinalIgnoreCase) ||
                ex.Message.Contains("There is no merge to abort", StringComparison.OrdinalIgnoreCase))
            {
                _Logging.Debug(_Header + "no merge in progress to abort in " + targetWorkDir);
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "unable to abort failed merge in " + targetWorkDir + ": " + ex.Message);
            }

            try
            {
                await RunGitAsync(targetWorkDir, token, "reset", "--merge").ConfigureAwait(false);
                _Logging.Warn(_Header + "reset merge state in " + targetWorkDir);
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "unable to reset merge state in " + targetWorkDir + ": " + ex.Message);
            }

            if (!String.IsNullOrEmpty(targetBranch))
            {
                try
                {
                    await EnsureTargetBranchCheckedOutAsync(targetWorkDir, sourceRepoPath, targetBranch, token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _Logging.Warn(_Header + "unable to return to target branch " + targetBranch + " after failed merge in " + targetWorkDir + ": " + ex.Message);
                }
            }
        }

        private async Task EnsureTargetBranchCheckedOutAsync(string targetWorkDir, string sourceRepoPath, string targetBranch, CancellationToken token)
        {
            if (String.IsNullOrEmpty(targetWorkDir)) throw new ArgumentNullException(nameof(targetWorkDir));
            if (String.IsNullOrEmpty(sourceRepoPath)) throw new ArgumentNullException(nameof(sourceRepoPath));
            if (String.IsNullOrEmpty(targetBranch)) throw new ArgumentNullException(nameof(targetBranch));

            if (await BranchExistsAsync(targetWorkDir, targetBranch, token).ConfigureAwait(false))
            {
                await RunGitAsync(targetWorkDir, token, "checkout", targetBranch).ConfigureAwait(false);
                return;
            }

            if (await TryEnsureLocalBranchAsync(targetWorkDir, targetBranch, token).ConfigureAwait(false))
            {
                await RunGitAsync(targetWorkDir, token, "checkout", targetBranch).ConfigureAwait(false);
                return;
            }

            try
            {
                string fetchedTargetBranchRef = await FetchBranchIntoLocalRefAsync(targetWorkDir, sourceRepoPath, targetBranch, token).ConfigureAwait(false);
                await RunGitAsync(targetWorkDir, token, "checkout", "-B", targetBranch, fetchedTargetBranchRef).ConfigureAwait(false);
                return;
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    "Unable to materialize target branch " + targetBranch + " in " + targetWorkDir +
                    " using origin or source repo " + sourceRepoPath + ": " + ex.Message,
                    ex);
            }
        }

        private async Task<string> FetchBranchIntoLocalRefAsync(string targetWorkDir, string sourceRepoPath, string branchName, CancellationToken token)
        {
            if (String.IsNullOrEmpty(targetWorkDir)) throw new ArgumentNullException(nameof(targetWorkDir));
            if (String.IsNullOrEmpty(sourceRepoPath)) throw new ArgumentNullException(nameof(sourceRepoPath));
            if (String.IsNullOrEmpty(branchName)) throw new ArgumentNullException(nameof(branchName));

            string localRef = "refs/heads/armada-landing/" + branchName;
            string remoteRef = "refs/heads/" + branchName;
            if (DockGitAnchorPersistence.IsCommit(branchName)
                && await GetRevisionCommitShaAsync(sourceRepoPath, remoteRef, token).ConfigureAwait(false) == null)
                remoteRef = branchName;
            string refspec = "+" + remoteRef + ":" + localRef;

            await RunGitAsync(targetWorkDir, token, "fetch", sourceRepoPath, refspec).ConfigureAwait(false);
            return localRef;
        }

        private async Task<bool> TryEnsureLocalBranchAsync(string repoPath, string branchName, CancellationToken token)
        {
            try
            {
                return await EnsureLocalBranchAsync(repoPath, branchName, token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "unable to sync target branch " + branchName + " from origin in " + repoPath + ": " + ex.Message);
                return false;
            }
        }

        private async Task<string> RunProcessAsync(string? workingDirectory, string command, params string[] args)
        {
            return await RunProcessAsync(workingDirectory, command, CancellationToken.None, args).ConfigureAwait(false);
        }

        private async Task<string> RunProcessAsync(string? workingDirectory, string command, CancellationToken token, params string[] args)
        {
            // A git command that writes refs every dock of the clone shares holds the clone lock for its whole run, so
            // vessels on one clone never write its refs at the same moment. The lock is per process, never nested.
            if (String.Equals(command, "git", StringComparison.OrdinalIgnoreCase))
            {
                using (SharedCloneLockHandle? held = await _CloneLock.AcquireForGitAsync(workingDirectory, args, token).ConfigureAwait(false))
                {
                    return await RunProcessCoreAsync(workingDirectory, command, token, args).ConfigureAwait(false);
                }
            }

            return await RunProcessCoreAsync(workingDirectory, command, token, args).ConfigureAwait(false);
        }

        private async Task<string> RunProcessCoreAsync(string? workingDirectory, string command, CancellationToken token, params string[] args)
        {
            bool isGit = string.Equals(command, "git", StringComparison.OrdinalIgnoreCase);
            ProcessStartInfo startInfo;
            if (isGit)
            {
                // Fail fast on credential prompts: a private HTTPS remote with no cached credentials would
                // otherwise open the Git Credential Manager interface or wait on terminal input.
                startInfo = GitProcessStartInfo.Create(workingDirectory, args);
            }
            else
            {
                startInfo = new ProcessStartInfo(command);
                if (!String.IsNullOrEmpty(workingDirectory)) startInfo.WorkingDirectory = workingDirectory;
                foreach (string arg in args) startInfo.ArgumentList.Add(arg);
            }

            // Configurable process bound (default 120s): clone/push/fetch of large repos over slow
            // connections can easily exceed 30s, especially in CI or container environments.
            // Override with ARMADA_GIT_TIMEOUT_MS.
            TimeSpan processTimeout = GitProcessTimeouts.Resolve();
            BoundedProcessRequest request = new BoundedProcessRequest(startInfo, processTimeout)
            {
                // Standard output carries whole diffs and ref listings to callers that need all of it, so its
                // budget is far above any real mission diff; standard error only feeds messages.
                OutputLimitBytes = _GitOutputLimitBytes
            };

            // Elapsed-ms instrumentation: without this a stalled git invocation is indistinguishable
            // from a slow one in the admiral log, which made a multi-minute dispatch hang invisible.
            _Logging.Debug(_Header + "git process start: " + command + " " + String.Join(" ", args)
                + " timeoutMs=" + ((int)processTimeout.TotalMilliseconds));

            BoundedProcessResult result = await BoundedProcessRunner.RunAsync(request, token).ConfigureAwait(false);
            if (result.KillError != null)
                _Logging.Warn(_Header + "could not kill timed-out or cancelled git process " + command + "; it may still be running: " + result.KillError);

            if (result.Cancelled)
            {
                // A caller-initiated cancel is not a timeout -- surface it as cancellation so the
                // caller-cancel-wins semantics are preserved and the log is not misleading.
                _Logging.Debug(_Header + "git process cancelled by caller: " + command
                    + " elapsedMs=" + (long)result.Duration.TotalMilliseconds);
                token.ThrowIfCancellationRequested();
                throw new OperationCanceledException(token);
            }

            if (result.TimedOut)
            {
                _Logging.Warn(_Header + "git process TIMED OUT: " + command + " " + String.Join(" ", args)
                    + " elapsedMs=" + (long)result.Duration.TotalMilliseconds
                    + " timeoutMs=" + ((int)processTimeout.TotalMilliseconds));
                throw new TimeoutException(
                    command + " timed out after " + processTimeout.TotalSeconds.ToString("F0") + " seconds");
            }

            int exitCode = result.ExitCode ?? -1;
            string stdout = result.StandardOutput;
            string stderr = result.StandardError;
            _Logging.Debug(_Header + "git process end: " + command
                + " exit=" + exitCode
                + " elapsedMs=" + (long)result.Duration.TotalMilliseconds);
            string anomalies = BoundedProcessRunner.DescribeAnomalies(result);
            if (anomalies.Length > 0)
                _Logging.Warn(_Header + command + " " + String.Join(" ", args) + ": " + anomalies);

            if (exitCode != 0)
            {
                string trimmedStdErr = stderr.Trim();
                string trimmedStdOut = stdout.Trim();
                string detail = !String.IsNullOrEmpty(trimmedStdErr)
                    ? trimmedStdErr
                    : trimmedStdOut;
                string errorMessage = command + " failed (exit " + exitCode + "): " + detail;

                if (IsExpectedGitFailure(args, exitCode, stderr))
                    _Logging.Debug(_Header + errorMessage);
                else
                    _Logging.Warn(_Header + errorMessage);

                throw new InvalidOperationException(errorMessage);
            }

            return stdout;
        }

        /// <summary>
        /// Whether a non-zero git exit is an expected answer rather than a failure worth a warning: a
        /// "not found" during cleanup, or <c>merge-base --is-ancestor</c> answering "no" (exit 1 with no
        /// error text). A missing ref makes that command exit 128 with an error, which stays a warning.
        /// Logging every "no" as a failure buried real warnings under hundreds of empty ones a day.
        /// </summary>
        /// <param name="args">Git arguments.</param>
        /// <param name="exitCode">Exit code.</param>
        /// <param name="stderr">Standard error.</param>
        /// <returns>True when the exit is expected.</returns>
        internal static bool IsExpectedGitFailure(string[] args, int exitCode, string stderr)
        {
            string error = stderr ?? String.Empty;
            if (exitCode == 1
                && String.IsNullOrWhiteSpace(error)
                && args != null && args.Length > 0
                && String.Equals(args[0], "merge-base", StringComparison.Ordinal)
                && Array.IndexOf(args, "--is-ancestor") >= 0)
                return true;

            return error.Contains("not a working tree", StringComparison.OrdinalIgnoreCase)
                || error.Contains("not found", StringComparison.OrdinalIgnoreCase)
                || GitRemoteRefRule.IsRemoteRefAbsent(error)
                || error.Contains("is not a git repository", StringComparison.OrdinalIgnoreCase);
        }

        #endregion
    }
}
