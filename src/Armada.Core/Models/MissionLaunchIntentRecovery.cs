namespace Armada.Core.Models
{
    using System.Collections.Generic;

    /// <summary>
    /// Result of the startup recovery of open mission launch intents.
    /// </summary>
    public class MissionLaunchIntentRecovery
    {
        #region Public-Members

        /// <summary>Open intents found.</summary>
        public int OpenIntents { get; set; } = 0;

        /// <summary>Intents closed as recovered.</summary>
        public int IntentsClosed { get; set; } = 0;

        /// <summary>Orphan processes stopped.</summary>
        public List<int> StoppedProcessIds { get; set; } = new List<int>();

        /// <summary>One line per intent left open because a process could not be stopped.</summary>
        public List<string> Failures { get; set; } = new List<string>();

        #endregion
    }
}
