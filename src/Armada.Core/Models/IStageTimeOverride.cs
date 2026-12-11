namespace Armada.Core.Models
{
    using Armada.Core.Enums;

    /// <summary>
    /// The stage time fields a pipeline stage, a persona and a captain may each set. A null field takes the value of the
    /// next level: stage, then persona, then captain, then the captain's model endpoint (first-response timeout only),
    /// then the server settings.
    /// </summary>
    public interface IStageTimeOverride
    {
        #region Public-Members

        /// <summary>Milliseconds a run may take before its first output, or null to inherit.</summary>
        int? FirstResponseTimeoutMs { get; set; }

        /// <summary>Minutes one captain may spend on the stage across its runs, or null to inherit.</summary>
        int? StageBudgetMinutes { get; set; }

        /// <summary>What happens when the budget or the first-response timeout is exceeded, or null to inherit.</summary>
        OverrunActionEnum? OverrunAction { get; set; }

        #endregion
    }
}
