namespace Armada.Core.Models
{
    using System;
    using System.Collections.Generic;

    /// <summary>Earlier gate evidence adopted by a staged native Check.</summary>
    public sealed class StagedCheckAdoptionSnapshot
    {
        #region Public-Members

        /// <summary>Recorded adoption kind.</summary>
        public string Kind { get; set; } = String.Empty;

        /// <summary>Mission whose gate supplied the evidence.</summary>
        public string MissionId { get; set; } = String.Empty;

        /// <summary>Commit measured by that gate.</summary>
        public string CommitHash { get; set; } = String.Empty;

        /// <summary>Safe gate label.</summary>
        public string Label { get; set; } = String.Empty;

        /// <summary>Recorded UTC time the earlier gate passed.</summary>
        public DateTime PassedUtc { get; set; } = default;

        /// <summary>Check run whose pass was reused, for a <c>check_run_reuse</c> source; null otherwise.</summary>
        public string? SourceCheckRunId { get; set; } = null;

        /// <summary>Git tree hash both runs checked, for a <c>check_run_reuse</c> source; null otherwise.</summary>
        public string? TreeHash { get; set; } = null;

        /// <summary>Workflow profile id both runs ran under, for a <c>check_run_reuse</c> source; null otherwise.</summary>
        public string? WorkflowProfileId { get; set; } = null;

        /// <summary>Pinned sibling commits both runs used, for a <c>check_run_reuse</c> source; null otherwise.</summary>
        public List<string>? SiblingShas { get; set; } = null;

        /// <summary>False because this Check adopted evidence and ran no command.</summary>
        public bool ExecutedByThisCheck { get; set; } = false;

        #endregion
    }
}
