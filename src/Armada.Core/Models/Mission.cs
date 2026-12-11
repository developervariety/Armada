namespace Armada.Core.Models
{
    using System.Collections.Generic;
    using System.Text.Json.Serialization;
    using Armada.Core.Enums;

    /// <summary>
    /// An atomic unit of work assigned to a captain.
    /// </summary>
    public class Mission
    {
        #region Public-Members

        /// <summary>Last recorded admission evaluation; null for missing or unsupported old evidence.</summary>
        public MissionAdmissionObservation? LastAdmissionObservation { get; internal set; }

        /// <summary>Optional server-owned barrier for automatic verification and dependent admission.</summary>
        public MissionAutomaticWorkPermission? AutomaticWorkPermission { get; internal set; }

        /// <summary>Stored permission exists but cannot safely authorize automatic work.</summary>
        public bool AutomaticWorkPermissionInvalid { get; internal set; }
        internal string? AutomaticWorkPermissionRawJson { get; set; }
        internal long AutomaticWorkPermissionWriteRevision { get; set; }
        internal object? AutomaticWorkPermissionWriteStamp { get; set; }

        /// <summary>
        /// Status of the stored row when this object was last read or written; null for a mission never stored.
        /// A checked status write refuses to overwrite a row whose status moved since then.
        /// </summary>
        internal MissionStatusEnum? StoredStatus { get; set; }

        /// <summary>Durable branch membership used only by a final Architect integration mission.</summary>
        [JsonIgnore]
        public MissionIntegrationBarrier? IntegrationBarrier { get; internal set; }

        /// <summary>
        /// Typed notes loaded for rendering the captain's brief. Not stored on the mission row and not serialized;
        /// null until a caller loads them.
        /// </summary>
        [JsonIgnore]
        public List<MissionNote>? TypedNotes { get; set; } = null;

        internal long AdmissionWriteRevision { get; set; }
        internal object? AdmissionWriteStamp { get; set; }
        internal string? AdmissionWriteJson { get; set; }

        internal long IntegrationBarrierWriteRevision { get; set; }
        internal object? IntegrationBarrierWriteStamp { get; set; }
        internal string? IntegrationBarrierRawJson { get; set; }
        internal bool IntegrationBarrierRawJsonPresent { get; set; }
        internal bool IntegrationBarrierInvalid { get; set; }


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
        /// Owning user identifier.
        /// </summary>
        public string? UserId { get; set; } = null;

        /// <summary>
        /// Parent voyage identifier.
        /// </summary>
        public string? VoyageId { get; set; } = null;

        /// <summary>
        /// Target vessel identifier.
        /// </summary>
        public string? VesselId { get; set; } = null;

        /// <summary>
        /// Assigned captain identifier.
        /// </summary>
        public string? CaptainId { get; set; } = null;

        /// <summary>
        /// Mission title.
        /// </summary>
        public string Title
        {
            get => _Title;
            set
            {
                if (String.IsNullOrEmpty(value)) throw new ArgumentNullException(nameof(Title));
                _Title = value;
            }
        }

        /// <summary>
        /// Detailed mission description and instructions.
        /// </summary>
        public string? Description { get; set; } = null;

        /// <summary>
        /// Current mission status.
        /// </summary>
        public MissionStatusEnum Status { get; set; } = MissionStatusEnum.Pending;

        /// <summary>
        /// Current assignment pipeline state.
        /// </summary>
        public MissionAssignmentStateEnum AssignmentState { get; set; } = MissionAssignmentStateEnum.Pending;

        /// <summary>
        /// Why the assignment pass is holding this Pending mission back from a captain, as a reason code from
        /// <see cref="Armada.Core.Services.MissionAssignmentHold"/>. Null when nothing holds it. The assignment pass
        /// clears it when it releases the hold, and storing a Cancelled mission clears it too.
        /// </summary>
        public string? AssignmentHoldReason { get; set; } = null;

        /// <summary>
        /// Identifier of the record that holds this mission, such as the predecessor stage it waits on. Null when
        /// nothing holds it or the hold names no record.
        /// </summary>
        public string? AssignmentHoldEntityId { get; set; } = null;

        /// <summary>
        /// Mission priority (lower is higher priority).
        /// </summary>
        public int Priority { get; set; } = 100;

        /// <summary>
        /// Parent mission identifier for sub-tasks.
        /// </summary>
        public string? ParentMissionId { get; set; } = null;

        /// <summary>
        /// Git branch name for this mission's work.
        /// </summary>
        public string? BranchName { get; set; } = null;

        /// <summary>
        /// Assigned dock identifier for this mission's worktree.
        /// </summary>
        public string? DockId { get; set; } = null;

        /// <summary>Stable ID for the current dock provisioning attempt, retained across uncertain retries.</summary>
        public string? DockProvisionAttemptId { get; set; } = null;

        /// <summary>
        /// Harbor job that owns this mission attempt, or null for a local process.
        /// </summary>
        public string? HarborJobId { get; set; } = null;

        /// <summary>
        /// Operating system process identifier for the agent working this mission. A change of identifier clears <see cref="ProcessStartedUtc"/>, so a start time never outlives the
        /// process it describes.
        /// </summary>
        public int? ProcessId
        {
            get => _ProcessId;
            set
            {
                if (_ProcessId != value) ProcessStartedUtc = null;
                _ProcessId = value;
            }
        }

        /// <summary>
        /// Start time, in UTC, of the process named by <see cref="ProcessId"/>: its launch identity. After the admiral
        /// process restarts, it tells that process from an unrelated one that reuses the identifier. Null when the
        /// process was launched before start times were stored, or its start time could not be read; such a process
        /// is never killed by identifier alone.
        /// </summary>
        public DateTime? ProcessStartedUtc { get; set; } = null;

        /// <summary>
        /// Pull request URL if created.
        /// </summary>
        public string? PrUrl { get; set; } = null;

        /// <summary>
        /// Git commit hash (HEAD) captured when the mission completed.
        /// </summary>
        public string? CommitHash { get; set; } = null;

        /// <summary>Server-owned binding for a regenerated landing candidate's in-place Judge review.</summary>
        public GeneratedArtifactReviewBinding? GeneratedArtifactReview { get; internal set; } = null;

        /// <summary>
        /// Saved git diff snapshot captured at mission completion, before worktree reclamation.
        /// </summary>
        public string? DiffSnapshot { get; set; } = null;

        /// <summary>
        /// Accumulated agent stdout output captured during mission execution.
        /// Used by architect missions for [ARMADA:MISSION] marker parsing
        /// and by pipeline handoff to pass context to the next stage.
        /// </summary>
        public string? AgentOutput { get; set; } = null;

        /// <summary>
        /// Output of this mission's earlier runs, kept across an in-place re-run so no run's verdict or
        /// requested revisions is lost when <see cref="AgentOutput"/> is cleared for the next run. Each
        /// preserved run is headed by a marker naming its verdict and the reason it was re-run. The
        /// mission-output artifact surfaces this content before the current run, so an operator can read
        /// every run of a mission through the same read path. Null until the first re-run preserves a run.
        /// </summary>
        public string? PreservedRunOutput { get; set; } = null;

        /// <summary>Committed full-chain Research replay that owns the current launch generation.</summary>
        public string? ResearchReplayId { get; set; } = null;

        /// <summary>
        /// Persona assigned to this mission (e.g. "Worker", "Architect", "Judge").
        /// Null defaults to "Worker" for backward compatibility.
        /// </summary>
        public string? Persona { get; set; } = null;

        /// <summary>
        /// Recorded requested captain preference. Assignment remains subject to the configured
        /// persona, model, ownership and routing constraints.
        /// </summary>
        public string? RequestedCaptainId { get; set; } = null;

        /// <summary>
        /// Recorded nullable tier hint from captain preference resolution. Dispatch applies the
        /// configured eligibility and routing policy.
        /// </summary>
        public CaptainTierEnum? Tier { get; set; } = null;

        /// <summary>
        /// Mission ID that this mission depends on.
        /// When set, this mission cannot be assigned until the dependency completes successfully.
        /// Used by pipelines to chain persona stages.
        /// </summary>
        public string? DependsOnMissionId { get; set; } = null;

        /// <summary>
        /// Pipeline stage order this mission was created from, or null when it did not come from a
        /// pipeline stage. Same-order stages dispatch as parallel siblings, so this is what identifies
        /// a parallel group at scheduling time. Without it a group cannot be told apart from Architect
        /// fan-out's cloned chains, whose stages also share an upstream dependency but must run
        /// independently of each other.
        /// </summary>
        public int? StageOrder { get; set; } = null;

        /// <summary>
        /// Identity shared by every stage one mission description expands into, or null for a mission
        /// that did not come from a pipeline expansion. The parallel-stage barrier waits only on
        /// siblings that carry the same identity, so independent root chains of one voyage never
        /// hold each other's reviewers. A row without an identity keeps the grouping on voyage,
        /// upstream dependency and stage order alone.
        /// </summary>
        public string? StageChainId { get; set; } = null;

        /// <summary>
        /// Creates a new stage chain identity for one mission description's pipeline expansion.
        /// </summary>
        public static string NewStageChainId()
        {
            return "stc_" + Guid.NewGuid().ToString("N");
        }

        /// <summary>
        /// Optional captain Model filter for mission assignment. When set, dispatch
        /// considers only idle captains whose <see cref="Captain.Model"/> matches this
        /// value (case-insensitive) before applying persona-preference logic.
        /// </summary>
        public string? PreferredModel { get; set; } = null;

        /// <summary>
        /// Optional dispatch-time capability hint (e.g. audit, reasoning-heavy, mechanical, doc-only)
        /// used as a within-tier routing preference. Persisted at creation time and read by the
        /// asynchronous assignment loop when selecting a captain.
        /// </summary>
        public string? CapabilityHint { get; set; } = null;

        /// <summary>
        /// What kind of work this mission is. Decides which instruction modules the captain receives
        /// and how completion is judged: an Audit or Research mission that produces no commit has
        /// succeeded, while an Implementation mission that produces no commit has not. Defaults to
        /// Implementation so existing dispatches keep their current behaviour.
        /// </summary>
        public MissionModeEnum Mode { get; set; } = MissionModeEnum.Implementation;

        /// <summary>
        /// True when this mission is not expected to produce a commit, because its deliverable is a
        /// report rather than a change. Convenience for the completion gate and the prompt builder,
        /// so neither has to enumerate the mode values itself.
        /// </summary>
        [JsonIgnore]
        public bool IsReadOnlyMode
        {
            get { return MissionModes.IsReadOnly(Mode); }
        }

        /// <summary>
        /// Human-readable reason for failure or landing failure.
        /// Set when a mission transitions to Failed or LandingFailed status.
        /// </summary>
        public string? FailureReason { get; set; } = null;

        /// <summary>
        /// When terminal-voyage reconciliation gave this mission its Failed or Cancelled status. Null when the
        /// mission reached its status any other way. This, not the failure reason text, decides whether the
        /// mission is a record of an ended voyage.
        /// </summary>
        public DateTime? ReconciledUtc { get; set; } = null;

        /// <summary>
        /// Reason code terminal-voyage reconciliation recorded with <see cref="ReconciledUtc"/>.
        /// </summary>
        public string? ReconciledReason { get; set; } = null;

        /// <summary>
        /// Whether this mission's produced work is held for operator review: a Judge PASS the review
        /// decision held, or a produced stage whose definition-of-done gate has no recorded result for
        /// its current launch. While set, the mission is not handed off or landed and the landing drain
        /// does not treat the review chain as passed. Only an operator clears or fails the hold; nothing
        /// clears it automatically.
        /// </summary>
        public bool HeldForOperatorReview { get; set; } = false;

        /// <summary>
        /// Why the mission is held for operator review. Null when <see cref="HeldForOperatorReview"/> is false.
        /// </summary>
        public string? HeldForOperatorReviewReason { get; set; } = null;

        /// <summary>
        /// True when this mission is evaluation work. Evaluation missions stay out of production summaries.
        /// Set at create. A mission added to an evaluation voyage inherits the voyage flag, and a mission
        /// derived from an evaluation mission copies it. The default is false.
        /// </summary>
        public bool IsEvaluation { get; set; } = false;

        /// <summary>
        /// Whether this mission requires an explicit review approval before the pipeline may continue.
        /// Copied from the owning pipeline stage when the mission is created.
        /// </summary>
        public bool RequiresReview { get; set; } = false;

        /// <summary>
        /// Action to take if the review gate for this mission is denied.
        /// </summary>
        public ReviewDenyActionEnum ReviewDenyAction { get; set; } = ReviewDenyActionEnum.RetryStage;

        /// <summary>
        /// Reviewer comment from the most recent review decision.
        /// </summary>
        public string? ReviewComment { get; set; } = null;

        /// <summary>
        /// User identifier for the most recent reviewer.
        /// </summary>
        public string? ReviewedByUserId { get; set; } = null;

        /// <summary>
        /// Timestamp when this mission most recently entered the review gate.
        /// </summary>
        public DateTime? ReviewRequestedUtc { get; set; } = null;

        /// <summary>
        /// Timestamp when this mission's most recent review decision was made.
        /// </summary>
        public DateTime? ReviewedUtc { get; set; } = null;

        /// <summary>
        /// Selected playbooks supplied when creating or updating the mission.
        /// This is request metadata and is not stored directly on the mission row.
        /// </summary>
        public List<SelectedPlaybook> SelectedPlaybooks { get; set; } = new List<SelectedPlaybook>();

        /// <summary>
        /// Why a failed mission failed, read from the reason code of its latest recorded attempt. Computed when the
        /// mission is read and never stored; null for a mission that has not failed or whose latest attempt carries no
        /// reason code.
        /// </summary>
        public string? FailureKind { get; set; } = null;

        /// <summary>
        /// The reason each captain of the tenant was passed over while the mission is held as
        /// <c>no_eligible_captain</c>. Computed when the mission is read from the hold event and never stored; empty
        /// otherwise.
        /// </summary>
        public List<AssignmentHoldCaptainReason> AssignmentHoldCaptains { get; set; } = new List<AssignmentHoldCaptainReason>();

        /// <summary>
        /// Immutable snapshots of playbooks used for this mission.
        /// </summary>
        public List<MissionPlaybookSnapshot> PlaybookSnapshots { get; set; } = new List<MissionPlaybookSnapshot>();

        /// <summary>
        /// Optional list of file-copy operations performed by the Admiral after a
        /// dock worktree is created and before the captain process is spawned. Each
        /// entry copies a file from an absolute path on the Admiral host into a
        /// relative path within the dock worktree. Persisted as a JSON-serialized
        /// list on the missions row.
        /// </summary>
        public List<PrestagedFile>? PrestagedFiles { get; set; } = null;

        /// <summary>
        /// Creation timestamp in UTC.
        /// </summary>
        public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;

        /// <summary>
        /// Timestamp when work started in UTC.
        /// </summary>
        public DateTime? StartedUtc
        {
            get => _StartedUtc;
            set
            {
                _StartedUtc = value;
                RecalculateTotalRuntimeMs();
            }
        }

        /// <summary>
        /// Timestamp when work completed in UTC.
        /// </summary>
        public DateTime? CompletedUtc
        {
            get => _CompletedUtc;
            set
            {
                _CompletedUtc = value;
                RecalculateTotalRuntimeMs();
            }
        }

        /// <summary>
        /// Total runtime in milliseconds, computed from StartedUtc and CompletedUtc.
        /// </summary>
        public long? TotalRuntimeMs
        {
            get => _TotalRuntimeMs;
            set => _TotalRuntimeMs = value;
        }

        /// <summary>
        /// Last update timestamp in UTC.
        /// </summary>
        public DateTime LastUpdateUtc { get; set; } = DateTime.UtcNow;

        /// <summary>
        /// Number of times the auto-recovery handler has acted on a Failed merge-queue
        /// entry produced by this mission. Bounded by the auto-recovery handler at 2
        /// before surfacing.
        /// </summary>
        public int RecoveryAttempts { get; set; } = 0;

        /// <summary>
        /// Number of automatic landing retries already consumed for target-branch
        /// drift. This budget is separate from mission recovery attempts.
        /// </summary>
        public int LandingRetryCount { get; set; } = 0;

        /// <summary>
        /// Optional commit or ref the mission branch is cut from at assignment instead of the
        /// vessel default branch. Set on a first-stage mission from the objective's StartFromRef.
        /// </summary>
        public string? StartFromRef { get; set; } = null;

        /// <summary>
        /// Comma-separated captain ids already tried on this mission whose runs were
        /// unusable (for example a Judge that exited with empty output and no verdict).
        /// In-place re-runs append the failing captain so the next dispatch routes to a
        /// different captain rather than re-selecting the same degraded provider. The
        /// count of entries is the in-place re-run budget, which is deliberately kept
        /// separate from <see cref="RecoveryAttempts"/> so an intermittent provider never
        /// consumes the autonomous-rescue budget. For a Challenger, this field instead carries
        /// the Judge's same-model captain exclusions, which are hard assignment constraints.
        /// </summary>
        public string? RetrySkipCaptainIds { get; set; } = null;

        /// <summary>
        /// Timestamp of the most recent auto-recovery action (redispatch, rebase-captain,
        /// or surface) recorded for this mission. Null when no recovery has run.
        /// </summary>
        public DateTime? LastRecoveryActionUtc { get; set; } = null;

        /// <summary>
        /// Transient projection of the most-recent <c>mission.context_pack_usage</c> event for this
        /// mission. Never persisted to the database; populated on demand by armada_mission_status.
        /// Null when no such event has been emitted or when the payload is unreadable.
        /// </summary>
        public ContextPackUsageSummary? ContextPackUsage { get; set; } = null;

        /// <summary>
        /// Transient projection of the most-recent <c>mission.prompt_budget</c> and
        /// <c>mission.launch_prompt_budget</c> events for this mission. Never persisted to the
        /// database; populated on demand by armada_mission_status. Null when no budget event has
        /// been emitted or when the payload is unreadable.
        /// </summary>
        public PromptBudgetSummary? PromptBudget { get; set; } = null;

        /// <summary>
        /// How a brief edit reaches a running captain. Set on an update response only; not stored.
        /// </summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Delivery { get; set; } = null;

        /// <summary>
        /// Why <see cref="Delivery"/> has that value, naming the runtime when a brief edit is stored
        /// until the next launch. Set on an update response only; not stored.
        /// </summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? DeliveryReason { get; set; } = null;


        /// <summary>
        /// Milliseconds the current captain has spent on this stage in runs that already ended. A relaunch on the same
        /// captain keeps it, so the stage budget counts every run; a reroute to another captain starts it at zero.
        /// Server-owned and written only by the stage time budget.
        /// </summary>
        public long StageRunMs
        {
            get => _StageRunMs;
            set => _StageRunMs = value < 0 ? 0 : value;
        }

        /// <summary>
        /// Repository paths or globs this plan slice owns, from a contractVersion 4 Architect plan. Null for a mission
        /// that is not a version 4 slice; an empty list for a version 4 slice that declared none, which then runs
        /// alone.
        /// </summary>
        public List<string>? OwnedPaths { get; set; } = null;

        /// <summary>
        /// Repository paths or globs this plan slice reads but does not change, from a contractVersion 4 Architect
        /// plan. Null when not declared.
        /// </summary>
        public List<string>? ReadsPaths { get; set; } = null;

        #endregion

        #region Private-Members

        private string _Id = Constants.IdGenerator.GenerateKSortable(Constants.MissionIdPrefix, 24);
        private string _Title = "New Mission";
        private DateTime? _StartedUtc = null;
        private DateTime? _CompletedUtc = null;
        private long? _TotalRuntimeMs = null;
        private int? _ProcessId = null;

        private long _StageRunMs = 0;

        #endregion

        #region Constructors-and-Factories

        /// <summary>
        /// Instantiate.
        /// </summary>
        public Mission()
        {
        }

        /// <summary>
        /// Instantiate with title.
        /// </summary>
        /// <param name="title">Mission title.</param>
        /// <param name="description">Mission description.</param>
        public Mission(string title, string? description = null)
        {
            Title = title;
            Description = description;
        }

        #endregion

        #region Private-Methods

        private void RecalculateTotalRuntimeMs()
        {
            if (_StartedUtc.HasValue && _CompletedUtc.HasValue)
            {
                double totalMilliseconds = (_CompletedUtc.Value - _StartedUtc.Value).TotalMilliseconds;
                _TotalRuntimeMs = totalMilliseconds >= 0 ? Convert.ToInt64(totalMilliseconds) : null;
            }
            else
            {
                _TotalRuntimeMs = null;
            }
        }

        #endregion
    }
}
