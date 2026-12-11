namespace Armada.Core.Services
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Threading;
    using Armada.Core.Enums;

    /// <summary>
    /// Shared and exclusive leases on a Claude Code login home, within this process. A running captain holds a shared
    /// lease for its whole run, because the Claude Code CLI renews its own sign-in and owns the home's refresh token while
    /// it runs. Armada's own renewal takes the exclusive lease, which is granted only while nobody holds the home:
    /// refresh tokens rotate, so two holders renewing with one refresh token would sign the login out. Keys are the
    /// full home paths (case-insensitive on Windows and macOS). Thread safe.
    /// </summary>
    public sealed class ClaudeHomeLeases
    {
        #region Public-Members

        /// <summary>
        /// The leases of this process.
        /// </summary>
        public static ClaudeHomeLeases Shared { get; } = new ClaudeHomeLeases();

        /// <summary>
        /// Longest time <see cref="AcquireShared"/> waits for a running renewal, in milliseconds. Default 30000, clamped to
        /// 0..300000. A renewal holds its lease for one bounded token request.
        /// </summary>
        public int SharedWaitMilliseconds
        {
            get => _SharedWaitMilliseconds;
            set => _SharedWaitMilliseconds = Math.Clamp(value, 0, 300000);
        }

        #endregion

        #region Private-Members

        private readonly object _Lock = new object();
        private readonly Dictionary<string, int> _SharedCounts;
        private readonly HashSet<string> _Exclusive;
        private int _SharedWaitMilliseconds = 30000;

        #endregion

        #region Constructors-and-Factories

        /// <summary>
        /// Instantiate an independent lease table. Production code uses <see cref="Shared"/>.
        /// </summary>
        public ClaudeHomeLeases()
        {
            StringComparer comparer = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            _SharedCounts = new Dictionary<string, int>(comparer);
            _Exclusive = new HashSet<string>(comparer);
        }

        #endregion

        #region Public-Methods

        /// <summary>
        /// Take a shared lease on a login home for a captain run. Waits up to <see cref="SharedWaitMilliseconds"/> for a
        /// running renewal to finish, then takes the lease anyway, so a launch is never refused by a renewal.
        /// </summary>
        /// <param name="homeDirectory">The login home.</param>
        /// <returns>The lease; dispose it when the run ends.</returns>
        /// <exception cref="ArgumentNullException">The home is null or empty.</exception>
        public IDisposable AcquireShared(string homeDirectory)
        {
            string key = Key(homeDirectory);
            lock (_Lock)
            {
                DateTime deadline = DateTime.UtcNow.AddMilliseconds(_SharedWaitMilliseconds);
                while (_Exclusive.Contains(key))
                {
                    TimeSpan remaining = deadline - DateTime.UtcNow;
                    if (remaining <= TimeSpan.Zero) break;
                    Monitor.Wait(_Lock, remaining);
                }

                _SharedCounts.TryGetValue(key, out int count);
                _SharedCounts[key] = count + 1;
            }

            return new Lease(this, key, false);
        }

        /// <summary>
        /// Acquire a shared lease on a Claude Code login home when <paramref name="runtime"/> is
        /// <see cref="AgentRuntimeEnum.ClaudeCode"/> and <paramref name="isolationPlan"/> supplies a non-empty
        /// <see cref="CaptainAccountLaunch.ClaudeConfigDirVariable"/> directory; returns null otherwise.
        /// </summary>
        /// <param name="runtime">Captain runtime being launched.</param>
        /// <param name="isolationPlan">Isolation plan for the launch, or null.</param>
        /// <returns>The lease to dispose when the launch ends, or null when no Claude login home applies.</returns>
        public static IDisposable? AcquireSharedForLaunch(AgentRuntimeEnum runtime, CaptainLaunchIsolationPlan? isolationPlan)
        {
            if (runtime != AgentRuntimeEnum.ClaudeCode || isolationPlan == null) return null;
            if (!isolationPlan.EnvironmentOverrides.TryGetValue(CaptainAccountLaunch.ClaudeConfigDirVariable, out string? claudeHomeDir))
                return null;
            if (String.IsNullOrWhiteSpace(claudeHomeDir)) return null;
            return Shared.AcquireShared(claudeHomeDir);
        }

        /// <summary>
        /// Try to take the exclusive lease on a login home without waiting. Fails while any shared or exclusive lease is
        /// held on it.
        /// </summary>
        /// <param name="homeDirectory">The login home.</param>
        /// <param name="lease">The lease when taken; dispose it when the renewal ends.</param>
        /// <returns>True when the lease was taken.</returns>
        /// <exception cref="ArgumentNullException">The home is null or empty.</exception>
        public bool TryAcquireExclusive(string homeDirectory, out IDisposable? lease)
        {
            string key = Key(homeDirectory);
            lock (_Lock)
            {
                lease = null;
                if (_Exclusive.Contains(key)) return false;
                if (_SharedCounts.TryGetValue(key, out int count) && count > 0) return false;
                _Exclusive.Add(key);
            }

            lease = new Lease(this, key, true);
            return true;
        }

        /// <summary>
        /// True when any lease is held on the login home.
        /// </summary>
        /// <param name="homeDirectory">The login home.</param>
        /// <returns>True when held.</returns>
        public bool IsHeld(string homeDirectory)
        {
            string key = Key(homeDirectory);
            lock (_Lock)
            {
                return _Exclusive.Contains(key) || (_SharedCounts.TryGetValue(key, out int count) && count > 0);
            }
        }

        #endregion

        #region Private-Methods

        private static string Key(string homeDirectory)
        {
            if (String.IsNullOrWhiteSpace(homeDirectory)) throw new ArgumentNullException(nameof(homeDirectory));
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(homeDirectory.Trim()));
        }

        private void Release(string key, bool exclusive)
        {
            lock (_Lock)
            {
                if (exclusive)
                {
                    _Exclusive.Remove(key);
                }
                else if (_SharedCounts.TryGetValue(key, out int count))
                {
                    if (count <= 1) _SharedCounts.Remove(key);
                    else _SharedCounts[key] = count - 1;
                }

                Monitor.PulseAll(_Lock);
            }
        }

        #endregion

        #region Private-Types

        private sealed class Lease : IDisposable
        {
            private readonly ClaudeHomeLeases _Owner;
            private readonly string _Key;
            private readonly bool _Exclusive;
            private int _Disposed = 0;

            public Lease(ClaudeHomeLeases owner, string key, bool exclusive)
            {
                _Owner = owner;
                _Key = key;
                _Exclusive = exclusive;
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _Disposed, 1) != 0) return;
                _Owner.Release(_Key, _Exclusive);
            }
        }

        #endregion
    }
}
