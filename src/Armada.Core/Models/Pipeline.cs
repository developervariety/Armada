namespace Armada.Core.Models
{
    using System;
    using System.Collections.Generic;
    using System.Text.Json.Serialization;
    using Armada.Core.Enums;

    /// <summary>
    /// An ordered sequence of persona stages that a dispatch goes through.
    /// Pipelines define the workflow for processing missions (e.g. Architect then Worker then Judge).
    /// </summary>
    public class Pipeline : IOwnedRecord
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
        /// Tenant identifier.
        /// </summary>
        public string? TenantId { get; set; } = null;

        /// <summary>
        /// Owning user. The server records the creating caller.
        /// </summary>
        public string? UserId { get; set; } = null;

        /// <summary>
        /// Who may see the pipeline inside its tenant. Records that predate ownership are tenant-wide.
        /// </summary>
        public OwnershipScopeEnum OwnershipScope { get; set; } = OwnershipScopeEnum.TenantWide;

        /// <summary>
        /// Pipeline name (e.g. "WorkerOnly", "FullPipeline", "Reviewed").
        /// </summary>
        public string Name
        {
            get => _Name;
            set
            {
                if (String.IsNullOrEmpty(value)) throw new ArgumentNullException(nameof(Name));
                _Name = value;
            }
        }

        /// <summary>
        /// Human-readable description of the pipeline workflow.
        /// </summary>
        public string? Description { get; set; } = null;

        /// <summary>
        /// Ordered list of pipeline stages.
        /// </summary>
        public List<PipelineStage> Stages
        {
            get => _Stages;
            set => _Stages = value ?? new List<PipelineStage>();
        }

        /// <summary>
        /// Whether this is a built-in system pipeline. Built-in pipelines cannot be deleted.
        /// </summary>
        public bool IsBuiltIn { get; set; } = false;

        /// <summary>
        /// Whether the pipeline is active.
        /// </summary>
        public bool Active { get; set; } = true;

        /// <summary>
        /// Creation timestamp in UTC.
        /// </summary>
        public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;

        /// <summary>
        /// Last update timestamp in UTC.
        /// </summary>
        public DateTime LastUpdateUtc { get; set; } = DateTime.UtcNow;

        /// <summary>
        /// Set only on an update or delete response: how many Open or InProgress voyages were dispatched
        /// with this pipeline, by their recorded stage lists. Those voyages keep the stages they were
        /// dispatched with, and a rescue of one of them runs those stages. Never stored; null on every
        /// other read.
        /// </summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? RunningVoyageCount { get; set; } = null;


        /// <summary>
        /// Most slices an Architect plan of this pipeline may hold. Null uses the size the pre-Architect probe
        /// measures (the ArchitectSliceCap settings); 0 means no slice cap. The vessel mission limit stays a hard
        /// ceiling either way. Clamped to [0, 50].
        /// </summary>
        public int? MaxArchitectSlices
        {
            get => _MaxArchitectSlices;
            set => _MaxArchitectSlices = value.HasValue ? Math.Max(0, Math.Min(50, value.Value)) : null;
        }

        /// <summary>
        /// Most disjoint plan slices of one voyage of this pipeline that may run at the same time. Null or 0 means no
        /// limit beyond path ownership. Clamped to [0, 50].
        /// </summary>
        public int? MaxParallelSlices
        {
            get => _MaxParallelSlices;
            set => _MaxParallelSlices = value.HasValue ? Math.Max(0, Math.Min(50, value.Value)) : null;
        }

        #endregion

        #region Private-Members

        private string _Id = Constants.IdGenerator.GenerateKSortable("ppl_", 24);
        private string _Name = "WorkerOnly";
        private List<PipelineStage> _Stages = new List<PipelineStage>();

        private int? _MaxArchitectSlices = null;
        private int? _MaxParallelSlices = null;

        #endregion

        #region Constructors-and-Factories

        /// <summary>
        /// Instantiate.
        /// </summary>
        public Pipeline()
        {
        }

        /// <summary>
        /// Instantiate with name.
        /// </summary>
        /// <param name="name">Pipeline name.</param>
        public Pipeline(string name)
        {
            Name = name;
        }

        #endregion
    }
}
