namespace Armada.Core.Models
{
    using System.Collections.Generic;

    /// <summary>
    /// Payload of a <c>mission.landing_conflict_rework</c> event: a parallel plan slice's branch conflicted with its
    /// target in the merge queue, and the slice was sent back to its Worker for one rework round instead of failing.
    /// </summary>
    public sealed class LandingConflictReworkPayload
    {
        #region Public-Members

        /// <summary>Merge queue entry that conflicted.</summary>
        public string? MergeEntryId { get; set; } = null;

        /// <summary>Branch the slice was landing on.</summary>
        public string? TargetBranch { get; set; } = null;

        /// <summary>Files git reported as conflicted.</summary>
        public List<string> ConflictedFiles { get; set; } = new List<string>();

        #endregion
    }
}
