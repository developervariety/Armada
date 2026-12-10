namespace Armada.Core.Models
{
    using System;
    using System.Collections.Generic;
    using Armada.Core.Enums;

    /// <summary>
    /// One blocker per unfinished stage of a voyage. A finished voyage has none.
    /// </summary>
    public sealed class VoyageBlockerReport
    {
        #region Public-Members

        /// <summary>Voyage identifier.</summary>
        public string VoyageId { get; set; } = String.Empty;

        /// <summary>Voyage title.</summary>
        public string? Title { get; set; } = null;

        /// <summary>Voyage status.</summary>
        public VoyageStatusEnum VoyageStatus { get; set; } = VoyageStatusEnum.Open;

        /// <summary>True when the voyage is terminal, so nothing blocks it.</summary>
        public bool Finished { get; set; } = false;

        /// <summary>When the report was built.</summary>
        public DateTime GeneratedUtc { get; set; } = DateTime.UtcNow;

        /// <summary>Stages of the voyage.</summary>
        public int Stages { get; set; } = 0;

        /// <summary>Stages Complete or Cancelled.</summary>
        public int FinishedStages { get; set; } = 0;

        /// <summary>One blocker per unfinished stage, in stage order.</summary>
        public List<VoyageBlocker> Blockers { get; set; } = new List<VoyageBlocker>();

        #endregion
    }
}
