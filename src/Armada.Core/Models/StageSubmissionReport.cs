namespace Armada.Core.Models
{
    using System;
    using System.Collections.Generic;

    /// <summary>
    /// The typed submissions of one mission, newest first, as the read tool and the REST route return them.
    /// </summary>
    public sealed class StageSubmissionReport
    {
        #region Public-Members

        /// <summary>
        /// Mission the submissions belong to.
        /// </summary>
        public string MissionId { get; set; } = String.Empty;

        /// <summary>
        /// The submissions, newest first.
        /// </summary>
        public List<StageSubmission> Submissions { get; set; } = new List<StageSubmission>();

        #endregion
    }
}
