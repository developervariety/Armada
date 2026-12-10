namespace Armada.Core.Services
{
    using System;

    /// <summary>
    /// One mission's dock-provisioning failure record held by <see cref="DockProvisionBackoff"/>.
    /// </summary>
    public class DockProvisionFailure
    {
        #region Public-Members

        /// <summary>Consecutive provisioning failures, any cause.</summary>
        public int ConsecutiveFailures { get; }

        /// <summary>Consecutive provisioning failures with the latest cause.</summary>
        public int IdenticalCauseFailures { get; }

        /// <summary>The compared form of the latest cause.</summary>
        public string CauseKey { get; }

        /// <summary>Wait before the next attempt.</summary>
        public TimeSpan Delay { get; }

        /// <summary>When the next attempt may start.</summary>
        public DateTime RetryAtUtc { get; }

        /// <summary>True when the same-cause limit is reached and the mission fails.</summary>
        public bool Exhausted { get; }

        #endregion

        #region Constructors-and-Factories

        /// <summary>
        /// Instantiate.
        /// </summary>
        /// <param name="consecutiveFailures">Consecutive failures, any cause.</param>
        /// <param name="identicalCauseFailures">Consecutive failures with the latest cause.</param>
        /// <param name="causeKey">Compared form of the latest cause.</param>
        /// <param name="delay">Wait before the next attempt.</param>
        /// <param name="retryAtUtc">When the next attempt may start.</param>
        /// <param name="exhausted">Whether the same-cause limit is reached.</param>
        public DockProvisionFailure(int consecutiveFailures, int identicalCauseFailures, string causeKey, TimeSpan delay, DateTime retryAtUtc, bool exhausted)
        {
            ConsecutiveFailures = consecutiveFailures;
            IdenticalCauseFailures = identicalCauseFailures;
            CauseKey = causeKey ?? String.Empty;
            Delay = delay;
            RetryAtUtc = retryAtUtc;
            Exhausted = exhausted;
        }

        #endregion
    }
}
