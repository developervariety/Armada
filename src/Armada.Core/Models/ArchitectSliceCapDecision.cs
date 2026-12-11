namespace Armada.Core.Models
{
    using System;
    using Armada.Core.Enums;

    /// <summary>
    /// The slice cap an Architect plan is checked against, and where it came from.
    /// </summary>
    public sealed class ArchitectSliceCapDecision
    {
        #region Public-Members

        /// <summary>
        /// Size class of the request.
        /// </summary>
        public ArchitectPlanSizeEnum Size { get; set; } = ArchitectPlanSizeEnum.Medium;

        /// <summary>
        /// Slice cap; 0 means no cap.
        /// </summary>
        public int Cap { get; set; } = 0;

        /// <summary>
        /// "pipeline" or "server".
        /// </summary>
        public string Source { get; set; } = "server";

        #endregion
    }
}
