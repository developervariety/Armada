namespace Armada.Core.Services.Interfaces
{
    using System.Collections.Generic;
    using Armada.Core.Models;

    /// <summary>
    /// Git operations for repository and worktree management.
    /// </summary>
    public interface IGitService
    {
        /// <summary>
        /// Clone a repository as a bare repo.
        /// </summary>
        /// <param name="repoUrl">Remote repository URL.</param>
        /// <param name="localPath">Local path for the bare clone.</param>
        /// <param name="token">Cancellation token.</param>
        Task CloneBareAsync(string repoUrl, string localPath, CancellationToken token = default);

        /// <summary>
        /// Create a git worktree from a bare repository.
        /// </summary>
        /// <param name="repoPath">Path to the bare repository.</param>
        /// <param name="worktreePath">Path for the new worktree.</param>
        /// <param name="branchName">Branch name to create and checkout.</param>
        /// <param name="baseBranch">Base branch to create from.</param>
        /// <param name="detached">When true, create the worktree in detached HEAD state using the existing ref rather than a named branch.</param>
        /// <param name="token">Cancellation token.</param>
        Task CreateWorktreeAsync(string repoPath, string worktreePath, string branchName, string baseBranch = "main", bool detached = false, CancellationToken token = default);

        /// <summary>
        /// Remove a git worktree.
        /// </summary>
        /// <param name="worktreePath">Path to the worktree to remove.</param>
        /// <param name="token">Cancellation token.</param>
        Task RemoveWorktreeAsync(string worktreePath, CancellationToken token = default);

        /// <summary>
        /// Lock a worktree so no <c>git worktree prune</c> removes its registration while it is in use,
        /// including a prune run from a process that cannot see the worktree's directory.
        /// Executes: git worktree lock --reason {reason} {worktreePath}
        /// </summary>
        /// <remarks>
        /// The default implementation does nothing, so test doubles that provision no real worktree need
        /// no change.
        /// </remarks>
        /// <param name="worktreePath">Path to the worktree to lock.</param>
        /// <param name="reason">Reason recorded with the lock.</param>
        /// <param name="token">Cancellation token.</param>
        Task LockWorktreeAsync(string worktreePath, string reason, CancellationToken token = default)
        {
            return Task.CompletedTask;
        }

        /// <summary>
        /// Release a lock taken with <see cref="LockWorktreeAsync"/>, so the worktree can be removed.
        /// Executes: git worktree unlock {worktreePath}
        /// </summary>
        /// <remarks>The default implementation does nothing.</remarks>
        /// <param name="worktreePath">Path to the worktree to unlock.</param>
        /// <param name="token">Cancellation token.</param>
        Task UnlockWorktreeAsync(string worktreePath, CancellationToken token = default)
        {
            return Task.CompletedTask;
        }

        /// <summary>
        /// Fetch latest changes from remote.
        /// </summary>
        /// <param name="repoPath">Path to the repository.</param>
        /// <param name="token">Cancellation token.</param>
        Task FetchAsync(string repoPath, CancellationToken token = default);

        /// <summary>
        /// Push a branch to the remote.
        /// </summary>
        /// <param name="worktreePath">Path to the worktree.</param>
        /// <param name="remoteName">Remote name.</param>
        /// <param name="token">Cancellation token.</param>
        Task PushBranchAsync(string worktreePath, string remoteName = "origin", CancellationToken token = default);

        /// <summary>
        /// Create a pull request using the gh CLI.
        /// </summary>
        /// <param name="worktreePath">Path to the worktree.</param>
        /// <param name="title">PR title.</param>
        /// <param name="body">PR body.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>PR URL.</returns>
        Task<string> CreatePullRequestAsync(string worktreePath, string title, string body, CancellationToken token = default);

        /// <summary>
        /// Create a pull request with an explicit base branch. Existing implementations
        /// remain source compatible and fail closed until they support this operation.
        /// </summary>
        /// <param name="worktreePath">Path to the worktree.</param>
        /// <param name="title">PR title.</param>
        /// <param name="body">PR body.</param>
        /// <param name="baseBranch">Target branch for the PR.</param>
        /// <param name="token">Cancellation token.</param>
        Task<string> CreatePullRequestAsync(string worktreePath, string title, string body, string baseBranch, CancellationToken token = default)
        {
            throw new NotSupportedException("explicit_pull_request_base_not_supported");
        }

        /// <summary>Create a pull request with explicit head and base branches.</summary>
        /// <param name="worktreePath">Path to the repository or checkout.</param>
        /// <param name="title">PR title.</param>
        /// <param name="body">PR body.</param>
        /// <param name="headBranch">Source branch for the PR.</param>
        /// <param name="baseBranch">Target branch for the PR.</param>
        /// <param name="token">Cancellation token.</param>
        Task<string> CreatePullRequestAsync(string worktreePath, string title, string body, string headBranch, string baseBranch, CancellationToken token = default)
        {
            throw new NotSupportedException("explicit_pull_request_branches_not_supported");
        }

        /// <summary>
        /// Repair a worktree by resetting it to a clean state.
        /// </summary>
        /// <param name="worktreePath">Path to the worktree.</param>
        /// <param name="token">Cancellation token.</param>
        Task RepairWorktreeAsync(string worktreePath, CancellationToken token = default);

        /// <summary>Reconstruct an absent native checkout from an existing local branch without fetching or creating refs.</summary>
        /// <param name="repoPath">The owning repository.</param>
        /// <param name="worktreePath">The absent managed checkout path.</param>
        /// <param name="branchName">The exact existing local branch.</param>
        /// <param name="token">Cancellation token.</param>
        Task RecreateMissingWorktreeAsync(string repoPath, string worktreePath, string branchName, CancellationToken token = default)
        {
            throw new NotSupportedException("strict_worktree_reconstruction_not_supported");
        }

        /// <summary>
        /// Check if a path is a valid git repository.
        /// </summary>
        /// <param name="path">Path to check.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>True if the path is a git repository.</returns>
        Task<bool> IsRepositoryAsync(string path, CancellationToken token = default);

        /// <summary>
        /// Delete a local branch from a repository.
        /// </summary>
        /// <param name="repoPath">Path to the repository.</param>
        /// <param name="branchName">Branch name to delete.</param>
        /// <param name="token">Cancellation token.</param>
        Task DeleteLocalBranchAsync(string repoPath, string branchName, CancellationToken token = default, [System.Runtime.CompilerServices.CallerMemberName] string caller = "");

        /// <summary>
        /// Delete a branch from the remote origin.
        /// Executes: git push origin --delete {branchName}
        /// </summary>
        /// <param name="repoPath">Path to a repository with the remote configured.</param>
        /// <param name="branchName">Remote branch name to delete.</param>
        /// <param name="token">Cancellation token.</param>
        Task DeleteRemoteBranchAsync(string repoPath, string branchName, CancellationToken token = default, [System.Runtime.CompilerServices.CallerMemberName] string caller = "");

        /// <summary>
        /// Push a specific source ref to a destination ref on origin.
        /// Executes: git push origin {srcRef}:{destRef}
        /// </summary>
        /// <param name="repoPath">Path to the repository (bare or worktree).</param>
        /// <param name="srcRef">Source ref (branch or commit) to push.</param>
        /// <param name="destRef">Destination ref on origin to update.</param>
        /// <param name="token">Cancellation token.</param>
        Task PushRefSpecAsync(string repoPath, string srcRef, string destRef, CancellationToken token = default);

        /// <summary>
        /// Force-update a local branch ref to a specific commit without moving the worktree.
        /// Executes: git update-ref refs/heads/{branchName} {commitSha}
        /// </summary>
        /// <param name="repoPath">Path to the repository (bare or worktree).</param>
        /// <param name="branchName">Branch name whose ref is force-updated.</param>
        /// <param name="commitSha">Commit SHA the branch ref is pointed at.</param>
        /// <param name="token">Cancellation token.</param>
        Task ForceUpdateBranchRefAsync(string repoPath, string branchName, string commitSha, CancellationToken token = default)
        {
            // Optional stage-lag hardening. A stub that does not exercise the ref move still
            // satisfies the contract; the real GitService performs the update-ref.
            return Task.CompletedTask;
        }

        /// <summary>
        /// Create a worktree with a detached HEAD at an exact commit.
        /// Executes: git worktree add --detach {worktreePath} {commitSha}
        /// </summary>
        /// <remarks>
        /// A detached worktree binds no branch, so git never refuses it because another worktree
        /// already has that branch checked out. The default implementation delegates to the detached
        /// form of <see cref="CreateWorktreeAsync"/> so existing test doubles keep recording the call.
        /// </remarks>
        /// <param name="repoPath">Path to the repository (bare or worktree).</param>
        /// <param name="worktreePath">Path of the worktree to create.</param>
        /// <param name="commitSha">Commit the detached HEAD is placed at.</param>
        /// <param name="token">Cancellation token.</param>
        Task CreateDetachedWorktreeAtCommitAsync(string repoPath, string worktreePath, string commitSha, CancellationToken token = default)
        {
            return CreateWorktreeAsync(repoPath, worktreePath, commitSha, commitSha, true, token);
        }

        /// <summary>
        /// Move a local branch ref to a new commit only when it still points at the expected commit.
        /// Executes: git update-ref refs/heads/{branchName} {newSha} {expectedOldSha}
        /// </summary>
        /// <remarks>
        /// Git refuses the update when the ref has moved since it was read, so a concurrent writer is
        /// reported instead of overwritten. The default implementation is a no-op for test doubles that
        /// do not exercise ref moves.
        /// </remarks>
        /// <param name="repoPath">Path to the repository (bare or worktree).</param>
        /// <param name="branchName">Branch whose ref is advanced.</param>
        /// <param name="newSha">Commit the ref is moved to.</param>
        /// <param name="expectedOldSha">Commit the ref must still point at.</param>
        /// <param name="token">Cancellation token.</param>
        Task CompareAndSwapBranchRefAsync(string repoPath, string branchName, string newSha, string expectedOldSha, CancellationToken token = default)
        {
            return Task.CompletedTask;
        }

        /// <summary>
        /// Push the worktree's HEAD to a named branch on a remote. Works from a detached HEAD.
        /// Executes: git push {remoteName} HEAD:refs/heads/{branchName}
        /// </summary>
        /// <remarks>
        /// The default implementation delegates to <see cref="PushBranchAsync"/> so existing test
        /// doubles keep recording the push.
        /// </remarks>
        /// <param name="worktreePath">Worktree whose HEAD is pushed.</param>
        /// <param name="remoteName">Remote name.</param>
        /// <param name="branchName">Destination branch on the remote.</param>
        /// <param name="token">Cancellation token.</param>
        Task PushHeadToBranchAsync(string worktreePath, string remoteName, string branchName, CancellationToken token = default)
        {
            return PushBranchAsync(worktreePath, remoteName, token);
        }

        /// <summary>
        /// Copy a ref to another ref name inside the same repository, without network access.
        /// Executes: git update-ref {destRef} {srcRef}
        /// </summary>
        /// <remarks>
        /// Used to park a branch under refs/armada-preserved/ before the branch itself is deleted, so
        /// the commit stays reachable by name instead of surviving only as a dangling object that can
        /// be recovered only if someone recorded its SHA. Default-implemented as a no-op so existing
        /// test doubles need not grow a member they do not exercise.
        /// </remarks>
        /// <param name="repoPath">Path to the repository (bare or worktree).</param>
        /// <param name="srcRef">Source ref to copy, for example refs/heads/armada/captain/msn_x.</param>
        /// <param name="destRef">Fully-qualified destination ref.</param>
        /// <param name="token">Cancellation token.</param>
        Task CopyRefAsync(string repoPath, string srcRef, string destRef, CancellationToken token = default)
        {
            return Task.CompletedTask;
        }

        /// <summary>
        /// Get the symbolic ref currently stored in repository HEAD.
        /// </summary>
        /// <param name="repoPath">Path to the repository (bare or worktree).</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The symbolic HEAD ref, such as refs/heads/main.</returns>
        Task<string> GetRepositoryHeadRefAsync(string repoPath, CancellationToken token = default);

        /// <summary>
        /// Set repository HEAD to the symbolic ref for a local branch.
        /// </summary>
        /// <param name="repoPath">Path to the repository (bare or worktree).</param>
        /// <param name="branchName">Local branch name to store in HEAD.</param>
        /// <param name="token">Cancellation token.</param>
        Task SetRepositoryHeadAsync(string repoPath, string branchName, CancellationToken token = default);

        /// <summary>
        /// Prune stale worktree registrations (entries for worktrees whose directories no longer exist).
        /// </summary>
        /// <param name="repoPath">Path to the repository.</param>
        /// <param name="token">Cancellation token.</param>
        Task PruneWorktreesAsync(string repoPath, CancellationToken token = default);

        /// <summary>
        /// Enable auto-merge on a pull request using the gh CLI.
        /// </summary>
        /// <param name="worktreePath">Path to the worktree (for gh context).</param>
        /// <param name="prUrl">PR URL to auto-merge.</param>
        /// <param name="token">Cancellation token.</param>
        Task EnableAutoMergeAsync(string worktreePath, string prUrl, CancellationToken token = default);

        /// <summary>
        /// Merge a branch or full commit from a source repository into the target working directory.
        /// Fetches the source into a concrete local ref before merging it.
        /// </summary>
        /// <param name="targetWorkDir">The user's local working directory.</param>
        /// <param name="sourceRepoPath">Path to the bare repo containing the branch.</param>
        /// <param name="branchName">Branch name or full commit SHA to fetch and merge.</param>
        /// <param name="targetBranch">Target branch to checkout before merging (e.g. "main", "develop"). If null, uses current branch.</param>
        /// <param name="commitMessage">Optional custom merge commit message. If null, uses default.</param>
        /// <param name="token">Cancellation token.</param>
        Task MergeBranchLocalAsync(string targetWorkDir, string sourceRepoPath, string branchName, string? targetBranch = null, string? commitMessage = null, CancellationToken token = default);

        /// <summary>Merge with an explicit Markdown conflict policy and report auto-resolved paths.</summary>
        /// <param name="targetWorkDir">Integration working directory.</param>
        /// <param name="sourceRepoPath">Source repository.</param>
        /// <param name="branchName">Source branch or commit.</param>
        /// <param name="targetBranch">Optional target branch.</param>
        /// <param name="commitMessage">Optional merge message.</param>
        /// <param name="autoResolveAddOnlyMarkdown">Whether add-only Markdown conflicts may resolve.</param>
        /// <param name="resolved">Receives each resolved path.</param>
        /// <param name="token">Cancellation token.</param>
        Task MergeBranchLocalWithPolicyAsync(string targetWorkDir, string sourceRepoPath, string branchName,
            string? targetBranch, string? commitMessage, bool autoResolveAddOnlyMarkdown, Action<string>? resolved = null,
            CancellationToken token = default)
        {
            if (!autoResolveAddOnlyMarkdown) throw new NotSupportedException("This git implementation cannot enforce the disabled Markdown merge policy.");
            return MergeBranchLocalAsync(targetWorkDir, sourceRepoPath, branchName, targetBranch, commitMessage, token);
        }

        /// <summary>
        /// Pull latest changes from remote into a working directory.
        /// </summary>
        /// <param name="workingDirectory">Path to the working directory.</param>
        /// <param name="token">Cancellation token.</param>
        Task PullAsync(string workingDirectory, CancellationToken token = default);

        /// <summary>
        /// Pull latest changes from remote into a working directory, failing unless the update is fast-forward only.
        /// </summary>
        /// <param name="workingDirectory">Path to the working directory.</param>
        /// <param name="token">Cancellation token.</param>
        Task PullFastForwardOnlyAsync(string workingDirectory, CancellationToken token = default);

        /// <summary>
        /// Get the current branch name for a working directory.
        /// </summary>
        /// <param name="workingDirectory">Path to the working directory.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The current branch name, or null if it cannot be determined.</returns>
        Task<string?> GetCurrentBranchAsync(string workingDirectory, CancellationToken token = default);

        /// <summary>
        /// Check whether a working directory has no tracked or untracked changes.
        /// </summary>
        /// <param name="workingDirectory">Path to the working directory.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>True if the working directory is clean.</returns>
        Task<bool> IsWorkingDirectoryCleanAsync(string workingDirectory, CancellationToken token = default);

        /// <summary>
        /// Check whether the working directory has uncommitted changes to TRACKED files only.
        /// Untracked files are ignored, because a fast-forward preserves them and they never block
        /// a landing sync (git status --porcelain --untracked-files=no). Use this to guard an
        /// operation that itself tolerates untracked files, so the guard is not stricter than it.
        /// </summary>
        /// <param name="workingDirectory">Path to the working directory.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>True if tracked files have uncommitted changes.</returns>
        Task<bool> HasUncommittedTrackedChangesAsync(string workingDirectory, CancellationToken token = default);

        /// <summary>
        /// Get the committed branch diff against the base branch.
        /// </summary>
        /// <param name="worktreePath">Path to the worktree.</param>
        /// <param name="baseBranch">Base branch to diff against.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>Unified diff output.</returns>
        Task<string> DiffAsync(string worktreePath, string baseBranch = "main", CancellationToken token = default);

        /// <summary>Get the net tracked working-tree diff, including committed, staged and unstaged changes.</summary>
        /// <param name="worktreePath">Owned worktree path or opaque checkout address.</param>
        /// <param name="baseBranch">Base revision whose common ancestor with HEAD is compared.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>Unified diff; untracked files are excluded.</returns>
        Task<string> DiffWorkingTreeAsync(string worktreePath, string baseBranch = "main", CancellationToken token = default)
            => throw new NotSupportedException("live_worktree_diff_unavailable");


        /// <summary>
        /// Get the HEAD commit hash of a worktree.
        /// </summary>
        /// <param name="worktreePath">Path to the worktree.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The full SHA-1 commit hash, or null if it cannot be determined.</returns>
        Task<string?> GetHeadCommitHashAsync(string worktreePath, CancellationToken token = default);

        /// <summary>
        /// Get the list of files with unresolved merge conflicts (unmerged paths) in a worktree.
        /// Returns an empty list when the working tree is clean.
        /// </summary>
        /// <param name="worktreePath">Path to the worktree.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>Repository-relative paths of conflicted files.</returns>
        Task<IReadOnlyList<string>> GetConflictedFilesAsync(string worktreePath, CancellationToken token = default);

        // Mission-brief anchor queries. These enrich a brief; they are never required for a dispatch
        // to proceed, so each carries a default that reports "nothing resolved". An implementation
        // that cannot answer them degrades to a brief without anchors, which the renderer states
        // explicitly rather than passing off as an empty result.

        /// <summary>
        /// Resolve a revision to its abbreviated commit hash.
        /// </summary>
        /// <param name="repoPath">Repository or worktree path.</param>
        /// <param name="revision">Revision to resolve, for example a branch name.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The abbreviated hash, or null when it cannot be resolved.</returns>
        Task<string?> GetRevisionShaAsync(string repoPath, string revision, CancellationToken token = default)
        {
            return Task.FromResult<string?>(null);
        }

        /// <summary>
        /// Resolve a revision to the full object ID of a commit that exists in this repository.
        /// </summary>
        /// <remarks>
        /// Use this for branch creation and other writes. A hexadecimal string can be parsed as a
        /// revision name even when the named object is absent, so write paths must verify the commit
        /// object and must not replace it with an abbreviated display value.
        /// </remarks>
        Task<string?> GetRevisionCommitShaAsync(string repoPath, string revision, CancellationToken token = default)
        {
            return Task.FromResult<string?>(null);
        }

        /// <summary>
        /// Resolve the committer time of the commit a revision names.
        /// </summary>
        /// <remarks>
        /// Stall evaluation reads it as evidence of work: a branch tip committed inside the stall
        /// window means the captain is working. An implementation that cannot answer returns null,
        /// which the evaluator reports as "branch tip unavailable" rather than as an old commit.
        /// </remarks>
        /// <param name="repoPath">Repository or worktree path.</param>
        /// <param name="revision">Revision to resolve, for example a branch name.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The UTC committer time, or null when it cannot be resolved.</returns>
        Task<DateTime?> GetCommitTimeUtcAsync(string repoPath, string revision, CancellationToken token = default)
        {
            return Task.FromResult<DateTime?>(null);
        }

        /// <summary>Resolve an exact or unique suffix path at an immutable revision. Query errors propagate.</summary>
        Task<string?> ResolveAnchorPathOnRevisionAsync(string worktreePath, string revision, string relativePath,
            CancellationToken token = default) => throw new NotSupportedException("Pinned path queries are not supported.");

        /// <summary>
        /// Match a named path against the files and directories an immutable revision tracks: exactly, as a
        /// unique suffix, or, when neither matches, ignoring letter case. An ambiguous name reports how many
        /// paths it matched instead of resolving to one. Query errors propagate.
        /// </summary>
        Task<TrackedPathMatch> MatchAnchorPathOnRevisionAsync(string worktreePath, string revision, string relativePath,
            CancellationToken token = default) => throw new NotSupportedException("Pinned path queries are not supported.");

        /// <summary>
        /// Read every line of a tracked file as it exists on a revision. Returns null when the file cannot
        /// be read there, including when it is larger than the anchor reader accepts.
        /// </summary>
        /// <param name="worktreePath">Path to the repository or worktree.</param>
        /// <param name="revision">Branch, ref, or commit to read.</param>
        /// <param name="relativePath">Repository-relative path.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The file's lines, or null when it cannot be read on that revision.</returns>
        Task<IReadOnlyList<string>?> ReadFileLinesOnRevisionAsync(string worktreePath, string revision, string relativePath,
            CancellationToken token = default)
        {
            return Task.FromResult<IReadOnlyList<string>?>(null);
        }

        /// <summary>
        /// Read up to five path-history entries from an explicit revision, using full commit IDs.
        /// Throws when the revision or query is unavailable; an empty result means verified empty history.
        /// </summary>
        Task<IReadOnlyList<GitAnchorCommit>> GetCommitsTouchingPathOnRevisionAsync(string worktreePath,
            string revision, string relativePath, int maxCount, CancellationToken token = default)
        {
            throw new NotSupportedException("Pinned path history is unavailable.");
        }

        /// <summary>
        /// Search tracked content on an explicit revision with up to three repository-relative samples.
        /// Only a successful no-match exit is absence; errors and cancellation propagate.
        /// </summary>
        Task<GitAnchorPriorArt> SearchTrackedContentOnRevisionAsync(string worktreePath,
            string revision, string term, int maxSamples, CancellationToken token = default)
        {
            throw new NotSupportedException("Pinned content search is unavailable.");
        }

        /// <summary>
        /// Read a bounded window of a tracked file as it exists on a revision
        /// (<c>git show &lt;commit&gt;:&lt;path&gt;</c>), centred near a 1-based line. The window never
        /// exceeds <paramref name="maxLines"/> lines, and credential-shaped text is redacted.
        /// </summary>
        /// <param name="worktreePath">Path to the repository or worktree.</param>
        /// <param name="revision">Branch, ref, or commit to read.</param>
        /// <param name="relativePath">Repository-relative path.</param>
        /// <param name="line">The 1-based line the window is placed around.</param>
        /// <param name="maxLines">Maximum lines returned.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The excerpt, or null when the file cannot be read on that revision.</returns>
        Task<string?> ReadFileExcerptOnRevisionAsync(string worktreePath,
            string revision, string relativePath, int line, int maxLines, CancellationToken token = default)
        {
            return Task.FromResult<string?>(null);
        }

        /// <summary>
        /// Whether one ref is an ancestor of another, or null when it cannot be determined.
        /// </summary>
        /// <remarks>
        /// The default is null - UNKNOWN - and deliberately not true. An implementation that does
        /// not really consult a repository must not be able to answer "yes, the base is correct";
        /// a caller acting on that would report a verification it never performed.
        /// </remarks>
        /// <param name="repoPath">Repository or worktree path.</param>
        /// <param name="ancestorRef">The ref that should be contained.</param>
        /// <param name="descendantRef">The ref that should contain it.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>True, false, or null when ancestry could not be established.</returns>
        Task<bool?> TryIsAncestorAsync(string repoPath, string ancestorRef, string descendantRef, CancellationToken token = default)
        {
            return Task.FromResult<bool?>(null);
        }

        /// <summary>
        /// The stable patch-id of a commit's change against its first parent, as <c>git patch-id --stable</c> computes
        /// it. Two commits with the same change, such as a commit and its cherry-pick onto another parent, share it.
        /// </summary>
        /// <remarks>
        /// The default is null - UNKNOWN - for an implementation that cannot read a repository, such as a Harbor-routed
        /// one. A caller treats null as "not proven", never as a match.
        /// </remarks>
        /// <param name="repoPath">Repository path (working tree or bare repository).</param>
        /// <param name="commit">Commit to read.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The patch-id, or null when the commit cannot be read, has no change, or git fails.</returns>
        Task<string?> GetPatchIdAsync(string repoPath, string commit, CancellationToken token = default)
        {
            return Task.FromResult<string?>(null);
        }

        /// <summary>
        /// Whether a local branch exists, read so that "absent" is a real answer: true or false only when git answered,
        /// null when the repository could not be read.
        /// </summary>
        /// <remarks>
        /// The default is null - UNKNOWN - for an implementation that does not read a repository. A caller that acts on
        /// a branch being gone must refuse on null, never treat it as absent.
        /// </remarks>
        /// <param name="repoPath">Repository path (working tree or bare repository).</param>
        /// <param name="branchName">Branch name without <c>refs/heads/</c>.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>True when <c>refs/heads/&lt;branchName&gt;</c> exists, false when git reports it absent, null when unknown.</returns>
        Task<bool?> TryBranchExistsAsync(string repoPath, string branchName, CancellationToken token = default)
        {
            return Task.FromResult<bool?>(null);
        }

        /// <summary>
        /// Find commits reachable from a revision whose message carries a trailer with exactly the given key and
        /// value (for example <c>Armada-Mission-Id: msn_...</c>), newest first. The search is a bounded
        /// <c>git log &lt;revision&gt; --fixed-strings --grep</c> narrowed by <c>--since</c>, and each candidate's parsed
        /// trailers must match the value exactly, so a message that only mentions the value in prose does not count.
        /// </summary>
        /// <remarks>
        /// The default is an empty list - NO MATCH - for an implementation that cannot search a repository, such as a
        /// Harbor-routed one. A caller treats an empty result as "no proof", never as "disproved".
        /// </remarks>
        /// <param name="repoPath">Repository path (working tree or bare repository).</param>
        /// <param name="revision">Revision to search from (for example refs/remotes/origin/main).</param>
        /// <param name="trailerKey">Trailer key, without the colon.</param>
        /// <param name="trailerValue">Exact trailer value.</param>
        /// <param name="sinceUtc">Only commits committed at or after this time, or null for no bound.</param>
        /// <param name="maxCount">Maximum number of commits to return (at least 1).</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The matching commit hashes; empty when none match, the revision does not resolve, or git fails.</returns>
        Task<IReadOnlyList<string>> FindCommitsByTrailerAsync(string repoPath, string revision, string trailerKey, string trailerValue, DateTime? sinceUtc, int maxCount, CancellationToken token = default)
        {
            return Task.FromResult<IReadOnlyList<string>>(new List<string>());
        }

        /// <summary>Refresh one remote tracking branch without changing worktrees or pruning registrations.</summary>
        /// <param name="repoPath">Repository path.</param>
        /// <param name="branch">Remote branch name.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The refresh task; unsupported implementations refuse it.</returns>
        Task RefreshRemoteTrackingBranchAsync(string repoPath, string branch, CancellationToken token = default)
            => throw new NotSupportedException("A bounded remote tracking refresh is unavailable.");

        /// <summary>Search exact landing trailers while preserving an unavailable or failed search as unknown.</summary>
        /// <param name="repoPath">Repository path.</param>
        /// <param name="revision">Exact revision to search.</param>
        /// <param name="trailerKey">Trailer key.</param>
        /// <param name="trailerValue">Exact trailer value.</param>
        /// <param name="sinceUtc">Optional commit-time lower bound.</param>
        /// <param name="maxCount">Maximum matching commits.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>Matching commits, an empty completed search, or null when the search is unknown.</returns>
        Task<IReadOnlyList<string>?> TryFindCommitsByTrailerAsync(string repoPath, string revision, string trailerKey,
            string trailerValue, DateTime? sinceUtc, int maxCount, CancellationToken token = default)
        {
            return Task.FromResult<IReadOnlyList<string>?>(null);
        }

        /// <summary>
        /// List the most recent commits that touched a path, newest first.
        /// </summary>
        /// <param name="worktreePath">Path to the worktree.</param>
        /// <param name="relativePath">Repository-relative path.</param>
        /// <param name="maxCount">Maximum commits to return; zero or less returns none.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>Commits touching the path, newest first; empty when there are none.</returns>
        Task<IReadOnlyList<GitAnchorCommit>> GetCommitsTouchingPathAsync(
            string worktreePath,
            string relativePath,
            int maxCount,
            CancellationToken token = default)
        {
            return Task.FromResult<IReadOnlyList<GitAnchorCommit>>(Array.Empty<GitAnchorCommit>());
        }

        /// <summary>
        /// Report whether a path exists on a revision.
        /// </summary>
        /// <param name="worktreePath">Path to the worktree.</param>
        /// <param name="revision">Revision to test; defaults to HEAD when empty.</param>
        /// <param name="relativePath">Repository-relative path.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>True when the path exists on the revision.</returns>
        Task<bool> PathExistsOnRevisionAsync(
            string worktreePath,
            string revision,
            string relativePath,
            CancellationToken token = default)
        {
            return Task.FromResult(false);
        }

        /// <summary>
        /// Resolve a path a mission named by a suffix of its tracked path to the single tracked path
        /// that ends with it. A mission commonly names a file the way a reader would say it aloud
        /// ("Decoders/Foo.cs") rather than from the repository root, and an exact-path test on
        /// that name answers "absent" about a file that is present.
        /// </summary>
        /// <param name="worktreePath">Path to the worktree.</param>
        /// <param name="revision">Revision to resolve against; defaults to HEAD when empty.</param>
        /// <param name="relativePath">Path as the mission named it.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The tracked path when exactly one matches; null when none or several match.</returns>
        Task<string?> ResolveTrackedPathSuffixAsync(
            string worktreePath,
            string revision,
            string relativePath,
            CancellationToken token = default)
        {
            return Task.FromResult<string?>(null);
        }

        /// <summary>
        /// List every tracked file a name matches as a suffix at a revision, in path order. A bare file name
        /// such as "Program.cs" can match several files; the caller then decides which one the text means.
        /// </summary>
        /// <param name="worktreePath">Path to the worktree.</param>
        /// <param name="revision">Revision to list; defaults to HEAD when empty.</param>
        /// <param name="relativePath">Path as the text names it.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The matching tracked file paths; empty when none match or the query fails.</returns>
        Task<List<string>> ListTrackedPathCandidatesAsync(
            string worktreePath,
            string revision,
            string relativePath,
            CancellationToken token = default)
        {
            return Task.FromResult(new List<string>());
        }

        /// <summary>
        /// Search tracked content for a fixed term and report how many files contain it, with a few
        /// sample locations. A caller must establish that the repository answers git before calling
        /// this, because a search that cannot run is reported the same way as one that found nothing.
        /// </summary>
        /// <param name="worktreePath">Path to the worktree.</param>
        /// <param name="term">Fixed string to search for.</param>
        /// <param name="maxSamples">Maximum sample locations to collect.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The search result; never null.</returns>
        Task<GitAnchorPriorArt> SearchTrackedContentAsync(
            string worktreePath,
            string term,
            int maxSamples,
            CancellationToken token = default)
        {
            GitAnchorPriorArt empty = new GitAnchorPriorArt();
            empty.Term = term ?? "";
            return Task.FromResult(empty);
        }

        /// <summary>
        /// List repository-relative files changed during a mission since the worktree was provisioned.
        /// Includes committed changes plus current tracked and untracked working tree changes; untracked
        /// scratch files (editor backups, merge leftovers) are left out.
        /// </summary>
        /// <param name="worktreePath">Path to the worktree.</param>
        /// <param name="startCommit">Commit hash recorded when the dock was provisioned.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>Normalized changed file paths.</returns>
        Task<IReadOnlyList<string>> GetChangedFilesSinceAsync(string worktreePath, string startCommit, CancellationToken token = default);

        /// <summary>
        /// List repository-relative paths that differ between a base branch and the worktree tip
        /// (base...HEAD), for a caller that decides extra work from the change set, such as the
        /// definition-of-done gate deciding whether a producer change must run a consumer's suite.
        /// A failed read is reported as unavailable, never as an empty change: an empty
        /// <see cref="ChangedPathsRead.Paths"/> list is returned only with
        /// <see cref="ChangedPathsRead.Available"/> true. A caller must treat an unavailable read as
        /// "every path may have changed" and either do the work or refuse with the named reason.
        /// </summary>
        /// <remarks>
        /// This is the one definition: it reads through <see cref="ReadChangedPathsAgainstBaseAsync"/>
        /// and converts any failure except cancellation into an unavailable read carrying the error.
        /// Cancellation propagates.
        /// </remarks>
        /// <param name="worktreePath">Path to the worktree.</param>
        /// <param name="baseBranch">Base branch to diff against.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The changed paths, or an unavailable read naming why it failed.</returns>
        async Task<ChangedPathsRead> GetChangedFilePathsAgainstBaseAsync(string worktreePath, string baseBranch = "main", CancellationToken token = default)
        {
            try
            {
                IReadOnlyList<string> paths = await ReadChangedPathsAgainstBaseAsync(worktreePath, baseBranch, token).ConfigureAwait(false);
                return ChangedPathsRead.FromPaths(paths);
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                return ChangedPathsRead.Unavailable(
                    "could not read changed paths against " + baseBranch + " in " + worktreePath + ": " + ex.GetType().Name + ": " + ex.Message);
            }
        }

        /// <summary>
        /// List repository-relative paths that differ between two commits (fromCommit..toCommit), for a
        /// caller that must attribute a change to one stage: what a stage committed is the difference
        /// between the commit it was provisioned at and its final commit, not its difference from the
        /// target branch. Reads from a repository path, so it works after the stage's dock is gone.
        /// </summary>
        /// <remarks>
        /// The default reports the read as unavailable, never as an empty change: a git seam that does
        /// not really consult a repository must not be able to answer "this stage changed nothing".
        /// </remarks>
        /// <param name="repoPath">Repository or worktree path that holds both commits.</param>
        /// <param name="fromCommit">Commit the change starts from.</param>
        /// <param name="toCommit">Commit the change ends at.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The changed paths, or an unavailable read naming why it failed.</returns>
        Task<ChangedPathsRead> ReadChangedPathsBetweenCommitsAsync(string repoPath, string fromCommit, string toCommit, CancellationToken token = default)
        {
            return Task.FromResult(ChangedPathsRead.Unavailable("this git seam does not read changed paths between commits"));
        }

        /// <summary>
        /// List every path that differs between two full commit ids, with its status (added, modified, deleted,
        /// renamed, type changed), from a repository path, so the change one stage committed stays readable after
        /// its dock is gone. Both commits are verified first; only full object ids are accepted, so moving a branch
        /// can never change what is compared. Paths keep git's exact bytes and case.
        /// </summary>
        /// <remarks>
        /// Every git process runs under <paramref name="timeout"/> and <paramref name="outputLimitBytes"/>. A
        /// missing commit, a timeout, output past the limit, or a git error returns an unavailable read with a named
        /// code, never an empty change. More than <paramref name="maxPaths"/> entries returns the first ones as an
        /// incomplete read with the total. Cancellation propagates. The default reports the read as unsupported, so
        /// a git seam that does not consult a repository cannot answer "nothing changed".
        /// </remarks>
        /// <param name="repoPath">Repository path (normally the vessel's bare repository) that holds both commits.</param>
        /// <param name="fromCommit">Full id of the commit the change starts from.</param>
        /// <param name="toCommit">Full id of the commit the change ends at.</param>
        /// <param name="maxPaths">Most entries to return; at least one.</param>
        /// <param name="timeout">Deadline for each git process.</param>
        /// <param name="outputLimitBytes">Most bytes of comparison output to read.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The changed paths, or an unavailable read naming why it failed.</returns>
        Task<ChangedPathStatusRead> ReadChangedPathStatusesBetweenCommitsAsync(string repoPath, string fromCommit, string toCommit,
            int maxPaths, TimeSpan timeout, int outputLimitBytes, CancellationToken token = default)
        {
            return Task.FromResult(ChangedPathStatusRead.Unavailable(
                ChangedPathStatusRead.NotSupportedCode, "This git seam does not read changed paths between commits."));
        }

        /// <summary>
        /// Read every path the worktree's HEAD changes against the merge point with the base branch,
        /// for a landing gate that must see the whole change. A rename reports both its old and new
        /// name and names are read NUL-separated, so no quoting reaches a path rule. A failure throws:
        /// an unreadable change is unavailable evidence, never an empty change.
        /// </summary>
        /// <remarks>
        /// The default derives the paths from <see cref="DiffAsync"/> through <see cref="GitDiffPaths"/>,
        /// so a git seam that does not implement this member reports the paths of its diff and fails
        /// when its diff fails.
        /// </remarks>
        /// <param name="worktreePath">Path to the worktree.</param>
        /// <param name="baseBranch">Base branch to diff against.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>Changed file paths; empty only when the change is verified empty.</returns>
        async Task<IReadOnlyList<string>> ReadChangedPathsAgainstBaseAsync(string worktreePath, string baseBranch = "main", CancellationToken token = default)
        {
            string diff = await DiffAsync(worktreePath, baseBranch, token).ConfigureAwait(false);
            return GitDiffPaths.ExtractPaths(diff);
        }

        /// <summary>
        /// Check if a pull request has been merged using the gh CLI.
        /// </summary>
        /// <param name="workingDirectory">Path to a repo for gh context.</param>
        /// <param name="prUrl">PR URL to check.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>True if the PR has been merged.</returns>
        Task<bool> IsPrMergedAsync(string workingDirectory, string prUrl, CancellationToken token = default);

        /// <summary>Read provider-backed PR merge identity without deriving evidence from a merged boolean.</summary>
        /// <param name="workingDirectory">Owned repository context for the provider CLI.</param>
        /// <param name="prUrl">Canonical request URL.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>Complete provider evidence, or null when unsupported or unavailable.</returns>
        Task<PullRequestMergeEvidence?> ReadPullRequestMergeEvidenceAsync(string workingDirectory, string prUrl, CancellationToken token = default)
            => Task.FromResult<PullRequestMergeEvidence?>(null);

        /// <summary>
        /// Whether a repo-relative path is tracked by git (committed to the index). Used to decide
        /// where the generated mission instructions may live: a tracked root instruction file such
        /// as CLAUDE.md must never be overwritten, so the generated file goes under
        /// .armada/instructions/ instead. A root file that is merely present but untracked was
        /// written by an earlier generation pass and is the canonical location.
        /// </summary>
        /// <param name="worktreePath">Path to the worktree.</param>
        /// <param name="relativePath">Repo-relative path to test, e.g. "AGENTS.md".</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>True when the path is tracked by git.</returns>
        Task<bool> IsPathTrackedAsync(string worktreePath, string relativePath, CancellationToken token = default)
        {
            // Default: untracked. Real GitService overrides; unit stubs that predate the member
            // keep the behavior they had before it existed (mission brief lands at the root).
            return Task.FromResult(false);
        }

        /// <summary>
        /// Check if a local branch exists in the repository.
        /// </summary>
        /// <param name="repoPath">Path to the repository.</param>
        /// <param name="branchName">Branch name to check.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>True if the branch exists.</returns>
        Task<bool> BranchExistsAsync(string repoPath, string branchName, CancellationToken token = default);

        /// <summary>
        /// Ensure a local branch exists in the repository.
        /// If the matching remote branch exists, sync from it. Otherwise create the branch
        /// from the repository's effective default branch or another available base ref.
        /// Returns false only when the repository has no usable branch history yet.
        /// </summary>
        /// <param name="repoPath">Path to the repository.</param>
        /// <param name="branchName">Branch name to ensure.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>True if the branch exists or was created; false if the repo has no commits/branches.</returns>
        Task<bool> EnsureLocalBranchAsync(string repoPath, string branchName, CancellationToken token = default);

        /// <summary>
        /// Check if a path is registered as a git worktree.
        /// </summary>
        /// <param name="repoPath">Path to the repository.</param>
        /// <param name="worktreePath">Path to check.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>True if the path is a registered worktree.</returns>
        Task<bool> IsWorktreeRegisteredAsync(string repoPath, string worktreePath, CancellationToken token = default);

        /// <summary>
        /// Set the HEAD symbolic-ref in a bare repository to point to the given branch ref.
        /// Used to restore a bare repo HEAD after captain or integration branch cleanup so
        /// subsequent git operations do not see a dangling HEAD.
        /// </summary>
        /// <param name="repoPath">Path to the bare repository.</param>
        /// <param name="targetRef">Full ref name to point HEAD at (e.g. refs/heads/main).</param>
        /// <param name="token">Cancellation token.</param>
        Task SetHeadSymbolicRefAsync(string repoPath, string targetRef, CancellationToken token = default);

        /// <summary>
        /// Count commits reachable from <paramref name="toRef"/> but not from <paramref name="fromRef"/>.
        /// </summary>
        /// <param name="repoPath">Path to the repository.</param>
        /// <param name="fromRef">Base ref.</param>
        /// <param name="toRef">Tip ref.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>Number of commits ahead; 0 when refs are equal or on any error.</returns>
        Task<int> GetCommitCountBetweenAsync(string repoPath, string fromRef, string toRef, CancellationToken token = default);

        /// <summary>
        /// Count the commits reachable from <paramref name="toRef"/> and not from <paramref name="fromRef"/>.
        /// Executes: git rev-list --count {fromRef}..{toRef}
        /// </summary>
        /// <remarks>
        /// Unlike <see cref="GetCommitCountBetweenAsync"/>, a failure is null rather than zero, so a
        /// caller deciding whether unrecorded work exists can tell "none" from "could not tell". The
        /// default implementation answers null.
        /// </remarks>
        /// <param name="repoPath">Repository or checkout in which both refs resolve.</param>
        /// <param name="fromRef">Excluded ref.</param>
        /// <param name="toRef">Included ref.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The commit count, or null when git could not answer.</returns>
        Task<int?> TryCountCommitsBetweenAsync(string repoPath, string fromRef, string toRef, CancellationToken token = default)
        {
            return Task.FromResult<int?>(null);
        }

        /// <summary>
        /// Push the HEAD of a checkout to a branch in another local repository, without force.
        /// Executes: git push {repositoryPath} HEAD:refs/heads/{branchName}
        /// </summary>
        /// <remarks>
        /// The destination is a repository path, never a named remote, so this cannot reach a hosted
        /// remote by accident. The default implementation throws, so a double that cannot push says so.
        /// </remarks>
        /// <param name="worktreePath">Checkout whose HEAD is pushed.</param>
        /// <param name="repositoryPath">Local repository that receives the branch.</param>
        /// <param name="branchName">Destination branch name, without refs/heads/.</param>
        /// <param name="token">Cancellation token.</param>
        Task PushHeadToRepositoryBranchAsync(string worktreePath, string repositoryPath, string branchName, CancellationToken token = default)
        {
            throw new NotSupportedException("This git service cannot push a checkout HEAD to a repository path.");
        }

        /// <summary>
        /// Save a dock's uncommitted work, untracked files included and ignored files excluded, as a commit on
        /// the next free <c>refs/heads/recover/{missionId}-{n}</c> branch in the vessel repository the dock is a
        /// worktree of. The commit's parent is the dock's HEAD, so the branch also keeps every commit the dock made.
        /// </summary>
        /// <remarks>
        /// The snapshot is built in a private index, so the dock's own index, files and branch are never changed.
        /// When the newest recover branch of the mission already holds the same tree, no new branch is written.
        /// The default implementation reports a failure, so a double that cannot snapshot says so.
        /// </remarks>
        /// <param name="worktreePath">Dock worktree.</param>
        /// <param name="missionId">Mission whose work the dock holds; it names the branch.</param>
        /// <param name="message">Snapshot commit message.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The branch that holds the work, or why none does.</returns>
        Task<DockWorkSnapshot> SnapshotDockWorkAsync(string worktreePath, string missionId, string message, CancellationToken token = default)
        {
            return Task.FromResult(DockWorkSnapshot.Failed("this git service cannot snapshot a dock"));
        }
    }
}
