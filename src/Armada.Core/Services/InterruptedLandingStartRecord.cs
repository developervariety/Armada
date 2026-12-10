namespace Armada.Core.Services
{
    using System;
    using System.Text.Json.Serialization;

    /// <summary>
    /// The payload of a <see cref="InterruptedLandingResumer.LandingStartedEventType"/> event: which work a direct landing
    /// started to publish. The resumer runs a landing again only while the mission still carries the same work.
    /// </summary>
    public sealed class InterruptedLandingStartRecord
    {
        #region Public-Members

        /// <summary>
        /// The mission commit the landing started to publish.
        /// </summary>
        [JsonPropertyName("commitHash")]
        public string CommitHash { get; set; } = String.Empty;

        /// <summary>
        /// The mission branch the landing started to publish.
        /// </summary>
        [JsonPropertyName("branchName")]
        public string BranchName { get; set; } = String.Empty;

        /// <summary>
        /// The publishing mode (LocalMerge, MergeAndPush or PullRequest).
        /// </summary>
        [JsonPropertyName("landingMode")]
        public string LandingMode { get; set; } = String.Empty;

        #endregion
    }
}
