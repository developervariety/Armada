namespace Armada.Core.Harbor
{
    /// <summary>
    /// Reads whether the Harbor runner that owns a job is linked to this Admiral. The stall rule reads it, so a
    /// captain whose runner lost its link is held as unreachable instead of being judged stalled.
    /// </summary>
    public interface IHarborRunnerLinkProbe
    {
        /// <summary>
        /// Read the link state of the runner that owns a Harbor job.
        /// </summary>
        /// <param name="harborJobId">Server-issued Harbor job identifier.</param>
        /// <returns>The link state; <see cref="HarborRunnerLinkStateEnum.Unknown"/> when the job is not known here.</returns>
        HarborRunnerLinkStateEnum GetJobRunnerLinkState(string harborJobId);
    }
}
