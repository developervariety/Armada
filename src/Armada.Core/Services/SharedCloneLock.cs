namespace Armada.Core.Services
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>
    /// Locks for one git clone that several vessels share. Vessels with one repository URL share one clone, and every
    /// dock of every such vessel shares that clone's refs, so two git processes that write refs (fetch, push, prune,
    /// update-ref, branch and worktree changes) at the same moment fail with "cannot lock ref".
    /// </summary>
    /// <remarks>
    /// Two separate lock tables are kept:
    /// <list type="bullet">
    /// <item>The clone lock, keyed by the normalized common git directory, is taken around each single ref-writing git
    /// process (see <see cref="GitRefWriteClassifier"/>). It is the innermost lock: nothing waits for another lock while
    /// holding it, and it is never held across two processes, so it cannot deadlock.</item>
    /// <item>The landing target lock, keyed by host, clone and target branch (<see cref="LandingTargetKey"/>), is held
    /// for one whole direct landing, so two vessels that publish to one branch of one clone never push at once. It is
    /// taken inside the per-vessel <see cref="VesselRepositoryLock"/> and outside the clone lock, in that fixed order.</item>
    /// </list>
    /// Thread safety: every member is safe to call from any thread.
    /// </remarks>
    public sealed class SharedCloneLock
    {
        #region Public-Members

        /// <summary>
        /// The lock registry shared by every git caller in this process.
        /// </summary>
        public static SharedCloneLock Default { get; } = new SharedCloneLock();

        /// <summary>
        /// How long a git command waits for the clone lock before failing with
        /// <see cref="SharedCloneLockTimeoutException"/>. Default 10 minutes, minimum 1 second, maximum 1 hour. One fetch
        /// or push may run for the full git process timeout, so the default allows several queued commands.
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException">Thrown when the value is outside 1 second to 1 hour.</exception>
        public TimeSpan WaitTimeout
        {
            get
            {
                return _WaitTimeout;
            }
            set
            {
                if (value < TimeSpan.FromSeconds(1) || value > TimeSpan.FromHours(1))
                    throw new ArgumentOutOfRangeException(nameof(WaitTimeout), value, "WaitTimeout must be between 1 second and 1 hour.");
                _WaitTimeout = value;
            }
        }

        #endregion

        #region Private-Members

        private readonly ConcurrentDictionary<string, SemaphoreSlim> _CloneLocks = new ConcurrentDictionary<string, SemaphoreSlim>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, SemaphoreSlim> _TargetLocks = new ConcurrentDictionary<string, SemaphoreSlim>(StringComparer.Ordinal);
        private TimeSpan _WaitTimeout = TimeSpan.FromMinutes(10);
        private static readonly TimeSpan _ResolveTimeout = TimeSpan.FromSeconds(30);

        #endregion

        #region Constructors-and-Factories

        /// <summary>
        /// Instantiate a lock registry independent of <see cref="Default"/> (tests, or a host that wants its own).
        /// </summary>
        public SharedCloneLock()
        {
        }

        #endregion

        #region Public-Methods

        /// <summary>
        /// Normalize a clone path into the key its lock is stored under: the full path without trailing separators.
        /// Comparison ignores case, so one clone reached through two spellings on a case-insensitive host shares a lock;
        /// on a case-sensitive host two clones whose paths differ only in case wait for each other, which is safe.
        /// </summary>
        /// <param name="clonePath">Path of the repository's common git directory.</param>
        /// <returns>The key.</returns>
        /// <exception cref="ArgumentNullException">Thrown when clonePath is null or empty.</exception>
        public static string NormalizeKey(string clonePath)
        {
            if (String.IsNullOrEmpty(clonePath)) throw new ArgumentNullException(nameof(clonePath));
            string full;
            try
            {
                full = Path.GetFullPath(clonePath);
            }
            catch (ArgumentException)
            {
                full = clonePath;
            }
            catch (NotSupportedException)
            {
                full = clonePath;
            }

            string trimmed = full.TrimEnd('/', '\\');
            return trimmed.Length == 0 ? full : trimmed;
        }

        /// <summary>
        /// The landing target key: host, normalized clone path and target branch. Landings with one key publish to one
        /// ref and must not run at once, even when they belong to different vessels.
        /// </summary>
        /// <param name="host">The host that runs the landing ("admiral", or a Harbor runner identity).</param>
        /// <param name="clonePath">The clone the landing publishes from.</param>
        /// <param name="targetBranch">The branch the landing publishes to.</param>
        /// <returns>The key.</returns>
        /// <exception cref="ArgumentNullException">Thrown when clonePath is null or empty.</exception>
        public static string LandingTargetKey(string? host, string clonePath, string? targetBranch)
        {
            if (String.IsNullOrEmpty(clonePath)) throw new ArgumentNullException(nameof(clonePath));
            string resolvedHost = String.IsNullOrWhiteSpace(host) ? "admiral" : host!.Trim();
            string clone = String.Equals(resolvedHost, "admiral", StringComparison.Ordinal)
                ? ((OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()) ? NormalizeKey(clonePath).ToLowerInvariant() : NormalizeKey(clonePath))
                : clonePath;
            return resolvedHost + "\n" + clone + "\n" + (targetBranch ?? String.Empty).Trim();
        }

        /// <summary>
        /// Wait for the lock of one clone. Dispose the result to release it.
        /// </summary>
        /// <param name="clonePath">Path of the repository's common git directory.</param>
        /// <param name="operation">What will run under the lock, for the timeout message (for example "git fetch").</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>A handle that releases the lock when disposed.</returns>
        /// <exception cref="ArgumentNullException">Thrown when clonePath is null or empty.</exception>
        /// <exception cref="SharedCloneLockTimeoutException">Thrown when the lock is not free within <see cref="WaitTimeout"/>.</exception>
        /// <exception cref="OperationCanceledException">Thrown when the token is cancelled while waiting.</exception>
        public async Task<SharedCloneLockHandle> AcquireAsync(string clonePath, string operation, CancellationToken token = default)
        {
            string key = NormalizeKey(clonePath);
            SemaphoreSlim gate = _CloneLocks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
            TimeSpan timeout = _WaitTimeout;
            bool acquired = await gate.WaitAsync(timeout, token).ConfigureAwait(false);
            if (!acquired) throw new SharedCloneLockTimeoutException(key, operation ?? String.Empty, timeout);
            return new SharedCloneLockHandle(gate);
        }

        /// <summary>
        /// Take the clone lock for one git command when the command writes shared refs, and do nothing otherwise.
        /// The clone is the working directory's common git directory, so a dock and its bare clone share one lock.
        /// </summary>
        /// <param name="workingDirectory">The directory git runs in; null or empty never locks.</param>
        /// <param name="args">The git arguments, without the leading "git".</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>A handle to dispose after the command ends, or null when the command needs no lock.</returns>
        /// <exception cref="SharedCloneLockTimeoutException">Thrown when the lock is not free within <see cref="WaitTimeout"/>.</exception>
        /// <exception cref="OperationCanceledException">Thrown when the token is cancelled while waiting.</exception>
        public async Task<SharedCloneLockHandle?> AcquireForGitAsync(string? workingDirectory, IReadOnlyList<string>? args, CancellationToken token = default)
        {
            if (String.IsNullOrEmpty(workingDirectory) || !GitRefWriteClassifier.WritesSharedRefs(args)) return null;
            string clonePath = await ResolveClonePathAsync(workingDirectory!, token).ConfigureAwait(false);
            string operation = "git " + String.Join(" ", args!.Take(2));
            return await AcquireAsync(clonePath, operation, token).ConfigureAwait(false);
        }

        /// <summary>
        /// Wait for the landing target lock of one key from <see cref="LandingTargetKey"/>. A landing can run for many
        /// minutes, so this wait has no timeout and ends only when the lock is free or the token is cancelled.
        /// </summary>
        /// <param name="key">The landing target key.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>A handle that releases the lock when disposed.</returns>
        /// <exception cref="ArgumentNullException">Thrown when key is null or empty.</exception>
        /// <exception cref="OperationCanceledException">Thrown when the token is cancelled while waiting.</exception>
        public async Task<SharedCloneLockHandle> AcquireLandingTargetAsync(string key, CancellationToken token = default)
        {
            if (String.IsNullOrEmpty(key)) throw new ArgumentNullException(nameof(key));
            SemaphoreSlim gate = _TargetLocks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(token).ConfigureAwait(false);
            return new SharedCloneLockHandle(gate);
        }

        /// <summary>
        /// Whether the lock of one clone is held right now (diagnostics and tests).
        /// </summary>
        /// <param name="clonePath">Path of the repository's common git directory.</param>
        /// <returns>True while a command holds the lock.</returns>
        /// <exception cref="ArgumentNullException">Thrown when clonePath is null or empty.</exception>
        public bool IsHeld(string clonePath)
        {
            string key = NormalizeKey(clonePath);
            return _CloneLocks.TryGetValue(key, out SemaphoreSlim? gate) && gate.CurrentCount == 0;
        }

        /// <summary>
        /// Whether the landing target lock of one key is held right now (diagnostics and tests).
        /// </summary>
        /// <param name="key">The landing target key.</param>
        /// <returns>True while a landing holds the lock.</returns>
        public bool IsLandingTargetHeld(string key)
        {
            if (String.IsNullOrEmpty(key)) return false;
            return _TargetLocks.TryGetValue(key, out SemaphoreSlim? gate) && gate.CurrentCount == 0;
        }

        /// <summary>
        /// The clone a working directory writes refs into: its common git directory (the shared bare clone for a dock,
        /// .git for a plain checkout), as the absolute path git reports. A directory that is not a repository is its own
        /// key. git older than 2.31 echoes the unknown --path-format option, so the relative form is used there.
        /// </summary>
        /// <param name="workingDirectory">The directory git runs in.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The clone path.</returns>
        /// <exception cref="ArgumentNullException">Thrown when workingDirectory is null or empty.</exception>
        public static async Task<string> ResolveClonePathAsync(string workingDirectory, CancellationToken token = default)
        {
            if (String.IsNullOrEmpty(workingDirectory)) throw new ArgumentNullException(nameof(workingDirectory));
            if (!Directory.Exists(workingDirectory)) return workingDirectory;

            BoundedProcessResult absolute = await RunRevParseAsync(workingDirectory, token, "rev-parse", "--path-format=absolute", "--git-common-dir").ConfigureAwait(false);
            if (Succeeded(absolute))
            {
                string? line = absolute.StandardOutput
                    .Split('\n')
                    .Select(l => l.Trim())
                    .FirstOrDefault(l => l.Length > 0 && !l.StartsWith("--", StringComparison.Ordinal));
                if (!String.IsNullOrEmpty(line) && Path.IsPathRooted(line)) return line!;
            }

            BoundedProcessResult common = await RunRevParseAsync(workingDirectory, token, "rev-parse", "--git-common-dir").ConfigureAwait(false);
            string dir = Succeeded(common) ? common.StandardOutput.Trim() : String.Empty;
            if (String.IsNullOrEmpty(dir)) return workingDirectory;
            if (Path.IsPathRooted(dir)) return dir;
            return Path.Combine(workingDirectory, dir);
        }

        #endregion

        #region Private-Methods

        private static async Task<BoundedProcessResult> RunRevParseAsync(string workingDirectory, CancellationToken token, params string[] args)
        {
            BoundedProcessRequest request = new BoundedProcessRequest(GitProcessStartInfo.Create(workingDirectory, args), _ResolveTimeout)
            {
                OutputLimitBytes = 64 * 1024
            };
            BoundedProcessResult result = await BoundedProcessRunner.RunAsync(request, token).ConfigureAwait(false);
            if (result.Cancelled)
            {
                token.ThrowIfCancellationRequested();
                throw new OperationCanceledException(token);
            }

            return result;
        }

        private static bool Succeeded(BoundedProcessResult result)
        {
            return !result.TimedOut && !result.Cancelled && result.ExitCode == 0;
        }

        #endregion
    }
}
