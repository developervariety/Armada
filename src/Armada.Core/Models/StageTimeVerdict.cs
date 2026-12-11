namespace Armada.Core.Models
{
    using Armada.Core.Enums;

    /// <summary>
    /// The result of measuring one running mission against its stage time limits.
    /// </summary>
    public sealed class StageTimeVerdict
    {
        #region Public-Members

        /// <summary>Which limit is crossed.</summary>
        public StageTimeOverrunKindEnum Kind { get; set; } = StageTimeOverrunKindEnum.None;

        /// <summary>Milliseconds the current run has taken.</summary>
        public long CurrentRunMs { get; set; } = 0;

        /// <summary>Milliseconds the captain has spent on the stage, ended runs included.</summary>
        public long StageElapsedMs { get; set; } = 0;

        /// <summary>The crossed limit in milliseconds, or 0 when none is crossed.</summary>
        public long LimitMs { get; set; } = 0;

        /// <summary>True when the current run has produced output.</summary>
        public bool HasFirstResponse { get; set; } = false;

        #endregion
    }
}
