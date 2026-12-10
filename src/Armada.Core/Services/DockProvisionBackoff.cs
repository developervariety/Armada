namespace Armada.Core.Services
{
    using System;
    using System.Collections.Concurrent;

    /// <summary>
    /// Per-mission backoff after dock-provisioning failures. Each consecutive failure doubles the wait
    /// before the next attempt, from the initial delay up to the maximum. A run of failures with the same
    /// cause reaching the limit is terminal. A successful provisioning clears the mission's record.
    /// The record is held in memory; an admiral restart starts every mission at its first attempt again.
    /// </summary>
    public class DockProvisionBackoff
    {
        #region Public-Members

        /// <summary>
        /// Reason code for a mission that waits out a provisioning backoff, and prefix of its terminal failure.
        /// </summary>
        public const string LaunchFailingCode = "launch_failing";

        /// <summary>Default wait after the first failure.</summary>
        public static readonly TimeSpan DefaultInitialDelay = TimeSpan.FromSeconds(30);

        /// <summary>Default longest wait between attempts.</summary>
        public static readonly TimeSpan DefaultMaximumDelay = TimeSpan.FromMinutes(5);

        /// <summary>Default number of consecutive failures with the same cause that fails the mission.</summary>
        public const int DefaultIdenticalCauseLimit = 8;

        /// <summary>Wait after the first failure.</summary>
        public TimeSpan InitialDelay { get; }

        /// <summary>Longest wait between attempts.</summary>
        public TimeSpan MaximumDelay { get; }

        /// <summary>Consecutive failures with the same cause that fail the mission.</summary>
        public int IdenticalCauseLimit { get; }

        #endregion

        #region Private-Members

        private readonly Func<DateTime> _UtcNow;
        private readonly ConcurrentDictionary<string, DockProvisionFailure> _Failures = new ConcurrentDictionary<string, DockProvisionFailure>(StringComparer.Ordinal);

        #endregion

        #region Constructors-and-Factories

        /// <summary>
        /// Instantiate with the default delays and limit.
        /// </summary>
        public DockProvisionBackoff()
            : this(DefaultInitialDelay, DefaultMaximumDelay, DefaultIdenticalCauseLimit, null)
        {
        }

        /// <summary>
        /// Instantiate.
        /// </summary>
        /// <param name="initialDelay">Wait after the first failure; at least zero.</param>
        /// <param name="maximumDelay">Longest wait; at least the initial delay.</param>
        /// <param name="identicalCauseLimit">Consecutive same-cause failures that fail the mission; at least 1.</param>
        /// <param name="utcNow">Clock; null uses the system clock.</param>
        public DockProvisionBackoff(TimeSpan initialDelay, TimeSpan maximumDelay, int identicalCauseLimit, Func<DateTime>? utcNow)
        {
            InitialDelay = initialDelay < TimeSpan.Zero ? TimeSpan.Zero : initialDelay;
            MaximumDelay = maximumDelay < InitialDelay ? InitialDelay : maximumDelay;
            IdenticalCauseLimit = identicalCauseLimit < 1 ? 1 : identicalCauseLimit;
            _UtcNow = utcNow ?? (() => DateTime.UtcNow);
        }

        #endregion

        #region Public-Methods

        /// <summary>
        /// Record a provisioning failure and schedule the next attempt.
        /// </summary>
        /// <param name="missionId">Mission whose provisioning failed.</param>
        /// <param name="cause">Failure cause; the first line names the cause compared for identity.</param>
        /// <returns>The mission's failure record after this failure.</returns>
        public DockProvisionFailure RecordFailure(string missionId, string? cause)
        {
            if (String.IsNullOrEmpty(missionId)) throw new ArgumentNullException(nameof(missionId));
            string key = CauseKey(cause);
            DateTime now = _UtcNow();
            return _Failures.AddOrUpdate(
                missionId,
                id => Next(null, key, now),
                (id, previous) => Next(previous, key, now));
        }

        /// <summary>
        /// Whether the mission still waits out its backoff.
        /// </summary>
        /// <param name="missionId">Mission.</param>
        /// <param name="retryAtUtc">When the next attempt may start; MinValue when the mission does not wait.</param>
        /// <returns>True while the next attempt is not yet due.</returns>
        public bool IsWaiting(string missionId, out DateTime retryAtUtc)
        {
            retryAtUtc = DateTime.MinValue;
            if (String.IsNullOrEmpty(missionId) || !_Failures.TryGetValue(missionId, out DockProvisionFailure? failure)) return false;
            if (_UtcNow() >= failure.RetryAtUtc) return false;
            retryAtUtc = failure.RetryAtUtc;
            return true;
        }

        /// <summary>
        /// Forget the mission's failures, after a successful provisioning or a terminal failure.
        /// </summary>
        /// <param name="missionId">Mission.</param>
        public void Clear(string missionId)
        {
            if (!String.IsNullOrEmpty(missionId)) _Failures.TryRemove(missionId, out DockProvisionFailure? _);
        }

        #endregion

        #region Private-Methods

        private DockProvisionFailure Next(DockProvisionFailure? previous, string causeKey, DateTime now)
        {
            int consecutive = (previous?.ConsecutiveFailures ?? 0) + 1;
            int identical = previous != null && String.Equals(previous.CauseKey, causeKey, StringComparison.Ordinal)
                ? previous.IdenticalCauseFailures + 1
                : 1;
            TimeSpan delay = InitialDelay;
            for (int i = 1; i < consecutive && delay < MaximumDelay; i++)
                delay = TimeSpan.FromTicks(delay.Ticks * 2);
            if (delay > MaximumDelay) delay = MaximumDelay;
            return new DockProvisionFailure(consecutive, identical, causeKey, delay, now + delay, identical >= IdenticalCauseLimit);
        }

        private static string CauseKey(string? cause)
        {
            if (String.IsNullOrWhiteSpace(cause)) return String.Empty;
            string trimmed = cause.Trim();
            int newline = trimmed.IndexOf('\n');
            if (newline >= 0) trimmed = trimmed.Substring(0, newline).TrimEnd();
            return trimmed.Length > 200 ? trimmed.Substring(0, 200) : trimmed;
        }

        #endregion
    }
}
