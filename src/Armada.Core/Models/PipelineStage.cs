namespace Armada.Core.Models
{
    using System;
    using System.Text.Json.Serialization;
    using Armada.Core.Enums;

    /// <summary>
    /// A single stage within a pipeline, associating a persona with an execution order.
    /// </summary>
    public class PipelineStage : IStageTimeOverride
    {
        #region Public-Members

        /// <summary>
        /// Unique identifier.
        /// </summary>
        public string Id
        {
            get => _Id;
            set
            {
                if (String.IsNullOrEmpty(value)) throw new ArgumentNullException(nameof(Id));
                _Id = value;
            }
        }

        /// <summary>
        /// Pipeline identifier this stage belongs to.
        /// </summary>
        public string? PipelineId { get; set; } = null;

        /// <summary>
        /// Execution order within the pipeline (1-based).
        /// </summary>
        public int Order
        {
            get => _Order;
            set => _Order = value < 1 ? 1 : value;
        }

        /// <summary>
        /// Name of the persona for this stage (references Persona.Name).
        /// </summary>
        public string PersonaName
        {
            get => _PersonaName;
            set
            {
                if (String.IsNullOrEmpty(value)) throw new ArgumentNullException(nameof(PersonaName));
                _PersonaName = value;
            }
        }

        /// <summary>
        /// Description of what this stage does (e.g. "Plan the voyage", "Review the diff").
        /// </summary>
        public string? Description { get; set; } = null;

        /// <summary>
        /// Whether this stage requires an explicit review approval before the pipeline may continue.
        /// </summary>
        public bool RequiresReview { get; set; } = false;

        /// <summary>
        /// Action to take when the review gate is denied.
        /// </summary>
        public ReviewDenyActionEnum ReviewDenyAction { get; set; } = ReviewDenyActionEnum.RetryStage;

        /// <summary>
        /// Optional per-stage preferred Captain.Model. When set, the dispatcher uses this value
        /// for the mission record created from this stage instead of the dispatch's per-mission
        /// PreferredModel. Lets pipelines route different stages of the same mission to different
        /// model pools (for example, a Reviewed pipeline's Worker and Judge stages can use
        /// different tiers). When null, the mission preference is inherited. Tier selectors
        /// are normalized for this stage's persona; literal model names remain exact pins.
        /// </summary>
        public string? PreferredModel { get; set; } = null;


        /// <summary>
        /// Milliseconds a run may take before its first output, or null to inherit from the next level. Clamped to
        /// [1000, 3600000].
        /// </summary>
        public int? FirstResponseTimeoutMs
        {
            get => _FirstResponseTimeoutMs;
            set => _FirstResponseTimeoutMs = StageTimeLimits.ClampFirstResponseTimeoutMs(value);
        }

        /// <summary>
        /// Minutes one captain may spend on a stage across its runs, or null to inherit from the next level. Clamped
        /// to [1, 1440].
        /// </summary>
        public int? StageBudgetMinutes
        {
            get => _StageBudgetMinutes;
            set => _StageBudgetMinutes = StageTimeLimits.ClampStageBudgetMinutes(value);
        }

        /// <summary>
        /// What happens when the stage budget or the first-response timeout is exceeded, or null to inherit.
        /// </summary>
        public OverrunActionEnum? OverrunAction { get; set; } = null;

        #endregion

        #region Private-Members

        private string _Id = Constants.IdGenerator.GenerateKSortable("pps_", 24);
        private int _Order = 1;
        private string _PersonaName = "Worker";

        private int? _FirstResponseTimeoutMs = null;
        private int? _StageBudgetMinutes = null;

        #endregion

        #region Constructors-and-Factories

        /// <summary>
        /// Instantiate.
        /// </summary>
        public PipelineStage()
        {
        }

        /// <summary>
        /// Instantiate with order and persona.
        /// </summary>
        /// <param name="order">Execution order.</param>
        /// <param name="personaName">Persona name for this stage.</param>
        public PipelineStage(int order, string personaName)
        {
            Order = order;
            PersonaName = personaName;
        }

        #endregion
    }
}
