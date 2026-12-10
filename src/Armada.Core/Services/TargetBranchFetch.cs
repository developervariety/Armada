namespace Armada.Core.Services
{
    using System;
    using System.Threading;
    using System.Threading.Tasks;
    using SyslogLogging;
    using Armada.Core.Services.Interfaces;

    /// <summary>
    /// Fetch only the branch a landing reads. Docks of every vessel on one repository share one clone, so a full
    /// <c>fetch --all --prune</c> rewrites every other vessel's remote-tracking refs while they land. When the target
    /// branch is known, only <c>refs/remotes/origin/&lt;target&gt;</c> is refreshed; when the narrow fetch cannot run
    /// (no origin remote, a host that does not support it, an unknown branch) the caller's full fetch runs instead, so
    /// behaviour never gets worse than the full fetch.
    /// </summary>
    public static class TargetBranchFetch
    {
        #region Public-Methods

        /// <summary>
        /// Refresh the target branch's remote-tracking ref, falling back to <see cref="IGitService.FetchAsync"/>.
        /// </summary>
        /// <param name="git">Git service.</param>
        /// <param name="repoPath">Repository path (working tree or bare clone).</param>
        /// <param name="targetBranch">The branch the caller reads; null or blank runs the full fetch.</param>
        /// <param name="logging">Optional logging for the fallback.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>True when only the target branch was fetched; false when the full fetch ran.</returns>
        /// <exception cref="ArgumentNullException">Thrown when git is null or repoPath is null or empty.</exception>
        public static async Task<bool> FetchAsync(IGitService git, string repoPath, string? targetBranch, LoggingModule? logging = null, CancellationToken token = default)
        {
            if (git == null) throw new ArgumentNullException(nameof(git));
            if (String.IsNullOrEmpty(repoPath)) throw new ArgumentNullException(nameof(repoPath));

            if (IsSingleBranchName(targetBranch))
            {
                try
                {
                    await git.RefreshRemoteTrackingBranchAsync(repoPath, targetBranch!.Trim(), token).ConfigureAwait(false);
                    return true;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    logging?.Debug("[TargetBranchFetch] fetch of " + targetBranch + " alone did not run in " + repoPath
                        + ", fetching all remotes: " + ex.Message);
                }
            }

            await git.FetchAsync(repoPath, token).ConfigureAwait(false);
            return false;
        }

        #endregion

        #region Private-Methods

        private static bool IsSingleBranchName(string? branch)
        {
            if (String.IsNullOrWhiteSpace(branch)) return false;
            string trimmed = branch.Trim();
            foreach (char c in trimmed)
            {
                if (Char.IsWhiteSpace(c) || c == ':' || c == '*') return false;
            }

            return !trimmed.StartsWith("-", StringComparison.Ordinal);
        }

        #endregion
    }
}
