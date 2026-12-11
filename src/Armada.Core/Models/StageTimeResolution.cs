namespace Armada.Core.Models
{
    using Armada.Core.Enums;

    /// <summary>
    /// The stage time values that apply to one mission on one captain, and the level each came from: stage, persona,
    /// captain, endpoint (first-response timeout only), restart (stage budget only) or server. A null value means no
    /// limit is enforced.
    /// </summary>
    public sealed class StageTimeResolution
    {
        #region Public-Members

        /// <summary>Source label for a value set on the pipeline stage.</summary>
        public const string SourceStage = "stage";

        /// <summary>Source label for a value set on the persona.</summary>
        public const string SourcePersona = "persona";

        /// <summary>Source label for a value set on the captain.</summary>
        public const string SourceCaptain = "captain";

        /// <summary>Source label for a value set on the captain's model endpoint.</summary>
        public const string SourceEndpoint = "endpoint";

        /// <summary>Source label for a stage budget given when the mission was restarted.</summary>
        public const string SourceRestart = "restart";

        /// <summary>Source label for the server setting.</summary>
        public const string SourceServer = "server";

        /// <summary>Source label when nothing sets the value.</summary>
        public const string SourceNone = "none";

        /// <summary>First-response timeout in milliseconds, or null for none.</summary>
        public int? FirstResponseTimeoutMs { get; set; } = null;

        /// <summary>Where the first-response timeout came from.</summary>
        public string FirstResponseTimeoutSource { get; set; } = SourceNone;

        /// <summary>Stage budget in minutes, or null for none.</summary>
        public int? StageBudgetMinutes { get; set; } = null;

        /// <summary>Where the stage budget came from.</summary>
        public string StageBudgetSource { get; set; } = SourceNone;

        /// <summary>Action on an overrun.</summary>
        public OverrunActionEnum OverrunAction { get; set; } = OverrunActionEnum.RerouteThenEscalate;

        /// <summary>Where the overrun action came from.</summary>
        public string OverrunActionSource { get; set; } = SourceServer;

        #endregion
    }
}
