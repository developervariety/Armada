namespace Armada.Core.Services
{
    /// <summary>
    /// Names of the <see cref="CrashPoints"/> placed between the writes of multi-step operations. Each name says which
    /// write has happened and which has not.
    /// </summary>
    public static class CrashPointNames
    {
        #region Public-Members

        /// <summary>A direct landing (LocalMerge, MergeAndPush or PullRequest) recorded its start; nothing is published yet.</summary>
        public const string DirectLandingStarted = "landing.direct-started";

        /// <summary>The interrupted-landing resumer recorded a resume; the landing has not run again yet.</summary>
        public const string LandingResumeRecorded = "landing.resume-recorded";

        #endregion
    }
}
