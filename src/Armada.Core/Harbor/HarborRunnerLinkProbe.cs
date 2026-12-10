namespace Armada.Core.Harbor
{
    using System;
    using Armada.Core.Services;

    /// <summary>
    /// Reads a job's runner link state from the job coordinator (which runner owns the job) and the session
    /// registry (whether that runner has a current link).
    /// </summary>
    public sealed class HarborRunnerLinkProbe : IHarborRunnerLinkProbe
    {
        #region Private-Members

        private readonly HarborJobCoordinator _Coordinator;
        private readonly HarborRunnerSessionRegistry _Registry;

        #endregion

        #region Constructors-and-Factories

        /// <summary>
        /// Instantiate.
        /// </summary>
        /// <param name="coordinator">Job coordinator that binds each job to its runner.</param>
        /// <param name="registry">Session registry that holds each runner's current link.</param>
        /// <exception cref="ArgumentNullException">Thrown when an argument is null.</exception>
        public HarborRunnerLinkProbe(HarborJobCoordinator coordinator, HarborRunnerSessionRegistry registry)
        {
            _Coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
            _Registry = registry ?? throw new ArgumentNullException(nameof(registry));
        }

        #endregion

        #region Public-Methods

        /// <inheritdoc />
        public HarborRunnerLinkStateEnum GetJobRunnerLinkState(string harborJobId)
        {
            if (String.IsNullOrWhiteSpace(harborJobId)) return HarborRunnerLinkStateEnum.Unknown;
            if (!_Coordinator.TryGetJob(harborJobId, out HarborJobSnapshot? job) || job == null) return HarborRunnerLinkStateEnum.Unknown;
            if (HarborJobRecord.IsTerminal(job.State)) return HarborRunnerLinkStateEnum.Unknown;
            return _Registry.TryGetCurrent(job.RunnerId, out HarborRunnerSession? session) && session != null
                ? HarborRunnerLinkStateEnum.Linked
                : HarborRunnerLinkStateEnum.Unlinked;
        }

        #endregion
    }
}
