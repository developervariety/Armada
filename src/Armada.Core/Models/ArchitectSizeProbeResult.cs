namespace Armada.Core.Models
{
    using System;
    using System.Collections.Generic;
    using Armada.Core.Enums;

    /// <summary>
    /// What the pre-Architect size probe measured and the size class it chose.
    /// </summary>
    public sealed class ArchitectSizeProbeResult
    {
        #region Public-Members

        /// <summary>
        /// Size class.
        /// </summary>
        public ArchitectPlanSizeEnum Size { get; set; } = ArchitectPlanSizeEnum.Medium;

        /// <summary>
        /// Existing repository files the request names.
        /// </summary>
        public List<string> NamedFiles { get; set; } = new List<string>();

        /// <summary>
        /// Total lines of the named existing files.
        /// </summary>
        public long NamedLines { get; set; } = 0;

        /// <summary>
        /// Paths the request names that do not exist yet.
        /// </summary>
        public List<string> NewPaths { get; set; } = new List<string>();

        /// <summary>
        /// Tracked files in the repository, or null when not measured.
        /// </summary>
        public int? RepositoryFiles { get; set; } = null;

        /// <summary>
        /// Median changed lines of the most recent commits, or null when not measured.
        /// </summary>
        public int? RecentDiffMedianLines { get; set; } = null;

        /// <summary>
        /// Characters in the request text.
        /// </summary>
        public int RequestCharacters { get; set; } = 0;

        /// <summary>
        /// Plain reason for the size class.
        /// </summary>
        public string Reason { get; set; } = String.Empty;

        #endregion
    }
}
