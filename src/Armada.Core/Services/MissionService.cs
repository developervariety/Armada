namespace Armada.Core.Services
{
    using Armada.Core.Authorization;
    using System.Collections.Generic;
    using System.Text.Json;
    using SyslogLogging;
    using Armada.Core.Database;
    using Armada.Core.Enums;
    using Armada.Core.Harbor;
    using Armada.Core.Models;
    using Armada.Core.Settings;
    using Armada.Core.Services.Interfaces;
    using Armada.Core.Context;

    /// <summary>
    /// Service for mission lifecycle management.
    /// </summary>
    public partial class MissionService : IMissionService
    {
        #region Public-Members

        /// <summary>
        /// Event type recorded when an operator clears a Judge PASS held for operator review.
        /// </summary>
        public const string OperatorHoldClearedEventType = "mission.hold_cleared";

        /// <summary>
        /// Event type recorded when an operator fails a Judge PASS held for operator review.
        /// </summary>
        public const string OperatorHoldFailedEventType = "mission.hold_failed";

        /// <summary>
        /// Prefix of the operator-review hold reason placed on a produced mission whose definition-of-done gate has no
        /// recorded result for its current launch.
        /// </summary>
        public const string DefinitionOfDoneNotRunHoldPrefix = "definition_of_done_not_run: ";

        /// <summary>
        /// Prefix of the operator-review hold reason placed on a produced mission whose definition-of-done gate
        /// failed as a host fault (a Timeout with no failing test, or an Infra signal interruption) and has not
        /// yet used its one gate-only re-run.
        /// </summary>
        public const string DefinitionOfDoneHostFaultHoldPrefix = "definition_of_done_host_fault: ";

        /// <summary>
        /// Event recorded when a produced mission is held for a gate-only re-run after a host-fault Timeout or Infra
        /// interruption. The payload names the failure class and the load reading taken at the hold.
        /// </summary>
        public const string DefinitionOfDoneHostFaultHoldEventType = "mission.definition_of_done_host_fault_hold";

        /// <summary>
        /// Opening of the refusal when an operator clears a hold while the mission's definition-of-done gate is
        /// re-running.
        /// </summary>
        public const string GateRerunRunningReason = "gate_rerun_running";

        /// <inheritdoc />
        public Func<Mission, Dock, Task>? OnCaptureDiff { get; set; }

        /// <summary>Prepare diff and HEAD for an opted-in completion; its snapshot owner persists them atomically.</summary>
        public Func<Mission, Dock, Task>? OnPrepareCompletionDiff { get; set; }

        /// <summary>
        /// Advisory probe for a named runner that is full for the authenticated mission owner. Null keeps
        /// existing assignment behavior. The Harbor coordinator still checks capacity atomically at launch.
        /// </summary>
        public Func<AuthContext, string, CancellationToken, Task<bool>>? HarborCapacityProbe { get; set; }

        /// <inheritdoc />
        public Func<Mission, Dock, Task>? OnMissionComplete { get; set; }

        /// <inheritdoc />
        public Func<Voyage, Task>? OnVoyageComplete { get; set; }

        /// <inheritdoc />
        public Func<string, string?>? OnGetMissionOutput { get; set; }

        /// <inheritdoc />
        public Func<Mission, bool, Task>? OnMissionOutcome { get; set; }

        /// <summary>
        /// Optional callback invoked when a mission enters an approval-required review state.
        /// </summary>
        public Action<Mission>? OnReviewRequested { get; set; }

        /// <summary>
        /// Optional <c>memory_relevance</c> adapter. It sorts a brief's ranked memory leaves into read-first
        /// and reference files; it only reorders reading, and every leaf is still delivered. Null, or the
        /// decision set Off, keeps every leaf read-first.
        /// </summary>
        public TypedMemoryRelevanceAdapter? MemoryRelevanceAdapter { get; set; }

        /// <summary>
        /// Optional definition-of-done gate that runs in-dock build and unit-test commands
        /// before a Worker mission is accepted as complete. When set, the gate is evaluated
        /// after diff capture and before handoff/landing. A failing gate sets the mission to
        /// Failed and prevents landing.
        /// </summary>
        public DefinitionOfDoneGate? DefinitionOfDone
        {
            get => _DefinitionOfDoneGate;
            set => _DefinitionOfDoneGate = value;
        }

        #endregion

        #region Private-Members

        private string _Header = "[MissionService] ";
        private LoggingModule _Logging;
        private DatabaseDriver _Database;
        private ArmadaSettings _Settings;
        private IGitService? _Git;
        private IDockService _Docks;
        private ICaptainService _Captains;
        private ICaptainQuarantineService _CaptainQuarantine;
        private IResourcePressureAdmission _ResourcePressureAdmission;
        private IPromptTemplateService? _PromptTemplates;
        private PrestagedFileCopier _Prestaging;
        private JudgeFollowUpService _JudgeFollowUps;
        private readonly SiblingLaneAdmission _SiblingLaneAdmission;
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> _DeliveryFetchUtc =
            new System.Collections.Concurrent.ConcurrentDictionary<string, DateTime>(StringComparer.Ordinal);

        // Optional provider of the built context-retrieval service, resolved lazily at
        // brief-generation time because the service is built after this service is
        // constructed at startup. Null when no index was built; the slimming path then
        // falls back to the full memory section. Only consulted when brief slimming is on.
        private readonly Func<ContextRetrievalService?>? _ContextRetrievalProvider;
        private readonly DockProvisionBackoff _DockProvisionBackoff;
        private readonly MemoryVoyagePinStore _MemoryPins;
        private DefinitionOfDoneGate? _DefinitionOfDoneGate;

        /// <summary>
        /// The D2 <c>refusal</c> typed-decision adapter, when wired. Null keeps refusal classification
        /// on the deterministic rule alone. Set by the server after construction so existing
        /// construction sites and tests are unchanged. The structured refusal marker stays
        /// authoritative; the adapter may only promote a prose refusal the rule missed, or demote a
        /// quoted phrase, never overturn the marker.
        /// </summary>
        public TypedRefusalAdapter? RefusalAdapter { get; set; }

        /// <summary>
        /// The D4 <c>review_substance</c> typed-decision adapter, when wired. Null keeps Judge-PASS
        /// structural validation on the deterministic regex rule alone. Set by the server after
        /// construction so existing construction sites and tests are unchanged. The required-heading
        /// regex stays the rule and the fallback; the adapter may only hold a thin PASS the rule
        /// accepted for operator review, or accept a heading-form-only rejection into the same Check
        /// gate — it never fails a PASS the rule accepted, never lands, and never dispatches.
        /// </summary>
        public TypedReviewSubstanceAdapter? ReviewSubstanceAdapter { get; set; }

        /// <summary>
        /// The D20 <c>handoff_outcome</c> typed-decision adapter, when wired. Null keeps the
        /// deterministic stage handoff, which is the operationally-off state. Set by the server after
        /// construction so existing construction sites and tests are unchanged. When wired and gating,
        /// a blocked or off-premise outcome HALTS the voyage before the next stage (the pending
        /// dependents are cancelled, one incident is opened carrying the block, the branch is
        /// preserved), and a partial outcome MAILS the next stage the unmet criteria without halting.
        /// The decision never approves work, never lands, and never bypasses the Judge.
        /// </summary>
        public TypedHandoffOutcomeAdapter? HandoffOutcomeAdapter { get; set; }

        /// <summary>
        /// The D23 seam B <c>memory_review</c> adapter, when wired. Null leaves the memory records a
        /// Recorder mission wrote exactly as the captain stored them, which is the operationally-off
        /// state. When wired and gating, it may only lower a record's salience, link a duplicate to the
        /// record it repeats, and store a memory proposal for the owner; it never deletes a record and
        /// never changes its content.
        /// </summary>
        public RecorderMemoryReviewAdapter? RecorderMemoryReviewAdapter { get; set; }

        /// <summary>
        /// The D21 <c>revision_kind</c> typed-decision adapter, when wired. Null keeps every Judge
        /// NEEDS_REVISION on the deterministic path (autonomous recovery rescues it), which is the
        /// operationally-off state. Set by the server after construction so existing construction sites
        /// and tests are unchanged. When wired and gating, a NEEDS_REVISION whose every item is comment,
        /// doc, or boundary wording HOLDS the rescue (the failure is marked
        /// <see cref="RevisionCommentOnlyRescueBlockMarker"/> so recovery blocks it) and an incident is
        /// opened tagged for operator landing. The model never lands and never overrides a behavioural
        /// revision.
        /// </summary>
        public TypedRevisionKindAdapter? RevisionKindAdapter { get; set; }

        /// <summary>
        /// The D22 <c>test_covers</c> typed-decision adapter, when wired. Null keeps the TestEngineer
        /// handoff deterministic, which is the operationally-off state. Set by the server after
        /// construction so existing construction sites and tests are unchanged. When wired and gating, a
        /// doubted added test becomes a Judge INSTRUCTION prepended to the next brief ("verify test X
        /// fails without the change"); it never fails the stage.
        /// </summary>
        public TypedTestCoversAdapter? TestCoversAdapter { get; set; }

        /// <summary>
        /// The D24 <c>lint_finding</c> typed-decision adapter, when wired. Null keeps the Linter handoff
        /// deterministic, which is the operationally-off state. Set by the server after construction so
        /// existing construction sites and tests are unchanged. When wired and gating, only
        /// correctness/safety findings at must_fix or above reach the Judge as blocking and
        /// style-preference findings become evidence notes; the Linter's own result is unchanged.
        /// </summary>
        public TypedLintFindingAdapter? LintFindingAdapter { get; set; }

        /// <summary>
        /// The runner for operator-defined custom decisions on the MissionDiff surface, when wired. Null
        /// runs none, which is the operationally-off state. Set by the server after construction so
        /// existing construction sites and tests are unchanged. When a Worker stage hands off its diff,
        /// every MissionDiff decision that is not Off reads it; a bound decision that flags becomes a
        /// Judge review instruction prepended to the next brief. It is never a verdict and never fails
        /// the stage.
        /// </summary>
        public CustomTypedDecisionAdapter? CustomDecisionAdapter { get; set; }

        /// <summary>
        /// The marker appended to a Judge NEEDS_REVISION failure reason when the D21 <c>revision_kind</c>
        /// decision reads every revision item as non-behavioural. Autonomous recovery recognises it and
        /// blocks the rescue with reason <c>revision_comment_only</c>, so the work is an operator
        /// landing, not a wasted rescue chain.
        /// </summary>
        public const string RevisionCommentOnlyRescueBlockMarker = "[typed_decision:revision_comment_only]";

        /// The D17 <c>change_substance</c> typed-decision adapter, when wired. Null keeps the
        /// ineffective-rescue check on the deterministic, extension-based classifier alone. Set by the
        /// server after construction so existing construction sites and tests are unchanged. The
        /// extension classifier stays the rule and the fallback; the adapter may only RAISE a
        /// documentation-only reading to Substantive when it reads the rescue's added hunks as behaviour,
        /// so a behaviour change is not failed as prose. It never lowers a classification.
        /// </summary>
        public TypedChangeSubstanceAdapter? ChangeSubstanceAdapter { get; set; }

        /// <summary>
        /// The <c>capacity_escalation</c> typed-decision adapter, when wired. Null keeps Smart Routing on each
        /// persona's Default model list. Set by the server after construction so existing construction sites and
        /// tests are unchanged. Its reading only chooses which persona model group is tried first; it never makes
        /// a captain eligible and never moves a running mission.
        /// </summary>
        public TypedCapacityEscalationAdapter? CapacityEscalationAdapter
        {
            get => _CapacityEscalation.Adapter;
            set => _CapacityEscalation.Adapter = value;
        }

        /// <summary>The capacity reading resolver, whose per-mission cache dispatch and preview share the adapter of.</summary>
        public CapacityEscalationResolver CapacityEscalation => _CapacityEscalation;

        /// <summary>
        /// The D26 <c>prior_art</c> typed-decision adapter, when wired. Null keeps the Worker handoff
        /// without a prior-art check, which is the operationally-off state. Set by the server after
        /// construction so existing construction sites and tests are unchanged. When wired and gating over
        /// a Worker's diff, a re-implementation reading becomes a Judge review instruction prepended to
        /// the next brief; it is a review instruction, never a verdict, and the Judge still judges.
        /// </summary>
        public TypedPriorArtAdapter? PriorArtAdapter { get; set; }

        /// <summary>
        /// The D7 <c>leak_hunk</c> advisory adapter, when wired. Null leaves the pre-land dock-boundary
        /// scan deterministic, which is the operationally-off state. Set by the server after
        /// construction so existing construction sites and tests are unchanged. The deterministic
        /// scanner runs first and unconditionally and decides the block; the adapter can only attach
        /// advisory flags to its result, so it never fails a mission, never holds a landing, and never
        /// softens a deterministic finding.
        /// </summary>
        public LeakHunkAdapter? LeakHunkAdapter { get; set; }
        private const string _CreditAuthQuarantineReason =
            "Provider credit, billing, payment, or authentication failure detected during mission execution.";
        private const string ArchitectHandoffMarker = "<!-- ARMADA:ARCHITECT-HANDOFF -->";
        /// <summary>
        /// A voyage still Building after this long names a dispatch that did not finish; assignment reports it as a
        /// warning instead of a debug line.
        /// </summary>
        internal static readonly TimeSpan VoyageBuildStaleAfter = TimeSpan.FromMinutes(10);

        private const string ReviewFeedbackMarker = MissionNoteRenderer.ReviewFeedbackMarker;
        private const string ReviewerGuidanceMarker = MissionNoteRenderer.ReviewerGuidanceMarker;
        /// <summary>
        /// Reason recorded when no folder under repos/ matches a vessel name. The brief states this case
        /// as "nothing repository-specific to read"; every other reason is a fault the brief names.
        /// </summary>
        internal const string MemoryFolderNoMatchReason = "no folder under repos/ matches the vessel name";

        /// <summary>
        /// Vessels whose unresolved AI-Memory folder has already been logged by this process. Each
        /// brief still states the reason; the log names it once per vessel so it is visible without
        /// repeating on every dispatch.
        /// </summary>
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _UnresolvedMemoryFolderLogged =
            new System.Collections.Concurrent.ConcurrentDictionary<string, byte>(StringComparer.Ordinal);

        private static readonly HashSet<string> _IgnoredMissionArtifactFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "CODEX.md",
            "CLAUDE.md",
            "MUX.md",
            "AGENTS.override.md"
        };

        /// <summary>
        /// Tracks in-flight mission assignment operations by mission ID.
        /// Prevents duplicate provisioning/launch when multiple dispatch paths
        /// race on the same mission.
        /// </summary>
        // Captains selected for a mission but not yet claimed in the database. Assignment passes
        // run concurrently and each selects from the same Idle list, so without this two missions
        // in one pass pick the same captain, both provision full docks, and the second learns at
        // the final claim that the captain is gone -- after the whole provisioning cost is spent.
        private readonly SemaphoreSlim _CaptainSelectionLock = new SemaphoreSlim(1, 1);
        // Coordination lease that makes the global workload count and the durable Assigned write one step.
        private const string WorkloadAdmissionLeaseName = "captain-workload-admission";
        private static readonly TimeSpan _WorkloadAdmissionLeaseTtl = TimeSpan.FromMinutes(2);
        // Last requested-captain outcome recorded per waiting mission; cleared when the mission is assigned.
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _RequestedCaptainNotices =
            new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _UnassignableTicks =
            new System.Collections.Concurrent.ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        // Last captain-wait reason recorded per waiting mission; cleared when the mission is assigned.
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _CaptainWaitReasons =
            new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        private int _UnassignableIncidentTickThreshold = 10;

        /// <summary>
        /// Consecutive assignment passes a mission may stay unassignable by construction before an incident
        /// opens. Clamped to at least 1.
        /// </summary>
        public int UnassignableIncidentTickThreshold
        {
            get { return _UnassignableIncidentTickThreshold; }
            set { _UnassignableIncidentTickThreshold = value < 1 ? 1 : value; }
        }

        private readonly CapacityEscalationResolver _CapacityEscalation = new CapacityEscalationResolver();

        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _CaptainReservations =
            new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.Ordinal);

        // Graph repair and assignment writes must not use different snapshots of one Architect voyage.
        // The boundary is process-local, like the Admiral assignment and completion owners.
        private static readonly KeyedAsyncLock _ArchitectGraphBoundaries = new KeyedAsyncLock();

        private System.Collections.Concurrent.ConcurrentDictionary<string, byte> _InFlightAssignments =
            new System.Collections.Concurrent.ConcurrentDictionary<string, byte>(StringComparer.Ordinal);

        /// <summary>
        /// Tracks in-flight and recently handled mission completions by mission ID, with the launch
        /// attempt each one belonged to.
        /// </summary>
        private System.Collections.Concurrent.ConcurrentDictionary<string, CompletionGuardEntry> _InFlightCompletions = new System.Collections.Concurrent.ConcurrentDictionary<string, CompletionGuardEntry>();

        /// <summary>
        /// The mission whose completion handler this async flow is running, so the voyage rule that handler
        /// applies does not wait on the handler itself.
        /// </summary>
        private readonly AsyncLocal<string?> _HandlingCompletionOf = new AsyncLocal<string?>();

        /// <summary>How long a handled completion keeps de-duplicating late calls for the same launch.</summary>
        internal static readonly TimeSpan CompletionDuplicateWindow = TimeSpan.FromSeconds(30);

        /// <summary>Prefix of the failure reason recorded when the landing handoff throws before any merge entry exists.</summary>
        internal const string LandingHandoffFailedPrefix = "landing_handoff_failed: ";

        /// <summary>
        /// One completion-guard entry: the handler's gate and the launch attempt it handled.
        /// </summary>
        internal sealed class CompletionGuardEntry
        {
            /// <summary>Completes when the handler finishes.</summary>
            public Task Gate { get; }

            /// <summary>Launch attempt the handler ran for, or null when the mission was not launched.</summary>
            public MissionCompletionAttempt? Attempt { get; }

            /// <summary>Instantiate.</summary>
            public CompletionGuardEntry(Task gate, MissionCompletionAttempt? attempt)
            {
                Gate = gate ?? throw new ArgumentNullException(nameof(gate));
                Attempt = attempt;
            }
        }

        /// <summary>
        /// Test-only accessor for the in-flight completion gate. Exposed so a unit test
        /// can simulate a sweep tick landing inside the DoD gate window without having
        /// to drive a real completion handler.
        /// </summary>
        internal System.Collections.Concurrent.ConcurrentDictionary<string, CompletionGuardEntry> InFlightCompletionsForTests => _InFlightCompletions;

        /// <summary>
        /// Parsed mission definition extracted from an architect's output.
        /// </summary>
        private class ParsedArchitectMission
        {
            /// <summary>
            /// Mission title.
            /// </summary>
            public string Title { get; set; } = "";

            /// <summary>
            /// Mission description.
            /// </summary>
            public string Description { get; set; } = "";

            /// <summary>
            /// Optional dependency reference emitted by the architect.
            /// </summary>
            public string? DependsOnReference { get; set; } = null;

            [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
            public bool WaitForOtherMissions { get; set; }

            /// <summary>
            /// Paths the slice owns (plan contract version 4), or null when the plan is not a disjoint-slice plan.
            /// </summary>
            [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
            public List<string>? OwnedPaths { get; set; } = null;

            /// <summary>
            /// Paths the slice reads (plan contract version 4), or null when the plan is not a disjoint-slice plan.
            /// </summary>
            [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
            public List<string>? ReadsPaths { get; set; } = null;
        }

        /// <summary>
        /// Verdict extracted from a judge mission's output.
        /// </summary>
        internal enum JudgeVerdict
        {
            None,
            Pass,
            Fail,
            NeedsRevision
        }

        /// <summary>
        /// Maximum number of times a Judge mission that exits without an explicit verdict line is
        /// re-run in place before it is allowed to settle into a terminal failure. Bounds the
        /// spurious-failure recovery so an operationally dropped verdict (for example a backgrounded
        /// test run that terminated before the standalone verdict line) is retried rather than
        /// burning the auto-rescue budget on the first miss.
        /// </summary>
        private const int _MaxMissingJudgeVerdictRetries = 2;

        /// <summary>
        /// How long a Judge PASS may wait in its check-wait hold. Past it the PASS is rejected as
        /// unresolved, naming the Checks it waited on, rather than holding the voyage open forever.
        /// </summary>
        public TimeSpan JudgeCheckWaitBudget
        {
            get { return _JudgeCheckWaitBudget; }
            set { _JudgeCheckWaitBudget = value < TimeSpan.FromMinutes(1) ? TimeSpan.FromMinutes(1) : value; }
        }

        private TimeSpan _JudgeCheckWaitBudget = TimeSpan.FromHours(2);
        private static readonly TimeSpan _DeliveryFetchInterval = TimeSpan.FromMinutes(1);

        /// <summary>
        /// Clock for the check-wait hold. Tests replace it to move time instead of waiting.
        /// </summary>
        internal Func<DateTime> UtcNowProvider
        {
            get { return _UtcNow; }
            set { _UtcNow = value ?? (() => DateTime.UtcNow); }
        }

        private Func<DateTime> _UtcNow = () => DateTime.UtcNow;

        /// <summary>
        /// Marker a Judge review must contain to document an environmental exclusion when no
        /// independent Checks exist (rule 31). Without it, a PASS with no Checks is rejected.
        /// </summary>
        private const string _JudgeCheckExclusionMarker = "[JUDGE-CHECK-EXCLUSION]";

        /// <summary>
        /// Failure reason for a Judge PASS rejected because no green independent Checks are
        /// attached and no exclusion was documented. It must not instruct the captain to run
        /// armada_run_check: captains receive the local MCP connection, but Check ownership stays
        /// with the operator unless the mission explicitly delegates it (six High papercuts).
        /// </summary>
        internal static readonly string JudgeNoChecksFailureReason =
            "Judge PASS rejected: no green independent Checks attached. Independent Checks are attached by the operator, not by captains. " +
            "To complete the review without them, document an environmental exclusion with the " +
            _JudgeCheckExclusionMarker + " marker in the review, or ask the operator to attach Build+UnitTest Checks.";

        /// <summary>
        /// A diff section must exceed this size before it is treated as bulk generated data that
        /// carries no review signal. Small data files stay reviewable.
        /// </summary>
        private const int _GeneratedDataElideThresholdChars = 12000;

        /// <summary>
        /// Path markers that identify generated output trees whose large data files carry no
        /// review signal (snapshot/bundle regeneration).
        /// </summary>
        private static readonly string[] _GeneratedDataPathMarkers = new string[]
        {
            "/output/", "-export", "/export/", "/bundle", "/generated", "/Output/"
        };

        /// <summary>
        /// Extensions treated as data files for the bulk-generated-data elision policy.
        /// </summary>
        private static readonly string[] _GeneratedDataExtensions = new string[]
        {
            ".json", ".csv", ".xml", ".dat", ".txt"
        };

        // Character budget for the code-retrieval goal quoted in mission instructions. Long enough to
        // carry the title and opening intent, short enough that the brief is not repeated wholesale.
        private const int _MaxCodeRetrievalGoalLength = 300;

        #endregion

        #region Constructors-and-Factories

        /// <summary>
        /// Instantiate.
        /// </summary>
        /// <param name="logging">Logging module.</param>
        /// <param name="database">Database driver.</param>
        /// <param name="settings">Application settings.</param>
        /// <param name="docks">Dock service.</param>
        /// <param name="captains">Captain service.</param>
        /// <param name="promptTemplates">Prompt template service (optional for backward compatibility).</param>
        /// <param name="git">Git service used for branch cleanup on non-landed intermediate stages.</param>
        /// <param name="captainQuarantine">Optional captain quarantine service.</param>
        /// <param name="resourcePressureAdmission">Optional resource-pressure admission policy applied before launch.</param>
        /// <param name="contextRetrievalProvider">Optional provider of the context retrieval service.</param>
        /// <param name="dockProvisionBackoff">Optional dock-provisioning backoff; null uses the default delays and limit.</param>
        public MissionService(
            LoggingModule logging,
            DatabaseDriver database,
            ArmadaSettings settings,
            IDockService docks,
            ICaptainService captains,
            IPromptTemplateService? promptTemplates = null,
            IGitService? git = null,
            ICaptainQuarantineService? captainQuarantine = null,
            IResourcePressureAdmission? resourcePressureAdmission = null,
            Func<ContextRetrievalService?>? contextRetrievalProvider = null,
            DockProvisionBackoff? dockProvisionBackoff = null)
        {
            _Logging = logging ?? throw new ArgumentNullException(nameof(logging));
            _DockProvisionBackoff = dockProvisionBackoff ?? new DockProvisionBackoff();
            _Database = database ?? throw new ArgumentNullException(nameof(database));
            _Settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _Git = git;
            _Docks = docks ?? throw new ArgumentNullException(nameof(docks));
            _Captains = captains ?? throw new ArgumentNullException(nameof(captains));
            _CaptainQuarantine = captainQuarantine ?? new CaptainQuarantineService(_Database, _Settings, _Logging);
            _ResourcePressureAdmission = resourcePressureAdmission
                ?? new ResourcePressureAdmission(_Settings.ResourcePressureAdmission, new HostResourcePressureProbe(), _Logging);
            _PromptTemplates = promptTemplates;
            _Prestaging = new PrestagedFileCopier(_Logging);
            _JudgeFollowUps = new JudgeFollowUpService(_Database, _Logging);
            _SiblingLaneAdmission = new SiblingLaneAdmission(_Database, _Logging);
            _ContextRetrievalProvider = contextRetrievalProvider;
            _MemoryPins = new MemoryVoyagePinStore(Path.Combine(_Settings.DataDirectory, MemoryPinFolderName), _Logging);
        }

        #endregion

        #region Public-Methods

        /// <inheritdoc />
        public async Task<bool> TryAssignAsync(Mission mission, Vessel vessel, CancellationToken token = default)
        {
            if (mission == null) throw new ArgumentNullException(nameof(mission));
            if (vessel == null) throw new ArgumentNullException(nameof(vessel));

            if (!_InFlightAssignments.TryAdd(mission.Id, 0))
            {
                _Logging.Debug(_Header + "mission " + mission.Id + " assignment already in flight -- skipping duplicate");
                return false;
            }

            Captain? reservedCaptain = null;
            FleetCapacityReservation? workloadReservation = null;
            IDisposable? architectGraphBoundary = null;
            bool sliceReserved = false;
            bool assignmentSucceeded = false;
            try
            {
                Mission? latestMission = null;
                if (!String.IsNullOrEmpty(mission.TenantId))
                {
                    latestMission = await _Database.Missions.ReadAsync(mission.TenantId, mission.Id, token).ConfigureAwait(false);
                }
                if (latestMission == null)
                {
                    latestMission = await _Database.Missions.ReadAsync(mission.Id, token).ConfigureAwait(false);
                }
                if (latestMission != null)
                {
                    mission = latestMission;
                }

                if (!String.IsNullOrEmpty(mission.VoyageId))
                {
                    string graphVoyageId = mission.VoyageId;
                    List<Mission> graphMembers = await _Database.Missions.EnumerateByVoyageAsync(graphVoyageId, token).ConfigureAwait(false);
                    if (graphMembers.Any(member => String.Equals(member.Persona, "Architect", StringComparison.OrdinalIgnoreCase)))
                    {
                        architectGraphBoundary = await _ArchitectGraphBoundaries.AcquireAsync(graphVoyageId, token).ConfigureAwait(false);
                        // The discovery read can predate a completed repair. Only this snapshot may
                        // supply a dependency or any later assignment/hold write under the boundary.
                        Mission? graphMission = await _Database.Missions.ReadAsync(mission.Id, token).ConfigureAwait(false);
                        if (graphMission == null || !String.Equals(graphMission.VoyageId, graphVoyageId, StringComparison.Ordinal)) return false;
                        mission = graphMission;
                    }
                }

                if (mission.Status != MissionStatusEnum.Pending)
                {
                    _Logging.Debug(_Header + "mission " + mission.Id + " is " + mission.Status +
                        " in the database -- skipping assignment");
                    return false;
                }

                if (_DockProvisionBackoff.IsWaiting(mission.Id, out DateTime provisionRetryAtUtc))
                {
                    _Logging.Debug(_Header + "mission " + mission.Id + " " + DockProvisionBackoff.LaunchFailingCode
                        + ": next dock provisioning attempt at " + provisionRetryAtUtc.ToString("o"));
                    return false;
                }

                List<HarborJobRecord> unconfirmedHarborJobs;
                try
                {
                    unconfirmedHarborJobs = await _Database.HarborJobs.EnumerateAsync(new HarborJobQuery
                    {
                        MissionId = mission.Id,
                        RecoveryOnly = true,
                        Limit = 1
                    }, token).ConfigureAwait(false);
                }
                catch (Exception exception) when (!(exception is OperationCanceledException && token.IsCancellationRequested))
                {
                    _Logging.Warn(_Header + "cannot confirm Harbor stop state for mission " + mission.Id + "; assignment remains held: " + exception.Message);
                    await HoldForAssignmentAsync(mission, MissionAssignmentHold.HarborJobUnconfirmed, mission.Id,
                        "Harbor job stop state could not be read. No second writer may start until the durable job state is available.", token).ConfigureAwait(false);
                    return false;
                }
                if (unconfirmedHarborJobs.Count > 0)
                {
                    HarborJobRecord unconfirmedJob = unconfirmedHarborJobs[0];
                    await HoldForAssignmentAsync(mission, MissionAssignmentHold.HarborJobUnconfirmed, unconfirmedJob.JobId,
                        "Harbor job " + unconfirmedJob.JobId + " has no confirmed stop. No second writer may start for this mission.", token).ConfigureAwait(false);
                    return false;
                }

                Dock? persistedHarborAttempt = null;
                bool closedHarborAttempt = false;
                if (!String.IsNullOrWhiteSpace(mission.DockProvisionAttemptId))
                {
                    try
                    {
                        persistedHarborAttempt = await _Database.Docks.ReadByProvisionAttemptAsync(
                            mission.DockProvisionAttemptId!, token).ConfigureAwait(false);
                    }
                    catch (Exception exception) when (!(exception is OperationCanceledException && token.IsCancellationRequested))
                    {
                        await HoldForAssignmentAsync(mission, HarborProvisionAttemptUnavailableHold,
                            mission.DockProvisionAttemptId,
                            "The durable Harbor checkout attempt could not be read. Assignment stays with that attempt until its identity is available.",
                            token).ConfigureAwait(false);
                        return false;
                    }

                    if (persistedHarborAttempt != null)
                    {
                        if (!persistedHarborAttempt.Active)
                        {
                            if (!HarborRemovalIsConfirmed(persistedHarborAttempt, persistedHarborAttempt))
                            {
                                await HoldForAssignmentAsync(mission, HarborProvisionAttemptIdentityHold,
                                    persistedHarborAttempt.Id,
                                    "The saved Harbor checkout is inactive but has no durable terminal removal proof. Its provision attempt remains fenced.",
                                    token).ConfigureAwait(false);
                                return false;
                            }
                            await ClearHarborProvisionAttemptAfterConfirmedReclaimAsync(
                                mission, persistedHarborAttempt, token).ConfigureAwait(false);
                            closedHarborAttempt = String.IsNullOrWhiteSpace(mission.DockProvisionAttemptId);
                            persistedHarborAttempt = null;
                            mission.DockId = null;
                        }

                        if (persistedHarborAttempt != null)
                        {
                            string? attemptProblem = await ValidatePersistedHarborAttemptAsync(
                                mission, vessel, persistedHarborAttempt, token).ConfigureAwait(false);
                            if (attemptProblem != null)
                            {
                                await HoldForAssignmentAsync(mission, HarborProvisionAttemptIdentityHold,
                                    persistedHarborAttempt.Id, attemptProblem, token).ConfigureAwait(false);
                                return false;
                            }

                            // The persisted dock is the immutable identity of this provision attempt. Restore its
                            // branch and pointer before any captain or branch selection can create a second identity.
                            mission.BranchName = persistedHarborAttempt.BranchName;
                            mission.DockId = persistedHarborAttempt.Id;
                        }
                    }
                }

                if (!String.IsNullOrEmpty(mission.VoyageId))
                {
                    Voyage? voyage = await _Database.Voyages.ReadAsync(mission.VoyageId, token).ConfigureAwait(false);
                    // A voyage still Building has missions that are not yet created; none is admitted until the
                    // dispatch stores the voyage at Open and queues its missions again.
                    if (voyage != null && voyage.Status == VoyageStatusEnum.Building)
                    {
                        TimeSpan building = DateTime.UtcNow - voyage.CreatedUtc;
                        string buildingNote = "mission " + mission.Id + " not admitted: voyage " + voyage.Id
                            + " is still Building (" + (int)building.TotalSeconds + " s)";
                        if (building > VoyageBuildStaleAfter)
                            _Logging.Warn(_Header + buildingNote + "; the dispatch that created it did not finish, so the voyage needs an operator cancel or retry");
                        else
                            _Logging.Debug(_Header + buildingNote);
                        return false;
                    }

                    bool? continuation = voyage == null ? null
                        : await TryAdmitTerminalContinuationAsync(mission, voyage, token).ConfigureAwait(false);
                    if (continuation == false) return false;
                    if (voyage != null && continuation != true &&
                        (voyage.Status == VoyageStatusEnum.Cancelled ||
                         voyage.Status == VoyageStatusEnum.Failed ||
                         voyage.Status == VoyageStatusEnum.Complete))
                    {
                        mission.Status = MissionStatusEnum.Cancelled;
                        mission.ProcessId = null;
                        mission.CompletedUtc = DateTime.UtcNow;
                        mission.LastUpdateUtc = DateTime.UtcNow;
                        if (String.IsNullOrWhiteSpace(mission.FailureReason))
                        {
                            mission.FailureReason = "Parent voyage " + voyage.Id + " is " + voyage.Status + ".";
                        }

                        await MissionStatusWrites.WriteAsync(_Database.Missions, mission, _Logging, token).ConfigureAwait(false);
                        _Logging.Info(_Header + "mission " + mission.Id + " belongs to terminal voyage " + voyage.Id +
                            " (" + voyage.Status + ") -- cancelling instead of assigning");
                        return false;
                    }
                }

                // A vessel whose bare-repo LocalPath is the SAME directory as the operator's
                // WorkingDirectory cannot be provisioned safely: dock creation would operate inside
                // the working checkout. Refuse the assignment and leave the mission Pending so the
                // misconfiguration is fixed rather than silently destroying the checkout.
                if (UsesSharedLocalAndWorkingDirectory(vessel))
                {
                    _Logging.Warn(_Header + "vessel " + vessel.Id +
                        " uses the same path for LocalPath and WorkingDirectory (" +
                        (vessel.WorkingDirectory ?? vessel.LocalPath ?? "unknown") +
                        ") -- skipping mission assignment because dock provisioning requires a separate bare repository path");
                    return false;
                }

            // Check pipeline dependency -- skip if the mission depends on another that hasn't completed
            // or if the downstream handoff has not yet populated the mission's branch/context.
            // dependencyIsCrossVessel is captured here and consumed by branch-inheritance logic
            // below: cross-vessel deps cannot share a branch (different repos), so the downstream
            // mission must always start on a fresh branch in its own vessel.
            bool dependencyIsCrossVessel = false;
            string? dependencyBranchName = null;
            bool dependencyHasSameOwner = false;
            Mission? automaticPermissionDependency = null;

            // Captured for the stage-base check after provisioning: a stage must be cut from the
            // commit its predecessor actually produced, and proving that needs the hash here.
            string? upstreamCommitHash = null;
            string? administrativeRestartSource = null;
            string? integrationTargetSha = null;
            if (HasIntegrationBarrierRecord(mission))
            {
                integrationTargetSha = await PrepareIntegrationBarrierAssignmentAsync(mission, vessel, token).ConfigureAwait(false);
                if (String.IsNullOrWhiteSpace(integrationTargetSha)) return false;
                dependencyIsCrossVessel = false;
                dependencyBranchName = null;
                upstreamCommitHash = null;
            }
            else if (!String.IsNullOrEmpty(mission.DependsOnMissionId))
            {
                Mission? dependency = await _Database.Missions.ReadAsync(mission.DependsOnMissionId, token).ConfigureAwait(false);
                if (dependency == null)
                {
                    _Logging.Warn(_Header + "mission " + mission.Id + " depends on " + mission.DependsOnMissionId + " which was not found -- skipping assignment");
                    await HoldForAssignmentAsync(mission, MissionAssignmentHold.DependencyMissing, mission.DependsOnMissionId,
                        "Predecessor stage " + mission.DependsOnMissionId + " was not found.", token).ConfigureAwait(false);
                    return false;
                }

                // A dependency in another voyage that was cancelled or failed may have been replaced by
                // an autonomous rescue of its voyage. Wait on the rescue's completed stage instead, or the
                // dependant waits forever on a mission that will never complete.
                if (!IsDependencySatisfyingStatus(dependency.Status)
                    && !String.Equals(dependency.VoyageId, mission.VoyageId, StringComparison.Ordinal))
                {
                    Mission? replacement = await RescueDependencyResolver.FindReplacementAsync(_Database, dependency, token).ConfigureAwait(false);
                    if (replacement != null)
                    {
                        await RewireDependencyAsync(mission, dependency, replacement, token).ConfigureAwait(false);
                        dependency = replacement;
                    }
                }

                dependencyIsCrossVessel = !String.IsNullOrEmpty(dependency.VesselId)
                    && !String.IsNullOrEmpty(mission.VesselId)
                    && !String.Equals(dependency.VesselId, mission.VesselId, StringComparison.Ordinal);
                upstreamCommitHash = dependency.CommitHash;
                dependencyBranchName = dependency.BranchName;
                administrativeRestartSource = await AdministrativeRestartSource.ResolveAsync(_Database, mission, dependency, token).ConfigureAwait(false);
                if (administrativeRestartSource != null)
                {
                    // This explicitly consumed epoch continues saved work, not the planner's unchanged branch.
                    upstreamCommitHash = administrativeRestartSource;
                    dependencyBranchName = null;
                }
                dependencyHasSameOwner = OwnershipPolicy.SameTenant(mission.TenantId, dependency.TenantId)
                    && String.Equals(OwnershipPolicy.UserOfRecord(mission.UserId), OwnershipPolicy.UserOfRecord(dependency.UserId), StringComparison.Ordinal);
                automaticPermissionDependency = dependency;

                if (!await CanAdmitAutomaticWorkAsync(dependency, MissionAutomaticActionEnum.DependentAdmission, token).ConfigureAwait(false))
                {
                    await HoldForAssignmentAsync(mission, "dependent_automatic_work_permission_required", dependency.Id,
                        "The predecessor's current automatic-work permission or manual review does not permit dependent admission.", token).ConfigureAwait(false);
                    return false;
                }

                if (GeneratedArtifactReviewRule.IsAwaitingApproval(dependency))
                {
                    await HoldForAssignmentAsync(mission, "generated_candidate_review_pending", dependency.Id,
                        "Predecessor Judge must approve the exact regenerated candidate before this stage can start.", token).ConfigureAwait(false);
                    return false;
                }

                if (!IsDependencySatisfyingStatus(dependency.Status) && !ContinuationCoversDependency(mission, dependency))
                {
                    // Dependency not yet satisfied -- don't assign. PullRequestOpen unblocks
                    // dependents per the breaking-change PR-fallback design: the captain
                    // branch is finalized + push at PR-open time, so downstreams can
                    // continue chaining off it without waiting for the PR to merge.
                    await HoldForAssignmentAsync(mission, MissionAssignmentHold.DependencyUnfinished, dependency.Id,
                        "Predecessor stage " + dependency.Id + " is " + dependency.Status + ".", token).ConfigureAwait(false);
                    return false;
                }

                // Parallel-stage barrier. Same-order stages dispatch as siblings sharing one upstream
                // dependency, but DependsOnMissionId names only ONE of them -- so without this the next
                // order would start as soon as that single sibling finished while the rest of its group
                // was still running, letting a Judge review a diff its sibling reviewers had not
                // finished contributing to. The group is keyed on StageOrder, not on the shared parent
                // alone: Architect fan-out clones whole downstream chains whose stages also share a
                // parent but must run independently, and keying on the parent alone deadlocks them.
                if (!await DependencyGroupSatisfiedAsync(mission, dependency, token).ConfigureAwait(false))
                {
                    await HoldForAssignmentAsync(mission, MissionAssignmentHold.ParallelStagesRunning, dependency.Id,
                        "Predecessor stage " + dependency.Id + " finished, but a parallel sibling stage of the same order is still running.", token).ConfigureAwait(false);
                    return false;
                }

                // Cross-vessel deps must wait until the upstream lands (Complete). A cross-vessel
                // dep in WorkProduced means the captain finished work but the merge queue hasn't
                // yet pushed to the upstream's master, so the downstream's vessel can't see those
                // changes via git anyway. The same-vessel handoff path (branch sharing) does not
                // apply across repos.
                if (dependencyIsCrossVessel && dependency.Status == MissionStatusEnum.WorkProduced)
                {
                    _Logging.Info(_Header + "mission " + mission.Id + " depends on " + dependency.Id +
                        " on a different vessel (" + dependency.VesselId + ") which is still WorkProduced -- waiting for Complete before assigning");
                    await HoldForAssignmentAsync(mission, MissionAssignmentHold.CrossVesselDependencyNotLanded, dependency.Id,
                        "Predecessor stage " + dependency.Id + " on vessel " + dependency.VesselId + " produced work that has not landed yet.", token).ConfigureAwait(false);
                    return false;
                }

                // A slice brief is written before its serial dependency edges. Its marker alone does
                // not make the graph ready while the Architect is still materializing that graph.
                // A consumed administrative restart resumes exact preserved work, rather than
                // creating a new Architect slice. ResolveAsync already verified its epoch, owner,
                // predecessor and immutable source; ordinary assignments still require the graph.
                if (administrativeRestartSource == null
                    && String.Equals(dependency.Persona, "Architect", StringComparison.OrdinalIgnoreCase)
                    && !IsArchitectFanOutComplete(dependency))
                {
                    if (!IsCompletionInFlight(dependency.Id) && !_ArchitectRecoveries.ContainsKey(dependency.Id)
                        && !String.IsNullOrEmpty(dependency.VoyageId))
                    {
                        // Recovery owns the same graph boundary. Release before entering that
                        // owner, then stop this assignment without writing its old slice snapshot.
                        architectGraphBoundary?.Dispose();
                        architectGraphBoundary = null;
                        await TryRecoverArchitectFanOutAsync(dependency, token).ConfigureAwait(false);
                        // Recovery may change this slice's predecessor. A later assignment must
                        // read that stored graph anew before it chooses source or claims a captain.
                        return false;
                    }
                    await HoldForAssignmentAsync(mission, MissionAssignmentHold.DependencyCompletionInFlight, dependency.Id,
                        "The Architect is still preparing the complete mission graph.", token).ConfigureAwait(false);
                    return false;
                }

                // Same-vessel deps in a handoff-eligible status (WorkProduced/Complete/PullRequestOpen,
                // per the gate above) still require the explicit handoff (branch + prior-stage context)
                // so the downstream stage doesn't launch with the original dispatch prompt before
                // architect/test/judge prep runs.
                if (administrativeRestartSource == null && mission.GeneratedArtifactReview == null && !dependencyIsCrossVessel && !IsPipelineHandoffPrepared(mission, dependency))
                {
                    if (String.Equals(dependency.Persona, "Architect", StringComparison.OrdinalIgnoreCase))
                    {
                        // The Architect handoff is the special parse-and-materialize path
                        // (TryHandoffToNextStageAsync turns architect output into downstream mission
                        // rows); it cannot be reconstructed lazily here. Keep deferring until that
                        // batch handoff runs.
                        _Logging.Info(_Header + "mission " + mission.Id + " depends on architect " + dependency.Id +
                            " whose handoff is not prepared yet -- deferring assignment");
                        await HoldForAssignmentAsync(mission, MissionAssignmentHold.ArchitectHandoffPending, dependency.Id,
                            "Architect stage " + dependency.Id + " has not been turned into downstream stages yet.", token).ConfigureAwait(false);
                        return false;
                    }

                    // The upstream reached a handoff-eligible status but the handoff context was never
                    // propagated onto this dependent -- e.g. a rescue dependent row created after the
                    // upstream had already transitioned to WorkProduced (the creation-order race).
                    // Rather than parking at WaitingForDependency forever, lazily run the handoff for
                    // this single dependent now (stamp the upstream branch + inject the prior-stage
                    // preamble/context) and continue assignment in the same pass. Idempotent: once the
                    // branch is stamped, IsPipelineHandoffPrepared returns true on later passes.
                    //
                    // Defer when the upstream's completion is currently inside the in-flight completion
                    // gate -- the batch handoff that runs AFTER the DoD gate will materialise the
                    // dependent rows from the same context, so self-healing here races the batch and
                    // either appends a redundant prepare or, worse, drops a mailbox block the batch
                    // has not yet consumed. Try again on the next sweep tick once the completion
                    // handler clears its entry.
                    if (_InFlightCompletions.ContainsKey(dependency.Id) || _ArchitectRecoveries.ContainsKey(dependency.Id))
                    {
                        _Logging.Info(_Header + "mission " + mission.Id + " depends on " + dependency.Id +
                            " (" + dependency.Status + ") whose completion is still in flight -- deferring self-heal to next sweep tick");
                        await HoldForAssignmentAsync(mission, MissionAssignmentHold.DependencyCompletionInFlight, dependency.Id,
                            "Predecessor stage " + dependency.Id + " produced work and its completion handling is still running"
                            + " (the definition-of-done gate, including any declared consumer re-verification, then the handoff).", token).ConfigureAwait(false);
                        return false;
                    }

                    // Only the completion handler hands off a stage it has verified. A dependency that is not in flight
                    // here may be one whose completion was interrupted -- by an admiral restart, say -- after
                    // WorkProduced was written and before the definition-of-done gate recorded a result. Handing it
                    // off would pass work the gate never checked, so the handoff requires the gate's recorded result
                    // for the dependency's current launch; without it the dependency is held for the operator.
                    if (await DeferForUnverifiedDependencyAsync(mission, dependency, token).ConfigureAwait(false))
                    {
                        return false;
                    }

                    _Logging.Info(_Header + "mission " + mission.Id + " depends on " + dependency.Id +
                        " (" + dependency.Status + ") but handoff context was not propagated -- self-healing handoff before assignment");
                    await SelfHealDependentHandoffAsync(dependency, mission, token).ConfigureAwait(false);
                    Mission? afterHandoff = await _Database.Missions.ReadAsync(dependency.Id, token).ConfigureAwait(false);
                    if (afterHandoff == null || afterHandoff.HeldForOperatorReview
                        || GeneratedArtifactReviewRule.IsAwaitingApproval(afterHandoff)
                        || !IsDependencySatisfyingStatus(afterHandoff.Status)
                        || !IsPipelineHandoffPrepared(mission, afterHandoff))
                    {
                        await HoldForAssignmentAsync(mission,
                            GeneratedArtifactReviewRule.IsAwaitingApproval(afterHandoff) ? "generated_candidate_review_pending" : "dependency_handoff_pending",
                            dependency.Id, "The predecessor has not released this handoff after current verification.", token).ConfigureAwait(false);
                        return false;
                    }
                    upstreamCommitHash = afterHandoff.CommitHash;
                    dependencyBranchName = afterHandoff.BranchName;
                }
            }

            if (!await VerifyGeneratedCandidateBeforeAssignmentAsync(mission, vessel, upstreamCommitHash,
                dependencyHasSameOwner, dependencyIsCrossVessel, token).ConfigureAwait(false)) return false;

            if (await ShouldDeferArchitectSequencedMissionAsync(mission, token).ConfigureAwait(false))
            {
                _Logging.Info(_Header + "mission " + mission.Id +
                    " is architect-marked as sequential after implementation work -- deferring assignment");
                await HoldForAssignmentAsync(mission, MissionAssignmentHold.ArchitectSequenced, null,
                    "The Architect plan runs this mission after the implementation work.", token).ConfigureAwait(false);
                return false;
            }

            // A disjoint-slice plan slice starts only beside running slices whose paths it does not touch.
            SliceGateOutcome sliceGate = await EvaluateSliceGateAsync(mission, token).ConfigureAwait(false);
            if (sliceGate == SliceGateOutcome.Held) return false;
            sliceReserved = sliceGate == SliceGateOutcome.Reserved;

            // A runner-capacity hold is released only after its selected runner has been checked below.
            if (!IsHarborCapacityHold(mission) && !IsNoEligibleCaptainHold(mission)
                && !await ReleaseAssignmentHoldAsync(mission, token).ConfigureAwait(false)) return false;

            // Reserve the complete build-participating sibling lane while admission is checked and
            // the winning mission is made durable. Coordination leases make the read-to-write
            // transition atomic across server processes. Active mission rows hold the lane after
            // this short reservation is released.
            SiblingLaneReservation? laneReservation;
            try
            {
                laneReservation = await _SiblingLaneAdmission.TryReserveAsync(vessel, mission.Id, token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not resolve or reserve the sibling lane for mission "
                    + mission.Id + "; assignment fails closed: " + ex.Message);
                mission.AssignmentState = MissionAssignmentStateEnum.WaitingForVesselMutex;
                await WriteAssignmentAsync(mission, MissionStatusEnum.Pending, token).ConfigureAwait(false);
                return false;
            }
            await using SiblingLaneReservation? heldLaneReservation = laneReservation;
            if (laneReservation == null)
            {
                _Logging.Info(_Header + "sibling lane reservation is held; deferring mission " + mission.Id);
                mission.AssignmentState = MissionAssignmentStateEnum.WaitingForVesselMutex;
                await WriteAssignmentAsync(mission, MissionStatusEnum.Pending, token).ConfigureAwait(false);
                return false;
            }

            // Check the full sibling lane for active work. A broad-scope mission anywhere in the lane holds
            // every member. Other in-flight work on a build-participating sibling does not: each dock builds
            // against its own sibling checkout, and every landing re-measures the merged commit through the
            // vessel's required checks. The current vessel keeps its explicit AllowConcurrentMissions behavior.
            // Use lightweight summaries (id/title/status only) to avoid hydrating large
            // description, diff_snapshot, and agent_output columns for every pending check.
            List<ActiveMissionSummary> activeSummaries = new List<ActiveMissionSummary>();
            List<ActiveMissionSummary> activeSiblingSummaries = new List<ActiveMissionSummary>();
            foreach (string laneVesselId in laneReservation.Members)
            {
                List<ActiveMissionSummary> summaries = await _Database.Missions
                    .GetActiveVesselSummariesAsync(laneVesselId, token).ConfigureAwait(false);
                if (String.Equals(laneVesselId, vessel.Id, StringComparison.OrdinalIgnoreCase))
                    activeSummaries.AddRange(summaries);
                else
                    activeSiblingSummaries.AddRange(summaries);
            }
            List<ActiveMissionSummary> laneSummaries = activeSummaries.Concat(activeSiblingSummaries).ToList();
            List<ActiveMissionSummary> broadMissions = laneSummaries.Where(m => IsBroadScope(m)).ToList();

            if (broadMissions.Count > 0)
            {
                _Logging.Warn(_Header + "sibling lane for vessel " + vessel.Id + " has a broad-scope mission in progress -- deferring assignment of " + mission.Id);
                mission.AssignmentState = MissionAssignmentStateEnum.WaitingForVesselMutex;
                await WriteAssignmentAsync(mission, MissionStatusEnum.Pending, token).ConfigureAwait(false);
                _Logging.Info(_Header + "mission " + mission.Id + " assignment state -> " + mission.AssignmentState);
                return false;
            }

            // Check if this mission is broad-scope and vessel already has active work.
            // activeSummaries already contains only Assigned/InProgress missions.
            int concurrentCount = activeSummaries.Count;

            if (IsBroadScope(mission) && concurrentCount > 0)
            {
                _Logging.Warn(_Header + "broad-scope mission " + mission.Id + " deferred -- vessel " + vessel.Id + " has " + concurrentCount + " active mission(s)");
                mission.AssignmentState = MissionAssignmentStateEnum.WaitingForVesselMutex;
                await WriteAssignmentAsync(mission, MissionStatusEnum.Pending, token).ConfigureAwait(false);
                _Logging.Info(_Header + "mission " + mission.Id + " assignment state -> " + mission.AssignmentState);
                return false;
            }

            // Enforce per-vessel serialization unless explicitly allowed
            if (!vessel.AllowConcurrentMissions && concurrentCount > 0)
            {
                _Logging.Info(_Header + "vessel " + vessel.Id + " already has " + concurrentCount + " active mission(s); deferring " + mission.Id + " (AllowConcurrentMissions=false)");
                mission.AssignmentState = MissionAssignmentStateEnum.WaitingForVesselMutex;
                await WriteAssignmentAsync(mission, MissionStatusEnum.Pending, token).ConfigureAwait(false);
                _Logging.Info(_Header + "mission " + mission.Id + " assignment state -> " + mission.AssignmentState);
                return false;
            }

            // Warn about concurrent missions on same vessel when allowed
            if (vessel.AllowConcurrentMissions && concurrentCount > 0)
            {
                _Logging.Warn(_Header + "vessel " + vessel.Id + " already has " + concurrentCount + " active mission(s) -- potential for conflicts (AllowConcurrentMissions=true)");
            }

            Mission? admissionSnapshot = await _Database.Missions.ReadSummaryAsync(mission.Id, token).ConfigureAwait(false);
            if (admissionSnapshot == null || admissionSnapshot.Status != MissionStatusEnum.Pending
                || admissionSnapshot.TenantId != mission.TenantId || admissionSnapshot.UserId != mission.UserId
                || admissionSnapshot.VesselId != mission.VesselId || admissionSnapshot.CaptainId != mission.CaptainId
                || admissionSnapshot.DockId != mission.DockId || admissionSnapshot.ProcessId != mission.ProcessId
                || admissionSnapshot.BranchName != mission.BranchName || admissionSnapshot.VoyageId != mission.VoyageId)
                return false;

            // Both admission controls use the global active workload count. A per-vessel count
            // misses simultaneous compiler and agent pressure from other repositories. One global
            // workload reservation is held from this count until the mission is durably Assigned,
            // so two passes in different lanes cannot both count the same free slot. Voyage and
            // sibling-lane limits protect different resources and keep their own reservations.
            workloadReservation = await AcquireWorkloadReservationAsync(mission.Id, token).ConfigureAwait(false);
            Dictionary<MissionStatusEnum, int> statusCounts =
                await _Database.Missions.CountByStatusAsync(token).ConfigureAwait(false);
            int globalActive = 0;
            if (statusCounts != null)
            {
                if (statusCounts.TryGetValue(MissionStatusEnum.Assigned, out int assignedCount))
                    globalActive += assignedCount;
                if (statusCounts.TryGetValue(MissionStatusEnum.InProgress, out int inProgressCount))
                    globalActive += inProgressCount;
            }

            DateTime admissionObservedUtc = DateTime.UtcNow;
            int globalLimit = _Settings.MaxConcurrentCaptainWorkloads;
            bool admissionDeferred = false;
            ResourcePressureDecision? pressureDecision = null;
            string? deferralReason = null;
            if (globalLimit > 0 && globalActive >= globalLimit)
            {
                admissionDeferred = true;
                deferralReason = globalActive + " active captain workload(s) reached global limit "
                    + globalLimit + " (MaxConcurrentCaptainWorkloads).";
            }
            else
            {
                ResourcePressureDecision admission = _ResourcePressureAdmission.Evaluate(globalActive);
                pressureDecision = admission;
                admissionDeferred = !admission.Admit;
                if (admissionDeferred)
                    deferralReason = String.IsNullOrWhiteSpace(admission.Reason)
                        ? "Resource-pressure admission deferred launch without an explanation."
                        : admission.Reason;
            }

            MissionAdmissionObservation observation = new MissionAdmissionObservation
            {
                MissionId = admissionSnapshot.Id, TenantId = admissionSnapshot.TenantId,
                UserId = admissionSnapshot.UserId, VesselId = admissionSnapshot.VesselId,
                ObservedUtc = admissionObservedUtc, Admit = !admissionDeferred,
                Reason = deferralReason ?? pressureDecision?.Reason ?? String.Empty,
                GlobalActiveWorkloads = globalActive, GlobalWorkloadLimit = globalLimit,
                GlobalLimitReached = pressureDecision == null, PressureDecision = pressureDecision
            };
            if (!await _Database.Missions.TryRecordAdmissionAsync(admissionSnapshot, observation, token).ConfigureAwait(false))
                return false;

            if (admissionDeferred)
            {
                _Logging.Warn(_Header + "resource-pressure admission deferring mission " + mission.Id
                    + " on vessel " + vessel.Id + ": " + deferralReason);
                mission.AssignmentState = MissionAssignmentStateEnum.WaitingForResourcePressure;
                _Logging.Info(_Header + "mission " + mission.Id + " assignment state -> " + mission.AssignmentState);
                return false;
            }

            // Resolve preferred captain from voyage overrides or persona defaults before assignment. Legacy Routing
            // owns this preference with or without Smart Routing.
            await ResolvePreferredCaptainAsync(mission, token).ConfigureAwait(false);

            // Find an idle captain, preferring those matching the mission's persona,
            // honouring optional PreferredModel pin on the mission.
            Captain? captain;
            await _CaptainSelectionLock.WaitAsync(token).ConfigureAwait(false);
            try
            {
                mission.AssignmentState = MissionAssignmentStateEnum.WaitingForIdleCaptain;
                captain = await FindAvailableCaptainAsync(mission, token, persistedHarborAttempt?.CaptainId).ConfigureAwait(false);
                // Reserve the selection in-process before any provisioning cost is spent. A concurrent
                // pass that selected the same captain a moment earlier holds the reservation; re-pick
                // from the captains it left, a bounded number of times, before reporting none idle.
                int reservationAttempts = 0;
                while (captain != null && !_CaptainReservations.TryAdd(captain.Id, mission.Id))
                {
                    reservationAttempts++;
                    _Logging.Info(_Header + "captain " + captain.Id + " was selected for mission " + mission.Id
                        + " but is reserved by mission " + (_CaptainReservations.TryGetValue(captain.Id, out string? holder) ? holder : "(unknown)")
                        + " in a concurrent assignment pass; re-selecting (attempt " + reservationAttempts + ")");
                    if (reservationAttempts >= 3) { captain = null; break; }
                    captain = await FindAvailableCaptainAsync(mission, token, persistedHarborAttempt?.CaptainId).ConfigureAwait(false);
                }
                reservedCaptain = captain;
            }
            finally { _CaptainSelectionLock.Release(); }
            if (captain == null)
            {
                if (persistedHarborAttempt != null)
                {
                    await HoldForAssignmentAsync(mission, HarborProvisionAttemptCaptainHold,
                        persistedHarborAttempt.CaptainId,
                        "The captain bound to the existing Harbor checkout attempt is not currently eligible. The attempt will not move to another captain or branch.",
                        token).ConfigureAwait(false);
                    return false;
                }
                _Logging.Warn(_Header + "no idle captains available for mission " + mission.Id +
                    (mission.Persona != null ? " (persona: " + mission.Persona + ")" : "") +
                    (!String.IsNullOrEmpty(mission.PreferredModel) ? " (preferredModel: " + mission.PreferredModel + ")" : ""));
                if (mission.AssignmentState != MissionAssignmentStateEnum.WaitingForProviderUsage)
                    mission.AssignmentState = MissionAssignmentStateEnum.WaitingForIdleCaptain;
                if (IsHarborCapacityHold(mission)
                    && !await ReleaseAssignmentHoldAsync(mission, token).ConfigureAwait(false)) return false;
                if (!await ApplyNoEligibleCaptainHoldAsync(mission, token).ConfigureAwait(false)) return false;
                if (!IsNoEligibleCaptainHold(mission))
                    await WriteAssignmentAsync(mission, MissionStatusEnum.Pending, token).ConfigureAwait(false);
                _Logging.Info(_Header + "mission " + mission.Id + " assignment state -> " + mission.AssignmentState);
                if (!await TrackUnassignableByConstructionAsync(mission, token).ConfigureAwait(false))
                    await RecordCaptainWaitAsync(mission, token).ConfigureAwait(false);
                return false;
            }

            _UnassignableTicks.TryRemove(mission.Id, out int _);
            _CaptainWaitReasons.TryRemove(mission.Id, out string? _);

            if (HasIntegrationBarrierRecord(mission)
                && HarborMissionRouting.ResolveConfigured(_Settings.Harbor, captain, mission)?.CheckoutMode == HarborCheckoutModeEnum.HarborOwned)
            {
                await HoldForAssignmentAsync(mission, IntegrationBarrierUnverifiable, mission.VesselId,
                    "The configured Harbor checkout cannot prove the local landing target commit for this integration barrier.", token).ConfigureAwait(false);
                return false;
            }

            HarborMissionRoute? harborRoute = HarborMissionRouting.Resolve(_Settings.Harbor, captain, mission);
            if (await TryHoldForHarborCapacityAsync(mission, harborRoute, token).ConfigureAwait(false)) return false;
            if ((IsHarborCapacityHold(mission) || IsNoEligibleCaptainHold(mission))
                && !await ReleaseAssignmentHoldAsync(mission, token).ConfigureAwait(false)) return false;
            _NoEligibleCaptainNotices.TryRemove(mission.Id, out string? _);
            if (persistedHarborAttempt == null && !closedHarborAttempt
                && String.Equals(mission.AssignmentHoldReason, HarborProvisionAttemptUnavailableHold, StringComparison.Ordinal))
            {
                mission.BranchName = null;
                mission.DockId = null;
                if (!await ReleaseAssignmentHoldAsync(mission, token).ConfigureAwait(false)) return false;
            }
            if ((persistedHarborAttempt != null || closedHarborAttempt)
                && (String.Equals(mission.AssignmentHoldReason, HarborProvisionAttemptUnavailableHold, StringComparison.Ordinal)
                    || String.Equals(mission.AssignmentHoldReason, HarborProvisionAttemptIdentityHold, StringComparison.Ordinal)
                    || String.Equals(mission.AssignmentHoldReason, HarborProvisionAttemptCaptainHold, StringComparison.Ordinal))
                && !await ReleaseAssignmentHoldAsync(mission, token).ConfigureAwait(false)) return false;

            // Downstream pipeline stages continue on the upstream branch prepared during handoff,
            // which copies the upstream mission's branch name onto the dependent. Standalone
            // missions and fan-out workers get a fresh captain/mission branch. Cross-vessel deps
            // (different repos) cannot share a branch, so the downstream mission always starts
            // on a fresh branch in its own vessel even when DependsOnMissionId is populated.
            // Continuation is decided by EQUALITY with the dependency's branch, never by the name
            // merely being present: an earlier attempt writes the captain's own branch name before
            // provisioning, and when that attempt aborts (a claim race, a provisioning fault) the
            // name can survive on the row. Read as "inherited", it made a fan-out worker on a
            // branch cut from the default branch look like a stage that lost its predecessor's
            // commit, and the base guard failed four stages of one voyage for doing what the
            // pipeline intends.
            bool preserveInheritedBranch = !String.IsNullOrEmpty(mission.DependsOnMissionId)
                && !String.IsNullOrEmpty(mission.BranchName)
                && !dependencyIsCrossVessel
                && !String.IsNullOrEmpty(dependencyBranchName)
                && String.Equals(mission.BranchName, dependencyBranchName, StringComparison.Ordinal);

            // A root (stage-1) mission -- one with no dependency to inherit a branch from -- that is
            // being REASSIGNED keeps its committed work on its own persisted branch. A restart resets
            // such a mission to Pending but retains its branch and an active dock, so the replacement
            // captain must continue that branch, not cut a fresh one from the default branch and orphan
            // the committed work. The precise invariant: a reassigned root mission continues on its
            // committed branch when a verifiably-active matching dock authorizes it or when its saved ref
            // still resolves; it HOLDS when it had continuation state that is now gone (an active dock
            // whose ref vanished, or a resolvable ref with no active dock); it falls to a fresh branch
            // only when it has NEITHER an active dock NOR a resolvable committed ref -- the legacy
            // aborted-first-assignment policy, preserved. This is kept separate from the inherited-branch
            // rule above; it never relaxes it.
            //
            // Continuation authority is an ACTIVE dock of this vessel, tenant and branch found by QUERY,
            // not the mission's DockId pointer: every assignment-failure cleanup clears that pointer, so
            // keying on it loses authority on the retry and silently cuts fresh (the defect on the retry
            // path). The reconcile-retained dock stays Active while its mission is unfinished, so the
            // query re-authorizes every attempt. A bare branch name left by an aborted FIRST assignment
            // is cleared on that failure (a fresh branch is not preserved), so it never reaches here.
            HarborMissionRoute? checkoutRoute = HarborMissionRouting.ResolveConfigured(_Settings.Harbor, captain, mission);
            bool harborOwnedCheckout = checkoutRoute?.CheckoutMode == HarborCheckoutModeEnum.HarborOwned;
            bool preserveConflictReworkBranch = false;
            if (persistedHarborAttempt == null
                && !preserveInheritedBranch
                && !String.IsNullOrEmpty(mission.BranchName)
                && MergeQueueService.ConflictReworkAlreadyUsed(mission, null))
            {
                string? reworkBranchHead = await ReadSavedMissionBranchAsync(mission, vessel, checkoutRoute, token).ConfigureAwait(false);
                if (!String.IsNullOrEmpty(reworkBranchHead))
                {
                    preserveConflictReworkBranch = true;
                    _Logging.Info(_Header + "mission " + mission.Id + " continues its conflict-rework branch " + mission.BranchName
                        + " (head " + reworkBranchHead + ") under captain " + captain.Id);
                }
                else
                {
                    await HoldForAssignmentAsync(mission, MissionAssignmentHold.RootContinuationRefMissing, mission.BranchName,
                        "This conflict-rework slice's branch " + mission.BranchName
                        + " no longer resolves in the vessel repository; holding rather than cutting a fresh branch, which would discard its prior work.",
                        token).ConfigureAwait(false);
                    await ReleaseClaimIfHeldAsync(captain.Id, mission.Id).ConfigureAwait(false);
                    return false;
                }
            }

            bool preserveReassignedRootBranch = false;
            // A barrier's dependency names its planner. Its own saved integration branch
            // uses the root continuation proof instead of inheriting that planner's branch.
            if (persistedHarborAttempt == null
                && !preserveConflictReworkBranch
                && (String.IsNullOrEmpty(mission.DependsOnMissionId) || integrationTargetSha != null)
                && !String.IsNullOrEmpty(mission.BranchName))
            {
                bool activeDockAuthorizes = await HasActiveDockForBranchAsync(mission.VesselId!, vessel.TenantId, mission.BranchName!, token).ConfigureAwait(false);

                string? savedBranchHead = await ReadSavedMissionBranchAsync(mission, vessel, checkoutRoute, token).ConfigureAwait(false);

                if (activeDockAuthorizes && !String.IsNullOrEmpty(savedBranchHead))
                {
                    preserveReassignedRootBranch = true;
                    _Logging.Info(_Header + "mission " + mission.Id + " continues its retained root branch " + mission.BranchName
                        + " (head " + savedBranchHead + ") under replacement captain " + captain.Id + " after reassignment");
                }
                else if (activeDockAuthorizes)
                {
                    // An active dock claims the branch but it no longer resolves in the vessel repository.
                    await HoldForAssignmentAsync(mission, MissionAssignmentHold.RootContinuationRefMissing, mission.BranchName,
                        "A restart retained this root mission's committed branch " + mission.BranchName
                        + " and an active dock, but that branch no longer resolves in the vessel repository; holding rather "
                        + "than cutting a fresh branch from the default branch, which would orphan the committed work.",
                        token).ConfigureAwait(false);
                    await ReleaseClaimIfHeldAsync(captain.Id, mission.Id).ConfigureAwait(false);
                    return false;
                }
                else if (!String.IsNullOrEmpty(savedBranchHead)
                    && !await SavedBranchHoldsNoCommittedWorkAsync(mission, vessel, savedBranchHead!, checkoutRoute, token).ConfigureAwait(false))
                {
                    // Committed work exists on the persisted branch but no active dock authorizes
                    // continuation (a failed provision left no live dock). Hold rather than cut a fresh
                    // branch from the default branch, which would orphan the committed work.
                    await HoldForAssignmentAsync(mission, MissionAssignmentHold.RootContinuationDockMissing, mission.BranchName,
                        "This root mission's persisted branch " + mission.BranchName + " holds committed work but no active "
                        + "dock authorizes continuation; holding rather than cutting a fresh branch from the default branch, "
                        + "which would orphan the committed work.",
                        token).ConfigureAwait(false);
                    await ReleaseClaimIfHeldAsync(captain.Id, mission.Id).ConfigureAwait(false);
                    return false;
                }
                // Neither an active dock nor committed work on a resolvable branch: nothing to continue and
                // no committed work to lose, so fall through to a fresh captain branch.
            }

            // Reuse the saved branch for an inherited stage OR a reassigned root continuation; both
            // attach the new worktree to an existing branch head rather than cutting from the default
            // branch. Branch-retention on a later failure/revert keys on this same combined flag.
            bool preserveHarborAttemptBranch = persistedHarborAttempt != null;
            bool preserveSavedBranch = preserveInheritedBranch || preserveReassignedRootBranch || preserveConflictReworkBranch
                || preserveHarborAttemptBranch || mission.GeneratedArtifactReview != null;
            if (integrationTargetSha != null && !preserveSavedBranch) mission.StartFromRef = integrationTargetSha;
            string branchName = preserveHarborAttemptBranch
                ? persistedHarborAttempt!.BranchName
                : preserveSavedBranch
                ? mission.BranchName!
                : BuildMissionBranchName(captain, mission);
            mission.BranchName = branchName;
            mission.CaptainId = captain.Id;
            _RequestedCaptainNotices.TryRemove(mission.Id, out string? _);
            mission.Status = MissionStatusEnum.Assigned;
            mission.AssignmentState = MissionAssignmentStateEnum.Provisioning;
            mission.LastUpdateUtc = DateTime.UtcNow;
            string? resolvedStartCommit = mission.GeneratedArtifactReview?.CandidateCommit;
            if (harborOwnedCheckout) mission.DockProvisionAttemptId ??= Guid.NewGuid().ToString("N");

            // A mission with a start ref and no inherited branch -- a first-stage mission, or a
            // worker fanned out from a planner that started off the target branch -- is cut from that
            // ref, not from the default branch. The ref is resolved in the vessel repository here,
            // before provisioning, so the worktree attaches to a branch that already sits at the
            // requested commit. An unresolvable ref fails the mission by name; it never falls back to
            // the default branch, because a captain working on the wrong base reads as a captain
            // defect two stages later.
            // A restarted dependent captured this exact same-owner predecessor commit. Handoff
            // can restore the old branch name even after its ref and checkout are gone, so resolve
            // the captured base before provision is allowed to create that branch.
            bool restoreCapturedUpstreamBase = preserveInheritedBranch && dependencyHasSameOwner
                && !String.IsNullOrWhiteSpace(upstreamCommitHash)
                && String.Equals(mission.StartFromRef?.Trim(), upstreamCommitHash, StringComparison.OrdinalIgnoreCase);
            if (!harborOwnedCheckout && (!preserveSavedBranch || restoreCapturedUpstreamBase || !String.IsNullOrEmpty(mission.ResearchReplayId))
                && !String.IsNullOrWhiteSpace(mission.StartFromRef))
            {
                resolvedStartCommit = await _Docks.PrepareBranchFromRefAsync(vessel, branchName, mission.StartFromRef!.Trim(), token).ConfigureAwait(false);
                if (String.IsNullOrEmpty(resolvedStartCommit))
                {
                    _Logging.Warn(_Header + "mission " + mission.Id + " start ref '" + mission.StartFromRef + "' does not resolve in vessel " + vessel.Id + "; failing assignment");
                    mission.Status = MissionStatusEnum.Failed;
                    mission.AssignmentState = MissionAssignmentStateEnum.Failed;
                    mission.FailureReason = "start_from_ref_missing: ref '" + mission.StartFromRef + "' does not resolve in the vessel repository.";
                    mission.CaptainId = null;
                    mission.BranchName = null;
                    mission.CompletedUtc = DateTime.UtcNow;
                    mission.LastUpdateUtc = DateTime.UtcNow;
                    await WriteAssignmentAsync(mission, MissionStatusEnum.Pending, token).ConfigureAwait(false);
                    await ReleaseClaimIfHeldAsync(captain.Id, mission.Id).ConfigureAwait(false);
                    return false;
                }

                _Logging.Info(_Header + "mission " + mission.Id + " branch " + branchName + " cut from start ref " + mission.StartFromRef + " at " + resolvedStartCommit);
            }

            // Persist Provisioning before the dock call. Provisioning can take seconds (worktree
            // creation, sibling checkouts), and without this write the mission row kept advertising
            // its pre-assignment state for that whole window -- so neither an operator nor the
            // assignment-state tests could observe Provisioning while it was actually happening.
            // A cancellation or other status change since this pass loaded the mission wins; stop before claiming a captain.
            // The workload reservation must still be owned when this write makes the admitted slot durable.
            try
            {
                await workloadReservation.VerifyOwnershipAsync(token).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex)
            {
                _Logging.Warn(_Header + "workload admission for mission " + mission.Id + " expired before assignment was recorded; deferring: " + ex.Message);
                mission.AssignmentState = MissionAssignmentStateEnum.WaitingForResourcePressure;
                return false;
            }
            if (!await WriteAssignmentAsync(mission, MissionStatusEnum.Pending, token).ConfigureAwait(false))
                return false;
            // The Assigned row now holds the workload slot; release the reservation before provisioning.
            await workloadReservation.DisposeAsync().ConfigureAwait(false);
            await RecordJudgeAssignmentAsync(mission, captain, token).ConfigureAwait(false);

            // Provision dock (worktree) and launch agent
            if (!await CanAdmitAssignmentDependenciesAsync(mission, automaticPermissionDependency, token).ConfigureAwait(false))
            {
                await RollBackPermissionBlockedAssignmentAsync(mission, captain, null, preserveSavedBranch).ConfigureAwait(false);
                return false;
            }
            Dock? dock;
            try
            {
                _Logging.Info(_Header + "provisioning dock for mission " + mission.Id + " on vessel " + vessel.Id + " with captain " + captain.Id);
                dock = await _Docks.ProvisionAsync(
                    vessel,
                    captain,
                    branchName,
                    mission.Id,
                    detachedWorktree: !PersonaRequiresBranchAttachment(mission.Persona),
                    token: token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "dock provisioning threw for mission " + mission.Id + " vessel " + vessel.Id + " captain " + captain.Id + ": " + ex.Message);
                Dock? durableAttempt = null;
                try
                {
                    if (!String.IsNullOrWhiteSpace(mission.DockProvisionAttemptId))
                        durableAttempt = await _Database.Docks.ReadByProvisionAttemptAsync(
                            mission.DockProvisionAttemptId!, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception readException)
                {
                    _Logging.Warn(_Header + "cannot confirm whether Harbor checkout intent was stored for mission "
                        + mission.Id + "; keeping the provision attempt held: " + readException.Message);
                    await HoldFailedHarborProvisionAsync(mission, captain, null, ex.Message, token).ConfigureAwait(false);
                    return false;
                }
                if (durableAttempt != null)
                {
                    await HoldFailedHarborProvisionAsync(mission, captain, durableAttempt, ex.Message, token).ConfigureAwait(false);
                    return false;
                }
                Mission? holdingStage = await FindPredecessorHoldingBranchAsync(mission, ex.Message, token).ConfigureAwait(false);
                if (holdingStage != null)
                {
                    await WaitForPredecessorDockAsync(mission, captain, holdingStage, ex.Message, token).ConfigureAwait(false);
                    return false;
                }
                await FailDockProvisionAsync(mission, captain, preserveSavedBranch, ex.Message, token).ConfigureAwait(false);
                return false;
            }

            if (dock == null)
            {
                _Logging.Warn(_Header + "dock provisioning failed for captain " + captain.Id + " vessel " + vessel.Id + " mission " + mission.Id + " -- reverting to Pending");
                await FailDockProvisionAsync(mission, captain, preserveSavedBranch, "dock provisioning failed", token).ConfigureAwait(false);
                return false;
            }

            _DockProvisionBackoff.Clear(mission.Id);

            if (dock.HostCheckout != null && !preserveSavedBranch && !String.IsNullOrWhiteSpace(mission.StartFromRef))
                resolvedStartCommit = dock.HostCheckout.BaseCommit;
            if (!await VerifyStartFromRefBaseAsync(mission, dock, captain, resolvedStartCommit, token).ConfigureAwait(false))
                return false;

            // Prove the stage is cut from its predecessor's commit before a captain works in it.
            // Inheriting a branch NAME is not the same as inheriting its commit: a local ref can
            // predate the upstream stage's push, and the worktree then looks correct while missing
            // the work. One Worker's dock was cut without the preceding stage's commit, rebuilt on
            // a base still carrying errors that stage had already fixed, failed on them, and took
            // ten downstream missions with it - and every symptom pointed at the Worker's code.
            if (!await VerifyStageBaseAsync(mission, dock, captain, upstreamCommitHash, dependencyIsCrossVessel, preserveInheritedBranch, token).ConfigureAwait(false))
            {
                return false;
            }

            // A continued branch comes back with the uncommitted work its previous checkout held: the
            // provisioning step saved that work to a recover ref and then rebuilt the checkout clean.
            bool restoredDockWork = false;
            if (mission.GeneratedArtifactReview == null && (preserveInheritedBranch || preserveReassignedRootBranch))
                restoredDockWork = await ResumeSavedDockWorkAsync(mission, dock, captain, token).ConfigureAwait(false);

            // Commit the assignment as two conditional writes, each undone explicitly when the other
            // fails, so no failure point leaves a half-assigned row. The captain claim goes first: it is
            // the compare-and-set that keeps one captain from serving two missions, and until it holds
            // the mission row must not record a dock for that captain.
            if (!await TryCommitAssignmentAsync(mission, captain, dock, preserveSavedBranch, token).ConfigureAwait(false))
                return false;
            _Logging.Info(_Header + "mission " + mission.Id + " assignment state -> " + mission.AssignmentState);

            await RecordStageStartAsync(mission, dock, token).ConfigureAwait(false);

            // Stage any prestaged files into the worktree before the captain is launched.
            // The validator already ran at dispatch time; this is the host-side copy step.
            // Failures here mark the mission Failed and reclaim the dock without ever
            // claiming a captain or launching an agent process.
            if (mission.PrestagedFiles != null && mission.PrestagedFiles.Count > 0)
            {
                string? prestageFailure = dock.HostCheckout == null
                    ? _Prestaging.CopyAll(mission.PrestagedFiles, dock.WorktreePath ?? "", allowIdenticalRestoredFiles: restoredDockWork)
                    : await StageOwnedFilesAsync(mission, dock, token).ConfigureAwait(false);
                if (prestageFailure != null)
                {
                    _Logging.Error(_Header + "prestaging failed for mission " + mission.Id + ": " + prestageFailure);

                    mission.Status = MissionStatusEnum.Failed;
                    mission.FailureReason = "Prestaged file staging failed: " + prestageFailure;
                    mission.CompletedUtc = DateTime.UtcNow;
                    mission.LastUpdateUtc = DateTime.UtcNow;
                    await WriteAssignmentAsync(mission, MissionStatusEnum.Assigned, token).ConfigureAwait(false);

                    try
                    {
                        await _Docks.ReclaimAsync(dock.Id, token: token).ConfigureAwait(false);
                    }
                    catch (Exception reclaimEx)
                    {
                        _Logging.Warn(_Header + "failed to reclaim dock " + dock.Id +
                            " after prestaging failure for mission " + mission.Id + ": " + reclaimEx.Message);
                    }
                    await ClearHarborProvisionAttemptAfterConfirmedReclaimAsync(mission, dock, token).ConfigureAwait(false);

                    return false;
                }
            }

            // Refresh in-memory captain state to match the atomic update
            captain.State = CaptainStateEnum.Working;
            captain.CurrentMissionId = mission.Id;
            captain.CurrentDockId = dock.Id;
            captain.LastHeartbeatUtc = DateTime.UtcNow;
            captain.LastUpdateUtc = DateTime.UtcNow;

            // The attempt record of the new launch does not exist yet, so the newest record names the captain
            // the mission is moving away from.
            string? previousCaptainId = await ReadPreviousAttemptCaptainIdAsync(mission, token).ConfigureAwait(false);
            // Read before this launch records its own attempt fact, so the newest fact is the one that sent the mission back.
            string? reassignmentCause = await ReadReassignmentCauseAsync(mission, token).ConfigureAwait(false);

            // Create assignment signal
            Signal signal = new Signal(SignalTypeEnum.Assignment, mission.Title);
            signal.TenantId = mission.TenantId;
            signal.UserId = mission.UserId;
            signal.ToCaptainId = captain.Id;
            await _Database.Signals.CreateAsync(signal, token).ConfigureAwait(false);

            // Launch agent process via captain service. Writing the mission instructions is part of the launch: a
            // failure there (an I/O error, or the admiral running out of memory while it builds the brief) takes the
            // same rollback as a failed process start, so the captain is never left Working with no process.
            if (_Captains.OnLaunchAgent != null)
            {
                try
                {
                    await GenerateClaudeMdAsync(dock.WorktreePath!, mission, vessel, captain, token).ConfigureAwait(false);
                    await EnsureMissionInstructionsPresentAsync(dock.WorktreePath!, mission, captain, token).ConfigureAwait(false);

                    if (!await CanAdmitAssignmentDependenciesAsync(mission, automaticPermissionDependency, token).ConfigureAwait(false))
                    {
                        await RollBackPermissionBlockedAssignmentAsync(mission, captain, dock, preserveSavedBranch).ConfigureAwait(false);
                        return false;
                    }

                    int processId = await _Captains.OnLaunchAgent.Invoke(captain, mission, dock).ConfigureAwait(false);
                    captain.ProcessId = processId;
                    captain.ProcessStartedUtc = ProcessSupervisor.GetRecordedLaunchStartUtc(processId);
                    await _Database.Captains.UpdateAsync(captain, token).ConfigureAwait(false);

                    mission.ProcessId = processId;

                    mission.ProcessStartedUtc = ProcessSupervisor.GetRecordedLaunchStartUtc(processId);
                    mission.Status = MissionStatusEnum.InProgress;
                    mission.AssignmentState = MissionAssignmentStateEnum.Assigned;
                    mission.StartedUtc = DateTime.UtcNow;
                    mission.LastUpdateUtc = DateTime.UtcNow;
                    if (!await WriteAssignmentAsync(mission, MissionStatusEnum.Assigned, token).ConfigureAwait(false))
                    {
                        CaptainSuiteCommandLaunch.Fail(_Database, mission.Id);
                        // The mission was cancelled or otherwise changed while the agent launched: stop that agent rather than
                        // leave it working on a mission nobody wants.
                        await _Captains.RecallAsync(captain.Id, token: token).ConfigureAwait(false);
                        return false;
                    }
                    await CaptainSuiteCommandLaunch.CommitAsync(_Database, mission.Id, processId, token).ConfigureAwait(false);
                    _Logging.Info(_Header + "mission " + mission.Id + " assignment state -> " + mission.AssignmentState);
                    await MissionAttemptFactRecorder.RecordAsync(_Database, mission, MissionAttemptFactTypeEnum.AttemptStarted, null, _Logging, token).ConfigureAwait(false);

                    _Logging.Info(_Header + "launched agent process " + processId + " for captain " + captain.Id);
                }
                catch (Exception ex)
                {
                    CaptainSuiteCommandLaunch.Fail(_Database, mission.Id);
                    bool promptBudgetExceeded = ex is InvalidOperationException
                        && ex.Message.StartsWith("prompt_budget_exceeded:", StringComparison.Ordinal);
                    bool capacityWait = ex is HarborLaunchException harborFailure
                        && String.Equals(harborFailure.Reason, MissionAssignmentHold.HarborRunnerCapacity, StringComparison.Ordinal);
                    if (capacityWait)
                        _Logging.Info(_Header + "runner capacity filled before mission " + mission.Id + " could launch; waiting for a slot");
                    else
                        _Logging.Warn(_Header + "failed to prepare or launch agent for captain " + captain.Id + " on mission " + mission.Id + ": " + ex.GetType().Name + ": " + ex.Message);

                    // Rollback captain state - release back to idle so it can accept future work
                    await _Captains.ReleaseAsync(captain, token).ConfigureAwait(false);

                    // Rollback mission state for re-dispatch; a full runner is a wait rather than a launch failure.
                    mission.AssignmentState = capacityWait
                        ? MissionAssignmentStateEnum.WaitingForDependency
                        : MissionAssignmentStateEnum.Failed;
                    mission.Status = promptBudgetExceeded ? MissionStatusEnum.Failed : MissionStatusEnum.Pending;
                    if (promptBudgetExceeded)
                    {
                        mission.FailureReason = ex.Message;
                        mission.CompletedUtc = DateTime.UtcNow;
                    }
                    mission.CaptainId = null;
                    // Keep a retained root-continuation (or inherited) branch so the retry continues it
                    // rather than cutting a fresh one from the default branch and orphaning committed work.
                    if (!preserveSavedBranch)
                        mission.BranchName = null;
                    mission.DockId = null;
                    mission.ProcessId = null;
                    mission.StartedUtc = null;
                    mission.LastUpdateUtc = DateTime.UtcNow;
                    bool assignmentRestored = await WriteAssignmentAsync(mission, MissionStatusEnum.Assigned, token).ConfigureAwait(false);
                    _Logging.Info(_Header + "mission " + mission.Id + " assignment state -> " + mission.AssignmentState);

                    try
                    {
                        await _Docks.ReclaimAsync(dock.Id, token: token).ConfigureAwait(false);
                    }
                    catch (Exception reclaimEx)
                    {
                        _Logging.Warn(_Header + "failed to reclaim dock " + dock.Id +
                            " after launch failure for mission " + mission.Id + ": " + reclaimEx.Message);
                    }
                    await ClearHarborProvisionAttemptAfterConfirmedReclaimAsync(mission, dock, token).ConfigureAwait(false);

                    if (promptBudgetExceeded && assignmentRestored)
                    {
                        await AppendMissionActivityAsync(mission.Id, "assignment refused: " + ex.Message, token).ConfigureAwait(false);
                        await MissionAttemptFactRecorder.RecordAsync(_Database, mission, MissionAttemptFactTypeEnum.Failed,
                            "prompt_budget_exceeded", _Logging, token).ConfigureAwait(false);
                    }

                    if (capacityWait)
                    {
                        string? runnerId = ((HarborLaunchException)ex).RunnerId ?? harborRoute?.RunnerId;
                        if (assignmentRestored)
                            await HoldForAssignmentAsync(mission, MissionAssignmentHold.HarborRunnerCapacity, runnerId,
                                "The configured Harbor runner has no free job slot.", token).ConfigureAwait(false);
                        return false;
                    }

                    Signal errorSignal = new Signal(SignalTypeEnum.Error, "Failed to launch agent: " + ex.Message);
                    errorSignal.TenantId = mission.TenantId;
                    errorSignal.UserId = mission.UserId;
                    errorSignal.FromCaptainId = captain.Id;
                    await _Database.Signals.CreateAsync(errorSignal, token).ConfigureAwait(false);

                    return false;
                }
            }
            else
            {
                // No launch handler configured - rollback assignment
                _Logging.Warn(_Header + "no OnLaunchAgent handler configured - cannot launch agent for captain " + captain.Id);

                await _Captains.ReleaseAsync(captain, token).ConfigureAwait(false);

                mission.Status = MissionStatusEnum.Pending;
                mission.CaptainId = null;
                if (!preserveSavedBranch)
                    mission.BranchName = null;
                mission.DockId = null;
                mission.ProcessId = null;
                mission.LastUpdateUtc = DateTime.UtcNow;
                bool assignmentRestored = await WriteAssignmentAsync(mission, MissionStatusEnum.Assigned, token).ConfigureAwait(false);

                try
                {
                    await _Docks.ReclaimAsync(dock.Id, token: token).ConfigureAwait(false);
                }
                catch (Exception reclaimEx)
                {
                    _Logging.Warn(_Header + "failed to reclaim dock " + dock.Id +
                        " after missing launch handler for mission " + mission.Id + ": " + reclaimEx.Message);
                }
                await ClearHarborProvisionAttemptAfterConfirmedReclaimAsync(mission, dock, token).ConfigureAwait(false);

                return false;
            }

            _Logging.Info(_Header + "assigned mission " + mission.Id + " to captain " + captain.Id + " at " + dock.WorktreePath);
            await FollowMissionToCaptainAsync(mission, captain, previousCaptainId, reassignmentCause, token).ConfigureAwait(false);
            assignmentSucceeded = true;
            return true;
            }
            finally
            {
                architectGraphBoundary?.Dispose();
                if (sliceReserved && !assignmentSucceeded)
                    ReleaseSliceReservation(mission.Id);
                if (workloadReservation != null)
                    await workloadReservation.DisposeAsync().ConfigureAwait(false);
                if (reservedCaptain != null)
                    _CaptainReservations.TryRemove(new KeyValuePair<string, string>(reservedCaptain.Id, mission.Id));
                _InFlightAssignments.TryRemove(mission.Id, out _);
            }
        }

        /// <inheritdoc />
        public async Task HandleCompletionAsync(Captain captain, CancellationToken token = default)
        {
            if (captain == null) throw new ArgumentNullException(nameof(captain));
            if (String.IsNullOrEmpty(captain.CurrentMissionId)) return;

            await HandleCompletionAsync(captain, captain.CurrentMissionId, token).ConfigureAwait(false);
        }

        /// <inheritdoc />
        public async Task HandleCompletionAsync(Captain captain, string missionId, CancellationToken token = default)
        {
            if (captain == null) throw new ArgumentNullException(nameof(captain));
            if (String.IsNullOrEmpty(missionId)) return;

            using (IDisposable executionBoundary = await MissionExecutionBoundary.Locks.AcquireAsync(missionId, token).ConfigureAwait(false))
            {
                // De-duplication: only one completion handler runs per launch of a mission. The process
                // exit callback and the health check can both report the same exit, concurrently or a few
                // seconds apart. A completion for a LATER launch is a new event whichever path requeued
                // the mission, so MissionCompletionAttempt decides that once for every requeue path.
                Mission? launched = await ReadMissionForCompletionAsync(captain, missionId, token).ConfigureAwait(false);
                if (!MissionExecutionBoundary.OwnsReplayLaunch(launched, captain)) return;
                MissionCompletionAttempt? attempt = MissionCompletionAttempt.Of(launched);
                TaskCompletionSource<bool> gate = new TaskCompletionSource<bool>();
                CompletionGuardEntry entry = new CompletionGuardEntry(gate.Task, attempt);
                if (!TryEnterCompletionGuard(missionId, entry))
                {
                    return;
                }

                bool handledSuccessfully = false;
                try
                {
                    _HandlingCompletionOf.Value = missionId;
                    await HandleCompletionCoreAsync(captain, missionId, token).ConfigureAwait(false);
                    ReleaseSliceReservation(missionId);
                    handledSuccessfully = true;
                }
                finally
                {
                    gate.TrySetResult(true);
                    if (!handledSuccessfully)
                    {
                        _InFlightCompletions.TryRemove(new KeyValuePair<string, CompletionGuardEntry>(missionId, entry));
                    }
                    else
                    {
                        // Keep the entry for the window so late duplicates of this launch still see it. A
                        // later launch may have replaced it meanwhile; remove only this handler's own entry.
                        _ = Task.Run(async () =>
                        {
                            await Task.Delay(CompletionDuplicateWindow).ConfigureAwait(false);
                            _InFlightCompletions.TryRemove(new KeyValuePair<string, CompletionGuardEntry>(missionId, entry));
                        });
                    }
                }

                // Landing can complete the mission after the core handler's earlier state checks.
                // Recheck only after this attempt's guard is settled, so the last concurrent handler
                // can decide the voyage without waiting for the periodic health sweep.
                if (handledSuccessfully && !String.IsNullOrWhiteSpace(launched?.VoyageId))
                {
                    try
                    {
                        await UpdateVoyageTerminalStatusAsync(launched.VoyageId, token).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        // Completion and landing already succeeded. Keep the periodic safety net and
                        // report reconciliation failure without reclassifying the captain's result.
                        _Logging.Warn(_Header + "could not reconcile voyage after mission completion " + missionId + ": " + ex.Message);
                    }
                }
            }
        }

        /// <inheritdoc />
        public bool IsCompletionInFlight(string missionId)
        {
            if (String.IsNullOrEmpty(missionId)) return false;
            return _InFlightCompletions.TryGetValue(missionId, out CompletionGuardEntry? entry)
                && entry != null
                && !entry.Gate.IsCompleted;
        }

        private bool IsOtherCompletionInFlight(string missionId)
        {
            return !String.Equals(missionId, _HandlingCompletionOf.Value, StringComparison.Ordinal)
                && IsCompletionInFlight(missionId);
        }

        private bool TryEnterCompletionGuard(string missionId, CompletionGuardEntry entry)
        {
            while (true)
            {
                if (_InFlightCompletions.TryAdd(missionId, entry)) return true;
                if (!_InFlightCompletions.TryGetValue(missionId, out CompletionGuardEntry? existing) || existing == null) continue;

                if (!existing.Gate.IsCompleted)
                {
                    _Logging.Debug(_Header + "mission " + missionId + " completion already in flight -- skipping duplicate");
                    return false;
                }

                if (!MissionCompletionAttempt.IsNewAttempt(existing.Attempt, entry.Attempt))
                {
                    _Logging.Debug(_Header + "mission " + missionId + " completion for "
                        + (entry.Attempt != null ? entry.Attempt.ToString() : "a mission that has not been launched again")
                        + " was already handled inside the duplicate window -- skipping duplicate");
                    return false;
                }

                if (_InFlightCompletions.TryUpdate(missionId, entry, existing))
                {
                    _Logging.Info(_Header + "mission " + missionId + " completion for new " + entry.Attempt
                        + " is processed inside the duplicate window of the handled "
                        + (existing.Attempt != null ? existing.Attempt.ToString() : "unlaunched completion"));
                    return true;
                }
            }
        }

        private async Task<Mission?> ReadMissionForCompletionAsync(Captain captain, string missionId, CancellationToken token)
        {
            Mission? mission = null;
            if (!String.IsNullOrEmpty(captain.TenantId))
            {
                mission = await _Database.Missions.ReadAsync(captain.TenantId, missionId, token).ConfigureAwait(false);
            }
            if (mission == null)
            {
                mission = await _Database.Missions.ReadAsync(missionId, token).ConfigureAwait(false);
            }
            return mission;
        }

        /// <inheritdoc />
        public async Task<int> RecoverDanglingHandoffsAsync(CancellationToken token = default)
        {
            int redriven = 0;
            List<Mission> workProduced = await _Database.Missions.EnumerateByStatusAsync(MissionStatusEnum.WorkProduced, token).ConfigureAwait(false);

            foreach (Mission produced in workProduced)
            {
                if (String.IsNullOrEmpty(produced.VoyageId)) continue;
                if (!await CanAdmitAutomaticWorkAsync(produced, MissionAutomaticActionEnum.DependentAdmission, token).ConfigureAwait(false)) continue;
                if (String.Equals(produced.Persona, "Architect", StringComparison.OrdinalIgnoreCase))
                {
                    if (await TryRecoverArchitectFanOutAsync(produced, token).ConfigureAwait(false)) redriven++;
                    continue;
                }
                if (produced.HeldForOperatorReview)
                {
                    _Logging.Debug(_Header + "not re-driving handoff for mission " + produced.Id + ": held for operator review");
                    continue;
                }

                List<Mission> voyageMissions = await _Database.Missions.EnumerateByVoyageAsync(produced.VoyageId, token).ConfigureAwait(false);
                List<Mission> pendingDependents = voyageMissions
                    .Where(m => m.DependsOnMissionId == produced.Id && m.Status == MissionStatusEnum.Pending)
                    .ToList();
                if (pendingDependents.Count == 0) continue;

                bool anyUnprepared = pendingDependents.Any(dep => !IsPipelineHandoffPrepared(dep, produced));
                if (!anyUnprepared) continue;

                string? missingGateResult = await DescribeMissingDefinitionOfDoneResultAsync(produced, token).ConfigureAwait(false);
                if (missingGateResult != null)
                {
                    await HoldForMissingDefinitionOfDoneResultAsync(produced, missingGateResult, token).ConfigureAwait(false);
                    continue;
                }

                _Logging.Warn(_Header + "re-driving dangling pipeline handoff for WorkProduced mission " + produced.Id +
                    " (" + pendingDependents.Count + " pending dependent(s) not prepared)");
                try
                {
                    await TryHandoffToNextStageAsync(produced, token).ConfigureAwait(false);
                    redriven++;
                }
                catch (Exception ex)
                {
                    _Logging.Warn(_Header + "error re-driving handoff for mission " + produced.Id + ": " + ex.Message);
                }
            }

            return redriven;
        }

        /// <inheritdoc />
        public async Task<Mission> ApproveReviewAsync(string missionId, string? reviewedByUserId, string? comment = null, bool conditional = false, CancellationToken token = default)
        {
            if (String.IsNullOrEmpty(missionId)) throw new ArgumentNullException(nameof(missionId));

            Mission mission = await RequireReviewMissionAsync(missionId, token).ConfigureAwait(false);
            if (mission.HeldForOperatorReview)
            {
                throw new InvalidOperationException("Mission " + missionId + " has a Judge PASS held for operator review ("
                    + (mission.HeldForOperatorReviewReason ?? "no reason recorded") + "). Clear or fail the hold with armada_review_hold first.");
            }
            bool hasDependentPipelineStages = await HasDependentPipelineStages(mission.VoyageId, mission.Id, token).ConfigureAwait(false);

            mission.ReviewComment = NormalizeReviewComment(comment);
            mission.ReviewedByUserId = reviewedByUserId;
            mission.ReviewedUtc = DateTime.UtcNow;

            if (hasDependentPipelineStages)
            {
                mission.Status = MissionStatusEnum.Complete;

                // Entering a success state supersedes any earlier attempt's failure reason.
                mission.FailureReason = null;
                mission.LastUpdateUtc = DateTime.UtcNow;
                await MissionStatusWrites.WriteAsync(_Database.Missions, mission, _Logging, token).ConfigureAwait(false);
                if (mission.Status != MissionStatusEnum.Complete) return mission;

                await TryHandoffToNextStageAsync(mission, token).ConfigureAwait(false);

                // Conditionally Approve: fold the reviewer's guidance into the freshly-prepared next stage(s)
                // before they dispatch, so the next captain is required to take that feedback into account.
                if (conditional && !String.IsNullOrWhiteSpace(mission.ReviewComment))
                {
                    await ApplyConditionalFeedbackToNextStagesAsync(mission, mission.ReviewComment!, token).ConfigureAwait(false);
                }

                await DispatchPendingMissionsAsync(token).ConfigureAwait(false);
                await UpdateVoyageTerminalStatusAsync(mission.VoyageId, token).ConfigureAwait(false);

                Mission? refreshed = await _Database.Missions.ReadAsync(mission.Id, token).ConfigureAwait(false);
                return refreshed ?? mission;
            }

            Dock? dock = await ReadMissionDockAsync(mission, token).ConfigureAwait(false);
            mission.Status = MissionStatusEnum.WorkProduced;

            // Entering a success state supersedes any earlier attempt's failure reason.
            mission.FailureReason = null;
            mission.LastUpdateUtc = DateTime.UtcNow;
            await MissionStatusWrites.WriteAsync(_Database.Missions, mission, _Logging, token).ConfigureAwait(false);
            if (mission.Status != MissionStatusEnum.WorkProduced) return mission;

            if (dock == null)
            {
                mission.Status = MissionStatusEnum.LandingFailed;
                mission.FailureReason = "Review approved but the mission dock was unavailable for landing.";
                mission.CompletedUtc = DateTime.UtcNow;
                mission.LastUpdateUtc = DateTime.UtcNow;
                await MissionStatusWrites.WriteAsync(_Database.Missions, mission, _Logging, token).ConfigureAwait(false);
                await UpdateVoyageTerminalStatusAsync(mission.VoyageId, token).ConfigureAwait(false);
                return mission;
            }

            if (OnMissionComplete != null)
            {
                await OnMissionComplete.Invoke(mission, dock).ConfigureAwait(false);
            }

            await ReclaimMissionDockAsync(dock.Id, token).ConfigureAwait(false);
            await DispatchPendingMissionsAsync(token).ConfigureAwait(false);
            await UpdateVoyageTerminalStatusAsync(mission.VoyageId, token).ConfigureAwait(false);

            Mission? landed = await _Database.Missions.ReadAsync(mission.Id, token).ConfigureAwait(false);
            return landed ?? mission;
        }

        /// <inheritdoc />
        public async Task<Mission> ClearOperatorReviewHoldAsync(string missionId, string operatorName, string reason, CancellationToken token = default)
        {
            Mission mission = await RequireHeldMissionAsync(missionId, operatorName, reason, token).ConfigureAwait(false);
            if (MissionAutomaticWorkPermissionPolicy.IsUnexpectedExitHeld(mission))
                throw new InvalidOperationException("An unexpected runtime exit is not a passing review. Reject the review or fail the hold before an explicit retry.");
            if ((mission.HeldForOperatorReviewReason ?? String.Empty).StartsWith("architect_fanout_recovery:", StringComparison.Ordinal))
                return await ClearArchitectRecoveryHoldAsync(mission, operatorName, reason, token).ConfigureAwait(false);

            // A handoff-outcome hold has its own three choices, each recorded as a label on the decision.
            if (HandoffOutcomeHold.IsReason(mission.HeldForOperatorReviewReason))
            {
                throw new InvalidOperationException(HandoffOutcomeHold.ReasonPrefix + ": mission " + missionId
                    + " is holding its handoff for an operator choice, not a Judge PASS. Use armada_handoff_hold with release, mail_release or rescue. Hold: "
                    + mission.HeldForOperatorReviewReason);
            }

            string operatorText = operatorName.Trim();
            string reasonText = reason.Trim();
            string previousHold = mission.HeldForOperatorReviewReason ?? "no reason recorded";

            // A PASS waiting on its Checks is not an operator decision: releasing it by hand would pass
            // work whose Checks never passed at the reviewed commit. It releases itself when they pass.
            if (JudgeCheckWaitHold.IsReason(mission.HeldForOperatorReviewReason))
            {
                throw new InvalidOperationException("Mission " + missionId + " is held until its independent Checks pass at the reviewed commit, "
                    + "not for operator review. It is released automatically when they pass and rejected when one fails; "
                    + "use action fail to reject it now. Hold: " + previousHold);
            }

            // The gate re-run tests the mission's dock and acts on its own result: a pass releases the hold and hands
            // off, a failure fails the mission. Clearing the hold meanwhile would hand the branch on while the re-run
            // still holds the dock, so the next stage could not check the branch out.
            if (_GateRerunsInFlight.ContainsKey(mission.Id) || DefinitionOfDoneGateRuns.IsRunning(mission.Id))
            {
                throw new InvalidOperationException(GateRerunRunningReason + ": the definition-of-done gate of mission " + missionId
                    + " is re-running on its dock. The re-run records a result and then releases the hold (pass) or fails the "
                    + "mission (failure) by itself; use action fail to reject the work now. Hold: " + previousHold);
            }

            string? criterionIncidentId = JudgeCriterionConflicts.IsHoldReason(previousHold) ? JudgeCriterionConflicts.ReadIncidentId(previousHold) : null;
            ClearOperatorReviewHold(mission);
            mission.LastUpdateUtc = DateTime.UtcNow;
            await _Database.Missions.UpdateAsync(mission, token).ConfigureAwait(false);
            await AppendMissionActivityAsync(mission.Id, "operator review hold cleared by " + operatorText + ": " + reasonText, token).ConfigureAwait(false);
            if (criterionIncidentId != null)
                await CloseCriterionReviewIncidentAsync(mission, criterionIncidentId, "Operator " + operatorText
                    + " ruled the criterion conflict in favour of the work as it stands; it proceeds to handoff or landing: " + reasonText, token).ConfigureAwait(false);
            await RecordHoldEventAsync(mission, OperatorHoldClearedEventType,
                "Operator " + operatorText + " cleared the Judge PASS hold on mission " + mission.Id + " (" + previousHold + "): " + reasonText,
                operatorText, reasonText, previousHold, token).ConfigureAwait(false);
            _Logging.Info(_Header + "mission " + mission.Id + " operator review hold cleared by " + operatorText + ": " + reasonText);

            return await ContinueReleasedPassAsync(mission, "Operator review hold cleared", token).ConfigureAwait(false);
        }

        /// <summary>
        /// Run the handoff or landing a released Judge PASS was held in front of.
        /// </summary>
        /// <param name="mission">The mission, with its hold already cleared and persisted.</param>
        /// <param name="releasedBy">Opening of the failure reason when the dock is gone.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The mission after handoff or landing.</returns>
        private async Task<Mission> ContinueReleasedPassAsync(Mission mission, string releasedBy, CancellationToken token)
        {
            // A mission waiting at a review gate continues through that gate's approval; the hold only
            // stood in front of it. A produced mission now runs the handoff or landing the hold stopped.
            if (mission.Status != MissionStatusEnum.WorkProduced) return mission;
            if (mission.GeneratedArtifactReview != null
                && !await ApproveGeneratedCandidateAsync(mission, true, token).ConfigureAwait(false))
                return await _Database.Missions.ReadAsync(mission.Id, token).ConfigureAwait(false) ?? mission;

            bool hasDependentPipelineStages = await HasDependentPipelineStages(mission.VoyageId, mission.Id, token).ConfigureAwait(false);
            if (hasDependentPipelineStages)
            {
                await TryHandoffToNextStageAsync(mission, token).ConfigureAwait(false);
                // The next stage checks out this branch in its own dock, which git refuses while this dock still
                // has it checked out. Completion reclaims the dock after the handoff for the same reason.
                if (!String.IsNullOrEmpty(mission.DockId))
                    await ReclaimMissionDockAsync(mission.DockId!, token).ConfigureAwait(false);
                await ResumeProducedGeneratedLandingAsync(mission, token).ConfigureAwait(false);
                await DispatchPendingMissionsAsync(token).ConfigureAwait(false);
                await UpdateVoyageTerminalStatusAsync(mission.VoyageId, token).ConfigureAwait(false);
                Mission? handedOff = await _Database.Missions.ReadAsync(mission.Id, token).ConfigureAwait(false);
                return handedOff ?? mission;
            }

            Dock? dock = await ReadMissionDockAsync(mission, token).ConfigureAwait(false);
            if (dock == null)
            {
                mission.Status = MissionStatusEnum.LandingFailed;
                mission.FailureReason = releasedBy + " but the mission dock was unavailable for landing.";
                mission.CompletedUtc = DateTime.UtcNow;
                mission.LastUpdateUtc = DateTime.UtcNow;
                await MissionStatusWrites.WriteAsync(_Database.Missions, mission, _Logging, token).ConfigureAwait(false);
                await UpdateVoyageTerminalStatusAsync(mission.VoyageId, token).ConfigureAwait(false);
                return mission;
            }

            if (OnMissionComplete != null)
            {
                await OnMissionComplete.Invoke(mission, dock).ConfigureAwait(false);
            }

            Mission? afterLanding = await _Database.Missions.ReadAsync(mission.Id, token).ConfigureAwait(false);
            if (afterLanding != null)
            {
                await ReapTerminalMissionBranchAsync(afterLanding, token).ConfigureAwait(false);
            }

            await ReclaimMissionDockAsync(dock.Id, token).ConfigureAwait(false);
            await DispatchPendingMissionsAsync(token).ConfigureAwait(false);
            await UpdateVoyageTerminalStatusAsync(mission.VoyageId, token).ConfigureAwait(false);

            Mission? landed = await _Database.Missions.ReadAsync(mission.Id, token).ConfigureAwait(false);
            return landed ?? mission;
        }

        /// <summary>
        /// Event type recorded when a Judge PASS held for its Checks is released or decided.
        /// </summary>
        public const string CheckWaitHoldDecidedEventType = "mission.check_hold_decided";

        /// <summary>
        /// Decide every Judge PASS held until its independent Checks pass. A PASS whose Checks all
        /// passed at exactly the reviewed commit is released as it stands and proceeds to handoff or
        /// landing without a new Judge run. A failed Check at that commit rejects it, as it would
        /// have at completion. A PASS whose reviewed commit changed is re-run, because the review
        /// no longer describes the work. A PASS still waiting past <see cref="JudgeCheckWaitBudget"/>
        /// is rejected as unresolved. Any other PASS keeps waiting.
        /// </summary>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The number of held PASSes decided (released, rejected, or re-run).</returns>
        public async Task<int> ReleaseJudgeCheckWaitHoldsAsync(CancellationToken token = default)
        {
            List<Mission> produced = await _Database.Missions.EnumerateByStatusAsync(MissionStatusEnum.WorkProduced, token).ConfigureAwait(false);
            int decided = 0;
            foreach (Mission candidate in produced)
            {
                bool passHold = JudgeCheckWaitHold.IsHeld(candidate);
                bool revisionHold = !passHold && JudgeRevisionCheckWaitHold.IsHeld(candidate);
                if (!passHold && !revisionHold) continue;
                if (!IsPersona(candidate.Persona, PersonaCatalog.Judge)) continue;

                try
                {
                    bool done = passHold
                        ? await DecideJudgeCheckWaitHoldAsync(candidate, token).ConfigureAwait(false)
                        : await DecideJudgeRevisionCheckWaitHoldAsync(candidate, token).ConfigureAwait(false);
                    if (done) decided++;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _Logging.Warn(_Header + "could not decide the check-wait hold of judge mission " + candidate.Id + ": " + ex.Message);
                }
            }

            return decided;
        }

        /// <summary>
        /// Complete a Judge held for its Checks when its reviewed work is already on the vessel's default branch.
        /// A Judge that runs again would review work that is delivered, and the voyage would stay open until it
        /// ended. The proof is the one the landing reconcile sweep reads; without proof the hold is decided as usual.
        /// </summary>
        /// <returns>True when the Judge was completed.</returns>
        private async Task<bool> TryCompleteDeliveredCheckWaitHoldAsync(Mission mission, CancellationToken token)
        {
            if (GeneratedArtifactReviewRule.IsAwaitingApproval(mission)) return false;
            LandingReconcileEvidence? evidence = await ReadDeliveryEvidenceAsync(mission, token).ConfigureAwait(false);
            if (evidence == null) return false;

            Dock? dock = await ReadMissionDockAsync(mission, token).ConfigureAwait(false);
            ClearOperatorReviewHold(mission);
            mission.Status = MissionStatusEnum.Complete;
            mission.CompletedUtc = DateTime.UtcNow;
            mission.FailureReason = null;
            mission.ProcessId = null;
            mission.DockId = null;
            mission.LastUpdateUtc = DateTime.UtcNow;
            if (!await _Database.Missions.TryUpdateIfStatusAsync(mission, MissionStatusEnum.WorkProduced, token).ConfigureAwait(false)) return false;

            await RecordCheckWaitDecisionAsync(mission, "delivered",
                evidence.Describe() + " The Judge does not run again and the mission completes without landing.", token).ConfigureAwait(false);
            _Logging.Info(_Header + "judge mission " + mission.Id + " completed from its check-wait hold: " + evidence.Describe());

            if (dock != null) await ReclaimMissionDockAsync(dock.Id, token).ConfigureAwait(false);
            await UpdateVoyageTerminalStatusAsync(mission.VoyageId, token).ConfigureAwait(false);
            return true;
        }

        private async Task<LandingReconcileEvidence?> ReadDeliveryEvidenceAsync(Mission mission, CancellationToken token)
        {
            if (_Git == null || String.IsNullOrEmpty(mission.VesselId)) return null;
            try
            {
                Vessel? vessel = await _Database.Vessels.ReadAsync(mission.VesselId, token).ConfigureAwait(false);
                if (vessel == null || String.IsNullOrWhiteSpace(vessel.LocalPath)) return null;

                // The default branch reflects the remote only after a fetch; a hold is decided every cycle, so
                // the fetch is repeated at most once per interval for a vessel.
                DateTime now = _UtcNow();
                if (!_DeliveryFetchUtc.TryGetValue(vessel.Id, out DateTime fetchedUtc) || now - fetchedUtc >= _DeliveryFetchInterval)
                {
                    await _Git.FetchAsync(vessel.LocalPath, token).ConfigureAwait(false);
                    _DeliveryFetchUtc[vessel.Id] = now;
                }

                // A later stage starts from its predecessor's tip, so "before any work" is the first stage's start.
                Mission firstStage = mission;
                HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal) { mission.Id };
                while (!String.IsNullOrEmpty(firstStage.DependsOnMissionId))
                {
                    Mission? predecessor = await _Database.Missions.ReadAsync(firstStage.DependsOnMissionId, token).ConfigureAwait(false);
                    if (predecessor == null || !seen.Add(predecessor.Id)) break;
                    firstStage = predecessor;
                }

                LandingReconcileProof proof = new LandingReconcileProof(_Database, _Git, _Logging, _Settings.LogDirectory);
                return await proof.ProveDeliveredAsync(mission, vessel, firstStage, null, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Without proof the hold is decided as it would be for work that is not delivered.
                _Logging.Warn(_Header + "could not read whether the work of judge mission " + mission.Id + " is already delivered: " + ex.Message);
                return null;
            }
        }

        private async Task<bool> DecideJudgeCheckWaitHoldAsync(Mission mission, CancellationToken token)
        {
            string holdReason = mission.HeldForOperatorReviewReason ?? String.Empty;
            if (!JudgeCheckWaitHold.TryParse(holdReason, out DateTime sinceUtc, out string recordedCommit, out string? operatorReview))
            {
                _Logging.Warn(_Header + "judge mission " + mission.Id + " check-wait hold reason is not readable; it stays held: " + holdReason);
                return false;
            }

            if (await TryCompleteDeliveredCheckWaitHoldAsync(mission, token).ConfigureAwait(false)) return true;

            if (!JudgeCheckWaitHold.IsSameReviewedCommit(recordedCommit, mission.CommitHash))
            {
                // The review describes a commit the mission no longer carries: only a new review can
                // decide the new one.
                string moved = "reviewed commit changed from " + recordedCommit + " to " + (mission.CommitHash ?? "(none)");
                await RecordCheckWaitDecisionAsync(mission, "rerun", moved, token).ConfigureAwait(false);
                Dock? staleDock = await ReadMissionDockAsync(mission, token).ConfigureAwait(false);
                await ResetMissionForReRunAsync(mission, MissionAttemptFactRules.JudgeCheckWaitReason, token).ConfigureAwait(false);
                if (staleDock != null) await ReclaimMissionDockAsync(staleDock.Id, token).ConfigureAwait(false);
                _Logging.Info(_Header + "judge mission " + mission.Id + " re-run: " + moved);
                return true;
            }

            JudgeCheckGate gate = await EvaluateJudgeCheckGateAsync(mission, token).ConfigureAwait(false);
            switch (gate)
            {
                case JudgeCheckGate.GreenChecks:
                case JudgeCheckGate.NoChecksWithExclusion:
                    return await ReleaseCheckWaitPassAsync(mission, operatorReview, token).ConfigureAwait(false);

                case JudgeCheckGate.HasFailed:
                    await RejectCheckWaitPassAsync(mission, BuildFailedCheckRejectionReason(_LastJudgeGateChecks, _LastJudgeGatePatterns), token).ConfigureAwait(false);
                    return true;

                case JudgeCheckGate.NoChecksNoExclusion:
                    await RejectCheckWaitPassAsync(mission, JudgeNoChecksFailureReason, token).ConfigureAwait(false);
                    return true;

                case JudgeCheckGate.HasPending:
                default:
                    TimeSpan waited = _UtcNow() - sinceUtc;
                    if (waited < _JudgeCheckWaitBudget) return false;

                    string unresolved = DescribeUnresolvedChecks(_LastJudgeGateChecks, _LastJudgeReviewedCommit);
                    string reason =
                        "Judge PASS rejected: independent Checks at the reviewed commit did not resolve within "
                        + FormatWaitBudget(_JudgeCheckWaitBudget) + " (real-signal gate)."
                        + (String.IsNullOrEmpty(unresolved)
                            ? String.Empty
                            : " Unresolved Checks: " + unresolved + ".")
                        + " Inspect those Check records; the Judge captain is not the subject of this rejection.";
                    await RejectCheckWaitPassAsync(mission, reason, token).ConfigureAwait(false);
                    return true;
            }
        }

        /// <summary>
        /// Hold a Judge NEEDS_REVISION whose independent Checks are unresolved, so the Judge runs again
        /// with their result instead of spending a rescue on work that may be correct. Once per mission.
        /// </summary>
        /// <returns>True when the verdict is held; false when it is recorded as usual.</returns>
        private async Task<bool> TryHoldRevisionForChecksAsync(Mission mission, CancellationToken token, CompletionWriteState? completionWrites = null)
        {
            JudgeCheckGate gate = await EvaluateJudgeCheckGateAsync(mission, token).ConfigureAwait(false);
            if (gate != JudgeCheckGate.HasPending) return false;

            EnumerationResult<ArmadaEvent> earlier = await _Database.Events.EnumerateAsync(new EnumerationQuery
            {
                MissionId = mission.Id,
                EventType = JudgeRevisionCheckWaitHold.HeldEventType,
                PageNumber = 1,
                PageSize = 1
            }, token).ConfigureAwait(false);
            if (earlier.TotalRecords > 0)
            {
                _Logging.Info(_Header + "judge mission " + mission.Id
                    + " asked for a revision with Checks still unresolved again; its one re-run is spent, so the verdict stands");
                return false;
            }

            string holding = DescribeUnresolvedChecks(_LastJudgeGateChecks, _LastJudgeReviewedCommit);
            mission.HeldForOperatorReview = true;
            mission.HeldForOperatorReviewReason = JudgeRevisionCheckWaitHold.BuildReason(_UtcNow(), mission.CommitHash, holding);
            mission.LastUpdateUtc = DateTime.UtcNow;
            if (completionWrites == null) await _Database.Missions.UpdateAsync(mission, token).ConfigureAwait(false);
            else await completionWrites.SaveOrAbandonAsync(mission, token).ConfigureAwait(false);
            await AppendMissionActivityAsync(mission.Id,
                "Judge NEEDS_REVISION held until the independent Checks resolve at " + mission.CommitHash
                + (String.IsNullOrEmpty(holding) ? String.Empty : "; waiting on: " + holding), token).ConfigureAwait(false);
            ArmadaEvent held = new ArmadaEvent(JudgeRevisionCheckWaitHold.HeldEventType,
                "Judge NEEDS_REVISION on mission " + mission.Id + " held until its Checks resolve; the Judge runs again then")
            {
                TenantId = mission.TenantId,
                UserId = mission.UserId,
                EntityType = "mission",
                EntityId = mission.Id,
                MissionId = mission.Id,
                VesselId = mission.VesselId,
                VoyageId = mission.VoyageId
            };
            await _Database.Events.CreateAsync(held, token).ConfigureAwait(false);
            _Logging.Info(_Header + "judge mission " + mission.Id + " NEEDS_REVISION held: independent Checks unresolved at "
                + mission.CommitHash + (String.IsNullOrEmpty(holding) ? String.Empty : "; holding: " + holding));
            return true;
        }

        /// <summary>
        /// Decide a held NEEDS_REVISION: once its Checks resolve, its reviewed commit moves, or the wait
        /// budget ends, the Judge runs again and decides with what the Checks say.
        /// </summary>
        private async Task<bool> DecideJudgeRevisionCheckWaitHoldAsync(Mission mission, CancellationToken token)
        {
            string holdReason = mission.HeldForOperatorReviewReason ?? String.Empty;
            if (!JudgeRevisionCheckWaitHold.TryParse(holdReason, out DateTime sinceUtc, out string recordedCommit))
            {
                _Logging.Warn(_Header + "judge mission " + mission.Id + " revision check-wait hold reason is not readable; it stays held: " + holdReason);
                return false;
            }

            if (await TryCompleteDeliveredCheckWaitHoldAsync(mission, token).ConfigureAwait(false)) return true;

            string why;
            if (!JudgeCheckWaitHold.IsSameReviewedCommit(recordedCommit, mission.CommitHash))
            {
                why = "reviewed commit changed from " + recordedCommit + " to " + (mission.CommitHash ?? "(none)");
            }
            else
            {
                JudgeCheckGate gate = await EvaluateJudgeCheckGateAsync(mission, token).ConfigureAwait(false);
                if (gate == JudgeCheckGate.HasPending)
                {
                    if (_UtcNow() - sinceUtc < _JudgeCheckWaitBudget) return false;
                    why = "Checks still unresolved after " + FormatWaitBudget(_JudgeCheckWaitBudget);
                }
                else if (gate == JudgeCheckGate.HasFailed)
                {
                    // A failed Check at the reviewed commit corroborates the revision the Judge asked for:
                    // the work is demonstrably broken and a Judge re-run on the SAME commit cannot clear it.
                    // Record the held NEEDS_REVISION so autonomous recovery routes it to a revision Worker,
                    // instead of spending the one re-run on a Judge that must reach the same verdict.
                    string failedChecks = BuildFailedCheckRejectionReason(_LastJudgeGateChecks, _LastJudgeGatePatterns);
                    await RecordHeldRevisionAsync(mission,
                        "an independent Check failed at the reviewed commit " + (mission.CommitHash ?? "(none)")
                        + "; the held NEEDS_REVISION is recorded so a revision Worker runs instead of a Judge re-run. " + failedChecks,
                        token).ConfigureAwait(false);
                    _Logging.Info(_Header + "judge mission " + mission.Id
                        + " held NEEDS_REVISION routed to a revision Worker: an independent Check failed at the reviewed commit "
                        + mission.CommitHash);
                    return true;
                }
                else
                {
                    why = "Checks resolved (" + gate + ") at " + mission.CommitHash;
                }
            }

            await RecordCheckWaitDecisionAsync(mission, "revision_rerun", why + "; the Judge runs again", token).ConfigureAwait(false);
            Dock? heldDock = await ReadMissionDockAsync(mission, token).ConfigureAwait(false);
            await ResetMissionForReRunAsync(mission, MissionAttemptFactRules.JudgeRevisionCheckWaitReason, token, countRecoveryBudget: false).ConfigureAwait(false);
            if (heldDock != null) await ReclaimMissionDockAsync(heldDock.Id, token).ConfigureAwait(false);
            _Logging.Info(_Header + "judge mission " + mission.Id + " re-run after a held NEEDS_REVISION: " + why);
            return true;
        }

        /// <summary>
        /// Record a held NEEDS_REVISION as a terminal failure so autonomous recovery dispatches a revision
        /// Worker. Used when the Checks the verdict waited on resolved to a FAILURE at the reviewed commit:
        /// the work is demonstrably broken and a Judge re-run on the same commit cannot clear it. This
        /// mirrors the inline NEEDS_REVISION terminal path (the review is kept as the review comment, the
        /// follow-up is captured, and the revision-kind decision runs), so the failed-mission recovery
        /// sweep routes it exactly as a NEEDS_REVISION recorded at completion.
        /// </summary>
        private async Task RecordHeldRevisionAsync(Mission mission, string why, CancellationToken token)
        {
            Dock? dock = await ReadMissionDockAsync(mission, token).ConfigureAwait(false);

            ClearOperatorReviewHold(mission);
            mission.Status = MissionStatusEnum.Failed;
            mission.CompletedUtc = DateTime.UtcNow;
            mission.FailureReason = "Judge verdict: NEEDS_REVISION";
            // Persist the Judge's written review as the review comment, so the Worker rescue brief carries
            // the revisions to address rather than an empty feedback block (rescue_produced_no_commits).
            mission.ReviewComment = BuildJudgeReviewComment(mission.AgentOutput, mission.FailureReason);
            mission.ProcessId = null;
            mission.DockId = null;
            mission.LastUpdateUtc = DateTime.UtcNow;
            await MissionStatusWrites.WriteAsync(_Database.Missions, mission, _Logging, token).ConfigureAwait(false);
            await MissionAttemptFactRecorder.RecordAsync(_Database, mission, MissionAttemptFactTypeEnum.Failed,
                "judge_needs_revision", _Logging, token).ConfigureAwait(false);
            await RecordCheckWaitDecisionAsync(mission, "revision_worker", why, token).ConfigureAwait(false);

            // D21 revision_kind runs exactly as in the inline path; it is a no-op while the decision is Off.
            await ApplyRevisionKindDecisionAsync(mission, token).ConfigureAwait(false);
            await CaptureJudgeFollowUpAsync(mission, JudgeVerdict.NeedsRevision, ExtractSuggestedFollowUps(mission.AgentOutput), token).ConfigureAwait(false);

            if (dock != null) await ReclaimMissionDockAsync(dock.Id, token).ConfigureAwait(false);
            await UpdateVoyageTerminalStatusAsync(mission.VoyageId, token).ConfigureAwait(false);
            await ReapTerminalMissionBranchAsync(mission, token).ConfigureAwait(false);
        }

        private async Task<bool> ReleaseCheckWaitPassAsync(Mission mission, string? operatorReview, CancellationToken token)
        {
            string checks = DescribeGreenChecks(_LastJudgeGateChecks);
            if (!String.IsNullOrWhiteSpace(operatorReview))
            {
                // The Checks were only the first thing this PASS waited on; the review-substance hold
                // still needs an operator.
                mission.HeldForOperatorReviewReason = operatorReview;
                mission.LastUpdateUtc = DateTime.UtcNow;
                await _Database.Missions.UpdateAsync(mission, token).ConfigureAwait(false);
                await RecordCheckWaitDecisionAsync(mission, "operator_review",
                    "Checks passed at " + mission.CommitHash + checks + "; the PASS stays held for operator review: " + operatorReview, token).ConfigureAwait(false);
                return true;
            }

            ClearOperatorReviewHold(mission);
            mission.LastUpdateUtc = DateTime.UtcNow;
            await _Database.Missions.UpdateAsync(mission, token).ConfigureAwait(false);
            if (!await ApproveGeneratedCandidateAsync(mission, true, token).ConfigureAwait(false)) return false;
            await RecordCheckWaitDecisionAsync(mission, "released",
                "Checks passed at the reviewed commit " + mission.CommitHash + checks + "; the Judge PASS is released without a new Judge run", token).ConfigureAwait(false);
            _Logging.Info(_Header + "judge mission " + mission.Id + " PASS released: Checks passed at the reviewed commit " + mission.CommitHash);
            await ContinueReleasedPassAsync(mission, "Judge PASS released after its Checks passed", token).ConfigureAwait(false);
            return true;
        }

        private async Task RejectCheckWaitPassAsync(Mission mission, string failureReason, CancellationToken token)
        {
            Dock? dock = await ReadMissionDockAsync(mission, token).ConfigureAwait(false);

            ClearOperatorReviewHold(mission);
            mission.Status = MissionStatusEnum.Failed;
            mission.FailureReason = failureReason;
            mission.ReviewComment = BuildJudgeReviewComment(mission.AgentOutput, failureReason);
            mission.CompletedUtc = DateTime.UtcNow;
            mission.ProcessId = null;
            mission.DockId = null;
            mission.LastUpdateUtc = DateTime.UtcNow;
            await MissionStatusWrites.WriteAsync(_Database.Missions, mission, _Logging, token).ConfigureAwait(false);
            await MissionAttemptFactRecorder.RecordAsync(_Database, mission, MissionAttemptFactTypeEnum.Failed,
                failureReason == JudgeNoChecksFailureReason ? "judge_missing_checks" : null, _Logging, token).ConfigureAwait(false);
            await RecordCheckWaitDecisionAsync(mission, "rejected", failureReason, token).ConfigureAwait(false);
            _Logging.Warn(_Header + "judge mission " + mission.Id + " held PASS rejected: " + failureReason);

            if (dock != null) await ReclaimMissionDockAsync(dock.Id, token).ConfigureAwait(false);
            await CancelDependentPipelineStagesAsync(mission, token).ConfigureAwait(false);
            await UpdateVoyageTerminalStatusAsync(mission.VoyageId, token).ConfigureAwait(false);
            await ReapTerminalMissionBranchAsync(mission, token).ConfigureAwait(false);
        }

        private async Task RecordCheckWaitDecisionAsync(Mission mission, string outcome, string detail, CancellationToken token)
        {
            await AppendMissionActivityAsync(mission.Id, "check-wait hold " + outcome + ": " + detail, token).ConfigureAwait(false);
            ArmadaEvent evt = new ArmadaEvent(CheckWaitHoldDecidedEventType,
                "Judge check-wait hold " + outcome + " on mission " + mission.Id + ": " + detail)
            {
                TenantId = mission.TenantId,
                UserId = mission.UserId,
                EntityType = "mission",
                EntityId = mission.Id,
                MissionId = mission.Id,
                VesselId = mission.VesselId,
                VoyageId = mission.VoyageId
            };
            try
            {
                await _Database.Events.CreateAsync(evt, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not record check-wait decision for mission " + mission.Id + ": " + ex.Message);
            }
        }

        private static string DescribeGreenChecks(List<CheckRun>? checks)
        {
            if (checks == null) return String.Empty;
            List<string> ids = checks
                .Where(c => c != null && c.Status == CheckRunStatusEnum.Passed)
                .Select(c => c.Id)
                .OrderBy(id => id, StringComparer.Ordinal)
                .ToList();
            return ids.Count == 0 ? String.Empty : " (" + String.Join(", ", ids) + ")";
        }

        private static string FormatWaitBudget(TimeSpan budget)
        {
            if (budget.TotalHours >= 1 && budget.Minutes == 0) return ((int)budget.TotalHours) + " h";
            return ((int)Math.Round(budget.TotalMinutes)) + " min";
        }

        /// <inheritdoc />
        public async Task<Mission> FailOperatorReviewHoldAsync(string missionId, string operatorName, string reason, CancellationToken token = default)
        {
            Mission mission = await RequireHeldMissionAsync(missionId, operatorName, reason, token).ConfigureAwait(false);

            // A handoff-outcome hold has its own three choices, each recorded as a label on the decision.
            if (HandoffOutcomeHold.IsReason(mission.HeldForOperatorReviewReason))
            {
                throw new InvalidOperationException(HandoffOutcomeHold.ReasonPrefix + ": mission " + missionId
                    + " is holding its handoff for an operator choice, not a Judge PASS. Use armada_handoff_hold with release, mail_release or rescue. Hold: "
                    + mission.HeldForOperatorReviewReason);
            }

            string operatorText = operatorName.Trim();
            string reasonText = reason.Trim();
            string previousHold = mission.HeldForOperatorReviewReason ?? "no reason recorded";
            Dock? dock = await ReadMissionDockAsync(mission, token).ConfigureAwait(false);

            bool criterionReview = JudgeCriterionConflicts.IsHoldReason(previousHold);
            string? criterionIncidentId = criterionReview ? JudgeCriterionConflicts.ReadIncidentId(previousHold) : null;
            ClearOperatorReviewHold(mission);
            mission.Status = MissionStatusEnum.Failed;
            // A rejected criterion-review verdict keeps the rescue-block marker: a rescue would build the required fix
            // and fail the next Judge against the same criterion, so the work is dispatched again only after the
            // criterion is corrected.
            mission.FailureReason = criterionReview
                ? "operator_review_hold_failed: operator " + operatorText + " rejected the work held for a criterion ruling: " + reasonText
                    + " " + JudgeCriterionConflicts.RescueBlockMarker
                : "operator_review_hold_failed: operator " + operatorText + " failed the held Judge PASS: " + reasonText;
            mission.CompletedUtc = DateTime.UtcNow;
            mission.ProcessId = null;
            mission.DockId = null;
            mission.LastUpdateUtc = DateTime.UtcNow;
            await MissionStatusWrites.WriteAsync(_Database.Missions, mission, _Logging, token).ConfigureAwait(false);
            await MissionAttemptFactRecorder.RecordAsync(_Database, mission, MissionAttemptFactTypeEnum.Failed,
                "operator_review_hold_failed", _Logging, token).ConfigureAwait(false);
            await AppendMissionActivityAsync(mission.Id, "operator review hold failed by " + operatorText + ": " + reasonText, token).ConfigureAwait(false);
            await RecordHoldEventAsync(mission, OperatorHoldFailedEventType,
                "Operator " + operatorText + " failed the held Judge PASS on mission " + mission.Id + " (" + previousHold + "): " + reasonText,
                operatorText, reasonText, previousHold, token).ConfigureAwait(false);
            _Logging.Warn(_Header + "mission " + mission.Id + " held Judge PASS failed by operator " + operatorText + ": " + reasonText);
            if (criterionIncidentId != null)
                await CloseCriterionReviewIncidentAsync(mission, criterionIncidentId, "Operator " + operatorText
                    + " rejected the work held for the criterion conflict; the mission is Failed with no rescue: " + reasonText, token).ConfigureAwait(false);

            if (dock != null)
            {
                await ReclaimMissionDockAsync(dock.Id, token).ConfigureAwait(false);
            }

            await CancelDependentPipelineStagesAsync(mission, token).ConfigureAwait(false);
            await UpdateVoyageTerminalStatusAsync(mission.VoyageId, token).ConfigureAwait(false);
            await ReapTerminalMissionBranchAsync(mission, token).ConfigureAwait(false);
            return mission;
        }

        /// <inheritdoc />
        public async Task<Mission> DenyReviewAsync(string missionId, string? reviewedByUserId, string? comment = null, ReviewDenyActionEnum? actionOverride = null, CancellationToken token = default)
        {
            if (String.IsNullOrEmpty(missionId)) throw new ArgumentNullException(nameof(missionId));

            Mission mission = await RequireReviewMissionAsync(missionId, token).ConfigureAwait(false);
            Dock? dock = await ReadMissionDockAsync(mission, token).ConfigureAwait(false);
            string reviewComment = NormalizeReviewComment(comment) ?? "Review denied. Rework is required before this stage can continue.";

            mission.ReviewComment = reviewComment;
            mission.ReviewedByUserId = reviewedByUserId;
            mission.ReviewedUtc = DateTime.UtcNow;

            if (dock != null)
            {
                await ReclaimMissionDockAsync(dock.Id, token).ConfigureAwait(false);
            }

            // "More Work Required" and "Deny" surface as an explicit action from the reviewer; fall back to the
            // mission's configured deny action when the caller does not specify one.
            ReviewDenyActionEnum effectiveAction = actionOverride ?? mission.ReviewDenyAction;
            await MissionAttemptFactRecorder.RecordAsync(_Database, mission, MissionAttemptFactTypeEnum.ReviewDenied,
                "review_denied_" + effectiveAction.ToString(), _Logging, token).ConfigureAwait(false);

            if (effectiveAction == ReviewDenyActionEnum.FailPipeline)
            {
                mission.Status = MissionStatusEnum.Failed;
                mission.FailureReason = BuildReviewDeniedFailureReason(reviewComment);
                mission.CompletedUtc = DateTime.UtcNow;
                mission.ProcessId = null;
                mission.DockId = null;
                mission.LastUpdateUtc = DateTime.UtcNow;
                await MissionStatusWrites.WriteAsync(_Database.Missions, mission, _Logging, token).ConfigureAwait(false);
                await MissionAttemptFactRecorder.RecordAsync(_Database, mission, MissionAttemptFactTypeEnum.Failed,
                    "review_denied_" + effectiveAction.ToString(), _Logging, token).ConfigureAwait(false);

                await CancelDependentPipelineStagesAsync(mission, token).ConfigureAwait(false);
                await UpdateVoyageTerminalStatusAsync(mission.VoyageId, token).ConfigureAwait(false);

                // A FailPipeline review denial is a real terminal transition that never flows through
                // the HandleCompletionCoreAsync reap block, so reap its captain branch here too.
                await ReapTerminalMissionBranchAsync(mission, token).ConfigureAwait(false);
                return mission;
            }

            mission.Status = MissionStatusEnum.Pending;
            // Rework instructions go into a typed note; the stored description keeps the operator's text.
            if (_Database.MissionNotes != null)
            {
                await _Database.MissionNotes.UpsertAsync(new MissionNote(mission.Id, MissionNoteKindEnum.ReviewFeedback,
                    MissionNoteRenderer.ReviewFeedbackKey, ReworkPromptBuilder.Build(reviewComment) + "\n"), token).ConfigureAwait(false);
            }
            else
            {
                mission.Description = ApplyReviewFeedback(mission.Description, reviewComment);
            }
            mission.CaptainId = null;
            mission.DockId = null;
            mission.ProcessId = null;
            mission.PrUrl = null;
            mission.CommitHash = null;
            mission.DiffSnapshot = null;
            mission.AgentOutput = null;
            mission.FailureReason = null;
            mission.StartedUtc = null;
            mission.CompletedUtc = null;
            mission.TotalRuntimeMs = null;
            mission.LastUpdateUtc = DateTime.UtcNow;
            await MissionStatusWrites.WriteAsync(_Database.Missions, mission, _Logging, token).ConfigureAwait(false);

            if (!String.IsNullOrEmpty(mission.VesselId))
            {
                Vessel? vessel = await _Database.Vessels.ReadAsync(mission.VesselId, token).ConfigureAwait(false);
                if (vessel != null)
                {
                    await TryAssignAsync(mission, vessel, token).ConfigureAwait(false);
                    Mission? refreshed = await _Database.Missions.ReadAsync(mission.Id, token).ConfigureAwait(false);
                    if (refreshed != null) return refreshed;
                }
            }

            return mission;
        }


        /// <summary>
        /// Commit a provisioned assignment: claim the captain with its compare-and-set, then record
        /// the dock on the mission row only while that row is still Assigned. Every failure point
        /// persists its undo: a lost claim returns the mission row to Pending; a mission that changed
        /// status keeps that status and hands the claim back; either way the dock is discarded.
        /// </summary>
        /// <returns>True when both writes hold; false when the assignment was undone.</returns>
        private async Task<bool> TryCommitAssignmentAsync(
            Mission mission,
            Captain captain,
            Dock dock,
            bool preserveSavedBranch,
            CancellationToken token)
        {
            try
            {
                bool claimed = await _Database.Captains.TryClaimAsync(AssignmentTenantOf(mission), captain.Id, mission.Id, dock.Id, token).ConfigureAwait(false);
                if (!claimed)
                {
                    _Logging.Warn(_Header + "captain_claim_lost: captain " + captain.Id + " was claimed by another mission before mission "
                        + mission.Id + " committed its assignment; returning the mission to Pending");
                    await RevertUncommittedAssignmentAsync(mission, preserveSavedBranch, MissionAssignmentStateEnum.WaitingForIdleCaptain).ConfigureAwait(false);
                    await DiscardUncommittedDockAsync(mission, dock).ConfigureAwait(false);
                    return false;
                }

                mission.DockId = dock.Id;
                if (await WriteAssignmentAsync(mission, MissionStatusEnum.Assigned, token).ConfigureAwait(false))
                    return true;

                // The stored mission changed status after this pass loaded it (a cancellation, for
                // one). That write wins: leave the row alone and hand back the captain this pass took.
                _Logging.Warn(_Header + "mission_changed_during_assignment: mission " + mission.Id
                    + " left Assigned before its assignment committed; releasing captain " + captain.Id);
                mission.DockId = null;
                await ReleaseClaimIfHeldAsync(captain.Id, mission.Id).ConfigureAwait(false);
                await DiscardUncommittedDockAsync(mission, dock).ConfigureAwait(false);
                return false;
            }
            catch (Exception ex)
            {
                // Either write may have applied before the fault, so undo both conditionally.
                _Logging.Warn(_Header + "assignment_commit_failed: mission " + mission.Id + " captain " + captain.Id + ": " + ex.Message);
                await ReleaseClaimIfHeldAsync(captain.Id, mission.Id).ConfigureAwait(false);
                await RevertUncommittedAssignmentAsync(mission, preserveSavedBranch, MissionAssignmentStateEnum.Pending).ConfigureAwait(false);
                await DiscardUncommittedDockAsync(mission, dock).ConfigureAwait(false);
                return false;
            }
        }

        /// <summary>
        /// True when the vessel has an active dock bound to the given branch under the same tenant. This
        /// is the authority for continuing a reassigned root mission on its committed branch: it reads the
        /// live dock records rather than the mission's dock pointer, which every assignment-failure cleanup
        /// clears, so a retry re-authorizes from the same still-active dock. Dock rows per vessel are few,
        /// and this runs only for a root mission that already carries a persisted branch.
        /// </summary>
        /// <param name="vesselId">Vessel whose docks are searched.</param>
        /// <param name="tenantId">Tenant the dock must belong to.</param>
        /// <param name="branchName">Branch the dock must be bound to.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>True when a matching active dock exists.</returns>
        private async Task<bool> HasActiveDockForBranchAsync(string vesselId, string? tenantId, string branchName, CancellationToken token)
        {
            List<Dock> vesselDocks = await _Database.Docks.EnumerateByVesselAsync(vesselId, token).ConfigureAwait(false);
            foreach (Dock candidate in vesselDocks)
            {
                if (candidate.Active
                    && String.Equals(candidate.VesselId, vesselId, StringComparison.Ordinal)
                    && String.Equals(candidate.BranchName, branchName, StringComparison.Ordinal)
                    && String.Equals(candidate.TenantId, tenantId, StringComparison.Ordinal))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Return a mission row this pass wrote Assigned to Pending with no captain, dock, or new
        /// branch. The write is conditional on the row still being Assigned, so a status another
        /// writer set since then is kept. Undo writes ignore the pass's cancellation token so an
        /// aborted pass still undoes what it wrote.
        /// </summary>
        private async Task RevertUncommittedAssignmentAsync(Mission mission, bool preserveSavedBranch, MissionAssignmentStateEnum assignmentState)
        {
            mission.Status = MissionStatusEnum.Pending;
            mission.AssignmentState = assignmentState;
            mission.CaptainId = null;
            if (!preserveSavedBranch)
                mission.BranchName = null;
            mission.DockId = null;
            mission.LastUpdateUtc = DateTime.UtcNow;
            try
            {
                await WriteAssignmentAsync(mission, MissionStatusEnum.Assigned, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "failed to return mission " + mission.Id + " to Pending after an uncommitted assignment: " + ex.Message);
            }
        }

        /// <summary>
        /// Release a captain only while it still records this mission, so undoing one pass never
        /// frees a captain another mission has since claimed. Every assignment failure path uses this
        /// one release: before the claim commits, the pass does not hold the captain at all.
        /// </summary>
        private async Task ReleaseClaimIfHeldAsync(string captainId, string missionId)
        {
            try
            {
                Captain? current = await _Database.Captains.ReadAsync(captainId, CancellationToken.None).ConfigureAwait(false);
                if (current != null && String.Equals(current.CurrentMissionId, missionId, StringComparison.Ordinal))
                    await _Captains.ReleaseAsync(current, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "failed to release captain " + captainId + " after an uncommitted assignment of mission " + missionId + ": " + ex.Message);
            }
        }

        /// <summary>Reclaim the worktree and delete the record of a dock whose assignment did not commit.</summary>
        private async Task DiscardUncommittedDockAsync(Mission mission, Dock dock)
        {
            try
            {
                await ReclaimAndDeleteUncommittedDockAsync(mission, dock).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "failed to reclaim dock " + dock.Id +
                    " after an uncommitted assignment of mission " + mission.Id + ": " + ex.Message);
            }
        }

        /// <summary>
        /// Find the earlier stage of this mission's own chain whose active dock still has the inherited branch checked
        /// out, when that is why provisioning was refused. The chain is followed through each stage's dependency
        /// within the mission's voyage.
        /// </summary>
        /// <param name="mission">Mission whose dock could not be provisioned.</param>
        /// <param name="cause">The provisioning failure message.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The holding stage, or null when the holder is not an earlier stage of this chain.</returns>
        private async Task<Mission?> FindPredecessorHoldingBranchAsync(Mission mission, string cause, CancellationToken token)
        {
            if (String.IsNullOrEmpty(cause) || !cause.StartsWith("dock_worktree_held:", StringComparison.Ordinal)) return null;
            if (String.IsNullOrEmpty(mission.DependsOnMissionId)) return null;

            HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal) { mission.Id };
            string? nextId = mission.DependsOnMissionId;
            while (!String.IsNullOrEmpty(nextId) && seen.Add(nextId!))
            {
                Mission? stage = await _Database.Missions.ReadAsync(nextId!, token).ConfigureAwait(false);
                if (stage == null || !String.Equals(stage.VoyageId, mission.VoyageId, StringComparison.Ordinal)) return null;
                if (!String.IsNullOrEmpty(stage.DockId))
                {
                    Dock? dock = await _Database.Docks.ReadAsync(stage.DockId!, token).ConfigureAwait(false);
                    if (dock != null && dock.Active && !String.IsNullOrEmpty(dock.WorktreePath)
                        && cause.IndexOf(dock.WorktreePath, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        return stage;
                    }
                }
                nextId = stage.DependsOnMissionId;
            }

            return null;
        }

        /// <summary>
        /// Return a stage to Pending to wait while an earlier stage of its own chain still holds the inherited branch
        /// in its dock. That dock is released when the earlier stage's completion handling finishes, so this is a
        /// wait, not a dock collision: it does not count toward the held-dock retry bound.
        /// </summary>
        private async Task WaitForPredecessorDockAsync(Mission mission, Captain captain, Mission holdingStage, string cause, CancellationToken token)
        {
            bool changed = !String.Equals(mission.AssignmentHoldReason, MissionAssignmentHold.PredecessorDockHeld, StringComparison.Ordinal)
                || !String.Equals(mission.AssignmentHoldEntityId, holdingStage.Id, StringComparison.Ordinal);
            string detail = "earlier stage " + holdingStage.Id + " still has branch " + (mission.BranchName ?? "(unset)")
                + " checked out in its dock; this stage waits until that dock is released";
            mission.CaptainId = null;
            mission.DockId = null;
            mission.Status = MissionStatusEnum.Pending;
            mission.AssignmentState = MissionAssignmentStateEnum.WaitingForDependency;
            mission.AssignmentHoldReason = MissionAssignmentHold.PredecessorDockHeld;
            mission.AssignmentHoldEntityId = holdingStage.Id;
            mission.LastUpdateUtc = DateTime.UtcNow;
            bool written = await WriteAssignmentAsync(mission, MissionStatusEnum.Assigned, token).ConfigureAwait(false);
            if (written && changed)
            {
                await RecordAssignmentHoldEventAsync(mission, MissionAssignmentHold.HeldEventType, MissionAssignmentHold.PredecessorDockHeld,
                    holdingStage.Id, "Mission " + mission.Id + " is held from assignment (" + MissionAssignmentHold.PredecessorDockHeld + "): " + detail,
                    token).ConfigureAwait(false);
            }
            await AppendMissionActivityAsync(mission.Id, "assignment waits (" + MissionAssignmentHold.PredecessorDockHeld + "): " + detail, token).ConfigureAwait(false);
            _Logging.Info(_Header + "mission " + mission.Id + " waits for the dock of earlier stage " + holdingStage.Id + ": " + cause);
            await ReleaseClaimIfHeldAsync(captain.Id, mission.Id).ConfigureAwait(false);
        }

        /// <summary>
        /// Record a dock-provision failure so a status read shows it. The mission returns to Pending as
        /// <see cref="MissionAssignmentStateEnum.LaunchFailing"/> and waits out a backoff that doubles from
        /// 30 seconds to 5 minutes. A run of failures with the same cause reaching the limit fails the mission.
        /// A repeated <c>dock_worktree_held</c> failure is bounded sooner: the second one fails the mission.
        /// </summary>
        private async Task FailDockProvisionAsync(
            Mission mission,
            Captain captain,
            bool preserveSavedBranch,
            string cause,
            CancellationToken token)
        {
            bool heldNow = cause.StartsWith("dock_worktree_held:", StringComparison.Ordinal);
            bool heldBefore = mission.FailureReason != null
                && mission.FailureReason.StartsWith("dock_worktree_held:", StringComparison.Ordinal);
            bool bound = heldNow && heldBefore;
            DockProvisionFailure failure = _DockProvisionBackoff.RecordFailure(mission.Id, cause);

            mission.AssignmentState = MissionAssignmentStateEnum.Failed;
            mission.CaptainId = null;
            if (!preserveSavedBranch) mission.BranchName = null;
            // Keep the dock-authority pointer for a continuation that still carries committed work and will
            // retry. The retained active dock is this mission's continuation authority, and the orphan reaper
            // preserves an active dock while a Pending mission still points at it. Clearing the pointer on a
            // transient, retryable provisioning fault -- a boot-window ssh/fork failure, for one -- lets the
            // reaper reclaim the authority dock before the retry, which then strands the mission on
            // root_continuation_dock_missing. A mission with no committed branch to protect keeps the reset.
            if (!preserveSavedBranch) mission.DockId = null;
            mission.LastUpdateUtc = DateTime.UtcNow;
            mission.FailureReason = heldNow ? cause : (String.IsNullOrEmpty(cause) ? mission.FailureReason : cause);

            if (bound)
            {
                mission.Status = MissionStatusEnum.Failed;
                mission.CompletedUtc = DateTime.UtcNow;
                // A retry-exhausted mission is terminal; release its dock pointer so the dock is reclaimed.
                mission.DockId = null;
                mission.FailureReason = cause + " (retry bound)";
                await MissionStatusWrites.WriteAsync(_Database.Missions, mission, _Logging, token).ConfigureAwait(false);
                _DockProvisionBackoff.Clear(mission.Id);
                _Logging.Warn(_Header + "mission " + mission.Id + " failed: dock worktree held after a retry; " + cause);
            }
            else if (failure.Exhausted)
            {
                mission.Status = MissionStatusEnum.Failed;
                mission.CompletedUtc = DateTime.UtcNow;
                mission.DockId = null;
                mission.FailureReason = DockProvisionBackoff.LaunchFailingCode + ": dock provisioning failed "
                    + failure.IdenticalCauseFailures + " times in a row with the same cause; " + cause;
                await MissionStatusWrites.WriteAsync(_Database.Missions, mission, _Logging, token).ConfigureAwait(false);
                _DockProvisionBackoff.Clear(mission.Id);
                _Logging.Warn(_Header + "mission " + mission.Id + " failed: " + mission.FailureReason);
            }
            else
            {
                mission.Status = MissionStatusEnum.Pending;
                mission.AssignmentState = MissionAssignmentStateEnum.LaunchFailing;
                await WriteAssignmentAsync(mission, MissionStatusEnum.Assigned, token).ConfigureAwait(false);
                _Logging.Warn(_Header + "mission " + mission.Id + " assignment state -> " + mission.AssignmentState
                    + " (" + DockProvisionBackoff.LaunchFailingCode + (heldNow ? ", dock_worktree_held" : String.Empty)
                    + "): failure " + failure.ConsecutiveFailures + ", next attempt in " + (int)failure.Delay.TotalSeconds
                    + " s at " + failure.RetryAtUtc.ToString("o"));
            }

            await ReleaseClaimIfHeldAsync(captain.Id, mission.Id).ConfigureAwait(false);
        }

        /// <summary>
        /// Prove that a checkout provisioned from an explicit start ref contains the resolved
        /// commit before the captain starts. Rescue missions fail closed when the proof is unknown.
        /// </summary>
        private async Task<bool> VerifyStartFromRefBaseAsync(
            Mission mission,
            Dock dock,
            Captain captain,
            string? resolvedStartCommit,
            CancellationToken token)
        {
            bool exactReplay = !String.IsNullOrEmpty(mission.ResearchReplayId) || mission.GeneratedArtifactReview != null;
            if (String.IsNullOrWhiteSpace(resolvedStartCommit) && !exactReplay) return true;

            bool? containsStartCommit = null;
            if (_Git != null && !String.IsNullOrWhiteSpace(dock.WorktreePath))
            {
                try
                {
                    containsStartCommit = exactReplay
                        ? !String.IsNullOrWhiteSpace(resolvedStartCommit) && String.Equals(
                            await _Git.GetHeadCommitHashAsync(dock.WorktreePath!, token).ConfigureAwait(false),
                            resolvedStartCommit, StringComparison.OrdinalIgnoreCase)
                        : await _Git.TryIsAncestorAsync(dock.WorktreePath!, resolvedStartCommit!, "HEAD", token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _Logging.Warn(_Header + "start-ref ancestry probe failed for mission " + mission.Id + ": " + ex.Message);
                }
            }

            bool isRescue = RescueMissionMarker.IsAutoRescue(mission);
            if (containsStartCommit == true || (containsStartCommit == null && !isRescue && !exactReplay)) return true;

            string reason = mission.GeneratedArtifactReview != null
                ? "generated_candidate_checkout_mismatch: the Judge checkout must equal the exact regenerated candidate commit."
                : exactReplay
                ? "research_replay_source_mismatch: the replay checkout must equal its exact immutable source commit."
                : containsStartCommit == false
                ? "start_from_ref_base_missing: the provisioned checkout does not contain resolved start commit " + resolvedStartCommit + "."
                : "start_from_ref_unverified: Armada could not prove that the rescue checkout contains resolved start commit " + resolvedStartCommit + ".";
            mission.AssignmentState = MissionAssignmentStateEnum.Failed;
            mission.Status = MissionStatusEnum.Failed;
            mission.CompletedUtc = DateTime.UtcNow;
            mission.FailureReason = reason;
            mission.CaptainId = null;
            mission.DockId = null;
            mission.ProcessId = null;
            mission.LastUpdateUtc = DateTime.UtcNow;
            await MissionStatusWrites.WriteAsync(_Database.Missions, mission, _Logging, token).ConfigureAwait(false);
            await AppendMissionActivityAsync(mission.Id, "validation failed: " + reason, token).ConfigureAwait(false);
            try
            {
                await _Docks.ReclaimAsync(dock.Id, token: token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not reclaim dock " + dock.Id + " after start-ref verification failed: " + ex.Message);
            }
            await ClearHarborProvisionAttemptAfterConfirmedReclaimAsync(mission, dock, token).ConfigureAwait(false);
            await ReleaseClaimIfHeldAsync(captain.Id, mission.Id).ConfigureAwait(false);
            return false;
        }

        /// <summary>
        /// Confirm a downstream pipeline stage's checkout contains its predecessor's commit.
        /// </summary>
        /// <remarks>
        /// A verdict of BaseMissing fails the mission LOUDLY rather than letting the captain start.
        /// The alternative is what used to happen: the stage runs, fails on problems that were
        /// already fixed upstream, and the diagnosis begins at the stage's own diff - which is
        /// correct - while the real fault is the checkout it was handed.
        /// </remarks>
        /// <returns>True when the stage may proceed.</returns>
        private async Task<bool> VerifyStageBaseAsync(
            Mission mission,
            Dock dock,
            Captain captain,
            string? upstreamCommitHash,
            bool dependencyIsCrossVessel,
            bool stageContinuesUpstreamBranch,
            CancellationToken token)
        {
            bool? containsUpstream = null;

            bool applicable = !String.IsNullOrEmpty(mission.DependsOnMissionId)
                && !dependencyIsCrossVessel
                && stageContinuesUpstreamBranch
                && !String.IsNullOrWhiteSpace(upstreamCommitHash);

            if (applicable && _Git != null && !String.IsNullOrWhiteSpace(dock.WorktreePath))
            {
                try
                {
                    containsUpstream = await _Git.TryIsAncestorAsync(
                        dock.WorktreePath!, upstreamCommitHash!, "HEAD", token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    // Leave the verdict Unverifiable rather than guessing. A failed ancestry probe
                    // is not evidence that the base is wrong.
                    _Logging.Warn(_Header + "stage-base ancestry probe failed for mission " + mission.Id + ": " + ex.Message);
                }
            }

            StageBaseVerdictEnum verdict = StageBaseVerifier.Evaluate(
                mission.DependsOnMissionId,
                upstreamCommitHash,
                dependencyIsCrossVessel,
                containsUpstream,
                stageContinuesUpstreamBranch);

            if (verdict == StageBaseVerdictEnum.BaseMissing)
            {
                string reason = StageBaseVerifier.BuildBaseMissingReason(
                    mission.DependsOnMissionId, upstreamCommitHash, mission.BranchName);

                _Logging.Warn(_Header + "mission " + mission.Id + " " + reason);

                mission.AssignmentState = MissionAssignmentStateEnum.Failed;
                mission.Status = MissionStatusEnum.Failed;
                mission.CompletedUtc = DateTime.UtcNow;
                mission.FailureReason = reason;
                mission.LastUpdateUtc = DateTime.UtcNow;
                await MissionStatusWrites.WriteAsync(_Database.Missions, mission, _Logging, token).ConfigureAwait(false);
                await AppendMissionActivityAsync(mission.Id, "validation failed: " + reason, token).ConfigureAwait(false);

                await ReleaseClaimIfHeldAsync(captain.Id, mission.Id).ConfigureAwait(false);
                return false;
            }

            if (verdict == StageBaseVerdictEnum.Unverifiable && applicable)
            {
                // Say so. A base that could not be proved must not read as one that was.
                _Logging.Warn(_Header + "mission " + mission.Id + " stage base UNVERIFIED against upstream commit "
                    + upstreamCommitHash + "; proceeding without proof");
            }

            return true;
        }

        /// <summary>
        /// Render a change set for a failure record, bounded so a wide diff cannot flood the field.
        /// </summary>
        /// <param name="changedPaths">Paths the mission changed.</param>
        /// <returns>Readable description of the change set.</returns>
        private static string DescribeChangedPaths(IReadOnlyList<string> changedPaths)
        {
            if (changedPaths == null || changedPaths.Count == 0) return "(no files changed).";

            const int maxListed = 10;
            int listed = Math.Min(maxListed, changedPaths.Count);
            string joined = String.Join(", ", changedPaths.Take(listed));
            if (changedPaths.Count > listed)
                joined += ", and " + (changedPaths.Count - listed) + " more";

            return changedPaths.Count + " file(s): " + joined + ".";
        }

        /// <summary>
        /// The line a Worker or TestEngineer writes to claim it finished its mission.
        /// </summary>
        internal const string CompletionMarker = "[ARMADA:RESULT] COMPLETE";

        /// <summary>
        /// The line a Judge writes instead. A Judge delivers a verdict rather than a commit,
        /// so its verdict IS its completion claim.
        /// </summary>
        internal const string VerdictMarker = "[ARMADA:VERDICT]";

        /// <summary>
        /// Report whether captain output claims the mission finished, by whichever marker the
        /// persona uses. The marker counts only at the start of a line (<see cref="ProgressParser"/>);
        /// prose that mentions it mid-line is not a claim. Its ABSENCE is the signal, and it is the only one the platform has:
        /// a captain whose provider stream dies mid-run leaves no other trace, because the
        /// runtime wrapper still exits 0.
        /// </summary>
        /// <remarks>
        /// Every persona that claims completion must be represented here. A persona whose
        /// marker is missing from this check reads as a captain that never finished, and its
        /// missions fail as no-ops however well they ran. Architect is exempt one level up:
        /// it claims completion with [ARMADA:MISSION] blocks that the handoff parses itself.
        /// </remarks>
        internal static bool HasCompletionMarker(string? agentOutput)
        {
            return ProgressParser.HasTerminalMarker(agentOutput);
        }

        /// <summary>
        /// Detect a captain false-complete event with the legacy diff-count signal.
        /// </summary>
        internal static bool DetectNoOpCompletion(Mission mission, TimeSpan runtime, int diffLineCount, int agentOutputLength, bool hasAgentOutput)
        {
            // No dock metadata reaches this overload, so an empty branch diff is unknown, not proven.
            return DetectNoOpCompletion(
                mission,
                runtime,
                diffLineCount,
                agentOutputLength,
                hasAgentOutput,
                diffLineCount > 0,
                HasCompletionMarker(mission?.AgentOutput),
                diffLineCount > 0);
        }

        /// <summary>
        /// Detect a false completion using changes made during this dock assignment.
        /// The full branch diff can contain work from an earlier rescue or pipeline stage,
        /// so it must not be used as proof that the current captain produced work.
        /// </summary>
        internal static bool DetectNoOpCompletion(
            Mission mission,
            TimeSpan runtime,
            int diffLineCount,
            int agentOutputLength,
            bool hasAgentOutput,
            bool hasChangesSinceDockStart)
        {
            return DetectNoOpCompletion(
                mission,
                runtime,
                diffLineCount,
                agentOutputLength,
                hasAgentOutput,
                hasChangesSinceDockStart,
                HasCompletionMarker(mission?.AgentOutput));
        }

        /// <summary>
        /// Detect a false completion using changes made during this dock assignment and
        /// whether the captain claimed completion at all.
        /// </summary>
        /// <remarks>
        /// Runtime alone cannot discriminate. A captain can work for minutes, read the whole
        /// repository, and still deliver nothing when its provider stream dies mid-run -- the
        /// runtime wrapper exits 0 either way, so a long run is not evidence of a result.
        /// </remarks>
        internal static bool DetectNoOpCompletion(
            Mission mission,
            TimeSpan runtime,
            int diffLineCount,
            int agentOutputLength,
            bool hasAgentOutput,
            bool hasChangesSinceDockStart,
            bool hasCompletionMarker)
        {
            return DetectNoOpCompletion(
                mission,
                runtime,
                diffLineCount,
                agentOutputLength,
                hasAgentOutput,
                hasChangesSinceDockStart,
                hasCompletionMarker,
                true);
        }

        /// <summary>
        /// Detect a false completion, stating whether the change read since dock start is known.
        /// </summary>
        /// <param name="mission">Mission under completion.</param>
        /// <param name="runtime">Captain runtime.</param>
        /// <param name="diffLineCount">Captured branch diff line count, kept for diagnostics.</param>
        /// <param name="agentOutputLength">Captured AgentOutput length.</param>
        /// <param name="hasAgentOutput">Whether a real captain wrote output.</param>
        /// <param name="hasChangesSinceDockStart">Whether files changed since the dock was provisioned.</param>
        /// <param name="hasCompletionMarker">Whether the captain claimed completion.</param>
        /// <param name="dockChangesKnown">False when the dock start commit could not be read and no change was seen, so an empty result is unknown rather than proven.</param>
        /// <returns>True when the completion is a no-op.</returns>
        internal static bool DetectNoOpCompletion(
            Mission mission,
            TimeSpan runtime,
            int diffLineCount,
            int agentOutputLength,
            bool hasAgentOutput,
            bool hasChangesSinceDockStart,
            bool hasCompletionMarker,
            bool dockChangesKnown)
        {
            return DetectNoOpCompletion(
                mission,
                runtime,
                diffLineCount,
                agentOutputLength,
                hasAgentOutput,
                hasChangesSinceDockStart,
                hasCompletionMarker,
                dockChangesKnown,
                false);
        }

        /// <summary>
        /// Detect a false completion, stating whether the branch already held the deliverable when this stage
        /// started: an earlier Worker stage of the same chain produced it (<see cref="FindUpstreamProducingStageAsync"/>),
        /// or the dock started from a ref that holds commits the landing target lacks
        /// (<see cref="DescribeStartRefAheadOfTargetAsync"/>).
        /// </summary>
        /// <param name="mission">Mission under completion.</param>
        /// <param name="runtime">Captain runtime.</param>
        /// <param name="diffLineCount">Captured branch diff line count, kept for diagnostics.</param>
        /// <param name="agentOutputLength">Captured AgentOutput length.</param>
        /// <param name="hasAgentOutput">Whether a real captain wrote output.</param>
        /// <param name="hasChangesSinceDockStart">Whether files changed since the dock was provisioned.</param>
        /// <param name="hasCompletionMarker">Whether the captain claimed completion.</param>
        /// <param name="dockChangesKnown">False when the dock start commit could not be read and no change was seen.</param>
        /// <param name="branchAlreadyHoldsWork">True when an earlier Worker stage of this mission's chain, on the same branch, produced verified work, or when the dock start commit holds commits the vessel's landing target branch does not have.</param>
        /// <returns>True when the completion is a no-op.</returns>
        internal static bool DetectNoOpCompletion(
            Mission mission,
            TimeSpan runtime,
            int diffLineCount,
            int agentOutputLength,
            bool hasAgentOutput,
            bool hasChangesSinceDockStart,
            bool hasCompletionMarker,
            bool dockChangesKnown,
            bool branchAlreadyHoldsWork)
        {
            if (mission == null) return false;

            // A persona whose deliverable is not a repository commit is always exempt: the
            // Architect produces a downstream mission plan and the Recorder writes native memory,
            // so each legitimately ends with an empty diff whatever the voyage mission mode.
            if (PersonaCatalog.IsNoOpCompletionExempt(mission.Persona)) return false;

            // A real captain writes a result line and an AgentOutput body. A unit-test
            // stub does not set AgentOutput at all. The presence of an AgentOutput is
            // the signal that a real captain ran (even briefly). Without that signal we
            // cannot distinguish a stub from a false-complete.
            if (!hasAgentOutput) return false;

            // The branch may contain changes from an earlier rescue or pipeline stage.
            // Only changes made since this dock was provisioned prove that this captain
            // did work. Keep diffLineCount in the signature for diagnostics and callers
            // that do not have dock metadata, but do not treat a stale branch diff as proof.
            // This is the one condition that exonerates a captain outright.
            if (hasChangesSinceDockStart) return false;

            if (mission.IsReadOnlyMode)
            {
                // Read-only (Audit/Research) missions deliver a report, never a diff, so the
                // empty-diff check cannot discriminate for them -- the report IS the
                // AgentOutput. A false-complete can restate a long brief and exceed a
                // small acknowledgment threshold, so require a substantive report before
                // accepting the mission. Real multi-item audit reports should be larger.
                // Do not exempt a long run: minutes spent reading and no report delivered
                // is the exact shape of a stream that died before the report was written.
                const int readOnlyMinReportChars = 1000;
                return agentOutputLength < readOnlyMinReportChars;
            }

            // An Implementation mission must produce a commit, and this one produced none.
            // A captain that never wrote its completion marker never claimed to have
            // finished, so no reading of the run makes the empty diff the intended outcome.
            // Neither runtime nor output length can discriminate here, because a stream that
            // dies mid-run leaves a long runtime and a long truncated narration behind.
            if (!hasCompletionMarker) return true;

            // A no-op is judged against the stage's OWN work. When the branch already held the deliverable as
            // this stage started, an unchanged branch is its correct result, and failing it would cancel the Judge
            // that reviews that work. The work came either from an earlier Worker stage of the same chain (a
            // revising Worker whose reviews left nothing to fix) or from the start ref itself (an objective that
            // starts from commits not yet on the landing target). A Worker that starts at or behind the target
            // with no producing predecessor has nothing on its branch to deliver, so it keeps the rule below.
            if (branchAlreadyHoldsWork) return false;

            // A persona that must commit and changed nothing since its dock was provisioned
            // delivered nothing, whatever it claimed. Neither runtime nor narration length can
            // stand in for the diff. An unreadable dock start leaves the empty result unknown,
            // so only the short-run rule below may decide then.
            if (dockChangesKnown && PersonaMustProduceChanges(mission.Persona)) return true;

            // The captain claims it finished with nothing committed. That flavor of
            // false-complete ends within seconds and writes only an acknowledgment.
            const int noOpMaxSeconds = 60;
            if (runtime.TotalSeconds >= noOpMaxSeconds) return false;

            const int implementationMaxNoOpChars = 200;
            return agentOutputLength < implementationMaxNoOpChars;
        }

        internal static string BuildNoOpCompletionFailureReason(Mission mission, TimeSpan runtime, int agentOutputLength)
        {
            string modeLabel = mission == null ? "mission" : mission.Mode.ToString() + " mission";
            bool hasMarker = HasCompletionMarker(mission?.AgentOutput);
            bool malformedMarker = !hasMarker && ProgressParser.HasMalformedTerminalMarker(mission?.AgentOutput);
            string signal = hasMarker
                ? "exited with a completion marker"
                : malformedMarker ? "exited 0 with a malformed terminal marker"
                : "exited 0 with no valid terminal marker (" + CompletionMarker + " or " + VerdictMarker + ")";
            string cause = hasMarker
                ? "The captain claimed completion without producing work."
                : malformedMarker ? "The output holds a terminal word followed by text on the same line. Put the summary before a standalone terminal marker."
                : "No valid terminal marker was recorded. The output alone does not establish why the run ended.";
            return "no_op_completion_detected: captain " + signal + " after "
                + Math.Round(runtime.TotalSeconds, 1)
                + "s with an empty diff and "
                + agentOutputLength
                + " chars of AgentOutput on a " + modeLabel + ". " + cause
                + " The mission is re-queued rather than marked WorkProduced so the rescue path can retry with a different captain.";
        }

        /// <summary>
        /// Core completion logic, called under in-flight deduplication guard.
        /// </summary>
        private async Task HandleCompletionCoreAsync(Captain captain, string missionId, CancellationToken token,
            bool resumeAutomaticCompletion = false)
        {
            try
            {
                await HandleCompletionWithPermissionWritesAsync(captain, missionId, token, resumeAutomaticCompletion).ConfigureAwait(false);
            }
            catch (CompletionWriteAbandonedException)
            {
                _Logging.Info(_Header + "completion stopped after its owned snapshot changed; an earlier completion write may already have committed: " + missionId);
            }
        }

        private async Task HandleCompletionWithPermissionWritesAsync(Captain captain, string missionId, CancellationToken token,
            bool resumeAutomaticCompletion = false)
        {
            Mission? mission = null;
            if (!String.IsNullOrEmpty(captain.TenantId))
            {
                mission = await _Database.Missions.ReadAsync(captain.TenantId, missionId, token).ConfigureAwait(false);
            }
            if (mission == null)
            {
                mission = await _Database.Missions.ReadAsync(missionId, token).ConfigureAwait(false);
            }
            if (mission == null) return;
            CompletionWriteState? completionWrites = mission.AutomaticWorkPermission != null || mission.AutomaticWorkPermissionInvalid
                ? new CompletionWriteState(_Database, await _Database.Missions.ReadAsync(mission.Id, token).ConfigureAwait(false)) : null;
            if (completionWrites != null && !completionWrites.MatchesInitial(mission)) return;


            // A late health or exit callback cannot convert a failed runtime hold into produced work.
            if (MissionAutomaticWorkPermissionPolicy.IsUnexpectedExitHeld(mission)) return;

            bool continuingAutomaticWork = resumeAutomaticCompletion && mission.Status == MissionStatusEnum.WorkProduced
                && mission.AutomaticWorkPermission != null && !mission.AutomaticWorkPermissionInvalid
                && !mission.HeldForOperatorReview && !mission.ProcessId.HasValue && mission.StartedUtc.HasValue
                && !String.IsNullOrWhiteSpace(mission.CommitHash);
            if (resumeAutomaticCompletion && !continuingAutomaticWork) return;
            bool reuseAutomaticVerification = continuingAutomaticWork
                && await HasCurrentAutomaticVerificationAsync(mission, token).ConfigureAwait(false);

            // The captain's work is finished, so a suite lease it still holds is released before the
            // definition-of-done gate queues for the same vessel slot.
            CaptainSuiteLeaseRegistry.ReleaseForMission(mission.Id);

            // Idempotency guard: if the mission has already been processed (e.g. by a concurrent
            // health check or process exit handler), skip to avoid double-processing.
            if ((mission.Status == MissionStatusEnum.WorkProduced && !continuingAutomaticWork) ||
                mission.Status == MissionStatusEnum.Complete ||
                mission.Status == MissionStatusEnum.Failed ||
                mission.Status == MissionStatusEnum.Cancelled ||
                mission.Status == MissionStatusEnum.LandingFailed ||
                mission.Status == MissionStatusEnum.PullRequestOpen)
            {
                _Logging.Debug(_Header + "mission " + missionId + " already in post-work state " + mission.Status + " -- skipping completion handler");

                // Mission state and the durable audit item cannot share one transaction on every
                // provider. Replay the idempotent outbox write before returning so a transient
                // follow-up storage fault on the first completion attempt cannot lose the item.
                await ReplayJudgeFollowUpCaptureAsync(mission, token).ConfigureAwait(false);

                // A caller may have persisted terminal Failed/Cancelled state BEFORE invoking the
                // completion handler (e.g. a process-exit failure path), so the earlier reap block
                // below never runs for it. Reap here as well -- the helper no-ops for any non-terminal
                // or non-Failed/Cancelled status (WorkProduced, Complete, LandingFailed, PullRequestOpen).
                await ReapTerminalMissionBranchAsync(mission, token).ConfigureAwait(false);
                return;
            }

            // Mark mission as work produced (agent finished, landing not yet attempted)
            mission.Status = MissionStatusEnum.WorkProduced;
            mission.ProcessId = null;

            // A retried mission still carries the reason its earlier attempt failed. The requeue
            // paths keep that text on purpose so a Pending mission shows why it is being retried,
            // but once an attempt succeeds the text describes a superseded attempt and nothing
            // about the current state. Left in place it reads as a failure that did not happen:
            // a mission can sit in WorkProduced with a real commit and a stale provider error,
            // and any reader that checks FailureReason before Status concludes the mission failed.
            // The DoD gate below sets a fresh reason if it rejects this work.
            mission.FailureReason = null;

            // An operator-review hold belongs to the attempt whose Judge PASS was held. A new completion
            // is judged afresh, and the Judge block below sets the hold again if this PASS is held too.
            ClearOperatorReviewHold(mission);
            mission.LastUpdateUtc = DateTime.UtcNow;
            if (completionWrites == null) await MissionStatusWrites.WriteAsync(_Database.Missions, mission, _Logging, token).ConfigureAwait(false);
            else if (!await completionWrites.SaveAsync(mission, token).ConfigureAwait(false)) return;
            if (mission.Status != MissionStatusEnum.WorkProduced)
            {
                _Logging.Info(_Header + "completion stopped for mission " + mission.Id + ": stored status is " + mission.Status);
                return;
            }
            _Logging.Info(_Header + "mission " + mission.Id + " work produced by captain " + captain.Id);

            // Get dock for diff capture (prefer mission-level DockId, fall back to captain-level)
            Dock? dock = null;
            string? dockId = mission.DockId ?? captain.CurrentDockId;
            if (!String.IsNullOrEmpty(dockId))
            {
                dock = !String.IsNullOrEmpty(mission.TenantId)
                    ? await _Database.Docks.ReadAsync(mission.TenantId, dockId, token).ConfigureAwait(false)
                    : await _Database.Docks.ReadAsync(dockId, token).ConfigureAwait(false);
            }

            if (dock != null && String.IsNullOrEmpty(mission.BranchName) && !String.IsNullOrEmpty(dock.BranchName))
            {
                mission.BranchName = dock.BranchName;
                mission.LastUpdateUtc = DateTime.UtcNow;
                if (completionWrites == null) await _Database.Missions.UpdateAsync(mission, token).ConfigureAwait(false);
                else if (!await completionWrites.SaveAsync(mission, token).ConfigureAwait(false)) return;
                _Logging.Info(_Header + "backfilled branch " + dock.BranchName + " onto mission " + mission.Id +
                    " from dock " + dock.Id + " before pipeline handoff");
            }

            if (completionWrites != null)
            {
                if (OnPrepareCompletionDiff != null && dock != null)
                {
                    await OnPrepareCompletionDiff(mission, dock).ConfigureAwait(false);
                    if (!await completionWrites.SaveAsync(mission, token, allowCapturedSourceAdvance: true).ConfigureAwait(false)) return;
                }
                else if (OnCaptureDiff != null && dock != null)
                {
                    _Logging.Warn(_Header + "opted-in completion has no prepare-only capture owner; captured source was not saved");
                    return;
                }
            }
            else
            {
            // Capture diff BEFORE pipeline handoff so the next stage gets the actual diff
            if (dock != null && OnCaptureDiff != null)
            {
                try
                {
                    await OnCaptureDiff.Invoke(mission, dock).ConfigureAwait(false);
                    // Re-read mission to get the persisted DiffSnapshot
                    Mission? refreshed = await _Database.Missions.ReadAsync(mission.Id, token).ConfigureAwait(false);
                    if (refreshed != null && !String.IsNullOrEmpty(refreshed.DiffSnapshot))
                    {
                        mission.DiffSnapshot = refreshed.DiffSnapshot;
                    }
                }
                catch (Exception ex)
                {
                    _Logging.Warn(_Header + "error capturing diff for mission " + mission.Id + ": " + ex.Message);
                }
            }
            }

            // Capture accumulated agent stdout output before pipeline handoff.
            // MUST run before no-op completion detection, because that check
            // reads mission.AgentOutput which is populated from the runtime
            // output buffer. Without this ordering, AgentOutput is null and
            // DetectNoOpCompletion cannot distinguish a false-complete from a
            // legitimate short mission.
            // A valid typed submission of this attempt comes first while captured printed output stays preserved as a
            // quoted block below it, so stage parsers read the authoritative submission and marker text stays fallback.
            StageSubmission? preferredSubmission = await ReadPreferredSubmissionAsync(mission, token).ConfigureAwait(false);
            if (OnGetMissionOutput != null || preferredSubmission != null)
            {
                string? agentOutput = OnGetMissionOutput != null ? OnGetMissionOutput(mission.Id) : mission.AgentOutput;
                agentOutput = StageSubmissionService.CombineOutput(agentOutput, preferredSubmission);
                if (!String.IsNullOrEmpty(agentOutput))
                {
                    mission.AgentOutput = RuntimeLogFormatter.RedactSecrets(agentOutput);
                    if (completionWrites == null) await _Database.Missions.UpdateAsync(mission, token).ConfigureAwait(false);
                    else if (!await completionWrites.SaveAsync(mission, token).ConfigureAwait(false)) return;
                }
            }

            // Permission precedes failure/refusal policy too: those paths can launch another captain
            // or cancel pending stages even when no verification command has started yet.
            if (!reuseAutomaticVerification && (mission.AutomaticWorkPermission != null || mission.AutomaticWorkPermissionInvalid))
            {
                Mission? permitted = await TryGetAutomaticVerificationPermissionAsync(mission, captain, token).ConfigureAwait(false);
                if (permitted == null) return;
                mission = permitted;
            }

            bool failedForScopeViolation = false;
            if (dock != null)
            {
                failedForScopeViolation = await TryFailMissionForScopeViolationAsync(mission, dock, token, completionWrites).ConfigureAwait(false);
                if (failedForScopeViolation)
                    await ClearHarborProvisionAttemptAfterConfirmedReclaimAsync(mission, dock, token).ConfigureAwait(false);
            }

            // A stage whose final outcome is [ARMADA:RESULT] BLOCKED did not finish: its captain asks a
            // question only the owner can answer. Every persona and mode reads it through the one rule
            // (CaptainBlockedResult), before any gate that would read the stage as done, refused, or a
            // no-op. The mission fails with the question in its FailureReason, so it never completes,
            // hands off, or lands, the voyage cannot complete as a success, and recovery holds the rescue
            // because a re-run without the answer asks the same question. The owner sees the question on
            // an incident.
            bool failedForBlockedResult = false;
            if (!failedForScopeViolation && CaptainBlockedResult.TryRead(mission.AgentOutput, out string blockedQuestion))
            {
                failedForBlockedResult = true;
                mission.Status = MissionStatusEnum.Failed;
                mission.CompletedUtc = DateTime.UtcNow;
                mission.LastUpdateUtc = DateTime.UtcNow;
                mission.FailureReason = CaptainBlockedResult.BuildFailureReason(mission.Persona, blockedQuestion);
                if (completionWrites == null) await MissionStatusWrites.WriteAsync(_Database.Missions, mission, _Logging, token).ConfigureAwait(false);
                else if (!await completionWrites.SaveAsync(mission, token).ConfigureAwait(false)) return;
                await AppendMissionActivityAsync(mission.Id, "captain blocked: stage ended with [ARMADA:RESULT] BLOCKED; held for operator triage", token).ConfigureAwait(false);
                _Logging.Warn(_Header + "mission " + mission.Id + " (" + (mission.Persona ?? "Worker") + ", " + mission.Mode
                    + ") ended with [ARMADA:RESULT] BLOCKED; failed as captain_blocked with no handoff and no rescue");
                await RaiseBlockedQuestionAsync(mission, blockedQuestion, token).ConfigureAwait(false);
            }

            // Current-stage work must be complete before review. A criterion that explicitly awaits
            // the configured downstream Judge remains that Judge's obligation, not a reason to cancel it.
            bool failedForIncompleteReport = false;
            string? incompleteStatement = null;
            if (!failedForScopeViolation && !failedForBlockedResult && mission.IsReadOnlyMode
                && String.Equals(mission.Persona ?? "Worker", "Worker", StringComparison.Ordinal))
                incompleteStatement = await ReadIncompleteReportStatementAsync(mission, token).ConfigureAwait(false);
            string? truncationReason = null;
            if (incompleteStatement == null && !failedForScopeViolation && !failedForBlockedResult && mission.IsReadOnlyMode
                && String.Equals(mission.Persona ?? "Worker", "Worker", StringComparison.Ordinal)
                && ReportIncompleteResult.TryReadTruncation(mission.AgentOutput, out string truncation))
                truncationReason = truncation;
            if (incompleteStatement != null || truncationReason != null)
            {
                failedForIncompleteReport = true;
                mission.Status = MissionStatusEnum.Failed;
                mission.CompletedUtc = DateTime.UtcNow;
                mission.LastUpdateUtc = DateTime.UtcNow;
                mission.FailureReason = incompleteStatement != null
                    ? ReportIncompleteResult.BuildFailureReason(mission.Persona, incompleteStatement)
                    : ReportIncompleteResult.BuildTruncatedFailureReason(mission.Persona, truncationReason!, mission.AgentOutput);
                if (completionWrites == null) await MissionStatusWrites.WriteAsync(_Database.Missions, mission, _Logging, token).ConfigureAwait(false);
                else if (!await completionWrites.SaveAsync(mission, token).ConfigureAwait(false)) return;
                await AppendMissionActivityAsync(mission.Id, incompleteStatement != null
                    ? "report incomplete: the report states its acceptance criteria are not met; reviewer stages not run"
                    : "report incomplete: the report output is truncated (" + truncationReason + "); reviewer stages not run", token).ConfigureAwait(false);
                _Logging.Warn(_Header + "mission " + mission.Id + " (" + (mission.Persona ?? "Worker") + ", " + mission.Mode
                    + (incompleteStatement != null
                        ? ") ended COMPLETE with a report that states its acceptance criteria are not met; failed as report_incomplete with no handoff"
                        : ") ended with a truncated report (" + truncationReason + "); failed as report_incomplete with no handoff"));
            }

            // Every gate below reads a stage that finished; a blocked stage and an unfinished report did not.
            bool failedBeforeGates = failedForBlockedResult || failedForIncompleteReport;

            // Detect "false complete": a captain that ends its run within seconds with an
            // empty diff and a tiny AgentOutput, with or without the [ARMADA:RESULT] COMPLETE
            // marker, and did no real work. The captain-side fix is not always available
            // (provider-side behavior), so the platform has to catch it. A no-op completion
            // that reaches WorkProduced corrupts the downstream pipeline with empty progress
            // and breaks rescue judgment.
            // A captain that refused its mission is classified before any validation gate, because a
            // refusal usually also looks like a no-op (short run, no diff) and would otherwise be
            // recorded as a false complete with its reason lost. When the brief carried an owner policy,
            // the continuation service records the refusal and either requeues the mission once for an
            // approved alternate runtime or fails it with the reason.
            bool failedForPolicyRefusal = false;
            if (!failedForScopeViolation && !failedBeforeGates)
            {
                CaptainRefusal refusal = CaptainRefusalClassifier.Classify(mission.AgentOutput);
                refusal = await RefineRefusalAsync(mission, refusal, token).ConfigureAwait(false);
                if (refusal.IsRefusal)
                {
                    Vessel? refusalVessel = null;
                    if (!String.IsNullOrEmpty(mission.VesselId))
                    {
                        refusalVessel = !String.IsNullOrEmpty(mission.TenantId)
                            ? await _Database.Vessels.ReadAsync(mission.TenantId, mission.VesselId, token).ConfigureAwait(false)
                            : await _Database.Vessels.ReadAsync(mission.VesselId, token).ConfigureAwait(false);
                    }
                    bool policyPresent = refusalVessel != null
                        && await ResolveAuthorizationPolicyAsync(refusalVessel, token).ConfigureAwait(false) != null;

                    PolicyRefusalContinuationDecision refusalDecision = await new PolicyRefusalContinuationService(_Database, _Settings, _Logging)
                        .HandleAsync(mission, captain, refusal, policyPresent, token,
                            completionWrites == null ? null : completionWrites.SaveOrAbandonAsync).ConfigureAwait(false);
                    await AppendMissionActivityAsync(mission.Id, "captain refusal (" + refusal.Kind + "): " + refusalDecision.Outcome +
                        " -- " + refusalDecision.Reason, token).ConfigureAwait(false);

                    if (refusalDecision.Outcome == PolicyRefusalContinuationOutcomeEnum.Continue)
                    {
                        if (dock != null)
                        {
                            try
                            {
                                await _Docks.ReclaimAsync(dock.Id, token: token).ConfigureAwait(false);
                            }
                            catch (Exception reclaimEx)
                            {
                                _Logging.Warn(_Header + "error reclaiming dock " + dock.Id +
                                    " for refusal continuation of mission " + mission.Id + ": " + reclaimEx.Message);
                            }
                            await ClearHarborProvisionAttemptAfterConfirmedReclaimAsync(mission, dock, token).ConfigureAwait(false);
                        }

                        Captain? refusingCaptain = await _Database.Captains.ReadAsync(captain.Id, token).ConfigureAwait(false);
                        if (refusingCaptain != null && refusingCaptain.CurrentMissionId == mission.Id)
                        {
                            await _Captains.ReleaseAsync(refusingCaptain, token).ConfigureAwait(false);
                        }
                        return;
                    }

                    failedForPolicyRefusal = refusalDecision.Outcome == PolicyRefusalContinuationOutcomeEnum.Stop;
                }
            }

            bool failedForNoOpCompletion = false;
            bool? dockProducedChanges = null;
            if (!failedForScopeViolation && !failedBeforeGates && !failedForPolicyRefusal && mission.StartedUtc.HasValue)
            {
                TimeSpan runtime = (mission.CompletedUtc ?? DateTime.UtcNow) - mission.StartedUtc.Value;
                int diffLineCount = String.IsNullOrEmpty(mission.DiffSnapshot)
                    ? 0
                    : mission.DiffSnapshot.Split('\n').Length;
                int agentOutputLength = mission.AgentOutput?.Length ?? 0;
                bool hasAgentOutput = !String.IsNullOrEmpty(mission.AgentOutput);
                bool? changesSinceDockStart = await HasChangesSinceDockStartAsync(dock, diffLineCount, token).ConfigureAwait(false);
                bool hasChangesSinceDockStart = changesSinceDockStart == true;
                dockProducedChanges = hasChangesSinceDockStart;
                bool hasCompletionMarker = HasCompletionMarker(mission.AgentOutput);
                Mission? upstreamProducer = null;
                string? startRefAhead = null;
                if (!hasChangesSinceDockStart && hasCompletionMarker && !mission.IsReadOnlyMode && PersonaMustProduceChanges(mission.Persona))
                {
                    upstreamProducer = await FindUpstreamProducingStageAsync(mission, token).ConfigureAwait(false);
                    if (upstreamProducer == null) startRefAhead = await DescribeStartRefAheadOfTargetAsync(mission, dock, token).ConfigureAwait(false);
                }
                bool branchAlreadyHoldsWork = upstreamProducer != null || startRefAhead != null;
                if (DetectNoOpCompletion(mission, runtime, diffLineCount, agentOutputLength, hasAgentOutput, hasChangesSinceDockStart, hasCompletionMarker, changesSinceDockStart.HasValue, branchAlreadyHoldsWork))
                {
                    failedForNoOpCompletion = true;
                    mission.Status = MissionStatusEnum.Failed;
                    mission.CompletedUtc = DateTime.UtcNow;
                    mission.LastUpdateUtc = DateTime.UtcNow;
                    mission.FailureReason = BuildNoOpCompletionFailureReason(mission, runtime, agentOutputLength);
                    if (completionWrites == null) await MissionStatusWrites.WriteAsync(_Database.Missions, mission, _Logging, token).ConfigureAwait(false);
                    else if (!await completionWrites.SaveAsync(mission, token).ConfigureAwait(false)) return;
                    await AppendMissionActivityAsync(mission.Id, "validation failed: " + mission.FailureReason, token).ConfigureAwait(false);
                    _Logging.Warn(_Header + "mission " + mission.Id + " failed no-op-completion check runtime="
                        + Math.Round(runtime.TotalSeconds, 1) + "s diffLines=" + diffLineCount + " agentOutputLen=" + agentOutputLength);
                }
                else if (upstreamProducer != null && !hasChangesSinceDockStart)
                {
                    string note = "revision made no change: the captain claimed completion with nothing committed since dock start; "
                        + "earlier stage " + upstreamProducer.Id + " (" + (upstreamProducer.Persona ?? "Worker") + ", stage "
                        + upstreamProducer.StageOrder + ") produced the branch's work at " + upstreamProducer.CommitHash
                        + ", so this stage completes with no change needed";
                    await AppendMissionActivityAsync(mission.Id, note, token).ConfigureAwait(false);
                    _Logging.Info(_Header + "mission " + mission.Id + " " + note);
                }
                else if (startRefAhead != null && !hasChangesSinceDockStart)
                {
                    string note = "start ref already holds the work: the captain claimed completion with nothing committed since dock start; "
                        + startRefAhead + ", so this stage completes with no change needed and later stages review the branch against the target";
                    await AppendMissionActivityAsync(mission.Id, note, token).ConfigureAwait(false);
                    _Logging.Info(_Header + "mission " + mission.Id + " " + note);
                }
            }

            // Judge a rescue by what it CHANGED, not by whether it ran. A rescue that starts,
            // logs, and exits satisfies every liveness measure the platform keeps, and none of
            // them can tell a repaired defect from a day spent writing about one. The case this
            // exists for ran twenty-four hours, drew escalating stall nudges, died on a runtime
            // crash, and left a single changed documentation file behind.
            //
            // Only rescues are assessed. A first-attempt mission that produces docs may simply
            // have been dispatched to write docs; a RESCUE was dispatched against a named defect,
            // so a change set that cannot carry behavior is evidence on its own.
            bool failedForIneffectiveRescue = false;
            if (!failedForScopeViolation && !failedBeforeGates && !failedForNoOpCompletion && !failedForPolicyRefusal &&RescueMissionMarker.IsAutoRescue(mission)
                && !PersonaCatalog.IsNoOpCompletionExempt(mission.Persona))
            {
                IReadOnlyList<string> changedPaths = DiffPathExtractor.ExtractChangedPaths(mission.DiffSnapshot);
                Objective? rescuedObjective = await FindLinkedObjectiveAsync(mission, token).ConfigureAwait(false);
                // D17 change_substance: the extension-based classifier is the rule. When wired, the model
                // may RAISE a documentation-only reading to Substantive because it read the rescue's added
                // hunks as behaviour; it never lowers it. So a behaviour change hidden behind a docs-only
                // extension read is not failed as an ineffective rescue.
                ChangeSubstanceEnum rescueSubstance = await ResolveRescueChangeSubstanceAsync(mission, changedPaths, token).ConfigureAwait(false);
                RescueEffectivenessAssessment assessment = RescueEffectivenessEvaluator.Assess(
                    rescueSubstance,
                    RescueEffectivenessEvaluator.RequiredChange(mission.Mode, rescuedObjective?.Kind));

                if (assessment.IsIneffective)
                {
                    failedForIneffectiveRescue = true;
                    mission.Status = MissionStatusEnum.Failed;
                    mission.CompletedUtc = DateTime.UtcNow;
                    mission.LastUpdateUtc = DateTime.UtcNow;
                    mission.FailureReason = "ineffective_rescue: " + assessment.Reason
                        + " Change set: " + DescribeChangedPaths(changedPaths)
                        + " Dispatch a replacement with a brief that quotes the defect, rather than retrying this one.";
                    if (completionWrites == null) await MissionStatusWrites.WriteAsync(_Database.Missions, mission, _Logging, token).ConfigureAwait(false);
                    else if (!await completionWrites.SaveAsync(mission, token).ConfigureAwait(false)) return;
                    await AppendMissionActivityAsync(mission.Id, "validation failed: " + mission.FailureReason, token).ConfigureAwait(false);
                    _Logging.Warn(_Header + "mission " + mission.Id + " failed ineffective-rescue check substance="
                        + assessment.Substance + " changedPaths=" + changedPaths.Count);
                }
            }

            // The gate runs the vessel's build and unit-test command inside the dock. When the
            // captain changed nothing, those commands measure the BASE COMMIT, so a pass reports
            // that the base was green and reports nothing at all about this mission. Recording
            // that as "validation passed" is worse than recording nothing: it reads later as a
            // verification that happened, which is how an empty result comes to look like
            // accepted work. Read-only missions are exempt -- an unchanged branch is their
            // intended outcome, and their own report gate judges them.
            bool dodGateHasWorkToVerify = !(dockProducedChanges == false && !mission.IsReadOnlyMode);

            if (!reuseAutomaticVerification && !failedForScopeViolation && !failedBeforeGates && !failedForNoOpCompletion && !failedForPolicyRefusal
                && !failedForIneffectiveRescue && dock != null && _DefinitionOfDoneGate != null)
            {
                Mission? permitted = await TryGetAutomaticVerificationPermissionAsync(mission, captain, token).ConfigureAwait(false);
                if (permitted == null) return;
                mission = permitted;
            }

            // A read-only (Audit or Research) mission whose dock head still equals its dock start commit
            // produced no commit. The gate's build and unit-test commands would then measure only the
            // base branch, so a base branch that is already red would fail a mission that changed
            // nothing. Skip the gate with a named reason. A read-only mission that did commit, and every
            // Implementation mission, keeps the gate unchanged. When either commit cannot be read the
            // gate runs, because a skip must rest on proof that nothing was committed.
            bool dodSkippedForReadOnlyNoCommit = false;
            if (!reuseAutomaticVerification && !failedForScopeViolation && !failedBeforeGates && !failedForNoOpCompletion && !failedForPolicyRefusal && !failedForIneffectiveRescue && dock != null
                && _DefinitionOfDoneGate != null && mission.IsReadOnlyMode)
            {
                string? readOnlyNoCommitDetail = await DescribeReadOnlyNoCommitAsync(dock, token).ConfigureAwait(false);
                if (readOnlyNoCommitDetail != null)
                {
                    dodSkippedForReadOnlyNoCommit = true;
                    string skipReason = DefinitionOfDoneGate.ReadOnlyNoCommitSkipReason + ": " + mission.Mode
                        + " mission produced no commit (" + readOnlyNoCommitDetail + "); build and unit-test commands would measure only the base branch";
                    await AppendMissionActivityAsync(mission.Id, "validation skipped: " + skipReason, token).ConfigureAwait(false);
                    await RecordDefinitionOfDoneEvaluationAsync(mission, captain, dock,
                        DefinitionOfDoneEvaluationRecord.FromResult(DefinitionOfDoneResult.Skipped(skipReason), DateTime.UtcNow),
                        token).ConfigureAwait(false);
                    _Logging.Info(_Header + "mission " + mission.Id + " definition-of-done gate skipped: " + skipReason);
                }
            }

            if (!reuseAutomaticVerification && !failedForScopeViolation && !failedBeforeGates && !failedForNoOpCompletion && !failedForPolicyRefusal &&!failedForIneffectiveRescue && dock != null
                && _DefinitionOfDoneGate != null && !dodGateHasWorkToVerify)
            {
                await AppendMissionActivityAsync(
                    mission.Id,
                    "validation skipped: definition-of-done gate cannot verify a mission that changed nothing; "
                    + "its commands would measure the base commit, not this captain's work",
                    token).ConfigureAwait(false);
                await RecordDefinitionOfDoneEvaluationAsync(mission, captain, dock,
                    DefinitionOfDoneEvaluationRecord.NotVerifiable(
                        "mission changed nothing since dock start; commands would measure the base commit"),
                    token).ConfigureAwait(false);
                _Logging.Warn(_Header + "mission " + mission.Id
                    + " reached the DoD gate having changed nothing since dock start; gate skipped rather than passed");
            }

            // Definition-of-done gate: run in-dock build and unit-test before accepting Worker work. A later
            // stage that committed production code re-verifies the declared consumers of the branch.
            bool failedForDodGate = false;
            bool dodGateCancelled = false;
            string? terminalFailureReasonCode = null;
            if (!reuseAutomaticVerification && !failedForScopeViolation && !failedBeforeGates && !failedForNoOpCompletion && !failedForPolicyRefusal &&!failedForIneffectiveRescue && dock != null
                && _DefinitionOfDoneGate != null && dodGateHasWorkToVerify && !dodSkippedForReadOnlyNoCommit)
            {
                while (true)
                {
                    Mission? permitted = await TryGetAutomaticVerificationPermissionAsync(mission, captain, token).ConfigureAwait(false);
                    if (permitted == null) return;
                    mission = permitted;
                    DateTime dodStartedUtc = DateTime.UtcNow;
                    try
                    {
                        await AppendMissionActivityAsync(mission.Id, "validation started: definition-of-done gate", token).ConfigureAwait(false);
                        DefinitionOfDoneResult dodResult = await _DefinitionOfDoneGate.EvaluateAsync(mission, dock, token, TryReadDockStartCommit(dock.Id)).ConfigureAwait(false);
                        DefinitionOfDoneEvaluationRecord dodRecord = DefinitionOfDoneEvaluationRecord.FromResult(dodResult, dodStartedUtc);
                        await PersistDefinitionOfDoneOutputCaptureAsync(mission, dodResult, dodRecord, token).ConfigureAwait(false);
                        // A skipped result carries Passed=true so completion accepts it. Report it as
                        // skipped before the passed branch: "validation passed" would claim a build
                        // and test run that never happened.
                        if (!String.IsNullOrEmpty(dodResult.SkippedReason))
                        {
                            await AppendMissionActivityAsync(mission.Id, "validation skipped: " + dodResult.SkippedReason, token).ConfigureAwait(false);
                        }
                        else if (!dodResult.Passed)
                        {
                            if (IsFirstHostFaultEligibleForGateRerun(dodResult))
                            {
                                await AppendMissionActivityAsync(mission.Id, "validation failed: " + BuildDodFailureReason(dodResult), token).ConfigureAwait(false);
                                await HoldForHostFaultDefinitionOfDoneAsync(mission, dodResult, token, completionWrites).ConfigureAwait(false);
                            }
                            else
                            {
                                failedForDodGate = true;
                                terminalFailureReasonCode = MissionAttemptFactReasonCode.FromDefinitionOfDoneFailure(dodResult.FailureClass);
                                mission.Status = MissionStatusEnum.Failed;
                                mission.CompletedUtc = DateTime.UtcNow;
                                mission.LastUpdateUtc = DateTime.UtcNow;
                                mission.FailureReason = BuildDodFailureReason(dodResult);
                                if (completionWrites == null) await MissionStatusWrites.WriteAsync(_Database.Missions, mission, _Logging, token).ConfigureAwait(false);
                                else if (!await completionWrites.SaveAsync(mission, token).ConfigureAwait(false)) return;
                                await AppendMissionActivityAsync(mission.Id, "validation failed: " + mission.FailureReason, token).ConfigureAwait(false);
                                _Logging.Warn(_Header + "mission " + mission.Id + " failed DoD gate classification=" +
                                    dodResult.FailureClass);
                            }
                        }
                        else
                        {
                            await AppendMissionActivityAsync(mission.Id, "validation passed: definition-of-done gate", token).ConfigureAwait(false);
                        }

                        await RecordDefinitionOfDoneEvaluationAsync(mission, captain, dock, dodRecord, token).ConfigureAwait(false);
                    }
                    catch (MissionAutomaticWorkPermissionRequiredException)
                    {
                        // No result is invented. EvaluateAsync disposed its slot before this wait.
                        // A new current grant is required; the captain and counters are not restarted.
                        continue;
                    }
                    catch (DefinitionOfDoneGateCancelledException)
                    {
                        // The mission was cancelled while its gate ran. The cancel already wrote the mission's status, so
                        // this handler must not write the in-memory WorkProduced copy back over it: read the stored row
                        // and let the terminal path below clean up. Nothing is handed off or landed.
                        dodGateCancelled = true;
                        await AppendMissionActivityAsync(mission.Id,
                            "validation cancelled: definition-of-done gate stopped because the mission was cancelled", token).ConfigureAwait(false);
                        await RecordDefinitionOfDoneEvaluationAsync(mission, captain, dock,
                            DefinitionOfDoneEvaluationRecord.Cancelled(dodStartedUtc, "mission cancelled while the gate ran"), token).ConfigureAwait(false);
                        Mission? cancelledMission = await _Database.Missions.ReadAsync(mission.Id, token).ConfigureAwait(false);
                        if (cancelledMission != null) mission = cancelledMission;
                        _Logging.Info(_Header + "mission " + mission.Id + " definition-of-done gate cancelled with the mission (status "
                            + mission.Status + ")");
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (CompletionWriteAbandonedException) { return; }
                    catch (Exception dodEx)
                    {
                        failedForDodGate = true;
                        terminalFailureReasonCode = MissionAttemptFactReasonCode.FromDefinitionOfDoneFailure(DefinitionOfDoneFailureClassEnum.Infra);
                        mission.Status = MissionStatusEnum.Failed;
                        mission.CompletedUtc = DateTime.UtcNow;
                        mission.LastUpdateUtc = DateTime.UtcNow;
                        mission.FailureReason =
                            "DoD gate failed: classification=Infra; gate-evaluation command exited -1\n" +
                            "Gate evaluation could not be completed due to an infrastructure error.";
                        if (completionWrites == null) await MissionStatusWrites.WriteAsync(_Database.Missions, mission, _Logging, token).ConfigureAwait(false);
                        else if (!await completionWrites.SaveAsync(mission, token).ConfigureAwait(false)) return;
                        await AppendMissionActivityAsync(mission.Id, "validation failed: " + mission.FailureReason, token).ConfigureAwait(false);
                        _Logging.Warn(_Header + "infrastructure error in DoD gate for mission " + mission.Id +
                            " exceptionType=" + dodEx.GetType().Name);
                        await RecordDefinitionOfDoneEvaluationAsync(mission, captain, dock,
                            DefinitionOfDoneEvaluationRecord.EvaluationError(dodStartedUtc, dodEx.GetType().Name), token).ConfigureAwait(false);
                    }
                    break;
                }
            }

            bool retryingMissingVerdict = false;
            bool retryingAcceptanceFormat = false;
            if (!failedForScopeViolation && !failedBeforeGates && !failedForDodGate && !dodGateCancelled && String.Equals(mission.Persona, "Judge", StringComparison.OrdinalIgnoreCase))
            {
                JudgeVerdict verdict = ParseJudgeVerdict(mission.AgentOutput);
                JudgeVerdict parsedVerdict = verdict;
                string? verdictFailureReason = null;
                bool judgeGateRejected = false;
                bool heldRevisionForChecks = false;
                bool acceptanceFormatMiss = false;
                bool findingFormatMiss = false;
                JudgeFindingTriageResult? findingTriage = null;
                if ((verdict == JudgeVerdict.NeedsRevision || verdict == JudgeVerdict.Fail
                    || (verdict == JudgeVerdict.Pass && JudgeFindingTriage.HasSection(mission.AgentOutput)))
                    && JudgeCriterionConflicts.Extract(mission.AgentOutput).Count == 0)
                {
                    bool findingFormatRepaired = false;
                    findingTriage = await EvaluateJudgeFindingsAsync(mission, verdict == JudgeVerdict.Pass, token).ConfigureAwait(false);
                    if (!findingTriage.IsValid && verdict != JudgeVerdict.Pass && !JudgeFindingTriage.HasCorrection(mission.Description))
                    {
                        // One tool-less format-only restatement before the full re-run. It is accepted only when
                        // the same finding check passes and it adds no verdict, evidence, finding, score or mission.
                        int findingThreshold = findingTriage.Threshold;
                        bool allowEmptyFindings = verdict == JudgeVerdict.Pass;
                        if (await TryRepairOutputFormatAsync(mission, ArmadaMetrics.RepairJudgeFindingFormat, findingTriage.Error,
                            JudgeFindingTriage.OutputInstruction, JudgeVerdictLabel(verdict),
                            null,
                            text => JudgeFindingTriage.Evaluate(text, findingThreshold, allowEmptyFindings).IsValid, token).ConfigureAwait(false))
                        {
                            findingFormatRepaired = true;
                            if (completionWrites == null) await _Database.Missions.UpdateAsync(mission, token).ConfigureAwait(false);
                            else if (!await completionWrites.SaveAsync(mission, token).ConfigureAwait(false)) return;
                            findingTriage = await EvaluateJudgeFindingsAsync(mission, allowEmptyFindings, token).ConfigureAwait(false);
                        }
                    }
                    if (!findingTriage.IsValid)
                    {
                        verdictFailureReason = findingTriage.Error;
                        findingFormatMiss = !JudgeFindingTriage.HasCorrection(mission.Description);
                        if (!findingFormatMiss) verdict = JudgeVerdict.Fail;
                    }
                    else if (findingTriage.EligibleForPassGates && !(findingFormatRepaired && parsedVerdict != JudgeVerdict.Pass))
                    {
                        verdict = JudgeVerdict.Pass;
                    }
                    else if (verdict == JudgeVerdict.Pass && findingTriage.Blocking.Count > 0) verdict = JudgeVerdict.NeedsRevision;
                }
                if (verdict == JudgeVerdict.Pass)
                {
                    // The deterministic required-heading regex plus the narrative-length floor is the
                    // rule and the fallback. The D4 review_substance adapter (when wired) may only make
                    // it MORE conservative — hold a thin PASS the rule accepted for operator review — or
                    // accept a heading-form-only rejection into the same Check gate below; it never
                    // fails a PASS the rule accepted, never lands, and never dispatches.
                    IReadOnlyList<string>? currentCriteria = await ReadCurrentAcceptanceCriteriaAsync(mission, token).ConfigureAwait(false);
                    JudgePassValidation ruleValidation = EvaluateJudgePassValidation(mission.AgentOutput, mission.IsReadOnlyMode, mission.Description, currentCriteria);
                    if (IsAcceptanceFormatMiss(ruleValidation.Category, ruleValidation.FailureReason)
                        && !HasAcceptanceFormatCorrection(mission.Description)
                        && !String.IsNullOrWhiteSpace(JudgeAcceptanceWalk.ExtractSection(mission.AgentOutput, JudgeAcceptanceWalk.SectionName)))
                    {
                        // One tool-less format-only restatement before the full re-run. It must pass this same
                        // PASS validation and add no verdict, evidence, finding or mission; the Check gate below
                        // then runs on it unchanged.
                        bool repairReportOnly = mission.IsReadOnlyMode;
                        string? repairBrief = mission.Description;
                        IReadOnlyList<string>? repairCriteria = currentCriteria;
                        if (await TryRepairOutputFormatAsync(mission, ArmadaMetrics.RepairJudgeAcceptanceFormat, ruleValidation.FailureReason,
                            AcceptanceCriteriaLineForm, "PASS",
                            null,
                            text => EvaluateJudgePassValidation(text, repairReportOnly, repairBrief, repairCriteria).Category == ReviewSubstanceRuleCategory.Valid,
                            token).ConfigureAwait(false))
                        {
                            if (completionWrites == null) await _Database.Missions.UpdateAsync(mission, token).ConfigureAwait(false);
                            else if (!await completionWrites.SaveAsync(mission, token).ConfigureAwait(false)) return;
                            ruleValidation = EvaluateJudgePassValidation(mission.AgentOutput, mission.IsReadOnlyMode, mission.Description, currentCriteria);
                        }
                    }
                    verdictFailureReason = ruleValidation.FailureReason;
                    if (ruleValidation.Category != ReviewSubstanceRuleCategory.Valid)
                        terminalFailureReasonCode = "judge_pass_" + ruleValidation.Category.ToString();
                    ReviewSubstanceVerdict substanceVerdict = await RefineReviewSubstanceAsync(mission, ruleValidation, token).ConfigureAwait(false);
                    if (!substanceVerdict.Validated)
                    {
                        // A PASS that fails structural validation degrades to a re-run request
                        // (NEEDS_REVISION semantics) so the mission stays non-terminal and the
                        // review is not recorded as a rejection.
                        verdict = JudgeVerdict.NeedsRevision;
                        acceptanceFormatMiss = IsAcceptanceFormatMiss(ruleValidation.Category, ruleValidation.FailureReason)
                            && !HasAcceptanceFormatCorrection(mission.Description);
                    }
                    else
                    {
                        if (substanceVerdict.Held)
                        {
                            // The model held a thin-but-validated PASS. The hold is persisted on the
                            // mission and recorded (typed_decision.gated); it is NOT auto-failed, and the
                            // downstream Check gate still runs unchanged. A PASS the Check gate accepts
                            // then stops before handoff and landing until an operator clears or fails
                            // the hold; the model never approves it and nothing clears it automatically.
                            string holdReason = substanceVerdict.HoldReason ?? "typed_decision:review_substance: thin PASS";
                            mission.HeldForOperatorReview = true;
                            mission.HeldForOperatorReviewReason = holdReason;
                            mission.LastUpdateUtc = DateTime.UtcNow;
                            if (completionWrites == null) await _Database.Missions.UpdateAsync(mission, token).ConfigureAwait(false);
                            else if (!await completionWrites.SaveAsync(mission, token).ConfigureAwait(false)) return;
                            await AppendMissionActivityAsync(mission.Id,
                                "review substance held for operator review: " + (substanceVerdict.HoldReason ?? "thin PASS"), token).ConfigureAwait(false);
                            _Logging.Info(_Header + "judge mission " + mission.Id + " PASS held for operator review by review_substance (not failed): " +
                                (substanceVerdict.HoldReason ?? "thin PASS"));
                        }
                        else if (String.Equals(substanceVerdict.Outcome, "heading_form_only", StringComparison.Ordinal))
                        {
                            // The rule rejected on heading form alone; the model accepted the substance.
                            // The PASS proceeds into the same independent Check gate the rule would have
                            // run — nothing is landed here.
                            await AppendMissionActivityAsync(mission.Id,
                                "review substance accepted heading-form-only PASS into the Check gate: " + (ruleValidation.FailureReason ?? String.Empty), token).ConfigureAwait(false);
                            _Logging.Info(_Header + "judge mission " + mission.Id + " heading-form-only PASS accepted by review_substance into the Check gate");
                        }
                        // Real-signal gate: a Judge PASS must be backed by green independent Checks
                        // (Build/UnitTest from real command output the Judge did not produce), not by
                        // the agent's self-report or self-run tests. A failed Check overrides the PASS;
                        // unresolved Checks hold the PASS as it stands until they reach a verdict at the
                        // reviewed commit (ReleaseJudgeCheckWaitHoldsAsync decides it later, without a
                        // new Judge run); a PASS with no Checks at all is rejected unless the Judge
                        // documents an environmental exclusion with the explicit marker.
                        // Each rejection branch already terminalizes the mission with a SPECIFIC
                        // FailureReason (the generic "Judge verdict: ..." fall-through below would
                        // otherwise overwrite it and misreport a PASS as a judge rejection).
                        JudgeCheckGate checkGate = await EvaluateJudgeCheckGateAsync(mission, token).ConfigureAwait(false);
                        switch (checkGate)
                        {
                            case JudgeCheckGate.HasFailed:
                                mission.Status = MissionStatusEnum.Failed;
                                mission.CompletedUtc = DateTime.UtcNow;
                                mission.LastUpdateUtc = DateTime.UtcNow;
                                mission.FailureReason = BuildFailedCheckRejectionReason(_LastJudgeGateChecks, _LastJudgeGatePatterns);
                                terminalFailureReasonCode = "judge_failed_checks";
                                mission.ReviewComment = BuildJudgeReviewComment(mission.AgentOutput, mission.FailureReason);
                                ClearOperatorReviewHold(mission);
                                if (completionWrites == null) await MissionStatusWrites.WriteAsync(_Database.Missions, mission, _Logging, token).ConfigureAwait(false);
                                else if (!await completionWrites.SaveAsync(mission, token).ConfigureAwait(false)) return;
                                verdict = JudgeVerdict.Fail;
                                judgeGateRejected = true;
                                _Logging.Warn(_Header + "judge mission " + mission.Id + " PASS rejected by a failed independent Check (real-signal gate)");
                                break;

                            case JudgeCheckGate.HasPending:
                                {
                                    // The review is finished; only its Checks are not. Keep the PASS and
                                    // wait for their verdict at the reviewed commit instead of running
                                    // the whole Judge again. The hold stops handoff and landing and keeps
                                    // the dock for the landing the release runs.
                                    string holding = DescribeUnresolvedChecks(_LastJudgeGateChecks, _LastJudgeReviewedCommit);
                                    string? operatorReview = mission.HeldForOperatorReview ? mission.HeldForOperatorReviewReason : null;
                                    mission.HeldForOperatorReview = true;
                                    mission.HeldForOperatorReviewReason = JudgeCheckWaitHold.BuildReason(
                                        _UtcNow(), mission.CommitHash, holding, operatorReview);
                                    mission.LastUpdateUtc = DateTime.UtcNow;
                                    if (completionWrites == null) await _Database.Missions.UpdateAsync(mission, token).ConfigureAwait(false);
                                    else if (!await completionWrites.SaveAsync(mission, token).ConfigureAwait(false)) return;
                                    await AppendMissionActivityAsync(mission.Id,
                                        "Judge PASS held until the independent Checks pass at " + mission.CommitHash
                                        + (String.IsNullOrEmpty(holding) ? String.Empty : "; waiting on: " + holding), token).ConfigureAwait(false);
                                    _Logging.Info(_Header + "judge mission " + mission.Id +
                                        " PASS held: independent Checks not green for the reviewed commit " + mission.CommitHash
                                        + " yet; the PASS is released when they pass"
                                        + (String.IsNullOrEmpty(holding) ? String.Empty : "; holding: " + holding));
                                }
                                break;

                            case JudgeCheckGate.NoChecksNoExclusion:
                                mission.Status = MissionStatusEnum.Failed;
                                mission.CompletedUtc = DateTime.UtcNow;
                                mission.LastUpdateUtc = DateTime.UtcNow;
                                mission.FailureReason = JudgeNoChecksFailureReason;
                                terminalFailureReasonCode = "judge_missing_checks";
                                mission.ReviewComment = BuildJudgeReviewComment(mission.AgentOutput, mission.FailureReason);
                                ClearOperatorReviewHold(mission);
                                if (completionWrites == null) await MissionStatusWrites.WriteAsync(_Database.Missions, mission, _Logging, token).ConfigureAwait(false);
                                else if (!await completionWrites.SaveAsync(mission, token).ConfigureAwait(false)) return;
                                verdict = JudgeVerdict.Fail;
                                judgeGateRejected = true;
                                _Logging.Warn(_Header + "judge mission " + mission.Id + " PASS rejected: no independent Checks (real-signal gate)");
                                break;

                            case JudgeCheckGate.GreenChecks:
                                await ApproveGeneratedCandidateAsync(mission, true, token, completionWrites).ConfigureAwait(false);
                                break;
                            case JudgeCheckGate.NoChecksWithExclusion:
                                if (mission.GeneratedArtifactReview != null)
                                    await HoldGeneratedCandidateApprovalAsync(mission, "generated_candidate_required_checks_missing", token, completionWrites).ConfigureAwait(false);
                                break;
                            default:
                                break;
                        }
                    }
                }

                // A Judge that exits without any parseable verdict is an OPERATIONAL miss, not a
                // substantive rejection: the review may have reached a conclusion that was never
                // flushed (for example a backgrounded test run that scheduled a wakeup and then
                // terminated before the standalone [ARMADA:VERDICT] line). Re-run the Judge in
                // place a bounded number of times instead of marking it Failed -- a hard failure
                // opens an incident and burns the auto-rescue budget on verified-good work. The
                // RecoveryAttempts counter bounds the total automated recovery effort on this one
                // mission; explicit FAIL / NEEDS_REVISION verdicts skip this path and stay terminal.
                // A PASS whose acceptance-criteria section has the wrong line shape is a format miss, not a
                // rejection: the review reached PASS and only the mechanical check refused its layout. The
                // same Judge mission runs once more in place with the check's reason and the exact accepted
                // line form appended to its brief. The correction section is the persisted record that the
                // one re-run was used, so a second format miss fails as before. A NOT MET criterion is a
                // real rejection and never takes this path. The re-run does not consume the rescue budget.
                if (findingFormatMiss)
                {
                    string? refusedCaptainId = captain != null ? captain.Id : mission.CaptainId;
                    mission.Description = AppendFindingFormatCorrection(mission, verdictFailureReason);
                    await AppendMissionActivityAsync(mission.Id, "Judge finding format refused; one correction requested: "
                        + verdictFailureReason, token).ConfigureAwait(false);
                    await ResetMissionForReRunAsync(mission, "judge_finding_format", token, countRecoveryBudget: false, completionWrites: completionWrites).ConfigureAwait(false);
                    ArmadaMetrics.RecordStageEscalation(mission.Persona, ArmadaMetrics.EscalationFormatReRun);
                    await RecordJudgeReRunRequestedAsync(mission, parsedVerdict, "judge_finding_format", refusedCaptainId, verdictFailureReason, token).ConfigureAwait(false);
                    retryingMissingVerdict = true;
                    retryingAcceptanceFormat = true;
                }
                else if (acceptanceFormatMiss)
                {
                    string? refusedCaptainId = captain != null ? captain.Id : mission.CaptainId;
                    string priorReview = mission.AgentOutput ?? String.Empty;
                    mission.Description = AppendAcceptanceFormatCorrection(mission.Description, verdictFailureReason, priorReview,
                        await ReadIntermediateSliceCriteriaAsync(mission, token).ConfigureAwait(false));
                    await AppendMissionActivityAsync(mission.Id,
                        "Judge PASS acceptance criteria rejected on format (" + (verdictFailureReason ?? String.Empty) +
                        "); re-running the Judge once with the accepted line form", token).ConfigureAwait(false);
                    await ResetMissionForReRunAsync(mission, "judge_acceptance_format", token, countRecoveryBudget: false, completionWrites: completionWrites).ConfigureAwait(false);
                    ArmadaMetrics.RecordStageEscalation(mission.Persona, ArmadaMetrics.EscalationFormatReRun);
                    await RecordJudgeReRunRequestedAsync(mission, JudgeVerdict.Pass, "judge_acceptance_format", refusedCaptainId, verdictFailureReason, token).ConfigureAwait(false);
                    retryingMissingVerdict = true;
                    retryingAcceptanceFormat = true;
                    _Logging.Warn(_Header + "judge mission " + mission.Id +
                        " PASS failed the acceptance-criteria format check (" + (verdictFailureReason ?? String.Empty) +
                        "); re-running in place once with the accepted line form");
                }
                else if (ShouldRetryMissingJudgeVerdict(verdict != JudgeVerdict.None, CountRetrySkipCaptains(mission.RetrySkipCaptainIds)))
                {
                    // Record the captain that produced the empty/no-verdict output so the in-place
                    // re-run dispatches to a DIFFERENT captain (native fallback) instead of
                    // re-selecting the same degraded provider, and track the re-run in the same
                    // persisted list so it does NOT consume the autonomous-rescue budget
                    // (RecoveryAttempts). An intermittent Judge provider must never block the rescue.
                    AppendRetrySkipCaptain(mission, captain != null ? captain.Id : mission.CaptainId);
                    await ResetMissionForReRunAsync(mission, "missing_judge_verdict", token, countRecoveryBudget: false, completionWrites: completionWrites).ConfigureAwait(false);
                    ArmadaMetrics.RecordStageEscalation(mission.Persona, ArmadaMetrics.EscalationMissingVerdict);
                    retryingMissingVerdict = true;
                    _Logging.Warn(_Header + "judge mission " + mission.Id +
                        " produced no verdict line; re-running in place on a different captain (re-run " +
                        CountRetrySkipCaptains(mission.RetrySkipCaptainIds) + " of " + _MaxMissingJudgeVerdictRetries + ", skipping " +
                        (captain != null ? captain.Id : mission.CaptainId) + ")");
                }
                else if (verdict == JudgeVerdict.NeedsRevision && !judgeGateRejected
                    && await TryHoldRevisionForChecksAsync(mission, token, completionWrites).ConfigureAwait(false))
                {
                    // The Judge asked for a revision while its Checks were unresolved. Nothing is recorded
                    // yet: the Judge runs again once the Checks resolve (ReleaseJudgeCheckWaitHoldsAsync).
                    heldRevisionForChecks = true;
                }
                else if ((verdict == JudgeVerdict.NeedsRevision || verdict == JudgeVerdict.Fail) && !judgeGateRejected
                    && await TryHoldForCriterionConflictAsync(mission, verdict, verdictFailureReason, token, completionWrites).ConfigureAwait(false))
                {
                    // A required fix that necessarily breaks a stated acceptance criterion cannot be rescued: the rescue
                    // builds the fix and the next Judge fails it against the unchanged criterion. The verdict is held for
                    // an operator ruling instead of recorded as a failure, so the mission and its voyage do not read as a
                    // defect while the ruling is pending.
                }
                else if (verdict != JudgeVerdict.Pass && !judgeGateRejected)
                {
                    mission.Status = MissionStatusEnum.Failed;
                    mission.CompletedUtc = DateTime.UtcNow;
                    mission.LastUpdateUtc = DateTime.UtcNow;
                    mission.FailureReason = verdictFailureReason ?? verdict switch
                    {
                        JudgeVerdict.Fail => "Judge verdict: FAIL",
                        JudgeVerdict.NeedsRevision => "Judge verdict: NEEDS_REVISION",
                        _ => "Judge mission did not emit an explicit PASS verdict"
                    };
                    // Persist the Judge's written review as ReviewComment, not only as the one-line
                    // FailureReason. Autonomous recovery inlines ReviewComment into the Worker rescue
                    // brief as "Reviewer feedback to address"; if only FailureReason were set, the
                    // rescue worker would revise with an empty feedback block and risk reproducing
                    // the rejected work (rescue_produced_no_commits).
                    mission.ReviewComment = BuildJudgeReviewComment(mission.AgentOutput, mission.FailureReason);
                    if (completionWrites == null) await MissionStatusWrites.WriteAsync(_Database.Missions, mission, _Logging, token).ConfigureAwait(false);
                    else if (!await completionWrites.SaveAsync(mission, token).ConfigureAwait(false)) return;
                    _Logging.Warn(_Header + "judge mission " + mission.Id + " blocked landing with verdict " + verdict);

                    // D21 revision_kind. A NEEDS_REVISION whose every item is comment, doc, or boundary
                    // wording is an operator landing, not a rescue chain (memory: 11 comment-only rows,
                    // each a wasted rescue). Ask the model, before autonomous recovery classifies the
                    // failure; a gated all-non-behavioural reading marks the failure so recovery holds the
                    // rescue and opens an incident tagged for operator landing. When the adapter is not
                    // wired or the decision is Off, the deterministic recovery path stands unchanged. A verdict
                    // held for criterion review never reaches this branch: that hold routes it to the operator.
                    if (verdict == JudgeVerdict.NeedsRevision)
                    {
                        await ApplyRevisionKindDecisionAsync(mission, token).ConfigureAwait(false);
                    }
                }

                // Persist the Judge request before any delivery-record lookup. A merge entry can
                // appear later, but the audit item must already exist and survive that race.
                if (findingTriage?.IsValid == true && !retryingMissingVerdict)
                {
                    findingTriage.EffectiveVerdict = verdict.ToString();
                    await RecordJudgeFindingsAsync(mission, findingTriage, _FindingAppliedEvent, token).ConfigureAwait(false);
                }
                string? followUps = CombineFindingFollowUps(ExtractSuggestedFollowUps(mission.AgentOutput), findingTriage);
                bool hasFollowUps = !String.IsNullOrEmpty(followUps);
                if (!heldRevisionForChecks && !retryingAcceptanceFormat && (verdict == JudgeVerdict.NeedsRevision || hasFollowUps))
                {
                    await CaptureJudgeFollowUpAsync(mission, verdict, followUps, token).ConfigureAwait(false);
                }
            }

            if (retryingMissingVerdict)
            {
                // Free the dock and captain so the in-place re-run can be dispatched fresh on the
                // next scheduling tick, then skip handoff / landing / outcome entirely -- this
                // mission is back to Pending and must not be treated as produced or failed work.
                if (dock != null)
                {
                    try
                    {
                        await _Docks.ReclaimAsync(dock.Id, token: token).ConfigureAwait(false);
                    }
                    catch (Exception reclaimEx)
                    {
                        _Logging.Warn(_Header + "error reclaiming dock " + dock.Id +
                            " for judge re-run of mission " + mission.Id + ": " + reclaimEx.Message);
                    }
                    await ClearHarborProvisionAttemptAfterConfirmedReclaimAsync(mission, dock, token).ConfigureAwait(false);
                }

                Captain? retryCaptain = await _Database.Captains.ReadAsync(captain.Id, token).ConfigureAwait(false);
                if (retryCaptain != null && retryCaptain.CurrentMissionId == mission.Id)
                {
                    await _Captains.ReleaseAsync(retryCaptain, token).ConfigureAwait(false);
                }
                return;
            }

            bool hasDependentPipelineStages = await HasDependentPipelineStages(mission.VoyageId, mission.Id, token).ConfigureAwait(false);
            bool awaitingManualReview = false;
            if (!failedForScopeViolation && !failedForDodGate && !dodGateCancelled &&
                mission.Status == MissionStatusEnum.WorkProduced &&
                mission.RequiresReview)
            {
                mission.Status = MissionStatusEnum.Review;
                mission.CompletedUtc = DateTime.UtcNow;
                mission.ReviewRequestedUtc = DateTime.UtcNow;
                mission.ReviewComment = null;
                mission.ReviewedByUserId = null;
                mission.ReviewedUtc = null;
                mission.LastUpdateUtc = DateTime.UtcNow;
                if (completionWrites == null) await MissionStatusWrites.WriteAsync(_Database.Missions, mission, _Logging, token).ConfigureAwait(false);
                else if (!await completionWrites.SaveAsync(mission, token).ConfigureAwait(false)) return;
                OnReviewRequested?.Invoke(mission);
                awaitingManualReview = true;
            }

            // A Judge PASS held for operator review stops here: no handoff, no landing, and the dock is
            // kept for the landing an operator clear later runs. The reason is logged, never silent.
            bool heldForOperatorReview = mission.HeldForOperatorReview;
            if (heldForOperatorReview)
            {
                _Logging.Info(_Header + "mission " + mission.Id + " not handed off or landed: held for operator review ("
                    + (mission.HeldForOperatorReviewReason ?? "no reason recorded") + "); clear or fail it with armada_review_hold");
            }

            // Pipeline handoff: if missions in the same voyage depend on this one, prepare them
            bool preparedDownstreamStages = false;
            if (!failedForScopeViolation && !failedBeforeGates && !failedForDodGate && !dodGateCancelled && !failedForIneffectiveRescue && !awaitingManualReview && !heldForOperatorReview)
            {
                preparedDownstreamStages = await TryHandoffToNextStageAsync(mission, token).ConfigureAwait(false);
            }

            Mission? missionAfterHandoff = await _Database.Missions.ReadAsync(mission.Id, token).ConfigureAwait(false);
            if (missionAfterHandoff != null)
            {
                mission = missionAfterHandoff;
            }

            if (mission.Status == MissionStatusEnum.Pending && GeneratedArtifactReviewRule.IsAwaitingApproval(mission))
                return;

            if (mission.Status == MissionStatusEnum.Failed ||
                mission.Status == MissionStatusEnum.Cancelled ||
                mission.Status == MissionStatusEnum.LandingFailed)
            {
                await CancelDependentPipelineStagesAsync(mission, token).ConfigureAwait(false);
                await UpdateVoyageTerminalStatusAsync(mission.VoyageId, token).ConfigureAwait(false);

                // A mission that ends terminal Failed/Cancelled never runs the successful-land
                // cleanup (MergeQueueService.CleanupLandedBranchesAsync), so its captain branch
                // would otherwise pile up forever. Reap it here, honoring BranchCleanupPolicy and
                // the don't-reap-while-rescuing guard. The method guards its own status precondition,
                // so the LandingFailed branch (still needed by the landing-retry / rebase path) is
                // left untouched.
                await ReapTerminalMissionBranchAsync(mission, token).ConfigureAwait(false);
            }

            await EmitMissionOutcomeTelemetryAsync(mission, captain, token, terminalFailureReasonCode).ConfigureAwait(false);

            // D23 seam B. A Recorder stage that finished its work gets its memory records reviewed. The
            // review may lower salience, link duplicates, and store memory proposals; it never deletes
            // or rewrites a record, never throws, and does nothing while the decision is Off.
            if (RecorderMemoryReviewAdapter != null
                && IsPersona(mission.Persona, PersonaCatalog.Recorder)
                && (mission.Status == MissionStatusEnum.WorkProduced || mission.Status == MissionStatusEnum.Complete))
            {
                RecorderMemoryReviewResult review = await RecorderMemoryReviewAdapter.ReviewAsync(mission, token).ConfigureAwait(false);
                if (review.Reviewed > 0)
                {
                    _Logging.Info(_Header + "Recorder memory review for mission " + mission.Id + ": reviewed " + review.Reviewed
                        + ", salience lowered " + review.SalienceLowered + ", duplicates linked " + review.DuplicatesLinked
                        + ", proposals " + review.Proposed + " (" + review.Reason + ")");
                }
            }

            bool shouldAttemptLanding =
                !heldForOperatorReview &&
                !preparedDownstreamStages &&
                !hasDependentPipelineStages &&
                (mission.Status == MissionStatusEnum.WorkProduced ||
                mission.Status == MissionStatusEnum.PullRequestOpen);

            if (heldForOperatorReview)
            {
                _Logging.Info(_Header + "skipping landing for mission " + mission.Id + " because it is held for operator review");
            }
            else if (!shouldAttemptLanding)
            {
                _Logging.Info(_Header + "skipping landing for mission " + mission.Id +
                    " because it is not a terminal landed stage yet (status: " + mission.Status + ")");
            }

            if (OnMissionOutcome != null)
            {
                try
                {
                    await OnMissionOutcome.Invoke(mission, shouldAttemptLanding).ConfigureAwait(false);
                }
                catch (Exception outcomeEx)
                {
                    _Logging.Warn(_Header + "error in OnMissionOutcome handler for " + mission.Id + ": " + outcomeEx.Message);
                }
            }

            // Invoke OnMissionComplete synchronously (Phase A: push branch, create PR, or enqueue).
            // Captain stays in Working state until the handoff completes, preventing the captain
            // from being reassigned while git operations are still in progress.
            if (shouldAttemptLanding && dock != null && OnMissionComplete != null)
            {
                _Logging.Info(_Header + "executing synchronous landing handoff for mission " + mission.Id);
                try
                {
                    await OnMissionComplete.Invoke(mission, dock).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _Logging.Warn(_Header + "error in mission complete handler for " + mission.Id + ": " + ex.Message);
                    await RecordLandingHandoffFailureAsync(mission.Id, ex.Message, token).ConfigureAwait(false);
                }

                // The landing handoff itself can drive a mission terminal AFTER the earlier reap block
                // already ran on the WorkProduced status -- a protected-path violation or an auto-rescue
                // that produced no commits both mark the mission Failed inside MissionLandingHandler.
                // Re-read and reap so those branches don't leak. The helper no-ops for any non-Failed/
                // Cancelled status (Complete on a clean land, LandingFailed on a retryable land failure).
                Mission? afterLanding = await _Database.Missions.ReadAsync(mission.Id, token).ConfigureAwait(false);
                if (afterLanding != null)
                {
                    if (afterLanding.Status == MissionStatusEnum.Pending && GeneratedArtifactReviewRule.IsAwaitingApproval(afterLanding))
                    {
                        CaptainSuiteLeaseRegistry.CaptureRelease(mission.Id)();
                        await CaptainSuiteCommandLease.EndMissionAsync(_Database, mission.Id, token).ConfigureAwait(false);
                        return;
                    }
                    await ReapTerminalMissionBranchAsync(afterLanding, token).ConfigureAwait(false);
                }
            }

            // Reclaim the dock after the handoff completes (or if no handler was set)
            string? completionDockId = dock?.Id;
            bool cleanupArchitectBranch =
                preparedDownstreamStages &&
                String.Equals(mission.Persona, "Architect", StringComparison.OrdinalIgnoreCase);

            if (!String.IsNullOrEmpty(completionDockId) && !(awaitingManualReview && !hasDependentPipelineStages) && !heldForOperatorReview)
            {
                try
                {
                    await _Docks.ReclaimAsync(completionDockId, token: token).ConfigureAwait(false);
                }
                catch (Exception reclaimEx)
                {
                    _Logging.Warn(_Header + "error reclaiming dock " + completionDockId + " after mission " + mission.Id + ": " + reclaimEx.Message);
                }
            }

            if (cleanupArchitectBranch)
            {
                await CleanupArchitectBranchAsync(mission, dock, token).ConfigureAwait(false);
            }

            (SignalTypeEnum signalType, string signalPayload) = BuildMissionOutcomeSignal(mission);
            Signal signal = new Signal(signalType, signalPayload);
            signal.FromCaptainId = captain.Id;
            await _Database.Signals.CreateAsync(signal, token).ConfigureAwait(false);

            CaptainSuiteLeaseRegistry.ReleaseForMission(mission.Id);
            await CaptainSuiteCommandLease.EndMissionAsync(_Database, mission.Id, token).ConfigureAwait(false);

            // Release the captain to idle only AFTER the handoff and dock reclaim are done,
            // and only if the captain is still assigned to this mission. Orphan recovery can
            // finalize an older mission using a captain record that has already moved on.
            Mission? releaseMission = await _Database.Missions.ReadAsync(mission.Id, token).ConfigureAwait(false);
            bool quarantineForCreditAuthFailure =
                releaseMission != null &&
                releaseMission.Status == MissionStatusEnum.Failed &&
                ProviderQuotaLimitDetector.IsCreditAuthBenchSignal(releaseMission.FailureReason);
            Captain? latestCaptain = await _Database.Captains.ReadAsync(captain.Id, token).ConfigureAwait(false);
            if (latestCaptain != null && latestCaptain.CurrentMissionId == mission.Id)
            {
                if (quarantineForCreditAuthFailure)
                {
                    DateTime? retryAfterUtc = ProviderQuotaLimitDetector.ResolveQuotaRetryAfterUtc(
                        releaseMission!.FailureReason,
                        latestCaptain.Runtime,
                        DateTime.UtcNow);
                    await _CaptainQuarantine.QuarantineAsync(
                        latestCaptain,
                        _CreditAuthQuarantineReason,
                        retryAfterUtc,
                        token).ConfigureAwait(false);
                    _Logging.Warn(_Header + "captain " + captain.Id +
                        " quarantined after provider credit or authentication failure on mission " + mission.Id);
                }
                else
                {
                    await _Captains.ReleaseAsync(latestCaptain, token).ConfigureAwait(false);
                }
            }
            else
            {
                _Logging.Info(_Header + "skipping captain release for mission " + mission.Id +
                    " because captain " + captain.Id + " is now assigned to " + (latestCaptain?.CurrentMissionId ?? "nothing"));
            }

            await ResumeProducedGeneratedLandingAsync(mission, token).ConfigureAwait(false);

            await RecordAutomaticCompletionSettledAsync(mission, token).ConfigureAwait(false);

            // Try to pick up next pending mission
            List<Mission> pendingMissions = await _Database.Missions.EnumerateByStatusAsync(MissionStatusEnum.Pending, token).ConfigureAwait(false);
            if (pendingMissions.Any())
            {
                Mission nextMission = pendingMissions.OrderBy(m => m.Priority).ThenBy(m => m.CreatedUtc).First();
                if (!String.IsNullOrEmpty(nextMission.VesselId))
                {
                    Vessel? vessel = await _Database.Vessels.ReadAsync(nextMission.VesselId, token).ConfigureAwait(false);
                    if (vessel != null)
                    {
                        await TryAssignAsync(nextMission, vessel, token).ConfigureAwait(false);
                    }
                }
            }
        }

        /// <inheritdoc />
        public bool IsBroadScope(Mission mission)
        {
            if (mission == null) return false;
            return IsBroadScopeTitle(mission.Title);
        }

        /// <summary>
        /// Overload for lightweight scheduler summaries -- avoids requiring a full Mission hydration.
        /// </summary>
        public bool IsBroadScope(ActiveMissionSummary summary)
        {
            if (summary == null) return false;
            return IsBroadScopeTitle(summary.Title);
        }

        private static bool IsBroadScopeTitle(string? title)
        {
            // Inspect only the title. The description routinely embeds project rules
            // and negated guardrails ("Do NOT restructure", "never refactor", etc.)
            // which produced false positives that blocked otherwise-independent
            // concurrent missions on the same vessel. The title is short and
            // intentionally describes the mission's nature -- the right place to
            // look for broad-scope intent.
            string text = (title ?? "").ToLowerInvariant();

            string[] broadIndicators = new[]
            {
                "refactor entire",
                "refactor all",
                "rename across",
                "migrate project",
                "upgrade framework",
                "restructure",
                "rewrite",
                "overhaul",
                "global search and replace",
                "update all",
                "format all",
                "lint entire"
            };

            foreach (string indicator in broadIndicators)
            {
                if (text.Contains(indicator)) return true;
            }

            return false;
        }

        /// <inheritdoc />
        public async Task GenerateClaudeMdAsync(string worktreePath, Mission mission, Vessel vessel, Captain? captain = null, CancellationToken token = default)
        {
            if (String.IsNullOrEmpty(worktreePath)) throw new ArgumentNullException(nameof(worktreePath));
            if (mission == null) throw new ArgumentNullException(nameof(mission));
            if (vessel == null) throw new ArgumentNullException(nameof(vessel));

            await MissionNoteRenderer.LoadAsync(_Database, mission, token).ConfigureAwait(false);
            HashSet<string>? existingInstructionNames = await ReadOwnedInstructionNamesAsync(worktreePath, token).ConfigureAwait(false);
            string? runtimeName = captain != null ? captain.Runtime.ToString() : null;
            string instructionsFileName = MissionPromptBuilder.GetInstructionsFileName(runtimeName);
            string rootInstructionsPath = Path.Combine(worktreePath, instructionsFileName);
            // A present root instruction file -- tracked repo content (CLAUDE.md) or an untracked
            // local file -- must never be overwritten, so the generated brief goes under
            // .armada/instructions/. An ABSENT root file means the runtime auto-loads the filename
            // (OpenCode/AGENTS.md) or the launch prompt points at it, so the brief lands at the root.
            // This existence-based decision is the WRITE side. EnsureMissionInstructionsPresentAsync
            // decides the RESTORE side by tracked status, so a root file this pass generated is never
            // duplicated under .armada/instructions/ (probe papercut, 2026-08-09).
            // A native override file (Codex's AGENTS.override.md) is repository content only when the repository
            // tracks it. An untracked one at the root was written by an earlier pass for this dock and is replaced,
            // because the runtime loads the root file and would otherwise read the stale brief.
            bool rootIsRepositoryInstructions = MissionPromptBuilder.IsNativeOverrideInstructionsFile(instructionsFileName)
                ? await IsRootInstructionsTrackedAsync(worktreePath, instructionsFileName, token).ConfigureAwait(false)
                : await WorkspaceFileExistsAsync(rootInstructionsPath, token).ConfigureAwait(false);
            string instructionsRelativePath = rootIsRepositoryInstructions
                ? MissionPromptBuilder.GetGeneratedInstructionsRelativePath(runtimeName)
                : instructionsFileName;
            string instructionsPath = Path.Combine(worktreePath, instructionsRelativePath);

            TestOwnershipEnum testOwnership = await ResolveTestOwnershipAsync(mission, vessel, token).ConfigureAwait(false);
            string? judgePrimaryLens = await ResolveJudgeLensAsync(mission, token).ConfigureAwait(false);
            Dictionary<string, string> templateParams = MissionPromptBuilder.BuildTemplateParams(mission, vessel, captain, null, testOwnership);
            List<MissionPlaybookSnapshot> playbookSnapshots = await LoadMissionPlaybookSnapshotsAsync(mission, token).ConfigureAwait(false);

            string content = "";
            PromptModuleLedger ledger = new PromptModuleLedger();

            // Captain instructions
            if (captain != null && !String.IsNullOrEmpty(captain.SystemInstructions))
            {
                content += ledger.Track("mission.captain_instructions_wrapper", await ResolveSectionAsync("mission.captain_instructions_wrapper", templateParams, token).ConfigureAwait(false));

                // Captain instructions are written once for every mission the captain takes, so they
                // often order commits. A read-only mission keeps them and states which rule wins, or
                // the brief contradicts itself and the captain reports the conflict instead of working.
                if (mission.IsReadOnlyMode)
                    content += ledger.Track("mission.captain_instructions_read_only", BuildReadOnlyCaptainInstructionsNote(mission.Mode));

                content += "\n";
            }

            // Owner authorization and hard limits, from the one shared renderer. Every brief path reaches
            // this method, so an operator dispatch, a scheduled objective, a retry and a rescue all carry
            // the project's policy in the same words. Never elided by the budget backstop.
            string? authorizationPolicy = await ResolveAuthorizationPolicyAsync(vessel, token).ConfigureAwait(false);
            content += ledger.Track(MissionBriefPolicyRenderer.ModuleName, MissionBriefPolicyRenderer.Render(authorizationPolicy));
            content += "\n";
            if (!String.IsNullOrEmpty(mission.ResearchReplayId))
            {
                content += ledger.Track("mission.research_replay", "## Prior Research attempt\n"
                    + "This is a new full six-duty attempt on the same voyage. Current mission IDs now identify this attempt. "
                    + "Original reports and the failed verdict are immutable history under replay " + mission.ResearchReplayId + ". "
                    + "Read prior reports with armada_research_replay_output(replayId='" + mission.ResearchReplayId
                    + "', missionId='<original stage ID>'), paging through HasMore=false and verifying Sha256. "
                    + "Follow PriorResearchAttempt.PreviousReplayId to read earlier failed attempts in this same voyage. "
                    + "Use armada_mission_output for current-attempt evidence. Historical reports do not complete or waive any current duty. "
                    + "The source remains exactly " + mission.StartFromRef + "; all original criteria and independent duties still apply.\n\n");
            }

            // Vessel context sections
            if (!String.IsNullOrEmpty(vessel.ProjectContext))
            {
                content += ledger.Track("mission.project_context_wrapper", await ResolveSectionAsync("mission.project_context_wrapper", templateParams, token).ConfigureAwait(false));
                content += "\n";
            }

            if (!String.IsNullOrEmpty(vessel.StyleGuide))
            {
                content += ledger.Track("mission.code_style_wrapper", await ResolveSectionAsync("mission.code_style_wrapper", templateParams, token).ConfigureAwait(false));
                content += "\n";
            }

            // The vessel model context is read-only background the operator maintains. It renders once,
            // only when enabled and non-blank; the brief never asks a captain to update it, because
            // writing the vessel model context is an operator action.
            if (vessel.EnableModelContext && !String.IsNullOrWhiteSpace(vessel.ModelContext))
            {
                content += ledger.Track("mission.model_context_wrapper", await ResolveSectionAsync("mission.model_context_wrapper", templateParams, token).ConfigureAwait(false));
                content += "\n";
            }

            if (playbookSnapshots.Count > 0)
            {
                string playbooksMarkdown = await RenderSelectedPlaybooksMarkdownAsync(
                    worktreePath,
                    mission,
                    playbookSnapshots,
                    token).ConfigureAwait(false);

                // The renderer can drop every snapshot whose body holds only a heading or a
                // placeholder line. The wrapper calls
                // its content required reading, so emitting it empty tells a captain to read material
                // that the brief does not contain.
                if (!String.IsNullOrWhiteSpace(playbooksMarkdown))
                {
                    templateParams["SelectedPlaybooksMarkdown"] = playbooksMarkdown;
                    if (mission.IsReadOnlyMode)
                    {
                        content += ledger.Track("mission.playbooks_wrapper_read_only", BuildReadOnlyPlaybooksWrapperSection(playbooksMarkdown));
                    }
                    else
                    {
                        content += ledger.Track("mission.playbooks_wrapper", await ResolveSectionAsync("mission.playbooks_wrapper", templateParams, token).ConfigureAwait(false));
                    }
                    content += "\n";
                }
            }

            // The vessel's project-profile skills, injected as their own section. Tracked through the
            // ledger like every other module: an untracked section still costs the captain its bytes,
            // and an oversized brief must be visible in the accounting rather than shipping silently.
            // A read-only mission receives only the skills that do not govern code edits.
            string skillsMarkdown = await ResolveSkillsMarkdownAsync(vessel, token, mission.IsReadOnlyMode).ConfigureAwait(false);
            if (!String.IsNullOrWhiteSpace(skillsMarkdown))
            {
                content += ledger.Track("mission.skills", "## Skills\n\n" + skillsMarkdown + "\n");
                content += "\n";
            }

            if (_Settings.CodeIndex.Enabled)
            {
                content += ledger.Track("mission.code_index", await BuildCodeRetrievalSectionAsync(worktreePath, mission, token).ConfigureAwait(false));
                content += "\n";
            }

            // Shared durable memory, named once for every runtime. Previously a captain only learned
            // that AI-Memory existed when the vessel's own instruction file happened to mention it, so
            // the same fleet-wide memory was visible to some captains and invisible to others.
            //
            // The section is built once through BuildMemoryDeliveryAsync: with brief slimming OFF it is
            // byte-for-byte the full read-every-file section; with slimming ON the always-on core and the
            // mission's retrieved leaves are written as bounded files under _briefing/memory/ and the
            // section lists them, falling back to the full section if retrieval is unavailable or
            // degraded. Its telemetry rides the prompt-budget event.
            ContextBriefTelemetry? memorySlimming = null;
            List<ContextBriefFile> memoryFiles = new List<ContextBriefFile>();
            if (!String.IsNullOrWhiteSpace(_Settings.AiMemoryRoot))
            {
                string? memoryFolderReason;
                string? memoryRepoFolder = ResolveMemoryRepoFolder(_Settings.AiMemoryRoot, vessel.Name, out memoryFolderReason);
                if (memoryRepoFolder == null) LogUnresolvedMemoryFolderOnce(vessel.Name, memoryFolderReason);
                Func<List<ContextChunk>, CancellationToken, Task<ContextLeafSort>>? sortLeaves = null;
                TypedMemoryRelevanceAdapter? relevanceAdapter = MemoryRelevanceAdapter;
                if (relevanceAdapter != null && _Settings.TypedDecisions.For("memory_relevance").Mode != TypedDecisionModeEnum.Off)
                {
                    Mission briefedMission = mission;
                    sortLeaves = (leaves, ct) => relevanceAdapter.SortAsync(briefedMission, leaves, ct);
                }
                bool slimming = _Settings.ContextRetrieval.BriefSlimmingEnabled;
                Func<Task<ContextBriefDelivery>> buildMemory = () => BuildMemoryDeliveryAsync(
                    slimming,
                    _ContextRetrievalProvider?.Invoke(),
                    _Settings.AiMemoryRoot!, memoryRepoFolder, memoryFolderReason,
                    mission.Persona, vessel.Name,
                    BuildMemoryRetrievalQuery(mission),
                    _Settings.ContextRetrieval.BriefLeafBudgetBytes,
                    _Settings.ContextRetrieval.FetchToolEnabled,
                    sortLeaves,
                    _Logging, token);

                // Every stage of a voyage receives the memory its first slimmed brief staged, so a later
                // reviewer reads the bytes the Worker read; the manifest beside the files records them.
                ContextBriefDelivery memoryDelivery = slimming
                    ? await _MemoryPins.ResolveAsync(mission.VoyageId, mission.Id, buildMemory, token).ConfigureAwait(false)
                    : await buildMemory().ConfigureAwait(false);
                memorySlimming = memoryDelivery.Telemetry;
                memoryFiles = memoryDelivery.Files;
                await WriteWorkspaceBriefFilesAsync(worktreePath, ContextBriefRenderer.MemoryFolder, BuildStagedMemoryFiles(memoryDelivery), token).ConfigureAwait(false);
                content += ledger.Track("mission.ai_memory", memoryDelivery.Section);
                content += "\n";

                // Facts about this vessel that cannot be fixed today. Empty by default, and meant to
                // stay empty: the block reports its own count so a growing list reads as a regression.
                // Read-only missions get it too, because a deferred fact misleads an auditor exactly as
                // much as it misleads an implementer.
                List<DeferredFact> deferredFacts = LoadDeferredFacts(_Settings.AiMemoryRoot, memoryRepoFolder);
                string deferredFactsSection = BuildDeferredFactsSection(deferredFacts, DateTime.UtcNow);
                if (!String.IsNullOrEmpty(deferredFactsSection))
                {
                    content += ledger.Track("mission.deferred_facts", deferredFactsSection);
                }
                content += "\n";
            }

            // Git anchors: the base commit, the recent history of the paths this mission names, and
            // whether its subject terms already exist here. Every mission mode gets them, including
            // read-only ones -- establishing what already exists IS most of an Audit's work. A read-only
            // mission gets them as facts to report, never as "new work" or prior art to build on.
            GitAnchors gitAnchors = await ResolveDispatchGitAnchorsAsync(worktreePath, mission, vessel, token).ConfigureAwait(false);
            string gitAnchorsSection = BuildGitAnchorsSection(gitAnchors, mission.IsReadOnlyMode);
            if (!String.IsNullOrEmpty(gitAnchorsSection))
            {
                content += ledger.Track("mission.git_anchors", gitAnchorsSection);
                content += "\n";
            }

            if (mission.GeneratedArtifactReview != null)
            {
                GeneratedArtifactReviewBinding review = mission.GeneratedArtifactReview;
                content += ledger.Track("mission.generated_artifact_review",
                    "## Regenerated landing candidate\n\n"
                    + "This is a new review of the combined authored tree and its regenerated artifacts, on the same Judge duty.\n"
                    + "Earlier reviewed source: `" + review.SourceCommit + "`.\n"
                    + "Landing base: `" + review.TargetBaseCommit + "`.\n"
                    + "Frozen candidate: `" + review.CandidateCommit + "`.\n"
                    + "Preparation attempt: " + review.PreparationAttempt + ".\n"
                    + "Review exactly the frozen candidate. Earlier output remains historical and is not its approval. "
                    + "Required Checks must prove this candidate; an earlier source Check cannot satisfy them. "
                    + "Do not move the branch or replace its source. Give a new verdict with evidence for every required finding and criterion.\n\n");
            }

            // A stage whose checkout lacks the commit its predecessor recorded still runs; the brief names both
            // commits so the captain does not assume the predecessor's work is present.
            string startBehindPredecessor = await ReportStartBehindPredecessorAsync(worktreePath, mission, captain, token).ConfigureAwait(false);
            if (!String.IsNullOrEmpty(startBehindPredecessor))
            {
                content += ledger.Track("mission.start_behind_predecessor", startBehindPredecessor);
                content += "\n";
            }

            // Mission preamble and metadata -- resolve persona prompt first, then inject into metadata template
            // A read-only mission takes the mode-aware output contract instead of the persona template.
            // The producing templates carry implementation language of their own -- commit your scoped
            // changes, run checks before committing -- which contradicts the read-only rules further
            // down the same brief. Reviewer personas are unaffected: their contract already reports
            // rather than changes.
            // Apply the vessel's project-profile persona override so per-project customization takes
            // effect. A read-only mission keeps its mode-aware output contract: the override customizes
            // the producing persona template, which that contract deliberately replaces.
            PersonaOverride? personaOverride = mission.IsReadOnlyMode
                ? null
                : await ResolvePersonaOverrideAsync(vessel, mission.Persona, token).ConfigureAwait(false);
            // A captain whose endpoint serves a small context window renders the Lean or Compact persona prompt; an
            // operator override that chooses a variant or a template wins, and an unknown window keeps the full prompt.
            if (!mission.IsReadOnlyMode)
            {
                int? servedContext = await ReadCaptainServedContextAsync(captain, token).ConfigureAwait(false);
                PersonaOverride? servedOverride = ServedContextPromptVariant.Apply(mission.Persona, personaOverride, servedContext,
                    _Settings.PromptVariantCompactMaxContextTokens, _Settings.PromptVariantLeanMaxContextTokens);
                if (!ReferenceEquals(servedOverride, personaOverride))
                    _Logging.Debug(_Header + "mission " + mission.Id + " renders the " + servedOverride!.PromptVariant
                        + " persona prompt for a " + servedContext + "-token served context");
                personaOverride = servedOverride;
            }

            // Every module that embeds the mission description reads this one bounded copy. The
            // metadata module embeds it, and so do the persona templates that restate the objective,
            // so bounding only one of them leaves the other free to carry an arbitrarily long
            // persisted description into the brief. The full description stays in the mission record.
            //
            // When the description is too long to embed whole, the full text is written into the dock as
            // bounded files and the elision marker names them, so the middle is cut from the brief but
            // never from what the captain can read.
            //
            // A handoff written on another runtime can name that runtime's instruction file, which this dock
            // never receives, so the copy the captain reads names this runtime's file instead.
            //
            // A Git Anchors block copied from an earlier stage's brief describes another checkout, and the brief
            // adds this dock's own block, so the copy is dropped.
            string? renderedDescription = mission.Description == null && (mission.TypedNotes == null || mission.TypedNotes.Count == 0)
                ? null
                : MissionNoteRenderer.Render(mission);
            string? briefDescription = RewriteBriefPaths(
                RetargetInstructionFileNames(StripInheritedGitAnchorsBlocks(renderedDescription), instructionsFileName, worktreePath, existingInstructionNames),
                _Settings.BriefPathRewrites);
            // A handoff embeds a bounded preview of a long earlier-stage report; the complete report is written
            // beside it, so the downstream stage reads every finding from its own checkout.
            List<ContextBriefFile> handoffOutputFiles = await BuildHandoffOutputFilesAsync(mission, token).ConfigureAwait(false);
            await WriteWorkspaceBriefFilesAsync(worktreePath, HandoffOutputFolder, handoffOutputFiles, token).ConfigureAwait(false);
            // A description cut at the handoff names the dock file of its complete text; that text is staged
            // with the same path rewrites, so the cut never removes anything the captain can read.
            List<ContextBriefFile> fullHandoffFiles = await BuildFullHandoffFilesAsync(
                mission,
                text => RewriteBriefPaths(RetargetInstructionFileNames(text, instructionsFileName, worktreePath, existingInstructionNames), _Settings.BriefPathRewrites) ?? text,
                token).ConfigureAwait(false);
            await WriteWorkspaceBriefFilesAsync(worktreePath, HandoffFullTextFolder, fullHandoffFiles, token).ConfigureAwait(false);
            // A description copied from another brief can tell the captain to read staged files this dock never
            // receives. Every such read points at the complete handoff text when one is staged, otherwise at the
            // inline text. The description files depend on the rewritten text, so the check runs on the files
            // that text produces.
            string? fullHandoffFirstFile = fullHandoffFiles.Count > 0 ? fullHandoffFiles[0].RelativePath : null;
            List<ContextBriefFile> descriptionFiles = BuildMissionDescriptionFiles(briefDescription);
            HashSet<string>? presentBriefPaths = await ReadOwnedBriefPathsAsync(briefDescription, worktreePath, token).ConfigureAwait(false);
            for (int pass = 0; pass < 2; pass++)
            {
                briefDescription = RewriteUnstagedBriefingReads(briefDescription, worktreePath, descriptionFiles, fullHandoffFirstFile, presentBriefPaths);
                descriptionFiles = BuildMissionDescriptionFiles(briefDescription);
            }
            await WriteWorkspaceBriefFilesAsync(worktreePath, MissionDescriptionFolder, descriptionFiles, token).ConfigureAwait(false);
            string boundedDescription = BoundMetadataDescription(briefDescription, descriptionFiles, fullHandoffFirstFile);
            templateParams["MissionDescription"] = boundedDescription;

            // The output contract is stated here and nowhere else in the brief. A read-only mission's persona
            // prompt IS its contract; a producing mission's persona template is followed by the code-owned
            // contract, because the template carries role guidance and the contract carries the rules the
            // stage is validated against.
            // A custom persona has no code-owned read-only contract, so a read-only mission gets the read-only role
            // header followed by the persona's own template as specialty guidance.
            string personaPrompt;
            if (mission.IsReadOnlyMode)
            {
                personaPrompt = MissionPromptBuilder.GetPersonaOutputContract(mission.Persona, mission.Mode, judgePrimaryLens);
                if (String.IsNullOrEmpty(personaPrompt))
                {
                    personaPrompt = MissionPromptBuilder.BuildReadOnlyCustomPersonaPrompt(mission.Persona, mission.Mode,
                        await ResolvePersonaPromptAsync(mission.Persona, templateParams, personaOverride, token).ConfigureAwait(false));
                }
            }
            else
            {
                personaPrompt = AppendOutputContract(
                    await ResolvePersonaPromptAsync(mission.Persona, templateParams, personaOverride, token).ConfigureAwait(false),
                    MissionPromptBuilder.GetPersonaOutputContract(mission.Persona, mission.Mode, judgePrimaryLens));
            }
            templateParams["PersonaPrompt"] = personaPrompt;

            content += ledger.Track("mission.metadata", await ResolveSectionAsync("mission.metadata", templateParams, token).ConfigureAwait(false));
            content += "\n";

            // Every staged input is written by now, so a _briefing path the description names that is not in
            // the dock is absent when the captain starts. Naming those once saves a search and a report each.
            string unstagedPaths = BuildUnstagedBriefingPathsSection(await FindUnstagedWorkspaceBriefingPathsAsync(briefDescription, worktreePath, token).ConfigureAwait(false));
            if (!String.IsNullOrEmpty(unstagedPaths))
            {
                content += ledger.Track("mission.unstaged_briefing_paths", unstagedPaths);
                content += "\n";
            }

            // A staged earlier-stage report keeps its exact bytes, so a foreign instruction filename in it is
            // named here with this runtime's file rather than rewritten.
            string stagedInstructionNames = BuildStagedInstructionFileNamesSection(handoffOutputFiles, instructionsFileName, worktreePath, existingInstructionNames);
            if (!String.IsNullOrEmpty(stagedInstructionNames))
            {
                content += ledger.Track("mission.staged_instruction_file_names", stagedInstructionNames);
                content += "\n";
            }

            string siblingCheckouts = await BuildSiblingCheckoutsSectionAsync(worktreePath, mission, vessel, captain, token).ConfigureAwait(false);
            if (!String.IsNullOrEmpty(siblingCheckouts))
            {
                content += ledger.Track("mission.sibling_checkouts", siblingCheckouts);
                content += "\n";
            }

            // Objective scope, supplied once when the voyage links an objective: the objective's own
            // scope, acceptance criteria, and non-goals are the definition of done. Previously a linked
            // objective never reached the captain as distinct context -- the mission description alone
            // had to stand in for it -- and the Judge had no acceptance criteria to review against.
            // Objective text is written on whatever runtime planned it, so it names this runtime's
            // instruction file the same way the description does.
            string objectiveScope = RewriteBriefPaths(
                RetargetInstructionFileNames(await BuildObjectiveScopeSectionAsync(mission, token).ConfigureAwait(false), instructionsFileName, worktreePath, existingInstructionNames),
                _Settings.BriefPathRewrites) ?? String.Empty;
            if (!String.IsNullOrEmpty(objectiveScope))
            {
                content += ledger.Track("mission.objective_scope", objectiveScope);
                content += "\n";
            }

            content += ledger.Track("mission.required_checks", await BuildRequiredChecksBriefAsync(mission, vessel, token, worktreePath).ConfigureAwait(false));
            content += "\n";

            // An Architect writes each mission's file list, so it is told which files the required checks read;
            // a gated file left out of every mission fails the gate of a mission that was not allowed to edit it.
            string gateInputs = await BuildGateInputsSectionAsync(mission, vessel, token).ConfigureAwait(false);
            if (!String.IsNullOrEmpty(gateInputs))
            {
                content += ledger.Track("mission.gate_inputs", gateInputs);
                content += "\n";
            }

            // An Architect is told how large the request measures and how many slices its plan may have.
            string sizing = await BuildArchitectSizingSectionAsync(mission, vessel, worktreePath, token).ConfigureAwait(false);
            if (!String.IsNullOrEmpty(sizing))
            {
                content += ledger.Track("mission.architect_sizing", sizing);
                content += "\n";
            }

            // A Judge whose commit already has a passing UnitTest Check cites it and runs only
            // focused tests; without one it runs the full suite. The section states which case applies, read
            // when the brief is written so a Judge re-run after its Checks resolve sees the current state.
            if (!mission.IsReadOnlyMode && PersonaCatalog.Matches(mission.Persona, PersonaCatalog.Judge))
            {
                content += ledger.Track(JudgeCheckEvidence.ModuleName, await BuildJudgeCheckEvidenceSectionAsync(mission, token).ConfigureAwait(false));
                content += "\n";
            }

            // Rules, context conservation, merge conflicts, progress signals -- from templates or hardcoded fallback.
            //
            // An Audit or Research mission gets the read-only rule set instead of the implementation
            // one. The modules dropped here are the ones a read-only captain cannot use: commit and push
            // rules and merge-conflict avoidance (nothing is edited). Keeping
            // them produces a brief that contradicts its own mission, which captains report as a conflict
            // rather than silently obeying.
            if (mission.IsReadOnlyMode)
            {
                // A criterion that needs a build or test run wins over the read-only default against running
                // them; the rules state that, so the captain is not forbidden to verify what it must meet.
                Objective? readOnlyObjective = await FindLinkedObjectiveAsync(mission, token).ConfigureAwait(false);
                bool criteriaRequireRuns = CriteriaRequireVerificationRuns(readOnlyObjective?.AcceptanceCriteria);
                content += ledger.Track("mission.rules_read_only", BuildReadOnlyRulesSection(mission.Mode, criteriaRequireRuns));
            }
            else
            {
                // Only a PullRequest landing needs the captain's branch on the remote. Every other
                // mode lands from the bare repo, so a captain push buys nothing and leaves a remote
                // branch behind: cleanup under the LocalOnly policy deletes locally and never touches
                // origin, and a LocalMerge vessel opens no PR, so no host-side auto-delete collects
                // it either. Telling the captain not to push is what keeps the remote from growing
                // one dead branch per mission forever.
                string rulesModule = RequiresCaptainPush(vessel, _Settings) ? "mission.rules" : "mission.rules_no_push";
                content += ledger.Track(rulesModule, await ResolveSectionAsync(rulesModule, templateParams, token).ConfigureAwait(false));
            }

            content += "\n";

            // Context conservation is mode-aware. The implementation module forbids reading any file
            // over 200 lines, which is right for an edit but wrong for an audit: a read-only captain
            // comparing whole files against a reference then greps and measures each file before
            // reading it anyway, spending three turns where one would do, and re-reads files it was
            // told not to hold. The read-only variant trades that rule for a file budget.
            if (mission.IsReadOnlyMode)
            {
                content += ledger.Track("mission.context_conservation_read_only", BuildReadOnlyContextConservationSection(mission.Mode));
            }
            else
            {
                content += ledger.Track("mission.context_conservation", await ResolveSectionAsync("mission.context_conservation", templateParams, token).ConfigureAwait(false));
            }

            // Independent tool calls can share one turn on every runtime Armada drives, but no module
            // said so, and captains issued one call per turn as a result. Built in code rather than
            // added to a template, so an existing stored template row cannot silently drop it.
            content += "\n";
            content += ledger.Track("mission.tool_batching", BuildToolBatchingSection());

            if (!mission.IsReadOnlyMode)
            {
                content += "\n";
                content += ledger.Track("mission.merge_conflict_avoidance", await ResolveSectionAsync("mission.merge_conflict_avoidance", templateParams, token).ConfigureAwait(false));
            }

            content += "\n";
            content += ledger.Track("mission.progress_signals", FilterRuntimeSignalsForPersona(
                await ResolveSectionAsync("mission.progress_signals", templateParams, token).ConfigureAwait(false),
                mission.Persona));

            // Papercuts apply to every mission mode: an audit meets stale docs and dead links exactly as
            // an implementation does. Judge and Architect are excluded -- a judge reports what it finds
            // through its verdict, and an architect emits mission blocks only.
            if (!PersonaCatalog.Matches(mission.Persona, PersonaCatalog.Judge) &&
                !PersonaCatalog.Matches(mission.Persona, PersonaCatalog.Architect))
            {
                content += "\n";
                content += ledger.Track("mission.papercuts", BuildPapercutsSection(PriorArtToolOffFor(_Settings.TypedDecisions, vessel)));
            }

            if (captain != null && captain.Runtime == AgentRuntimeEnum.Codex)
            {
                content += "\n";
                content += ledger.Track("mission.codex_shell", CodexShellSection);
            }

            // A native override file hides the repository's own AGENTS.md from the runtime (Codex loads
            // AGENTS.override.md instead of AGENTS.md in the same directory), so the generated override carries the
            // repository's AGENTS.md, else its CLAUDE.md, as project instructions. Neither file is ever written.
            if (!rootIsRepositoryInstructions && MissionPromptBuilder.IsNativeOverrideInstructionsFile(instructionsFileName))
            {
                foreach (string projectFile in MissionPromptBuilder.NativeOverrideProjectInstructionFiles)
                {
                    string projectPath = Path.Combine(worktreePath, projectFile);
                    if (!await WorkspaceFileExistsAsync(projectPath, token).ConfigureAwait(false)) continue;
                    string projectText = SanitizeExistingInstructions(await ReadWorkspaceTextAsync(projectPath, token).ConfigureAwait(false));
                    if (String.IsNullOrWhiteSpace(projectText) || IsGeneratedModelContextDump(projectText)) continue;
                    templateParams["ExistingClaudeMd"] = projectText;
                    content += ledger.Track("mission.existing_instructions_wrapper", await ResolveSectionAsync("mission.existing_instructions_wrapper", templateParams, token).ConfigureAwait(false));
                    break;
                }
            }

            // If there's an existing repository instruction file, preserve it as read-only
            // context and write Armada's generated mission file elsewhere. Do not overwrite
            // tracked root instruction files such as CLAUDE.md.
            if (rootIsRepositoryInstructions)
            {
                string existing = await ReadWorkspaceTextAsync(rootInstructionsPath, token).ConfigureAwait(false);
                string sanitizedExisting = SanitizeExistingInstructions(existing);

                // A root file that is itself a stale Armada model-context dump is not project
                // instructions and must not be re-fed to a captain. Such a file survives
                // SanitizeExistingInstructions because it carries no "Mission Instructions" header to
                // cut at, and it can reach tens of kilobytes of accumulated model context.
                if (IsGeneratedModelContextDump(sanitizedExisting))
                {
                    _Logging.Warn(_Header + "root instruction file " + rootInstructionsPath +
                        " looks like a stale Armada model-context dump (" + sanitizedExisting.Length +
                        " chars); not inlining it into the mission brief");
                }
                else if (!String.IsNullOrWhiteSpace(sanitizedExisting))
                {
                    if (!String.Equals(existing, sanitizedExisting, StringComparison.Ordinal))
                    {
                        _Logging.Info(_Header + "sanitized generated mission sections from existing instructions at " + rootInstructionsPath);
                    }

                    // When the runtime loads the root file by itself, inlining it here would deliver the
                    // same text twice. Point at it instead of repeating it.
                    if (MissionPromptBuilder.RuntimeAutoLoadsInstructionsFile(runtimeName))
                    {
                        content += ledger.Track("mission.existing_instructions_pointer",
                            "\n## Existing Project Instructions\n" +
                            "Your runtime already loaded `" + instructionsFileName + "` from the working directory. " +
                            "It holds the durable project rules for this repository and is not repeated here. " +
                            "Those rules apply; this mission brief wins on conflict.\n");
                    }
                    else
                    {
                        templateParams["ExistingClaudeMd"] = sanitizedExisting;
                        content += ledger.Track("mission.existing_instructions_wrapper", await ResolveSectionAsync("mission.existing_instructions_wrapper", templateParams, token).ConfigureAwait(false));
                    }
                }
            }

            // Total-budget backstop: if the assembled brief still exceeds the captain instruction
            // budget after every per-module cap, elide the largest content modules in place so no
            // mission ships an over-budget brief. The persona prompt, rules, and metadata skeleton are
            // never elided -- only the content-bearing modules that repeat vessel or mission context.
            int assembledBytes = System.Text.Encoding.UTF8.GetByteCount(content);
            List<KeyValuePair<string, int>> assembledModules = ledger.GetModulesLargestFirst();
            content = EnforceTotalBriefBudget(content, ledger, _Settings.CaptainInstructionByteBudget, boundedDescription);

            await WriteWorkspaceTextAsync(instructionsPath, content, token).ConfigureAwait(false);

            // Persist a stable copy outside the dock so the dashboard and APIs can still
            // show the generated mission instructions after the worktree is reclaimed.
            try
            {
                string instructionsSnapshotDir = Path.Combine(_Settings.LogDirectory, "instructions");
                Directory.CreateDirectory(instructionsSnapshotDir);
                string snapshotPath = Path.Combine(instructionsSnapshotDir, mission.Id + "." + instructionsFileName);
                await File.WriteAllTextAsync(snapshotPath, content).ConfigureAwait(false);

                // The memory files the brief lists are part of what the captain was sent; keep them beside
                // the instruction snapshot so a review can read exactly what was delivered.
                string descriptionSnapshotDir = Path.Combine(instructionsSnapshotDir, mission.Id + ".mission");
                if (Directory.Exists(descriptionSnapshotDir)) Directory.Delete(descriptionSnapshotDir, true);
                if (descriptionFiles.Count > 0)
                {
                    Directory.CreateDirectory(descriptionSnapshotDir);
                    foreach (ContextBriefFile descriptionFile in descriptionFiles)
                    {
                        await File.WriteAllTextAsync(Path.Combine(descriptionSnapshotDir, Path.GetFileName(descriptionFile.RelativePath)), descriptionFile.Content).ConfigureAwait(false);
                    }
                }

                string memorySnapshotDir = Path.Combine(instructionsSnapshotDir, mission.Id + ".memory");
                if (Directory.Exists(memorySnapshotDir)) Directory.Delete(memorySnapshotDir, true);
                if (memoryFiles.Count > 0)
                {
                    Directory.CreateDirectory(memorySnapshotDir);
                    foreach (ContextBriefFile memoryFile in memoryFiles)
                    {
                        await File.WriteAllTextAsync(Path.Combine(memorySnapshotDir, Path.GetFileName(memoryFile.RelativePath)), memoryFile.Content).ConfigureAwait(false);
                    }
                }
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not persist mission instructions snapshot for " + mission.Id + ": " + ex.Message);
            }

            // Ensure generated instruction and briefing artifacts are ignored locally so
            // agents do not commit Armada-owned context material. This does not hide
            // tracked files, so the write path above avoids modifying tracked root
            // instruction files in the first place.
            try
            {
                await AddWorkspaceExcludeAsync(worktreePath, instructionsRelativePath.Replace("\\", "/"), token).ConfigureAwait(false);
                await AddWorkspaceExcludeAsync(worktreePath, ".armada/instructions/", token).ConfigureAwait(false);
                await AddWorkspaceExcludeAsync(worktreePath, "_briefing/", token).ConfigureAwait(false);
            }
            catch (Exception ex) when (!HarborCheckoutAddress.IsHarbor(worktreePath))
            {
                _Logging.Warn(_Header + "could not update git exclude for " + instructionsFileName + ": " + ex.Message);
            }

            _Logging.Info(_Header + "generated mission instructions at " + instructionsPath);

            await RecordPromptBudgetAsync(mission, captain, ledger, instructionsRelativePath, content, memorySlimming, token).ConfigureAwait(false);
            await RecordPromptOverBudgetAsync(mission, captain, assembledBytes, assembledModules, ledger, content, token).ConfigureAwait(false);

            int finalBytes = System.Text.Encoding.UTF8.GetByteCount(content);
            if (finalBytes > _Settings.CaptainInstructionByteBudget)
                throw new InvalidOperationException("prompt_budget_exceeded: required instruction content is " + finalBytes
                    + " UTF-8 bytes; configured limit is " + _Settings.CaptainInstructionByteBudget
                    + ". No captain was launched. Keep required criteria and rules intact; revise the brief or its configured limit before retrying.");
        }

        /// <summary>
        /// Event type recorded when an assembled captain brief exceeds the instruction byte budget.
        /// </summary>
        internal const string PromptOverBudgetEventType = "mission.prompt_over_budget";

        /// <summary>
        /// Records a named warning event when the assembled brief exceeded the captain instruction byte budget,
        /// whether or not the total-budget backstop then brought it within the budget. The event names the
        /// assembled and written sizes, the budget, the largest modules as assembled, and every module the
        /// backstop shortened, so an operator can see what grew and what the captain lost. Telemetry never fails
        /// a dispatch, so every error is logged and swallowed.
        /// </summary>
        /// <param name="mission">Mission the instructions were generated for.</param>
        /// <param name="captain">Captain the instructions were generated for; may be null.</param>
        /// <param name="assembledBytes">UTF-8 size of the brief before the backstop ran.</param>
        /// <param name="assembledModules">Per-module sizes before the backstop ran, largest first.</param>
        /// <param name="ledger">Ledger after the backstop ran.</param>
        /// <param name="content">Final file content.</param>
        /// <param name="token">Cancellation token.</param>
        private async Task RecordPromptOverBudgetAsync(
            Mission mission,
            Captain? captain,
            int assembledBytes,
            List<KeyValuePair<string, int>> assembledModules,
            PromptModuleLedger ledger,
            string content,
            CancellationToken token)
        {
            int budget = _Settings.CaptainInstructionByteBudget;
            if (budget <= 0 || assembledBytes <= budget) return;

            try
            {
                int writtenBytes = System.Text.Encoding.UTF8.GetByteCount(content ?? "");
                List<string> elided = new List<string>();
                Dictionary<string, int> largest = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (KeyValuePair<string, int> entry in assembledModules)
                {
                    if (largest.Count < 5) largest[entry.Key] = entry.Value;
                    int after;
                    if (ledger.Modules.TryGetValue(entry.Key, out after) && after < entry.Value) elided.Add(entry.Key);
                }

                _Logging.Warn(_Header + "mission " + mission.Id + " brief assembled at " + assembledBytes +
                    " bytes, over the " + budget + " byte budget; written at " + writtenBytes + " bytes" +
                    (elided.Count > 0 ? " after shortening " + String.Join(", ", elided) : ""));

                ArmadaEvent evt = new ArmadaEvent(
                    PromptOverBudgetEventType,
                    "Instruction file assembled at " + assembledBytes + " bytes, over the " + budget + " byte budget");
                EventOwnerScope.ApplyFromMission(evt, mission);
                evt.EntityType = "mission";
                evt.EntityId = mission.Id;
                evt.CaptainId = captain?.Id;
                evt.MissionId = mission.Id;
                evt.VesselId = mission.VesselId;
                evt.VoyageId = mission.VoyageId;
                evt.Payload = JsonSerializer.Serialize(new
                {
                    MissionId = mission.Id,
                    Runtime = captain != null ? captain.Runtime.ToString() : null,
                    ByteBudget = budget,
                    AssembledBytes = assembledBytes,
                    WrittenBytes = writtenBytes,
                    StillOverBudget = writtenBytes > budget,
                    LargestModules = largest,
                    ShortenedModules = elided
                });
                await _Database.Events.CreateAsync(evt, token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not record over-budget warning for " + mission.Id + ": " + ex.Message);
            }
        }

        /// <summary>
        /// Appends the code-owned output contract to a producing persona's prompt under its own heading.
        /// Returns the prompt unchanged when the persona has no contract.
        /// </summary>
        /// <param name="personaPrompt">Rendered persona template.</param>
        /// <param name="outputContract">The persona's output contract, or empty.</param>
        /// <returns>The persona prompt followed by the contract.</returns>
        internal static string AppendOutputContract(string personaPrompt, string outputContract)
        {
            if (String.IsNullOrWhiteSpace(outputContract)) return personaPrompt ?? String.Empty;
            string prompt = (personaPrompt ?? String.Empty).TrimEnd();
            if (prompt.Contains(JudgeFindingTriage.OutputInstruction, StringComparison.Ordinal))
                outputContract = outputContract.Replace(JudgeFindingTriage.OutputInstruction, String.Empty, StringComparison.Ordinal);
            if (prompt.Length == 0) return "## Required Output Contract\n" + outputContract;
            return prompt + "\n\n## Required Output Contract\n" + outputContract;
        }

        /// <summary>
        /// Drops the Runtime Signals lines that belong to another persona: the verdict lines reach only a
        /// Judge, and the Architect line reaches only an Architect. Every other line is kept, so an
        /// operator-edited template keeps its own wording.
        /// </summary>
        /// <param name="section">Rendered runtime-signals section.</param>
        /// <param name="persona">Mission persona.</param>
        /// <returns>The section with only the lines this persona can use.</returns>
        internal static string FilterRuntimeSignalsForPersona(string section, string? persona)
        {
            if (String.IsNullOrEmpty(section)) return section ?? String.Empty;

            bool judge = PersonaCatalog.Matches(persona, PersonaCatalog.Judge);
            bool architect = PersonaCatalog.Matches(persona, PersonaCatalog.Architect);

            string[] lines = section.Split('\n');
            List<string> kept = new List<string>(lines.Length);
            foreach (string line in lines)
            {
                string trimmed = line.TrimStart();
                if (!judge && trimmed.StartsWith("- `[ARMADA:VERDICT]", StringComparison.Ordinal)) continue;
                if (!architect && trimmed.StartsWith("Architect missions", StringComparison.Ordinal)) continue;
                kept.Add(line);
            }

            return String.Join("\n", kept);
        }

        /// <summary>
        /// Persists what the admiral actually sent: the byte size of every module written into the generated
        /// instruction file plus the file total, as a mission.prompt_budget event. Warns when the file exceeds
        /// the configured budget. Telemetry must never fail a dispatch, so every error here is swallowed with
        /// a warning.
        /// </summary>
        /// <param name="mission">Mission the instructions were generated for.</param>
        /// <param name="captain">Captain the instructions were generated for; may be null.</param>
        /// <param name="ledger">Ledger populated while the file was assembled.</param>
        /// <param name="instructionsRelativePath">Dock-relative path the file was written to.</param>
        /// <param name="content">Final file content.</param>
        /// <param name="token">Cancellation token.</param>
        private async Task RecordPromptBudgetAsync(
            Mission mission,
            Captain? captain,
            PromptModuleLedger ledger,
            string instructionsRelativePath,
            string content,
            ContextBriefTelemetry? memorySlimming,
            CancellationToken token)
        {
            if (mission == null) throw new ArgumentNullException(nameof(mission));
            if (ledger == null) throw new ArgumentNullException(nameof(ledger));

            try
            {
                int fileBytes = System.Text.Encoding.UTF8.GetByteCount(content ?? "");
                int budget = _Settings.CaptainInstructionByteBudget;
                bool overBudget = budget > 0 && fileBytes > budget;

                List<KeyValuePair<string, int>> largestFirst = ledger.GetModulesLargestFirst();

                if (overBudget)
                {
                    string largest = largestFirst.Count > 0
                        ? largestFirst[0].Key + " at " + largestFirst[0].Value + " bytes"
                        : "no tracked module";
                    _Logging.Warn(_Header + "mission " + mission.Id + " instruction file is " + fileBytes +
                        " bytes, over the " + budget + " byte budget. Largest module: " + largest);
                }

                Dictionary<string, int> modules = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (KeyValuePair<string, int> entry in largestFirst) modules[entry.Key] = entry.Value;

                ArmadaEvent budgetEvent = new ArmadaEvent(
                    "mission.prompt_budget",
                    "Instruction file: " + fileBytes + " bytes across " + modules.Count + " modules");
                EventOwnerScope.ApplyFromMission(budgetEvent, mission);
                budgetEvent.EntityType = "mission";
                budgetEvent.EntityId = mission.Id;
                budgetEvent.CaptainId = captain?.Id;
                budgetEvent.MissionId = mission.Id;
                budgetEvent.VesselId = mission.VesselId;
                budgetEvent.VoyageId = mission.VoyageId;
                budgetEvent.Payload = JsonSerializer.Serialize(new
                {
                    MissionId = mission.Id,
                    Runtime = captain != null ? captain.Runtime.ToString() : null,
                    InstructionsRelativePath = instructionsRelativePath,
                    InstructionFileBytes = fileBytes,
                    TrackedModuleBytes = ledger.TotalBytes,
                    ModuleCount = modules.Count,
                    ByteBudget = budget,
                    OverBudget = overBudget,
                    Modules = modules,
                    // The brief-slimming accounting, present only when the flag was on for this brief,
                    // so the before/after cost of the slimmed memory section is measurable per persona.
                    // When it fell back to the full section, FellBack is true and the byte fields are
                    // whatever retrieval produced (all zero when none), so the fallback is not silent.
                    ContextSlimming = memorySlimming == null ? null : new
                    {
                        memorySlimming.Enabled,
                        memorySlimming.FellBack,
                        memorySlimming.FallbackReason,
                        memorySlimming.Degraded,
                        memorySlimming.CoreBytes,
                        memorySlimming.CoreCount,
                        memorySlimming.MustRetrieveBytes,
                        memorySlimming.MustRetrieveCount,
                        memorySlimming.LeafBytes,
                        memorySlimming.LeafCount,
                        memorySlimming.SectionBytes,
                        memorySlimming.FileCount,
                        memorySlimming.FileBytes,
                        memorySlimming.ReferenceLeafCount,
                        memorySlimming.LeafSortOutcome
                    }
                });

                await _Database.Events.CreateAsync(budgetEvent, token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not record prompt budget telemetry for " + mission.Id + ": " + ex.Message);
            }
        }

        /// <summary>
        /// Build the Objective Scope module for a mission whose voyage links an objective: the
        /// objective's own scope, acceptance criteria, and non-goals, supplied once, as the mission's
        /// definition of done. The Judge reviews against these criteria. Returns an empty string when
        /// the voyage links no objective or the lookup fails (a brief must never fail a dispatch).
        /// </summary>
        /// <param name="mission">Mission being briefed.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The Objective Scope section, or an empty string.</returns>
        /// <summary>
        /// Find the objective whose voyage list contains the mission's voyage. This is the one
        /// mission-to-objective lookup; the brief builder and the rescue gate both use it. Returns
        /// null when the mission has no voyage, the voyage links no objective, or the lookup fails.
        /// </summary>
        /// <param name="mission">Mission to resolve.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The linked objective, or null.</returns>
        private async Task<Objective?> FindLinkedObjectiveAsync(Mission? mission, CancellationToken token)
        {
            if (mission == null || String.IsNullOrEmpty(mission.VoyageId))
            {
                return null;
            }

            try
            {
                return await VoyageObjectiveResolver.ResolveAsync(_Database, mission.VoyageId, token).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                _Logging.Warn(_Header + "linked objective lookup failed for mission " + mission.Id + ": " + e.Message);
                return null;
            }
        }

        private async Task<string> BuildObjectiveScopeSectionAsync(Mission mission, CancellationToken token)
        {
            if (mission == null || String.IsNullOrEmpty(mission.VoyageId))
            {
                return String.Empty;
            }

            try
            {
                Objective? linked = await FindLinkedObjectiveAsync(mission, token).ConfigureAwait(false);
                if (linked == null)
                {
                    return String.Empty;
                }

                IReadOnlyList<string>? sliceCriteria = String.Equals(mission.Persona, "Judge", StringComparison.OrdinalIgnoreCase)
                    ? await ReadIntermediateSliceCriteriaAsync(mission, token).ConfigureAwait(false)
                    : null;
                System.Text.StringBuilder sb = new System.Text.StringBuilder();
                sb.Append("## Objective Scope (Definition of Done)\n\n");
                if (sliceCriteria != null)
                    sb.Append("This mission belongs to a linked objective. The objective below is the definition of done for the whole plan; this Judge reviews one intermediate slice of it:\n\n");
                else
                    sb.Append("This mission belongs to a linked objective. The objective below is the definition of done; work that does not meet it is not complete, and the Judge reviews against these acceptance criteria and non-goals:\n\n");
                sb.Append("**Title:** ").Append(linked.Title).Append("\n\n");
                sb.Append("**Objective id:** `").Append(linked.Id).Append("` (`get_objective` with no id returns the complete objective)\n\n");
                if (!String.IsNullOrWhiteSpace(linked.ParentObjectiveId))
                {
                    sb.Append("**Parent objective id:** `").Append(linked.ParentObjectiveId).Append("`\n\n");
                }
                if (ObjectiveTextLint.FindConflictingObjectiveIds(linked).Count > 0)
                {
                    sb.Append("Any other objective id the text calls current, parent or authorizing does not control.\n\n");
                }
                if (!String.IsNullOrWhiteSpace(linked.Description))
                {
                    sb.Append("**Scope:** ").Append(linked.Description.Trim()).Append("\n\n");
                }
                if (sliceCriteria != null)
                {
                    sb.Append("This Judge reviews an intermediate slice of the plan that serves this objective. Its acceptance walk is measured against the slice's own criteria below, not the objective's. The objective's criteria are owned by the Judge of the final slice, and an intermediate PASS does not complete the objective.\n\n");
                    sb.Append("**Slice acceptance criteria (this Judge's walk):**\n");
                    foreach (string ac in sliceCriteria) sb.Append("- ").Append(ac.Trim()).Append("\n");
                    sb.Append("\n");
                }
                else if (linked.AcceptanceCriteria != null && linked.AcceptanceCriteria.Count > 0)
                {
                    sb.Append("**Acceptance Criteria:**\n");
                    foreach (string ac in linked.AcceptanceCriteria)
                    {
                        if (!String.IsNullOrWhiteSpace(ac)) sb.Append("- ").Append(ac.Trim()).Append("\n");
                    }
                    sb.Append("\n");
                }
                if (linked.NonGoals != null && linked.NonGoals.Count > 0)
                {
                    sb.Append("**Non-Goals (out of scope):**\n");
                    foreach (string ng in linked.NonGoals)
                    {
                        if (!String.IsNullOrWhiteSpace(ng)) sb.Append("- ").Append(ng.Trim()).Append("\n");
                    }
                    sb.Append("\n");
                    sb.Append(BuildNonGoalPrecedenceLines(mission.Persona, linked.NonGoals));
                }
                return sb.ToString();
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not build objective scope for mission " + mission.Id + ": " + ex.Message);
                return String.Empty;
            }
        }

        /// <summary>
        /// Builds the shared-memory pointer. It names the index only and inlines no memory content:
        /// memory grows without bound, so inlining it would re-create the prompt bloat this module is
        /// measured against, and a captain can read the parts it needs. The path is emitted exactly as
        /// configured, so it must be the path as it resolves on the host the captain runs on.
        /// The wording must not contradict a repository instruction file the runtime auto-loads
        /// (a repo CLAUDE.md that names the active memory set): an absolute "do not read the whole
        /// tree" against an auto-loaded directive that says to read specific files reads as a
        /// contradiction the captain must resolve (probe papercut, 2026-08-09). Defer to the
        /// repository file instead.
        /// </summary>
        /// <param name="memoryRoot">Configured AI-Memory root path.</param>
        /// <param name="repoFolder">Real name of the vessel's folder under repos/, or null.</param>
        /// <param name="unresolvedReason">Why no folder resolved, or null. A reason other than "no match"
        /// (an ambiguous match, a root that cannot be probed) is stated in the brief.</param>
        /// <returns>The AI-Memory section.</returns>
        internal static string BuildAiMemorySection(string memoryRoot, string? repoFolder, string? unresolvedReason = null)
        {
            string root = (memoryRoot ?? "").TrimEnd('/', '\\');

            string scope;
            if (!String.IsNullOrEmpty(repoFolder))
            {
                scope = "This vessel's own memory is `" + root + "/repos/" + repoFolder + "/`. Read that as well.\n";
            }
            else if (String.IsNullOrEmpty(unresolvedReason) || unresolvedReason == MemoryFolderNoMatchReason)
            {
                scope = "This vessel has no folder under `" + root + "/repos/`, so there is nothing " +
                    "repository-specific to read.\n";
            }
            else
            {
                scope = "No memory folder under `" + root + "/repos/` was resolved for this vessel because " +
                    unresolvedReason + ". Do not guess one; read the shared set only.\n";
            }

            return
                "## Shared Memory\n" +
                "Durable, cross-mission knowledge for this fleet lives at `" + root + "`.\n" +
                "Read every file under `" + root + "/shared/`. The index there is a map and holds no rules, " +
                "so reading it alone tells you nothing.\n" +
                scope +
                "Do not read another repository's folder under `" + root + "/repos/`, and do not read the host " +
                "notes. Neither applies to this mission, and both cost you context you will want for the source.\n" +
                "If the repository instruction file (CLAUDE.md / AGENTS.md) names the memory files that load " +
                "for this runtime, follow it. " +
                "AI-Memory is the authoritative durable memory for this fleet; the runtime's own file-memory " +
                "protocol is not shared state, so do not write to it. " +
                "It is reference material, not authority: playbooks, vessel instructions, and this mission brief win on conflict.\n";
        }

        /// <summary>
        /// Dock-relative folder the full mission description is written to when the brief carries only a
        /// bounded copy of it.
        /// </summary>
        internal const string MissionDescriptionFolder = "_briefing/mission";

        /// <summary>
        /// Writes brief files into one dock folder, replacing any left by an earlier mission in the same
        /// dock. With no files it only removes the stale folder, so a brief never sits beside another
        /// mission's files.
        /// </summary>
        /// <param name="worktreePath">Dock worktree path.</param>
        /// <param name="folder">Dock-relative folder, using forward slashes.</param>
        /// <param name="files">Files to write; may be empty. Each path must lie under <paramref name="folder"/>.</param>
        /// <param name="token">Cancellation token.</param>
        internal static async Task WriteBriefFilesAsync(string worktreePath, string folder, List<ContextBriefFile> files, CancellationToken token = default)
        {
            if (String.IsNullOrEmpty(worktreePath)) return;

            string folderPath = Path.Combine(worktreePath, folder.Replace('/', Path.DirectorySeparatorChar));
            if (Directory.Exists(folderPath)) Directory.Delete(folderPath, true);
            if (files == null || files.Count == 0) return;

            Directory.CreateDirectory(folderPath);
            foreach (ContextBriefFile file in files)
            {
                string path = Path.Combine(worktreePath, file.RelativePath.Replace('/', Path.DirectorySeparatorChar));
                await File.WriteAllTextAsync(path, file.Content, token).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Folder under the data directory that holds each voyage's pinned memory.
        /// </summary>
        internal const string MemoryPinFolderName = "memory-pins";

        /// <summary>
        /// The files written into the dock's memory folder: the delivered memory files followed by the
        /// manifest of their bytes and SHA-256. Empty when the delivery has no files, so the full-section
        /// path writes no manifest.
        /// </summary>
        /// <param name="delivery">The memory delivery.</param>
        /// <returns>The files to write.</returns>
        internal static List<ContextBriefFile> BuildStagedMemoryFiles(ContextBriefDelivery delivery)
        {
            List<ContextBriefFile> staged = new List<ContextBriefFile>();
            if (delivery == null || delivery.Files == null || delivery.Files.Count == 0) return staged;
            staged.AddRange(delivery.Files);
            staged.Add(MemoryManifest.Build(delivery).ToFile());
            return staged;
        }

        /// <summary>
        /// The full mission description as bounded files, when it is too long to embed whole. Empty when the
        /// description fits the metadata module, so a short description never produces files.
        /// </summary>
        /// <param name="description">Persisted mission description.</param>
        /// <returns>The files, in reading order; empty when the description fits.</returns>
        internal static List<ContextBriefFile> BuildMissionDescriptionFiles(string? description)
        {
            if (String.IsNullOrEmpty(description) || description.Length <= _MaxMetadataDescriptionChars)
                return new List<ContextBriefFile>();
            return BriefFilePacker.Pack(MissionDescriptionFolder, "description", "Full mission description", description);
        }

        /// <summary>
        /// Build the AI-Memory part of the brief, through one seam whether or not brief slimming is on.
        ///
        /// With <paramref name="slimmingEnabled"/> FALSE it returns exactly
        /// <see cref="BuildAiMemorySection(string, string?, string?)"/> with no files and no telemetry. With
        /// it TRUE it delivers the always-on core plus the mission's retrieved leaves as bounded files in
        /// the dock, and a short section that lists them with a one-line fetch-tool pointer. It never tells
        /// the captain to read every file under shared/.
        ///
        /// When <paramref name="sortLeaves"/> is supplied it sorts the ranked leaves into read-first and
        /// reference material. A sort never removes a leaf; when it throws, every leaf stays read-first and
        /// the failure is recorded on the telemetry.
        ///
        /// Fail-safe: when the retrieval service is unavailable (no built index) or its result is
        /// degraded or empty of core, it falls back to the full memory section rather than shipping a
        /// captain fewer rules. A failure therefore degrades to the full section, never to less; the
        /// fallback is logged and recorded on the returned telemetry, never silent.
        /// </summary>
        /// <param name="slimmingEnabled">Whether the slimming flag is on for this brief.</param>
        /// <param name="retrieval">The built retrieval service, or null when no index was built.</param>
        /// <param name="memoryRoot">Configured AI-Memory root.</param>
        /// <param name="repoFolder">This vessel's folder under repos/, or null.</param>
        /// <param name="unresolvedReason">Why no folder resolved, or null.</param>
        /// <param name="persona">The mission persona, for leaf scoping. May be null.</param>
        /// <param name="vesselName">The vessel name, for leaf scoping and safety leaves. May be null.</param>
        /// <param name="query">The relevance query built from the mission. May be empty.</param>
        /// <param name="leafBudgetBytes">The ranked-leaf byte budget.</param>
        /// <param name="fetchToolEnabled">Whether to emit the on-demand fetch-tool pointer.</param>
        /// <param name="sortLeaves">Optional sorter for the ranked leaves. May be null.</param>
        /// <param name="logging">Optional logging for the fallback warning.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The section, the files to write, and the telemetry (null when slimming is off).</returns>
        internal static async Task<ContextBriefDelivery> BuildMemoryDeliveryAsync(
            bool slimmingEnabled,
            ContextRetrievalService? retrieval,
            string memoryRoot,
            string? repoFolder,
            string? unresolvedReason,
            string? persona,
            string? vesselName,
            string query,
            int leafBudgetBytes,
            bool fetchToolEnabled,
            Func<List<ContextChunk>, CancellationToken, Task<ContextLeafSort>>? sortLeaves,
            LoggingModule? logging,
            CancellationToken token = default)
        {
            if (!slimmingEnabled)
            {
                return new ContextBriefDelivery { Section = BuildAiMemorySection(memoryRoot, repoFolder, unresolvedReason) };
            }

            ContextBriefTelemetry t = new ContextBriefTelemetry { Enabled = true };

            ContextBriefDelivery FallBack(string reason)
            {
                logging?.Warn("[MissionService] brief slimming fell back to the full memory section: " + reason);
                t.FellBack = true;
                t.FallbackReason = reason;
                string full = BuildAiMemorySection(memoryRoot, repoFolder, unresolvedReason);
                t.SectionBytes = System.Text.Encoding.UTF8.GetByteCount(full);
                return new ContextBriefDelivery { Section = full, Telemetry = t };
            }

            if (retrieval == null) return FallBack("no built context index");

            ContextRetrievalResult result;
            try
            {
                ContextRetrievalRequest request = new ContextRetrievalRequest
                {
                    Query = query,
                    RequestingPersona = String.IsNullOrWhiteSpace(persona) ? null : persona,
                    Vessel = String.IsNullOrWhiteSpace(vesselName) ? null : vesselName,
                    MaxLeafBytes = leafBudgetBytes
                };

                result = retrieval.Retrieve(request);
            }
            catch (Exception ex)
            {
                // Retrieval never throws by contract, but the seam must not fail a dispatch on any
                // surprise: degrade to the full section.
                return FallBack("retrieval error: " + ex.Message);
            }

            // A degraded (internally failed) result, or one with no core, is not trusted for the
            // slimmed section: fall back to the full one. The full section names the whole tree,
            // so it is always at least as safe as any partial set.
            if (result == null || result.Core == null || result.Core.Count == 0)
                return FallBack("retrieval returned no core");
            if (result.Degraded)
            {
                t.Degraded = true;
                return FallBack("retrieval degraded" + (String.IsNullOrEmpty(result.Note) ? "" : ": " + result.Note));
            }

            HashSet<string>? referenceTopics = null;
            if (sortLeaves != null && result.Leaves != null && result.Leaves.Count > 0)
            {
                try
                {
                    ContextLeafSort sort = await sortLeaves(result.Leaves, token).ConfigureAwait(false);
                    referenceTopics = sort?.ReferenceTopics;
                    t.LeafSortOutcome = sort?.Outcome;
                }
                catch (Exception ex)
                {
                    // A sort only reorders reading; its failure keeps every leaf read-first.
                    logging?.Warn("[MissionService] memory leaf sort failed; every leaf stays read-first: " + ex.Message);
                    t.LeafSortOutcome = "error";
                }
            }

            ContextBriefDelivery delivery = ContextBriefRenderer.RenderDelivery(result, memoryRoot, repoFolder, fetchToolEnabled, referenceTopics);

            t.CoreCount = result.Core.Count;
            t.CoreBytes = result.Core.Sum(c => c.Bytes);
            t.MustRetrieveCount = result.MustRetrieve.Count;
            t.MustRetrieveBytes = result.MustRetrieve.Sum(c => c.Bytes);
            t.LeafCount = result.Leaves.Count;
            t.LeafBytes = result.Leaves.Sum(c => c.Bytes);
            t.ReferenceLeafCount = referenceTopics == null ? 0 : result.Leaves.Count(c => referenceTopics.Contains(c.Topic));
            t.SectionBytes = System.Text.Encoding.UTF8.GetByteCount(delivery.Section);
            t.FileCount = delivery.Files.Count;
            t.FileBytes = delivery.Files.Sum(f => f.Bytes);
            delivery.Telemetry = t;
            return delivery;
        }

        /// <summary>
        /// Build the relevance query for the slimmed memory section from the mission's title and
        /// description. Bounded so a very long persisted description does not dominate the query; the
        /// query only ranks leaves, so a prefix is sufficient.
        /// </summary>
        /// <param name="mission">The mission being briefed.</param>
        /// <returns>The query text, possibly empty.</returns>
        internal static string BuildMemoryRetrievalQuery(Mission mission)
        {
            if (mission == null) return "";
            string title = mission.Title ?? "";
            string description = mission.Description ?? "";
            string combined = (title + " " + description).Trim();
            const int maxQueryChars = 2000;
            if (combined.Length > maxQueryChars) combined = combined.Substring(0, maxQueryChars);
            return combined;
        }

        /// <summary>
        /// Renders the deferred-facts block: things about this vessel that cannot be fixed today and
        /// that a captain would otherwise trip over or re-derive.
        ///
        /// Every entry reads as "known, and being fixed under &lt;objective&gt;". It never reads as "this is
        /// normal", because a fact that reads as normal stops being fixed. An entry past its expiry is
        /// marked stale rather than dropped: a fact that quietly disappears cannot be told apart from
        /// one that was resolved.
        ///
        /// The block states its own entry count, so a list that is growing is visible as a regression
        /// rather than as adoption.
        /// </summary>
        /// <param name="facts">Entries that passed validation.</param>
        /// <param name="nowUtc">Current time, supplied so expiry is testable.</param>
        /// <returns>The section, or an empty string when there is nothing to state.</returns>
        internal static string BuildDeferredFactsSection(List<DeferredFact> facts, DateTime nowUtc)
        {
            if (facts == null || facts.Count == 0) return "";

            System.Text.StringBuilder builder = new System.Text.StringBuilder();
            builder.Append("## Known Deferred Facts (" + facts.Count + ")\n");
            builder.Append("These are known and already owned. Each names the objective that removes it. ");
            builder.Append("None of them is normal, and none of them is yours to fix in this mission ");
            builder.Append("unless the mission says so.\n\n");

            foreach (DeferredFact fact in facts)
            {
                if (fact.IsExpired(nowUtc))
                {
                    builder.Append("- STALE, unverified since " +
                        (String.IsNullOrEmpty(fact.LastVerifiedCommit) ? "an unrecorded commit" : "`" + fact.LastVerifiedCommit + "`") +
                        ": " + fact.Text + "\n");
                    builder.Append("  - Past its review date, so treat it as unknown rather than as current. " +
                        "Being fixed under " + fact.FixObjectiveId + ".\n");
                    continue;
                }

                builder.Append("- " + fact.Text + "\n");
                builder.Append("  - Known, and being fixed under " + fact.FixObjectiveId + ".");
                if (!String.IsNullOrEmpty(fact.LastVerifiedCommit))
                    builder.Append(" Last checked at `" + fact.LastVerifiedCommit + "`.");
                builder.Append("\n");
            }

            return BoundGitAnchorsSection(builder.ToString());
        }

        /// <summary>
        /// Reads and validates the vessel's deferred-facts file. Returns an empty list when the file is
        /// absent, which is the expected state: the list is meant to stay empty.
        /// </summary>
        /// <param name="memoryRoot">Configured AI-Memory root path.</param>
        /// <param name="repoFolder">Resolved folder for this vessel, or null.</param>
        /// <returns>Validated entries; never null.</returns>
        internal List<DeferredFact> LoadDeferredFacts(string? memoryRoot, string? repoFolder)
        {
            List<DeferredFact> accepted = new List<DeferredFact>();
            if (String.IsNullOrWhiteSpace(memoryRoot) || String.IsNullOrEmpty(repoFolder)) return accepted;

            try
            {
                string path = Path.Combine(memoryRoot!.TrimEnd('/', '\\'), "repos", repoFolder!, "deferred-facts.md");
                if (!File.Exists(path)) return accepted;

                List<string> refusals;
                DeferredFactsParser.Parse(File.ReadAllText(path), out accepted, out refusals);

                // A refused entry is an operator error, not a captain problem. It never reaches the
                // brief, and saying so in the log is what stops it being silently ignored for weeks.
                foreach (string refusal in refusals)
                {
                    _Logging.Warn(_Header + "deferred facts for " + repoFolder + ": " + refusal);
                }

                return accepted;
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not read deferred facts for " + repoFolder + ": " + ex.Message);
                return new List<DeferredFact>();
            }
        }

        /// <summary>
        /// Resolves the memory folder that belongs to one vessel, or null when the vessel has none.
        ///
        /// A captain told only to read the index picks folders by guesswork, and a captain that guesses
        /// reads another repository's memory: material that applies to nothing it is doing, paid for on
        /// every mission of every vessel. Name the one folder that is its own instead.
        /// </summary>
        /// <param name="memoryRoot">Configured AI-Memory root path.</param>
        /// <param name="vesselName">Vessel name.</param>
        /// <returns>The real folder name under repos/, or null when none resolves.</returns>
        internal static string? ResolveMemoryRepoFolder(string? memoryRoot, string? vesselName)
        {
            string? unresolvedReason;
            return ResolveMemoryRepoFolder(memoryRoot, vesselName, out unresolvedReason);
        }

        /// <summary>
        /// Resolves the memory folder that belongs to one vessel and reports why when none resolves.
        ///
        /// Folder names under repos/ are not required to match the vessel name's spelling, so both
        /// sides are reduced with <see cref="NormalizeMemoryRepoFolder"/> before they are compared, and
        /// the folder's real name is returned so every path built from it exists. When two or more
        /// folders reduce to the same key, none is chosen: picking one would hand a captain another
        /// repository's memory. A root that cannot be probed resolves to no folder rather than failing
        /// the dispatch.
        /// </summary>
        /// <param name="memoryRoot">Configured AI-Memory root path.</param>
        /// <param name="vesselName">Vessel name.</param>
        /// <param name="unresolvedReason">Null when a folder resolves; otherwise why none did.</param>
        /// <returns>The real folder name under repos/, or null when none resolves.</returns>
        internal static string? ResolveMemoryRepoFolder(string? memoryRoot, string? vesselName, out string? unresolvedReason)
        {
            unresolvedReason = null;
            if (String.IsNullOrWhiteSpace(memoryRoot))
            {
                unresolvedReason = "no AI-Memory root is configured";
                return null;
            }

            string candidate = NormalizeMemoryRepoFolder(vesselName);
            if (String.IsNullOrEmpty(candidate))
            {
                unresolvedReason = "the vessel name has no letters or digits to match against repos/";
                return null;
            }

            try
            {
                string reposPath = Path.Combine(memoryRoot.TrimEnd('/', '\\'), "repos");
                if (!Directory.Exists(reposPath))
                {
                    unresolvedReason = MemoryFolderNoMatchReason;
                    return null;
                }

                List<string> matches = new List<string>();
                foreach (string directory in Directory.GetDirectories(reposPath))
                {
                    string name = Path.GetFileName(directory);
                    if (String.IsNullOrEmpty(name) || name.StartsWith(".", StringComparison.Ordinal)) continue;
                    if (String.Equals(NormalizeMemoryRepoFolder(name), candidate, StringComparison.Ordinal)) matches.Add(name);
                }

                if (matches.Count == 1) return matches[0];

                if (matches.Count == 0)
                {
                    unresolvedReason = MemoryFolderNoMatchReason;
                    return null;
                }

                matches.Sort(StringComparer.Ordinal);
                unresolvedReason = "the vessel name matches " + matches.Count + " folders under repos/ (" +
                    String.Join(", ", matches) + "), so none was chosen";
                return null;
            }
            catch (Exception ex)
            {
                // A memory root that cannot be probed is not a reason to fail a dispatch. Name no folder,
                // which leaves the captain with the shared set only, and carry the reason.
                unresolvedReason = "the memory root could not be probed (" + ex.GetType().Name + ": " + ex.Message + ")";
                return null;
            }
        }

        /// <summary>
        /// Logs why a vessel has no AI-Memory folder, at most once per vessel per process. A missing
        /// folder is logged at Info because many vessels legitimately have none; an ambiguous match or
        /// an unreadable root is logged at Warn.
        /// </summary>
        /// <param name="vesselName">Vessel name.</param>
        /// <param name="unresolvedReason">Reason reported by the folder resolver, or null.</param>
        private void LogUnresolvedMemoryFolderOnce(string? vesselName, string? unresolvedReason)
        {
            if (!ClaimUnresolvedMemoryFolderLog(vesselName)) return;

            string reason = String.IsNullOrEmpty(unresolvedReason) ? MemoryFolderNoMatchReason : unresolvedReason!;
            string message = _Header + "no AI-Memory repository folder resolved for vessel " + vesselName + ": " + reason;
            if (reason == MemoryFolderNoMatchReason) _Logging.Info(message);
            else _Logging.Warn(message);
        }

        /// <summary>
        /// Returns true the first time it is called for a vessel name in this process, false after.
        /// </summary>
        /// <param name="vesselName">Vessel name.</param>
        /// <returns>True when the caller should log.</returns>
        internal static bool ClaimUnresolvedMemoryFolderLog(string? vesselName)
        {
            return _UnresolvedMemoryFolderLogged.TryAdd(vesselName ?? "", 0);
        }

        /// <summary>
        /// Reduces a name to the key used to match a vessel to its folder under repos/: lower case,
        /// letters and digits only, so "Some-Vessel", "SomeVessel" and "some-vessel" all become
        /// "somevessel". Both the vessel name and each folder name are reduced before comparison; the
        /// key itself is never used as a path.
        /// </summary>
        /// <param name="vesselName">Vessel or folder name.</param>
        /// <returns>The match key, or an empty string.</returns>
        internal static string NormalizeMemoryRepoFolder(string? vesselName)
        {
            if (String.IsNullOrWhiteSpace(vesselName)) return "";

            System.Text.StringBuilder builder = new System.Text.StringBuilder();
            foreach (char c in vesselName!)
            {
                if (Char.IsLetterOrDigit(c)) builder.Append(Char.ToLowerInvariant(c));
            }

            return builder.ToString();
        }

        /// <summary>
        /// Resolves the git facts a captain would otherwise discover itself: where its branch starts,
        /// what recently touched the paths the mission names, and whether the mission's subject terms
        /// already exist on the checkout.
        ///
        /// Resolution runs against the provisioned dock, which is a full worktree of the vessel
        /// repository at the mission's base. It never throws: an unresolved block states why it is
        /// empty, because a silently missing anchors section reads as "no prior art exists", which is
        /// a stronger claim than the admiral is entitled to make.
        ///
        /// The repository is probed once with a cheap command before any search runs. A search that
        /// cannot run and a search that found nothing are indistinguishable at the git exit code, so
        /// the probe is what separates them; without it a broken checkout would render as a
        /// "verified absent" line, which is a false fact stated with full confidence.
        /// </summary>
        /// <param name="worktreePath">Provisioned dock path.</param>
        /// <param name="mission">Mission whose subjects are resolved.</param>
        /// <param name="vessel">Vessel supplying the target branch.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>Resolved anchors, or an unresolved instance carrying the reason.</returns>
        private async Task<GitAnchors> ResolveGitAnchorsAsync(
            string worktreePath,
            Mission mission,
            Vessel vessel,
            CancellationToken token)
        {
            if (mission == null) throw new ArgumentNullException(nameof(mission));
            if (vessel == null) throw new ArgumentNullException(nameof(vessel));

            if (_Git == null) return GitAnchors.Unresolved("no git service is configured on this admiral");
            if (String.IsNullOrEmpty(worktreePath)) return GitAnchors.Unresolved("no dock path was available");

            GitAnchors anchors = new GitAnchors();
            anchors.TargetBranch = vessel.DefaultBranch ?? "";

            try
            {
                string? head = await _Git.GetHeadCommitHashAsync(worktreePath, token).ConfigureAwait(false);
                if (String.IsNullOrEmpty(head))
                {
                    return GitAnchors.Unresolved("the dock did not answer git rev-parse HEAD");
                }

                // At brief-generation time the dock has just been provisioned, so its HEAD is the
                // commit this mission's work starts from. Rendered abbreviated, to match the target tip
                // below: showing one full hash beside one short hash reads as two different commits.
                string? shortHead = await _Git.GetRevisionShaAsync(worktreePath, "HEAD", token).ConfigureAwait(false);
                anchors.BaseCommit = String.IsNullOrEmpty(shortHead) ? head! : shortHead!;

                // The target tip is resolved separately and is not always the same commit: a dock cut
                // from an older base lands through the merge queue against a target that has since
                // moved, which is how sibling commits have been dropped before. A captain that can see
                // both values can see that gap.
                if (!String.IsNullOrEmpty(anchors.TargetBranch))
                {
                    string? tip = await _Git.GetRevisionShaAsync(worktreePath, anchors.TargetBranch, token).ConfigureAwait(false);
                    anchors.TargetTip = tip ?? "";
                }

                string missionText = (mission.Title ?? "") + "\n" + (mission.Description ?? "");
                List<string> paths = ExtractGitAnchorPaths(missionText);
                List<string> terms = MissionSubjectExtractor.ExtractTerms(missionText);

                foreach (string path in paths)
                {
                    GitAnchorFileHistory history = new GitAnchorFileHistory();
                    history.Path = path;
                    history.ExistsOnRevision = await _Git.PathExistsOnRevisionAsync(
                        worktreePath, "HEAD", path, token).ConfigureAwait(false);

                    // A mission names a file the way a reader says it, which is usually a suffix of the
                    // tracked path. Reporting that name as absent states a false fact about a present
                    // file, and a captain that believes it writes a second copy of landed work. Resolve
                    // the suffix before concluding anything, and anchor the history on what git tracks.
                    if (!history.ExistsOnRevision)
                    {
                        string? resolved = await _Git.ResolveTrackedPathSuffixAsync(
                            worktreePath, "HEAD", path, token).ConfigureAwait(false);

                        if (!String.IsNullOrEmpty(resolved))
                        {
                            history.RequestedPath = path;
                            history.Path = resolved!;
                            history.ExistsOnRevision = true;
                        }
                        else
                        {
                            // A name several tracked paths end with is ambiguous, never absent.
                            TrackedPathMatch? match = await TryMatchTrackedPathAsync(worktreePath, "HEAD", path, token).ConfigureAwait(false);
                            if (match != null && String.IsNullOrEmpty(match.Path) && match.CandidateCount > 1)
                                history.MatchingPathCount = match.CandidateCount;
                            else
                                history.IsExternalSourceTree = MissionSubjectExtractor.IsExternalSourceTreePath(path);
                            if (!history.IsExternalSourceTree && history.MatchingPathCount == 0)
                                await ApplyAnchorPathFallbacksAsync(history, path, worktreePath, "HEAD", vessel, missionText, token).ConfigureAwait(false);
                        }
                    }

                    IReadOnlyList<GitAnchorCommit> commits = await _Git.GetCommitsTouchingPathAsync(
                        worktreePath, history.Path, MaxAnchorCommitsPerPath, token).ConfigureAwait(false);

                    history.Commits = new List<GitAnchorCommit>(commits);
                    anchors.Files.Add(history);
                }

                await AddCitationChecksAsync(anchors, missionText, worktreePath, "HEAD", vessel, token).ConfigureAwait(false);

                foreach (string term in terms)
                {
                    GitAnchorPriorArt priorArt = await _Git.SearchTrackedContentAsync(
                        worktreePath, term, MaxAnchorSampleLocations, token).ConfigureAwait(false);

                    anchors.PriorArt.Add(priorArt);
                }

                return anchors;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not resolve git anchors for mission " + mission.Id + ": " + ex.Message);

                // Keep whatever resolved before the failure and mark the block incomplete. Discarding
                // it would throw away correct facts, and the renderer states the shortfall rather than
                // presenting a half-finished block as a finished one.
                anchors.ResolutionError = "git anchor resolution failed: " + ex.Message;
                return anchors;
            }
        }

        /// <summary>
        /// Renders the git anchors block. The block states facts and points at locations; it never
        /// pastes file content, because the captain can read a named file far more cheaply than the
        /// brief can carry it.
        ///
        /// A negative prior-art result is rendered as explicitly as a positive one. Proving that
        /// something is absent is several turns of searching, and a captain that cannot prove it
        /// either duplicates landed work or stops to ask.
        /// </summary>
        /// <param name="anchors">Resolved anchors.</param>
        /// <param name="readOnly">True for an Audit or Research mission. The same facts are stated as things to
        /// report: an absent path is not "new work", and a subject term is not prior art to build on.</param>
        /// <returns>The git anchors section, or an empty string when there is nothing to state.</returns>
        internal static string BuildGitAnchorsSection(GitAnchors anchors, bool readOnly = false)
        {
            if (anchors == null) return "";

            System.Text.StringBuilder builder = new System.Text.StringBuilder();
            builder.Append("## Git Anchors\n");
            builder.Append("Resolved by the admiral at dispatch. These are facts about this checkout, ");
            builder.Append("supplied so you do not spend turns deriving them. Verify anything you intend to rely on.\n\n");

            // Nothing resolved: emit nothing. A block that says only "this failed" spends brief bytes
            // to leave the captain exactly where it started, and the absence of the section is the
            // state every captain already handles. The reason goes to the log and the budget
            // telemetry, where the operator reads it.
            if (!anchors.HasContent) return "";

            if (!String.IsNullOrEmpty(anchors.TargetBranch))
                builder.Append("- Target branch: `" + anchors.TargetBranch + "`\n");
            if (!String.IsNullOrEmpty(anchors.BaseCommit))
                builder.Append((readOnly ? "- This checkout's HEAD: `" : "- Your work starts at (this checkout's HEAD): `") + anchors.BaseCommit + "`\n");
            if (!String.IsNullOrEmpty(anchors.TargetTip))
            {
                builder.Append("- Target branch tip at dispatch: `" + anchors.TargetTip + "`\n");

                if (!String.IsNullOrEmpty(anchors.BaseCommit) &&
                    !IsSameCommit(anchors.BaseCommit, anchors.TargetTip))
                {
                    builder.Append("  - These differ: your checkout is not at the target tip. ");
                    builder.Append("Expect the landing to rebase or merge, and do not assume the tip's content is present here.\n");
                }
            }

            if (anchors.Files.Count > 0)
            {
                builder.Append("\n### Recent history of the paths this mission names\n");
                foreach (GitAnchorFileHistory file in anchors.Files)
                {
                    if (!file.ExistsOnRevision)
                    {
                        if (file.MatchingPathCount > 1)
                        {
                            builder.Append("- `" + file.Path + "` matches " + file.MatchingPathCount +
                                " tracked paths on this checkout; find the one meant before relying on it.\n");
                            continue;
                        }

                        if (file.IsExternalSourceTree && file.SiblingCheckout.Length > 0)
                        {
                            builder.Append("- `" + file.Path + "` is not tracked here; the sibling checkout `" + file.SiblingCheckout +
                                "` tracks it at its HEAD. Read it there; never create it in this repository.\n");
                            continue;
                        }

                        if (file.IsExternalSourceTree)
                        {
                            // A read-only sibling tree is absent from every checkout by design. Calling
                            // that new work tells a captain to create the source it was sent to read.
                            builder.Append("- `" + file.Path + "` is not tracked here and reads as a path in a " +
                                "sibling read-only source tree, which is provisioned beside the dock rather than in it. " +
                                "Read it there; never create it in this repository.\n");
                            continue;
                        }

                        if (file.UnverifiedSiblingCheckouts.Count > 0)
                        {
                            // A sibling that was not searched may hold the path, so absence is not established.
                            builder.Append("- `" + file.Path + "` is not tracked here. It may be a sibling path, not verified here: the sibling checkout" +
                                (file.UnverifiedSiblingCheckouts.Count == 1 ? " `" : "s `") + String.Join("`, `", file.UnverifiedSiblingCheckouts) +
                                "` could not be searched beside this dock. Do not treat it as absent" + (readOnly ? ".\n" : " or as new work.\n"));
                            continue;
                        }

                        if (CitedPathPrefix.IsBareName(file.Path))
                        {
                            // A bare name says where nothing is: the file may sit under a name or in a
                            // checkout the text does not give, so it is stated as not found, never as absent.
                            builder.Append("- `" + file.Path + "` is not found in this checkout or in a provisioned sibling checkout" +
                                (file.CitedWithLines
                                    ? ", but the text cites lines in it: find where that code lives now.\n"
                                    : (readOnly ? ".\n" : "; if the mission creates it, it is new work.\n")));
                            continue;
                        }

                        if (file.CitedWithLines)
                        {
                            // Cited lines name existing code, so the citation is out of date, not a file to create.
                            builder.Append("- `" + file.Path + "` does not exist on this checkout, but the text cites lines in it: " +
                                "the citation is stale, so find where that code lives now.\n");
                            continue;
                        }

                        builder.Append("- `" + file.Path + "` does not exist on this checkout." +
                            (readOnly ? "\n" : " It is new work, not an edit.\n"));
                        continue;
                    }

                    if (!String.IsNullOrEmpty(file.RequestedPath))
                    {
                        builder.Append("- `" + file.Path + "` (the mission names it `" + file.RequestedPath +
                            "`; the repository tracks it at the path above)\n");
                    }
                    else
                    {
                        builder.Append("- `" + file.Path + "`\n");
                    }
                    if (file.Commits.Count == 0)
                    {
                        builder.Append("  - no commit history found for this path\n");
                        continue;
                    }

                    foreach (GitAnchorCommit commit in file.Commits)
                    {
                        builder.Append("  - " + commit.ToBriefLine() + "\n");
                    }
                }
            }

            if (anchors.CitationIssues.Count > 0)
            {
                builder.Append("\n### Cited line ranges to recheck\n");
                foreach (string issue in anchors.CitationIssues)
                {
                    builder.Append("- " + issue + "\n");
                }
            }

            if (anchors.PriorArt.Count > 0)
            {
                builder.Append(readOnly
                    ? "\n### Tracked content for this mission's subject terms\n"
                    : "\n### Prior art for this mission's subject terms\n");
                foreach (GitAnchorPriorArt priorArt in anchors.PriorArt)
                {
                    if (!priorArt.Found)
                    {
                        // Named against the commit the search actually ran on, which is this
                        // checkout's HEAD. Attributing it to the target tip would overstate the
                        // claim whenever the dock was cut from an older base.
                        builder.Append("- `" + priorArt.Term + (readOnly ? "`: not found in tracked content as of `" : "`: VERIFIED ABSENT from tracked content as of `") +
                            (String.IsNullOrEmpty(anchors.BaseCommit) ? "this checkout" : anchors.BaseCommit) +
                            "`.\n");
                        continue;
                    }

                    builder.Append("- `" + priorArt.Term + "`: present in " + priorArt.MatchingFileCount +
                        (priorArt.MatchingFileCount == 1 ? " file" : " files"));

                    if (priorArt.SampleLocations.Count > 0)
                    {
                        builder.Append("; for example " + String.Join(", ", priorArt.SampleLocations));
                    }

                    builder.Append("\n");
                }
            }

            // A partial resolution must say so. Without this line the captain reads a block that
            // resolved paths but never finished searching as a complete one, and "no absent line for
            // my term" then reads as "my term is present" -- the exact wrong conclusion.
            if (!String.IsNullOrEmpty(anchors.ResolutionError))
            {
                builder.Append("\nINCOMPLETE: anchor resolution stopped early (" + anchors.ResolutionError + "). ");
                builder.Append("What is listed above is accurate. What is missing was never checked, ");
                builder.Append("so treat any subject absent from this block as unknown, not as absent from the repository.\n");
            }

            return BoundGitAnchorsSection(builder.ToString());
        }

        /// <summary>
        /// Reports whether two commit strings name the same commit when one is abbreviated and the other
        /// is not. Git hands back a full hash from rev-parse HEAD and a short one from rev-parse --short,
        /// so an ordinal comparison of the two calls the same commit different.
        ///
        /// That mattered in production: the anchors block told captains "your checkout is not at the
        /// target tip" on every dispatch where it WAS at the tip. A confident false statement is worse
        /// than no statement, because a captain plans around it.
        /// </summary>
        /// <param name="left">First commit string; full or abbreviated.</param>
        /// <param name="right">Second commit string; full or abbreviated.</param>
        /// <returns>True when either is a prefix of the other.</returns>
        internal static bool IsSameCommit(string? left, string? right)
        {
            if (String.IsNullOrEmpty(left) || String.IsNullOrEmpty(right)) return false;

            string shorter = left!.Length <= right!.Length ? left! : right!;
            string longer = left!.Length <= right!.Length ? right! : left!;

            // Git will not abbreviate below four characters, and a shorter prefix would start matching
            // unrelated commits. Treat anything shorter as not comparable rather than guessing.
            if (shorter.Length < 4) return false;

            return longer.StartsWith(shorter, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Caps the anchors block on a line boundary with a visible marker. The block is an aid, so it
        /// must never be the module that pushes a brief over budget; a truncated aid that says it was
        /// truncated is safe, while a silently cut one implies the list it shows is complete.
        /// </summary>
        /// <param name="section">Rendered section.</param>
        /// <returns>The section, capped.</returns>
        internal static string BoundGitAnchorsSection(string section)
        {
            if (String.IsNullOrEmpty(section)) return section ?? "";
            if (section.Length <= MaxGitAnchorsSectionChars) return section;

            string head = section.Substring(0, MaxGitAnchorsSectionChars);
            int lastNewline = head.LastIndexOf('\n');
            if (lastNewline > 0) head = head.Substring(0, lastNewline + 1);

            return head + "[git anchors truncated at " + MaxGitAnchorsSectionChars +
                " characters; run git log or git grep yourself for the rest]\n";
        }

        /// <summary>
        /// Whether this vessel's landing mode actually needs the captain to push its branch to origin.
        /// Only a PullRequest landing does: the PR is opened against the remote branch, so without the
        /// push there is nothing to review. LocalMerge, MergeQueue and None all land from the bare
        /// repository, where the captain's commit is already reachable.
        /// </summary>
        /// <remarks>
        /// This is a branch-accumulation control, not a convenience. A pushed branch outlives the
        /// mission: the cleanup paths honour BranchCleanupPolicy, and under LocalOnly they delete from
        /// the bare repo and leave origin alone. A LocalMerge vessel also never opens a PR, so the
        /// git host's own auto-delete-on-merge never fires. The remote therefore keeps one branch per
        /// mission, permanently, unless the push never happens.
        ///
        /// An unresolved mode returns true, preserving the historical instruction. The legacy boolean
        /// settings can still derive a PullRequest landing, and suppressing the push in that case
        /// would strand the branch with no way to open the PR.
        /// </remarks>
        /// <param name="vessel">The mission's vessel; may be null.</param>
        /// <param name="settings">Settings supplying the fallback landing mode.</param>
        /// <returns>True when the captain must push.</returns>
        internal static bool RequiresCaptainPush(Vessel? vessel, ArmadaSettings settings)
        {
            LandingModeEnum? resolved = vessel?.LandingMode ?? settings?.LandingMode;
            if (resolved == null)
            {
                return true;
            }
            return resolved.Value == LandingModeEnum.PullRequest;
        }

        /// <summary>
        /// Builds the line that follows a captain's own instructions in a read-only brief. It keeps the
        /// captain instructions and states that the read-only rules win over any edit, commit, or push
        /// order in them.
        /// </summary>
        /// <param name="mode">The mission mode; named in the text so the captain knows why.</param>
        /// <returns>The precedence line.</returns>
        internal static string BuildReadOnlyCaptainInstructionsNote(MissionModeEnum mode)
        {
            return "This is a " + mode + " mission. Where the captain instructions above ask you to edit, commit, " +
                "or push, the read-only rules in this brief take precedence.\n";
        }

        /// <summary>
        /// Builds the rule set for a mission whose deliverable is a report rather than a change. It
        /// replaces the implementation rules, which require commits and pushes, with the boundaries a
        /// read-only mission actually needs. It also states the completion contract explicitly, so a
        /// captain is not left inferring that producing nothing is a failure.
        /// </summary>
        /// <param name="mode">The mission mode; named in the text so the captain knows why.</param>
        /// <returns>The rules section.</returns>
        internal static string BuildReadOnlyRulesSection(MissionModeEnum mode)
        {
            return BuildReadOnlyRulesSection(mode, false);
        }

        /// <summary>
        /// Builds the read-only rule set. Read-only forbids changing the repository; by default it also forbids
        /// running builds and tests. When an acceptance criterion requires a build or test run, the criterion
        /// wins over that default and the section says so (<see cref="ReadOnlyVerificationRunRule"/>), so the
        /// captain is not told to meet a criterion it is forbidden to verify.
        /// </summary>
        /// <param name="mode">The mission mode; named in the text so the captain knows why.</param>
        /// <param name="criteriaRequireVerificationRuns">True when an acceptance criterion requires a build or test run.</param>
        /// <returns>The rules section.</returns>
        internal static string BuildReadOnlyRulesSection(MissionModeEnum mode, bool criteriaRequireVerificationRuns)
        {
            string runRule = criteriaRequireVerificationRuns
                ? "- " + ReadOnlyVerificationRunRule + "\n"
                : "- Do not run builds, tests, or any command that changes repository state.\n";
            return
                "## Rules (" + mode + " mission, read-only)\n" +
                "- This mission delivers a report. Do not edit, create, or delete repository files.\n" +
                "- Do not commit, stage, or push anything. Producing no commit is the expected outcome, not a failure.\n" +
                runRule +
                "- Read anything you need. Prefer targeted reads over broad exploration.\n" +
                "- Report exact evidence: file paths, line numbers, command output, and counts you actually observed.\n" +
                "- If a question cannot be answered from the evidence available, say so plainly rather than estimating.\n" +
                "- Work only within this worktree, except for paths this mission explicitly names.\n" +
                "- Put your findings in your final message. That message is the deliverable.\n" +
                "- Exit with code 0 on success.\n" +
                "- Use only ASCII characters in all output. No ANSI colour codes or terminal formatting.\n";
        }

        /// <summary>
        /// Builds the context-conservation rules for a mission whose deliverable is a report. The
        /// implementation module cannot be reused here. Its central rule -- never read a file over 200
        /// lines, grep for the section first -- assumes the captain needs one region of one file. An
        /// audit compares whole files against a reference, so the same rule makes the captain grep and
        /// measure a file before reading all of it regardless, turning one read into three turns, and
        /// makes it re-read files it was told not to retain. That module also tells the captain to
        /// commit when scope runs long, which a read-only mission cannot do.
        ///
        /// The budget is therefore expressed in files rather than lines. The mission's scope sets how
        /// much is read: a large file is read in chunks to its end, re-reading what compaction removed is
        /// allowed, and work the captain could not finish is reported as unfinished against the
        /// acceptance criteria rather than as a successful partial report.
        /// </summary>
        /// <param name="mode">The mission mode; named in the text so the captain knows why.</param>
        /// <returns>The context conservation section.</returns>
        internal static string BuildReadOnlyContextConservationSection(MissionModeEnum mode)
        {
            return
                "## Context Conservation (CRITICAL)\n" +
                "\n" +
                "Your context window is limited. When it fills, your runtime compacts earlier turns or stops " +
                "the process. The mission mode is " + mode + ", so spend the budget on the evidence the " +
                "mission requires, not on repeated measurement. These rules decide how you read; the " +
                "mission's own scope and acceptance criteria decide how much. Nothing here shortens a " +
                "mission that requires whole files or every listed file.\n" +
                "\n" +
                "1. **Read each file you need once, in full.** When your mission compares a file against a " +
                "reference, the whole file is what you need. Do not grep it, measure it, and then read it " +
                "anyway -- that costs three steps for one file's worth of evidence. A file too large for one " +
                "read is read in consecutive chunks to its end.\n" +
                "\n" +
                "2. **Do not re-read text you still hold.** Reading the next chunk of a file is not a re-read, " +
                "and neither is reading a region again after your runtime compacted it away. Record each " +
                "finding as you reach it, with its path and line numbers, so compaction does not cost you " +
                "the evidence.\n" +
                "\n" +
                "3. **Use grep instead of a read only when you want a specific value across many files.** " +
                "For a single named file you are going to analyze, read it.\n" +
                "\n" +
                "4. **Do not explore beyond the files your mission names.** Locate the paths you were " +
                "given, then stop searching and start reading.\n" +
                "\n" +
                "5. **If you cannot finish what the mission requires**, examine the files in the order the " +
                "mission lists and keep going until the work is done or you truly cannot continue. Then name " +
                "every file or region you did not examine, and mark each acceptance criterion they affect as " +
                "not met. An unfinished study is reported as unfinished: it is never a success, and an honest " +
                "boundary is still better than a guessed finding.\n";
        }

        /// <summary>
        /// Builds the tool-batching directive. Every runtime Armada drives can issue several
        /// independent tool calls in one turn, but nothing in the brief said so, and captains issued
        /// exactly one call per turn: a failed 96-turn audit made 95 tool calls. Turn count drives
        /// wall-clock time and provider request volume, so the omission was expensive.
        ///
        /// This is built in code rather than folded into the context-conservation template because the
        /// template can be overridden per deployment, and an existing stored row would silently drop a
        /// line appended to the seeded default.
        /// </summary>
        /// <returns>The tool batching section.</returns>
        internal static string BuildToolBatchingSection()
        {
            return
                "## Tool Batching\n" +
                "\n" +
                "Issue independent tool calls together in one step rather than one per step. If the next " +
                "call does not need the previous call's output, both belong in the same step.\n" +
                "\n" +
                "- Reading six files you already know the paths of is one step, not six.\n" +
                "- Several greps over different files are one step.\n" +
                "- A command whose input is the previous command's output must wait. Nothing else must.\n" +
                "- Keep each batch small enough that you can read every result in full; split a batch whose " +
                "combined output could be cut off by the reader's page or line limit.\n" +
                "\n" +
                "This reduces the number of round trips the mission needs. It does not change what you " +
                "read or how carefully you work.\n";
        }

        /// <summary>
        /// Builds the papercut directive. A captain that meets broken friction -- a stale doc, a dead
        /// link, a brief that contradicts itself, a missing sibling repository -- works around it and
        /// says nothing, so the next captain on the same vessel pays the same cost again. This asks for
        /// one line per problem and forbids fixing it out of scope, which keeps the report cheap and the
        /// diff clean.
        ///
        /// Built in code for the same reason as the tool-batching section: a stored template row that
        /// predates this module would silently drop it.
        /// </summary>
        /// <summary>
        /// Builds the playbook wrapper for a read-only mission. The stock wrapper calls its content
        /// required reading, but vessel playbooks describe implementation workflows (code style,
        /// test conventions) and often carry validation commands a read-only mission is forbidden to
        /// run; probe captains reported that as a delivered-unresolved contradiction (2026-08-10).
        /// The read-only wrapper demotes the playbooks to reference material and states the
        /// precedence explicitly.
        /// </summary>
        /// <param name="playbooksMarkdown">Rendered playbook content.</param>
        /// <returns>The read-only playbook wrapper section.</returns>
        internal static string BuildReadOnlyPlaybooksWrapperSection(string playbooksMarkdown)
        {
            return
                "## Playbooks\n" +
                "The playbooks below describe implementation workflows (code style, test conventions) and may " +
                "name validation commands. This is a report-only mission: read what applies, skip the rest, " +
                "and the mission rules win on conflict.\n" +
                "\n" +
                playbooksMarkdown;
        }

        /// <returns>The papercut section.</returns>
        internal static string BuildPapercutsSection()
        {
            return BuildPapercutsSection(false);
        }

        /// <summary>
        /// Builds the papercut directive. An unavailable typed-decision answer is expected on some vessels and
        /// content, so the section says it is not friction; where the prior-art tool is off for the whole vessel
        /// it says so by name, because the role text asks for that call when the tool is available.
        /// </summary>
        /// <param name="priorArtOff">True when <c>armada_check_prior_art</c> answers unavailable for every call on this vessel.</param>
        /// <returns>The papercut section.</returns>
        internal static string BuildPapercutsSection(bool priorArtOff)
        {
            return
                "## Papercuts\n" +
                "\n" +
                "Report friction you meet. Do not work around it silently. One line each, on its own line:\n" +
                "\n" +
                "`[ARMADA:PAPERCUT] {\"category\":\"MissingDoc\",\"severity\":\"Low\",\"title\":\"one line\",\"detail\":\"optional\",\"path\":\"optional/file.cs\"}`\n" +
                "\n" +
                "- Categories: BriefContradiction, ToolFailure, MissingDoc, BrokenLink, RepoFriction, " +
                "TestFlake, EnvSetup, PlatformBug, Other. Severity: Low, Medium, High.\n" +
                "- Report it, do not fix it. A fix outside your scope is a merge conflict for another captain.\n" +
                "- Never block on a papercut. Report it and continue.\n" +
                "- Your own assigned work is not a papercut. Report what made the work harder than it needed to be.\n" +
                (priorArtOff
                    ? "- `armada_check_prior_art` answers `unavailable` for this vessel. Skip it and search the checkout; that is not a papercut.\n"
                    : "- A typed-decision tool can answer `unavailable` for some content. Continue without it; that is not a papercut.\n") +
                "- No credentials, tokens, or absolute host paths. Ten per mission at most.\n";
        }

        /// <summary>
        /// Builds the code-retrieval guidance. The staged context pack is a plain file in the dock and
        /// needs no tooling to read; when it is absent or incomplete, ordinary file search is the
        /// fallback. The guidance stays useful when a deployment explicitly disables captain MCP.
        /// </summary>
        /// <param name="worktreePath">Dock worktree path.</param>
        /// <param name="mission">Mission the pack was generated for.</param>
        /// <returns>The code-retrieval section.</returns>
        private async Task<string> BuildCodeRetrievalSectionAsync(string worktreePath, Mission mission, CancellationToken token)
        {
            string contextPackPath = Path.Combine(worktreePath, "_briefing", "context-pack.md");
            bool hasPack = await WorkspaceFileExistsAsync(contextPackPath, token).ConfigureAwait(false);

            string content = "## Code Index Context\n";
            if (hasPack)
            {
                content += "A generated code-index context pack is staged at `_briefing/context-pack.md`. " +
                    "Read it before broad code search.\n";
                string checkoutState = "Context pack checkout: unverified. The pack metadata or dock HEAD could not be verified.\n";
                try
                {
                    string pack = await ReadWorkspaceTextAsync(contextPackPath, token, bounded: true).ConfigureAwait(false);
                    const string startPrefix = "Start commit (the mission checkout; assigned files marked as read at the start commit): ";
                    const string indexPrefix = "Indexed commit (related evidence and assigned files taken from the index): ";
                    string[] lines = pack.Replace("\r\n", "\n").Split('\n');
                    string[] starts = lines.Where(line => line.StartsWith(startPrefix, StringComparison.Ordinal)).ToArray();
                    string[] indexes = lines.Where(line => line.StartsWith(indexPrefix, StringComparison.Ordinal)).ToArray();
                    string? head = _Git == null ? null : await _Git.GetHeadCommitHashAsync(worktreePath, token).ConfigureAwait(false);
                    if (starts.Length == 1 && indexes.Length == 1)
                    {
                        string start = starts[0].Substring(startPrefix.Length).Trim();
                        string indexed = indexes[0].Substring(indexPrefix.Length).Trim();
                        bool FullCommit(string? value) => value != null && (value.Length == 40 || value.Length == 64)
                            && value.All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F'));
                        if (FullCommit(start) && FullCommit(indexed) && FullCommit(head))
                        {
                            bool matches = String.Equals(start, head, StringComparison.OrdinalIgnoreCase);
                            checkoutState = "Context pack checkout: " + (matches ? "current." : "stale.")
                                + " Recorded start: " + start + "; actual dock HEAD: " + head + ". "
                                + "Indexed commit: " + indexed + ". Verify indexed evidence against the checkout.\n";
                        }
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception)
                {
                    // A missing, oversized, invalid or unreadable pack cannot establish freshness.
                    // Preserve its bytes and keep the ordinary-search fallback in the guidance.
                }
                content += checkoutState;
            }
            else
            {
                content += "No `_briefing/context-pack.md` is staged in this dock. " +
                    "Use ordinary file search, scoped as narrowly as the task allows.\n";
            }

            content +=
                "\n" +
                "Treat the pack as discovery evidence, not authority. Playbooks, vessel instructions, " +
                "project instructions, and this mission brief win on conflict.\n" +
                "\n" +
                "Snippets may reflect the default branch and must be verified against the current branch before editing.\n" +
                "\n" +
                "If the pack is absent or misses material files, search the worktree directly and record the miss " +
                "in the `Pack:` line, not as a papercut.\n" +
                "\n" +
                "Final report must include one `Pack:` line: `read before search`, `search before read`, " +
                "`not staged`, or `miss`, with a short reason.\n";

            return content;
        }

        /// <summary>
        /// Builds the code-retrieval goal quoted in the Code Index instructions. This is a semantic
        /// search query, not a restatement of the brief: the full description already appears verbatim
        /// under Mission Instructions, so embedding it here repeated the entire brief in every captain's
        /// prompt and diluted the retrieval signal with acceptance criteria and non-goals. Capped to the
        /// leading intent, single-line.
        /// </summary>
        /// <param name="mission">Mission whose retrieval goal is being built.</param>
        internal static string BuildCodeRetrievalGoal(Mission mission)
        {
            string title = (mission.Title ?? "").Trim();
            string description = (mission.Description ?? "").Trim();

            string goal;
            if (String.IsNullOrWhiteSpace(description)) goal = title;
            else if (String.IsNullOrWhiteSpace(title)) goal = description;
            else goal = title + " -- " + description;

            goal = goal.Replace("\r", " ").Replace("\n", " ");
            return TruncateRetrievalGoal(goal, _MaxCodeRetrievalGoalLength);
        }

        /// <summary>
        /// Truncates a retrieval goal at a word boundary when one falls in the back half of the budget,
        /// otherwise hard-cuts. Returns the input unchanged when it already fits.
        /// </summary>
        /// <param name="goal">Goal text.</param>
        /// <param name="maxLength">Maximum characters to keep.</param>
        internal static string TruncateRetrievalGoal(string? goal, int maxLength)
        {
            if (String.IsNullOrEmpty(goal)) return "";
            if (goal!.Length <= maxLength) return goal;

            int cut = goal.LastIndexOf(' ', Math.Min(maxLength, goal.Length - 1));
            if (cut < maxLength / 2) cut = maxLength;
            return goal.Substring(0, cut).TrimEnd() + " ...";
        }

        /// <summary>
        /// Loads rows from mission_playbook_snapshots. Those snapshots are persisted at dispatch time from the merged mission selections (see AdmiralService playbook persistence); instruction Markdown is assembled here, not recomputed solely from voyage-level voyage_playbooks lists.
        /// </summary>
        private async Task<List<MissionPlaybookSnapshot>> LoadMissionPlaybookSnapshotsAsync(Mission mission, CancellationToken token)
        {
            if (mission == null) throw new ArgumentNullException(nameof(mission));
            if (mission.PlaybookSnapshots != null && mission.PlaybookSnapshots.Count > 0)
                return mission.PlaybookSnapshots;

            if (String.IsNullOrEmpty(mission.Id))
                return new List<MissionPlaybookSnapshot>();

            List<MissionPlaybookSnapshot> snapshots = await _Database.Playbooks
                .GetMissionSnapshotsAsync(mission.Id, token)
                .ConfigureAwait(false);
            mission.PlaybookSnapshots = snapshots;
            return snapshots;
        }

        private async Task<string> RenderSelectedPlaybooksMarkdownAsync(
            string worktreePath,
            Mission mission,
            List<MissionPlaybookSnapshot> snapshots,
            CancellationToken token)
        {
            if (String.IsNullOrEmpty(worktreePath)) throw new ArgumentNullException(nameof(worktreePath));
            if (mission == null) throw new ArgumentNullException(nameof(mission));
            if (snapshots == null || snapshots.Count == 0) return String.Empty;

            List<string> sections = new List<string>();
            bool snapshotStateChanged = false;

            for (int i = 0; i < snapshots.Count; i++)
            {
                MissionPlaybookSnapshot snapshot = snapshots[i];

                // A playbook whose body is only a heading, or a "no accepted notes yet"
                // placeholder, costs the captain a read (or prompt tokens) to learn nothing.
                if (!HasSubstantivePlaybookContent(snapshot.Content)) continue;

                string header = "### " + snapshot.FileName;
                string? description = String.IsNullOrWhiteSpace(snapshot.Description) ? null : snapshot.Description.Trim();

                switch (snapshot.DeliveryMode)
                {
                    case PlaybookDeliveryModeEnum.InstructionWithReference:
                        string resolvedPath = HarborCheckoutAddress.IsHarbor(worktreePath)
                            ? await MaterializeOwnedReferencePlaybookAsync(worktreePath, snapshot, i, token).ConfigureAwait(false)
                            : await MaterializeReferencePlaybookAsync(mission, snapshot, i, token).ConfigureAwait(false);
                        if (!String.Equals(snapshot.ResolvedPath, resolvedPath, StringComparison.Ordinal))
                        {
                            snapshot.ResolvedPath = resolvedPath;
                            snapshot.WorktreeRelativePath = null;
                            snapshotStateChanged = true;
                        }

                        sections.Add(
                            header + "\n" +
                            (description != null ? description + "\n" : "") +
                            "Read and follow this playbook at `" + resolvedPath + "`.");
                        break;

                    case PlaybookDeliveryModeEnum.AttachIntoWorktree:
                        (string attachedPath, string relativePath) = await MaterializeWorktreePlaybookAsync(
                            worktreePath,
                            snapshot,
                            i,
                            token).ConfigureAwait(false);
                        if (!String.Equals(snapshot.ResolvedPath, attachedPath, StringComparison.Ordinal) ||
                            !String.Equals(snapshot.WorktreeRelativePath, relativePath, StringComparison.Ordinal))
                        {
                            snapshot.ResolvedPath = attachedPath;
                            snapshot.WorktreeRelativePath = relativePath;
                            snapshotStateChanged = true;
                        }

                        sections.Add(
                            header + "\n" +
                            (description != null ? description + "\n" : "") +
                            "Read and follow this attached playbook at `" + relativePath.Replace("\\", "/") + "`.");
                        break;

                    default:
                        sections.Add(
                            header + "\n" +
                            (description != null ? description + "\n\n" : "") +
                            snapshot.Content.TrimEnd());
                        break;
                }
            }

            if (snapshotStateChanged)
            {
                await _Database.Playbooks.SetMissionSnapshotsAsync(mission.Id, snapshots, token).ConfigureAwait(false);
            }

            return String.Join("\n\n", sections);
        }

        private async Task RewireDependencyAsync(Mission mission, Mission original, Mission replacement, CancellationToken token)
        {
            _Logging.Info(_Header + "mission " + mission.Id + " dependency " + original.Id + " (" + original.Status + ") was replaced by rescue stage "
                + replacement.Id + "; waiting on the replacement");
            mission.DependsOnMissionId = replacement.Id;
            mission.LastUpdateUtc = DateTime.UtcNow;
            await _Database.Missions.UpdateAsync(mission, token).ConfigureAwait(false);
            try
            {
                ArmadaEvent evt = new ArmadaEvent("mission.dependency_rewired",
                    "Mission " + mission.Id + " now depends on rescue stage " + replacement.Id + " in place of " + original.Status + " mission " + original.Id + ".");
                evt.TenantId = mission.TenantId;
                evt.UserId = mission.UserId;
                evt.EntityType = "mission";
                evt.EntityId = mission.Id;
                evt.MissionId = mission.Id;
                evt.VesselId = mission.VesselId;
                evt.VoyageId = mission.VoyageId;
                evt.Payload = JsonSerializer.Serialize(new
                {
                    originalDependencyId = original.Id,
                    originalStatus = original.Status.ToString(),
                    originalVoyageId = original.VoyageId,
                    replacementId = replacement.Id,
                    replacementVoyageId = replacement.VoyageId,
                    persona = replacement.Persona
                });
                await _Database.Events.CreateAsync(evt, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                _Logging.Warn(_Header + "could not record dependency rewire event for mission " + mission.Id + ": " + ex.Message);
            }
        }

        /// <summary>
        /// Returns true when a mission status satisfies a downstream dependency. PullRequestOpen
        /// counts because the captain branch is finalized and pushed at PR-open time.
        /// </summary>
        /// <param name="status">Upstream mission status.</param>
        internal static bool IsDependencySatisfyingStatus(MissionStatusEnum status)
        {
            return status == MissionStatusEnum.Complete
                || status == MissionStatusEnum.WorkProduced
                || status == MissionStatusEnum.PullRequestOpen;
        }

        /// <summary>
        /// Returns true when a sibling belongs to the same parallel stage group as the dependency:
        /// same voyage, same upstream dependency, and the same pipeline stage order. All three are
        /// required. Architect fan-out clones downstream chains whose stages share both voyage and
        /// upstream dependency, so StageOrder is what separates "parallel stages of one chain" from
        /// "cloned chains that must run independently". A mission with no StageOrder did not come from
        /// a pipeline stage and never participates in a barrier.
        /// </summary>
        /// <param name="sibling">Candidate sibling mission.</param>
        /// <param name="dependency">The mission named by the dependent's DependsOnMissionId.</param>
        internal static bool IsParallelStageSibling(Mission sibling, Mission dependency)
        {
            if (sibling == null || dependency == null) return false;
            if (!dependency.StageOrder.HasValue || !sibling.StageOrder.HasValue) return false;
            if (sibling.StageOrder.Value != dependency.StageOrder.Value) return false;
            if (!String.Equals(sibling.VoyageId, dependency.VoyageId, StringComparison.Ordinal)) return false;
            return String.Equals(sibling.DependsOnMissionId, dependency.DependsOnMissionId, StringComparison.Ordinal);
        }

        /// <summary>
        /// Returns true when a sibling holds the barrier for the dependency's group: it is a parallel
        /// stage sibling and, when both missions carry a stage chain identity, the identities match.
        /// Independent root chains of one voyage share voyage, upstream dependency and stage order,
        /// so the identity is what keeps one chain's cancelled root from holding another chain's
        /// reviewer. A mission without an identity keeps the conservative grouping of
        /// <see cref="IsParallelStageSibling"/>.
        /// </summary>
        /// <param name="sibling">Candidate sibling mission.</param>
        /// <param name="dependency">The mission named by the dependent's DependsOnMissionId.</param>
        internal static bool IsBarrierSibling(Mission sibling, Mission dependency)
        {
            if (!IsParallelStageSibling(sibling, dependency)) return false;
            if (String.IsNullOrEmpty(sibling.StageChainId) || String.IsNullOrEmpty(dependency.StageChainId)) return true;
            return String.Equals(sibling.StageChainId, dependency.StageChainId, StringComparison.Ordinal);
        }

        /// <summary>
        /// Returns true when every sibling in the dependency's parallel stage group has reached a
        /// satisfying status. The dependency itself is checked by the caller. Sequential pipelines put
        /// one stage per order, so their groups have a single member and this is always true.
        /// </summary>
        /// <param name="mission">Mission awaiting assignment.</param>
        /// <param name="dependency">The mission named by DependsOnMissionId.</param>
        /// <param name="token">Cancellation token.</param>
        private async Task<bool> DependencyGroupSatisfiedAsync(Mission mission, Mission dependency, CancellationToken token)
        {
            if (!dependency.StageOrder.HasValue || String.IsNullOrEmpty(dependency.VoyageId)) return true;

            List<Mission> voyageMissions = await _Database.Missions
                .EnumerateByVoyageAsync(dependency.VoyageId, token).ConfigureAwait(false);

            foreach (Mission sibling in voyageMissions)
            {
                if (sibling == null) continue;
                if (String.Equals(sibling.Id, dependency.Id, StringComparison.Ordinal)) continue;
                if (String.Equals(sibling.Id, mission.Id, StringComparison.Ordinal)) continue;
                if (!IsBarrierSibling(sibling, dependency)) continue;

                if (!await CanAdmitAutomaticWorkAsync(sibling, MissionAutomaticActionEnum.DependentAdmission, token).ConfigureAwait(false))
                    return false;

                if (!IsDependencySatisfyingStatus(sibling.Status) || GeneratedArtifactReviewRule.IsAwaitingApproval(sibling))
                {
                    _Logging.Debug(_Header + "mission " + mission.Id + " waiting on parallel sibling " +
                        sibling.Id + " (stage " + sibling.StageOrder + ", " + sibling.Status + ")");
                    return false;
                }
            }

            return true;
        }

        /// <summary>
        /// Returns true when a mission with this persona is REQUIRED to produce a code diff, so that an
        /// empty diff is a hard failure rather than a legitimate no-op. Only the Worker persona (the
        /// primary code producer, and the null/default per <see cref="Mission.Persona"/>) must produce
        /// changes. Architect emits stdout mission markers, and reviewer personas (Judge, TestEngineer,
        /// *Analyst, *Reviewer, etc.) approve or reject without committing, so an empty diff from them
        /// is a legitimate successful no-op. Kept in step with the landing gate in MissionLandingHandler
        /// so the completion-time check and the landing check cannot disagree.
        /// </summary>
        /// <param name="persona">Mission persona name.</param>
        internal static bool PersonaMustProduceChanges(string? persona)
        {
            if (String.IsNullOrWhiteSpace(persona)) return true;
            string normalized = persona.Trim().ToLowerInvariant().Replace(" ", "");
            return normalized == "worker";
        }

        /// <summary>
        /// Find the earlier Worker stage whose verified work a later stage of the same chain revises. Walks the
        /// mission's dependency chain inside its voyage and returns the first ancestor that must produce changes,
        /// ran at an EARLIER pipeline stage order, works on the same branch, produced a commit, and reached a
        /// status that hands off work (WorkProduced, Complete or PullRequestOpen) -- so it passed its own no-op
        /// check. Null when no such stage exists, which is the case for the first producing Worker of a pipeline,
        /// for the first Worker of a rescue, and for a sequential plan block that runs at the same stage order as
        /// the block before it.
        /// </summary>
        /// <param name="mission">The completing mission.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The upstream producing stage, or null.</returns>
        internal async Task<Mission?> FindUpstreamProducingStageAsync(Mission mission, CancellationToken token)
        {
            if (mission == null || mission.StageOrder == null) return null;
            if (String.IsNullOrWhiteSpace(mission.VoyageId) || String.IsNullOrWhiteSpace(mission.DependsOnMissionId)) return null;

            HashSet<string> visited = new HashSet<string>(StringComparer.Ordinal) { mission.Id };
            string? nextId = mission.DependsOnMissionId;
            const int maxDepth = 64;
            for (int depth = 0; depth < maxDepth && !String.IsNullOrWhiteSpace(nextId) && visited.Add(nextId!); depth++)
            {
                Mission? ancestor = await _Database.Missions.ReadAsync(nextId!, token).ConfigureAwait(false);
                if (ancestor == null || !String.Equals(ancestor.VoyageId, mission.VoyageId, StringComparison.Ordinal)) return null;

                bool sameBranch = String.IsNullOrWhiteSpace(mission.BranchName)
                    || String.IsNullOrWhiteSpace(ancestor.BranchName)
                    || String.Equals(ancestor.BranchName, mission.BranchName, StringComparison.Ordinal);
                if (PersonaMustProduceChanges(ancestor.Persona)
                    && ancestor.StageOrder != null
                    && ancestor.StageOrder.Value < mission.StageOrder.Value
                    && sameBranch
                    && !String.IsNullOrWhiteSpace(ancestor.CommitHash)
                    && IsDependencySatisfyingStatus(ancestor.Status))
                {
                    return ancestor;
                }

                nextId = ancestor.DependsOnMissionId;
            }

            return null;
        }

        /// <summary>
        /// Returns true when a persona must hold the mission branch attached, because it commits its
        /// work there. Git allows only one worktree per branch, so an attached stage that provisions
        /// while an earlier stage still holds the branch fails with exit 128 -- the collision behind
        /// the downstream-persona dock race. Personas that only read (Judge, Architect, the specialist
        /// reviewers, and the Recorder, which reads the finished work and writes only native memory)
        /// can run detached at the same commit instead, which is also what lets same-stage personas
        /// such as dual-Judge run concurrently. PortingReferenceAnalyst stays attached: it commits
        /// parity fixes, and it runs alone between the Worker and the TestEngineer.
        ///
        /// Unknown or blank personas default to attached: the worst case is today's behavior, whereas
        /// wrongly detaching a committing persona would orphan its commits.
        /// </summary>
        /// <param name="persona">Mission persona name.</param>
        internal static bool PersonaRequiresBranchAttachment(string? persona)
        {
            if (String.IsNullOrWhiteSpace(persona)) return true;

            switch (persona.Trim().ToLowerInvariant())
            {
                case "judge":
                case "architect":
                case "product manager":
                case "usability engineer":
                case "diagnosticprotocolreviewer":
                case "tenantsecurityreviewer":
                case "priorartanalyst":
                case "challenger":
                case "recorder":
                    return false;
                default:
                    return true;
            }
        }

        /// <summary>
        /// Returns true when a playbook body carries instruction a captain can act on. A snapshot
        /// holding only headings, rules, or a "no accepted notes yet" placeholder line is not staged
        /// or referenced.
        /// </summary>
        /// <param name="content">Captured playbook markdown.</param>
        internal static bool HasSubstantivePlaybookContent(string? content)
        {
            if (String.IsNullOrWhiteSpace(content)) return false;

            string[] lines = content.Replace("\r\n", "\n").Split('\n');
            foreach (string rawLine in lines)
            {
                string line = rawLine.Trim();
                if (line.Length == 0) continue;
                if (line.StartsWith("#", StringComparison.Ordinal)) continue;
                if (line.StartsWith("---", StringComparison.Ordinal)) continue;
                if (IsPlaybookPlaceholderLine(line)) continue;
                return true;
            }

            return false;
        }

        private static bool IsPlaybookPlaceholderLine(string line)
        {
            string trimmed = line.TrimEnd('.').Trim();
            return trimmed.StartsWith("No accepted ", StringComparison.OrdinalIgnoreCase)
                && trimmed.EndsWith(" yet", StringComparison.OrdinalIgnoreCase);
        }

        private async Task<string> MaterializeReferencePlaybookAsync(
            Mission mission,
            MissionPlaybookSnapshot snapshot,
            int selectionOrder,
            CancellationToken token)
        {
            string playbookDir = Path.Combine(_Settings.LogDirectory, "playbooks", mission.Id);
            Directory.CreateDirectory(playbookDir);

            string fileName = BuildMaterializedPlaybookFileName(selectionOrder, snapshot.FileName);
            string resolvedPath = Path.Combine(playbookDir, fileName);
            await File.WriteAllTextAsync(resolvedPath, snapshot.Content, token).ConfigureAwait(false);
            return resolvedPath;
        }

        private async Task<(string ResolvedPath, string RelativePath)> MaterializeWorktreePlaybookAsync(
            string worktreePath,
            MissionPlaybookSnapshot snapshot,
            int selectionOrder,
            CancellationToken token)
        {
            string relativeDir = Path.Combine(".armada", "playbooks");
            string absoluteDir = Path.Combine(worktreePath, relativeDir);

            string fileName = BuildMaterializedPlaybookFileName(selectionOrder, snapshot.FileName);
            string absolutePath = Path.Combine(absoluteDir, fileName);
            await WriteWorkspaceTextAsync(absolutePath, snapshot.Content, token).ConfigureAwait(false);

            await AddWorkspaceExcludeAsync(worktreePath, ".armada/playbooks/", token).ConfigureAwait(false);

            return (absolutePath, Path.Combine(relativeDir, fileName));
        }

        private static string BuildMaterializedPlaybookFileName(int selectionOrder, string? originalFileName)
        {
            string safeName = String.IsNullOrWhiteSpace(originalFileName) ? "PLAYBOOK.md" : originalFileName.Trim();
            foreach (char invalid in Path.GetInvalidFileNameChars())
            {
                safeName = safeName.Replace(invalid, '_');
            }

            return (selectionOrder + 1).ToString("D2") + "_" + safeName;
        }

        /// <summary>
        /// Resolve a persona prompt template by persona name. Falls back to default worker preamble.
        /// </summary>
        /// <summary>
        /// Resolve a distinct primary review lens for a Judge mission that runs alongside other
        /// Judges on the same voyage and stage (perspective-diverse pool, anti-Goodhart). Judges are
        /// assigned lenses round-robin over the canonical lens list; a solo Judge gets no primary
        /// lens and keeps the combined three-lens instruction. The assignment is recorded as a
        /// <c>mission.judge_lens</c> event for later analysis.
        /// </summary>
        /// <param name="mission">Mission being briefed.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The assigned primary lens, or null when the mission is not a parallel Judge.</returns>
        internal async Task<string?> ResolveJudgeLensAsync(Mission mission, CancellationToken token = default)
        {
            if (mission == null) return null;
            if (!String.Equals(mission.Persona, "Judge", StringComparison.OrdinalIgnoreCase)) return null;
            if (String.IsNullOrEmpty(mission.VoyageId)) return null;

            try
            {
                List<Mission> voyageMissions = await _Database.Missions.EnumerateByVoyageAsync(mission.VoyageId!, token).ConfigureAwait(false);
                List<Mission> parallelJudges = voyageMissions
                    .Where(m => m != null
                        && String.Equals(m.Persona, "Judge", StringComparison.OrdinalIgnoreCase)
                        && m.StageOrder == mission.StageOrder)
                    .OrderBy(m => m.CreatedUtc)
                    .ToList();

                if (parallelJudges.Count <= 1)
                {
                    return null;
                }

                int index = parallelJudges.FindIndex(m => String.Equals(m.Id, mission.Id, StringComparison.Ordinal));
                if (index < 0) index = 0;
                string lens = MissionPromptBuilder.JudgeLensNames[index % MissionPromptBuilder.JudgeLensNames.Length];

                try
                {
                    ArmadaEvent evt = new ArmadaEvent
                    {
                        EventType = "mission.judge_lens",
                        EntityType = "mission",
                        EntityId = mission.Id,
                        MissionId = mission.Id,
                        VoyageId = mission.VoyageId,
                        Message = "Judge mission " + mission.Id + " assigned primary lens " + lens,
                        Payload = System.Text.Json.JsonSerializer.Serialize(new
                        {
                            missionId = mission.Id,
                            lens,
                            parallelJudgeCount = parallelJudges.Count,
                            index
                        })
                    };
                    await _Database.Events.CreateAsync(evt, token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _Logging.Warn(_Header + "could not record judge lens for mission " + mission.Id + ": " + ex.Message);
                }

                return lens;
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not resolve judge lens for mission " + mission.Id + ": " + ex.Message);
                return null;
            }
        }

        /// <summary>
        /// Builds the Judge brief's independent Check evidence section. The commit under review is the
        /// predecessor stage's commit, which the Judge's dock starts from, or the Judge's own recorded
        /// commit when it has no predecessor. The Checks are the ones the Judge gate reads: the voyage's and
        /// the mission's, narrowed to this Judge's lane. A brief must never fail a dispatch, so a lookup
        /// error is logged and yields the no-evidence section, which asks for the full suite.
        /// </summary>
        /// <param name="mission">The Judge mission being briefed.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The section text.</returns>
        private async Task<string> BuildJudgeCheckEvidenceSectionAsync(Mission mission, CancellationToken token)
        {
            string? reviewedCommit = mission.CommitHash;
            try
            {
                if (!String.IsNullOrEmpty(mission.DependsOnMissionId))
                {
                    Mission? dependency = await _Database.Missions.ReadAsync(mission.DependsOnMissionId, token).ConfigureAwait(false);
                    if (dependency != null && !String.IsNullOrWhiteSpace(dependency.CommitHash)) reviewedCommit = dependency.CommitHash;
                }

                if (String.IsNullOrWhiteSpace(reviewedCommit)) return JudgeCheckEvidence.BuildSection(null, null);

                List<Mission>? voyageMissions = null;
                List<CheckRunQuery> queries = new List<CheckRunQuery>();
                if (!String.IsNullOrEmpty(mission.VoyageId))
                {
                    voyageMissions = await _Database.Missions.EnumerateByVoyageAsync(mission.VoyageId, token).ConfigureAwait(false);
                    queries.Add(new CheckRunQuery { VoyageId = mission.VoyageId });
                }
                queries.Add(new CheckRunQuery { MissionId = mission.Id });

                Dictionary<string, CheckRun> checks = await CheckRunEnumeration
                    .ReadAllAsync(_Database, mission.TenantId, queries, token).ConfigureAwait(false);
                List<CheckRun> laneChecks = VoyageLanes.ChecksForLaneOf(mission, voyageMissions, checks.Values);
                CheckRun? passing = JudgeCheckEvidence.FindPassingUnitTest(laneChecks, reviewedCommit);
                return JudgeCheckEvidence.BuildSection(passing, reviewedCommit, laneChecks);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not read independent Check evidence for judge mission " + mission.Id
                    + "; the brief asks for the full suite: " + ex.Message);
                return JudgeCheckEvidence.BuildSection(null, reviewedCommit);
            }
        }

        /// <summary>
        /// Resolves who owns tests for this mission. The dispatch pipeline id is not persisted on the
        /// mission or the voyage, so ownership is read from the stage missions the dispatch actually
        /// created, and only falls back to a pipeline definition when the voyage has no siblings yet.
        /// A brief must never fail a dispatch, so any lookup error resolves to sole ownership: telling
        /// a producing captain it owns tests is safe, while assuming a stage that may not exist is the
        /// failure this resolves.
        /// </summary>
        /// <param name="mission">Mission being briefed.</param>
        /// <param name="vessel">Vessel the mission runs on; may be null.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The resolved ownership.</returns>
        private async Task<TestOwnershipEnum> ResolveTestOwnershipAsync(Mission mission, Vessel? vessel, CancellationToken token = default)
        {
            if (mission == null) throw new ArgumentNullException(nameof(mission));

            try
            {
                if (!String.IsNullOrEmpty(mission.VoyageId))
                {
                    List<Mission> voyageMissions = await _Database.Missions.EnumerateByVoyageAsync(mission.VoyageId!, token).ConfigureAwait(false);
                    if (voyageMissions != null && voyageMissions.Count > 0)
                        return TestOwnershipResolver.Resolve(mission, voyageMissions);
                }

                if (vessel == null) return TestOwnershipEnum.SoleTestOwner;

                string? pipelineId = vessel.DefaultPipelineId;
                if (String.IsNullOrEmpty(pipelineId)) return TestOwnershipEnum.SoleTestOwner;

                // Dispatch refuses a default pipeline the vessel's owner may not use, so test ownership
                // is resolved as if that default were absent.
                Pipeline? pipeline = OwnedRecordScope.UsableFor(
                    await _Database.Pipelines.ReadAsync(pipelineId!, token).ConfigureAwait(false),
                    vessel.TenantId,
                    vessel.UserId);
                return TestOwnershipResolver.Resolve(mission, pipeline);
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not resolve test ownership for mission " + mission.Id + ": " + ex.Message);
                return TestOwnershipEnum.SoleTestOwner;
            }
        }

        private async Task<string> ResolvePersonaPromptAsync(
            string? persona,
            Dictionary<string, string> templateParams,
            PersonaOverride? personaOverride,
            CancellationToken token)
        {
            return await MissionPromptBuilder.ResolvePersonaPromptAsync(persona, templateParams, _PromptTemplates, personaOverride, token).ConfigureAwait(false);
        }

        /// <summary>
        /// Resolve the effective per-project persona override for a mission's persona by selecting the
        /// vessel's project profile (vessel then fleet then global). Best-effort: returns null on any
        /// error so a profile lookup never blocks dispatch.
        /// </summary>
        /// <param name="vessel">Vessel the mission runs against.</param>
        /// <param name="persona">Persona name the mission runs as.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The persona override to apply, or null when no profile customizes this persona.</returns>
        internal async Task<PersonaOverride?> ResolvePersonaOverrideAsync(Vessel vessel, string? persona, CancellationToken token)
        {
            if (vessel == null || String.IsNullOrWhiteSpace(persona)) return null;

            try
            {
                ProjectProfile? profile = await ResolveActiveProjectProfileAsync(vessel, token).ConfigureAwait(false);
                return ProjectProfileService.ResolvePersonaOverride(profile, persona);
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "error resolving persona override for vessel " + vessel.Id + ": " + ex.Message);
                return null;
            }
        }

        /// <summary>
        /// The one lookup from a vessel to the project profile that applies to it (vessel, then fleet, then
        /// global). Persona overrides, skills and the authorization policy all read the same profile, so
        /// they can never disagree about which profile a brief was built from.
        /// </summary>
        /// <param name="vessel">Vessel the mission runs against.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The applicable active profile, or null when none applies.</returns>
        private async Task<ProjectProfile?> ResolveActiveProjectProfileAsync(Vessel vessel, CancellationToken token)
        {
            List<ProjectProfile> profiles = await _Database.ProjectProfiles.EnumerateAllAsync(
                new ProjectProfileQuery { TenantId = vessel.TenantId, Active = true, PageNumber = 1, PageSize = 1000 },
                token).ConfigureAwait(false);
            if (profiles.Count == 0) return null;
            return ProjectProfileService.SelectForVessel(profiles, vessel);
        }

        /// <summary>
        /// Resolve the owner authorization policy recorded on the vessel's project profile.
        /// </summary>
        /// <param name="vessel">Vessel the mission runs against.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The policy text, or null when no profile records one.</returns>
        internal async Task<string?> ResolveAuthorizationPolicyAsync(Vessel vessel, CancellationToken token)
        {
            if (vessel == null) return null;
            ProjectProfile? profile = await ResolveActiveProjectProfileAsync(vessel, token).ConfigureAwait(false);
            return String.IsNullOrWhiteSpace(profile?.AuthorizationPolicy) ? null : profile!.AuthorizationPolicy;
        }

        /// <summary>
        /// Resolve the vessel's project-profile skills into a combined markdown block for prompt
        /// injection. Best-effort: returns an empty string on any error or when no profile or skill
        /// applies. Skill references in the profile may be skill ids or skill names.
        /// </summary>
        /// <param name="vessel">Vessel the mission runs against.</param>
        /// <param name="token">Cancellation token.</param>
        /// <param name="readOnlyMission">True for an Audit or Research mission, which receives only the skills
        /// that do not govern code edits (see <see cref="SkillGovernsCodeEdits"/>).</param>
        /// <returns>Rendered skills markdown, or an empty string when nothing applies.</returns>
        internal async Task<string> ResolveSkillsMarkdownAsync(Vessel vessel, CancellationToken token, bool readOnlyMission = false)
        {
            if (vessel == null) return String.Empty;

            try
            {
                ProjectProfile? profile = await ResolveActiveProjectProfileAsync(vessel, token).ConfigureAwait(false);
                if (profile == null || profile.Skills == null || profile.Skills.Count == 0) return String.Empty;

                List<Skill> skills = await _Database.Skills.EnumerateAllAsync(
                    new SkillQuery { TenantId = vessel.TenantId, Active = true, PageNumber = 1, PageSize = 1000 },
                    token).ConfigureAwait(false);
                if (skills.Count == 0) return String.Empty;

                Dictionary<string, Skill> byId = new Dictionary<string, Skill>(StringComparer.Ordinal);
                Dictionary<string, Skill> byName = new Dictionary<string, Skill>(StringComparer.OrdinalIgnoreCase);
                foreach (Skill skill in skills)
                {
                    byId[skill.Id] = skill;
                    if (!String.IsNullOrWhiteSpace(skill.Name)) byName[skill.Name.Trim()] = skill;
                }

                List<string> blocks = new List<string>();
                foreach (string reference in profile.Skills)
                {
                    if (String.IsNullOrWhiteSpace(reference)) continue;
                    Skill? resolved = null;
                    if (byId.TryGetValue(reference.Trim(), out Skill? byIdMatch)) resolved = byIdMatch;
                    else if (byName.TryGetValue(reference.Trim(), out Skill? byNameMatch)) resolved = byNameMatch;
                    if (resolved == null || String.IsNullOrWhiteSpace(resolved.Content)) continue;
                    if (readOnlyMission && SkillGovernsCodeEdits(resolved)) continue;
                    blocks.Add("### " + resolved.Name + "\n\n" + resolved.Content.Trim());
                }

                return String.Join("\n\n", blocks);
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "error resolving skills for vessel " + vessel.Id + ": " + ex.Message);
                return String.Empty;
            }
        }

        /// <summary>
        /// Skill categories whose skills govern how code is edited, structured, or tested. A read-only mission
        /// edits nothing, so a skill in one of these categories only costs it context.
        /// </summary>
        internal static readonly string[] EditGoverningSkillCategories = { "engineering", "testing" };

        /// <summary>
        /// Reports whether a skill governs code edits, judged by its category. A skill with no category is
        /// treated as general guidance and reaches every mission mode.
        /// </summary>
        /// <param name="skill">The skill.</param>
        /// <returns>True when the skill's category is an edit-governing category.</returns>
        internal static bool SkillGovernsCodeEdits(Skill skill)
        {
            if (skill == null || String.IsNullOrWhiteSpace(skill.Category)) return false;
            string category = skill.Category.Trim();
            foreach (string editCategory in EditGoverningSkillCategories)
            {
                if (String.Equals(category, editCategory, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        /// <summary>
        /// Preserve only stable project instructions from an existing runtime instruction file.
        /// Generated Armada mission blocks are stripped to avoid recursively injecting stale
        /// mission objectives into future captain prompts.
        /// </summary>
        /// <summary>
        /// Detects a root instruction file that is really a stale Armada-generated model-context dump
        /// rather than hand-written project rules. Such a file accumulates repository facts from earlier
        /// missions, can reach tens of kilobytes, and must never be inlined back into a captain brief.
        /// Matched on the generated header that opens every such dump.
        /// </summary>
        /// <param name="existing">Sanitized contents of a root instruction file.</param>
        /// <returns>True when the file is a generated model-context dump.</returns>
        internal static bool IsGeneratedModelContextDump(string? existing)
        {
            if (String.IsNullOrWhiteSpace(existing)) return false;

            // The generated dump opens with the Model Context heading followed by its provenance
            // sentence. A hand-written file that merely mentions model context does not match, because
            // the marker sentence is unique to Armada's own generator.
            const string marker = "context was accumulated by AI agents during previous missions";
            int markerIndex = existing.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (markerIndex < 0) return false;

            // Only treat it as a dump when the marker leads the file, so a project file that quotes it
            // far below real rules is still inlined.
            return markerIndex < 400;
        }

        private static string SanitizeExistingInstructions(string existing)
        {
            if (String.IsNullOrWhiteSpace(existing)) return String.Empty;

            int generatedSectionIndex = existing.IndexOf("# Mission Instructions", StringComparison.Ordinal);
            if (generatedSectionIndex < 0)
            {
                generatedSectionIndex = existing.IndexOf("## Mission Instructions", StringComparison.Ordinal);
            }

            if (generatedSectionIndex >= 0)
            {
                return existing.Substring(0, generatedSectionIndex).TrimEnd();
            }

            return existing.TrimEnd();
        }

        /// <summary>
        /// Resolve a named template section. Falls back to empty string if no template service or template not found.
        /// </summary>
        private async Task<string> ResolveSectionAsync(string templateName, Dictionary<string, string> templateParams, CancellationToken token)
        {
            if (_PromptTemplates != null)
            {
                string rendered = await _PromptTemplates.RenderAsync(templateName, templateParams, token).ConfigureAwait(false);
                if (!String.IsNullOrEmpty(rendered))
                    return rendered;
            }

            // Hardcoded fallbacks for backward compatibility when template service is unavailable
            string fallback = GetHardcodedFallback(templateName);
            if (!String.IsNullOrEmpty(fallback))
            {
                foreach (KeyValuePair<string, string> kvp in templateParams)
                {
                    fallback = fallback.Replace("{" + kvp.Key + "}", kvp.Value ?? "");
                }
            }
            return fallback;
        }

        /// <summary>
        /// Returns hardcoded prompt section content as a fallback when the template service is unavailable.
        /// </summary>
        private string GetHardcodedFallback(string templateName)
        {
            switch (templateName)
            {
                case "mission.rules":
                    return
                        "## Rules\n" +
                        "- Work only within this worktree directory\n" +
                        "- Commit all changes to the current branch\n" +
                        "- Commit and push your changes -- the Admiral will also push if needed\n" +
                        "- If you encounter a blocking issue, commit what you have and exit\n" +
                        "- Exit with code 0 on success\n" +
                        "- Do not use extended/Unicode characters (em dashes, smart quotes, etc.) -- use only ASCII characters in all output and commit messages\n" +
                        "- Do not use ANSI color codes or terminal formatting in output -- keep all output plain text\n" +
                        "- Never delete a `recover/` ref; the operator retires them.\n" +
                        "- Never write a mission, voyage, or objective id into committed content -- code, comments, tests, commit messages, or branch names.\n";

                case "mission.rules_no_push":
                    return
                        "## Rules\n" +
                        "- Work only within this worktree directory\n" +
                        "- Commit all changes to the current branch\n" +
                        "- Do NOT push. This vessel lands from its own repository, so your commit is already reachable once you make it. A push creates a remote branch nothing will ever delete.\n" +
                        "- If you encounter a blocking issue, commit what you have and exit\n" +
                        "- Exit with code 0 on success\n" +
                        "- Do not use extended/Unicode characters (em dashes, smart quotes, etc.) -- use only ASCII characters in all output and commit messages\n" +
                        "- Do not use ANSI color codes or terminal formatting in output -- keep all output plain text\n" +
                        "- Never delete a `recover/` ref; the operator retires them.\n" +
                        "- Never write a mission, voyage, or objective id into committed content -- code, comments, tests, commit messages, or branch names.\n";

                case "mission.context_conservation":
                    return ImplementationContextConservation.Build();

                case "mission.merge_conflict_avoidance":
                    return
                        "## Avoiding Merge Conflicts (CRITICAL)\n" +
                        "\n" +
                        "You are one of several captains working on this repository. Other captains may be working on " +
                        "other missions in parallel on separate branches. To prevent merge conflicts and landing failures, " +
                        "you MUST follow these rules:\n" +
                        "\n" +
                        "1. **Only modify files explicitly mentioned in your mission description.** If the description says " +
                        "to edit `src/routes/users.ts`, do NOT also refactor `src/routes/orders.ts` even if you notice " +
                        "improvements. Another captain may be working on that file.\n" +
                        "\n" +
                        "2. **Do not make \"helpful\" changes outside your scope.** Do not rename shared variables, " +
                        "reorganize imports in files you were not asked to touch, reformat code in unrelated files, " +
                        "update documentation files unless instructed, or modify configuration/project files " +
                        "(e.g., .csproj, package.json, tsconfig.json) unless your mission specifically requires it.\n" +
                        "\n" +
                        "3. **Do not modify barrel/index export files** (e.g., index.ts, mod.rs) unless your mission " +
                        "explicitly requires it. These are high-conflict files that many missions may need to touch.\n" +
                        "\n" +
                        "4. **Keep changes minimal and focused.** The fewer files you touch, the lower the risk of " +
                        "conflicts. If your mission can be completed by editing 2 files, do not edit 5.\n" +
                        "\n" +
                        "5. **If you must create new files**, prefer names that are specific to your mission's feature " +
                        "rather than generic names that another captain might also choose.\n" +
                        "\n" +
                        "6. **Do not modify or delete files created by another mission's branch.** You are working in " +
                        "an isolated worktree -- if you see files that seem unrelated to your mission, leave them alone.\n" +
                        "\n" +
                        "Violating these rules will cause your branch to conflict with other captains' branches during " +
                        "landing, resulting in a LandingFailed status and wasted work.\n";

                case "mission.progress_signals":
                    return
                        "## Progress Signals (Optional)\n" +
                        "You can report progress to the Admiral by printing these lines to stdout:\n" +
                        "- `[ARMADA:PROGRESS] 50` -- report completion percentage (0-100)\n" +
                        "- `[ARMADA:STATUS] Testing` -- transition mission to Testing status\n" +
                        "- `[ARMADA:STATUS] Review` -- transition mission to Review status\n" +
                        "- `[ARMADA:MESSAGE] your message here` -- send a progress message\n" +
                        "- `[ARMADA:TOKENS] input=1234 output=567 cached=0` -- report the tokens you consumed this session (input/prompt, output/completion, and cache-read). Emit this once near the end if your runtime can determine the counts; it lets the Admiral record real token usage instead of an estimate.\n" +
                        "- `[ARMADA:RESULT] COMPLETE` -- worker/test engineer mission finished successfully\n" +
                        "- `[ARMADA:VERDICT] PASS` -- judge approves the mission\n" +
                        "- `[ARMADA:VERDICT] FAIL` -- judge rejects the mission\n" +
                        "- `[ARMADA:VERDICT] NEEDS_REVISION` -- judge requests follow-up changes\n" +
                        "Architect missions must not emit `[ARMADA:VERDICT]`; they output `[ARMADA:MISSION]` blocks and end with `[ARMADA:RESULT] COMPLETE` or `[ARMADA:RESULT] BLOCKED`.\n";

                case "mission.playbooks_wrapper":
                    return
                        "## Playbooks\n" +
                        "These playbooks are part of the required instructions for this mission. Read and follow them.\n" +
                        "\n" +
                        "{SelectedPlaybooksMarkdown}\n";

                case "mission.captain_instructions_wrapper":
                    return
                        "## Captain Instructions\n" +
                        "{CaptainInstructions}\n";

                case "mission.project_context_wrapper":
                    return
                        "## Project Context\n" +
                        "{ProjectContext}\n";

                case "mission.code_style_wrapper":
                    return
                        "## Code Style\n" +
                        "{StyleGuide}\n";

                case "mission.model_context_wrapper":
                    return
                        "## Model Context\n" +
                        "The following context was accumulated by AI agents during previous missions on this repository. " +
                        "Use this information to work more effectively.\n" +
                        "\n" +
                        "{ModelContext}\n";

                case "mission.metadata":
                    return
                        "# Mission Instructions\n" +
                        "\n" +
                        "{PersonaPrompt}\n" +
                        "\n" +
                        "## Mission\n" +
                        "- **Title:** {MissionTitle}\n" +
                        "- **ID:** {MissionId}\n" +
                        "- **Voyage:** {VoyageId}\n" +
                        "\n" +
                        "## Description\n" +
                        "{MissionDescription}\n" +
                        "\n" +
                        "## Repository\n" +
                        "- **Name:** {VesselName}\n" +
                        "- **Branch:** {BranchName}\n" +
                        "- **Default Branch:** {DefaultBranch}\n";

                case "mission.existing_instructions_wrapper":
                    return
                        "\n## Existing Project Instructions\n" +
                        "\n" +
                        "{ExistingClaudeMd}";

                default:
                    return "";
            }
        }

        #endregion

        #region Private-Methods

        /// <summary>
        /// Write a mission this assignment pass loaded, but only while its stored status still equals the status the pass
        /// last saw. The pass holds its copy for the whole assignment, so a plain write would overwrite a status another
        /// writer set meanwhile -- a voyage cancellation turned back into Pending. That change wins instead.
        /// </summary>
        /// <returns>True when written; false when the stored status had changed and nothing was written.</returns>
        /// <summary>
        /// Wait for the single global captain-workload reservation. It serializes the read of the
        /// active workload count with the durable Assigned write across every server process.
        /// </summary>
        private async Task<FleetCapacityReservation> AcquireWorkloadReservationAsync(string missionId, CancellationToken token)
        {
            string holder = "captain-workload:" + missionId + ":" + Guid.NewGuid().ToString("N");
            while (true)
            {
                token.ThrowIfCancellationRequested();
                bool acquired = await _Database.CoordinationLeases.TryAcquireAsync(
                    WorkloadAdmissionLeaseName, holder, _WorkloadAdmissionLeaseTtl, null, token).ConfigureAwait(false);
                if (acquired)
                    return new FleetCapacityReservation(_Database.CoordinationLeases, WorkloadAdmissionLeaseName,
                        holder, _WorkloadAdmissionLeaseTtl, _Logging);
                await Task.Delay(25, token).ConfigureAwait(false);
            }
        }

        private async Task<bool> WriteAssignmentAsync(Mission mission, MissionStatusEnum storedStatus, CancellationToken token)
        {
            if (await _Database.Missions.TryUpdateIfStatusAsync(mission, storedStatus, token).ConfigureAwait(false))
                return true;
            _Logging.Info(_Header + "mission " + mission.Id + " is no longer " + storedStatus + "; assignment pass leaves its stored status unchanged");
            return false;
        }

        /// <summary>
        /// Park a Pending mission on WaitingForDependency and record why on the mission. The hold event is written
        /// only when the reason or the holding record changes, so a hold that lasts many assignment ticks records
        /// one event, not one per tick.
        /// </summary>
        private async Task HoldForAssignmentAsync(Mission mission, string reason, string? entityId, string detail, CancellationToken token)
        {
            bool changed = !String.Equals(mission.AssignmentHoldReason, reason, StringComparison.Ordinal)
                || !String.Equals(mission.AssignmentHoldEntityId, entityId, StringComparison.Ordinal);
            mission.AssignmentState = MissionAssignmentStateEnum.WaitingForDependency;
            mission.AssignmentHoldReason = reason;
            mission.AssignmentHoldEntityId = entityId;
            bool written = await WriteAssignmentAsync(mission, MissionStatusEnum.Pending, token).ConfigureAwait(false);
            _Logging.Info(_Header + "mission " + mission.Id + " assignment state -> " + mission.AssignmentState + " (" + reason + ")");
            if (written && changed && MissionAssignmentHold.IsNamedHold(reason))
            {
                _Logging.Info(_Header + "mission " + mission.Id + " assignment held: " + reason + " -- " + detail);
                await RecordAssignmentHoldEventAsync(mission, MissionAssignmentHold.HeldEventType, reason, entityId,
                    "Mission " + mission.Id + " is held from assignment (" + reason + "): " + detail, token).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Clear the recorded hold once the mission has passed every dependency check, and record the release when
        /// the hold was a named one. Returns false when the mission is no longer Pending, so assignment stops.
        /// </summary>
        private async Task<bool> ReleaseAssignmentHoldAsync(Mission mission, CancellationToken token)
        {
            if (mission.AssignmentHoldReason == null && mission.AssignmentHoldEntityId == null) return true;
            string? reason = mission.AssignmentHoldReason;
            string? entityId = mission.AssignmentHoldEntityId;
            mission.AssignmentHoldReason = null;
            mission.AssignmentHoldEntityId = null;
            if (!await WriteAssignmentAsync(mission, MissionStatusEnum.Pending, token).ConfigureAwait(false)) return false;
            if (MissionAssignmentHold.IsNamedHold(reason))
            {
                _Logging.Info(_Header + "mission " + mission.Id + " assignment hold released: " + reason);
                await RecordAssignmentHoldEventAsync(mission, MissionAssignmentHold.ReleasedEventType, reason!, entityId,
                    "Mission " + mission.Id + " is no longer held from assignment (" + reason + ").", token).ConfigureAwait(false);
            }
            return true;
        }

        private async Task RecordAssignmentHoldEventAsync(Mission mission, string eventType, string reason, string? entityId, string message, CancellationToken token)
        {
            try
            {
                ArmadaEvent evt = new ArmadaEvent(eventType, message);
                EventOwnerScope.ApplyFromMission(evt, mission);
                evt.EntityType = "mission";
                evt.EntityId = mission.Id;
                evt.MissionId = mission.Id;
                evt.VesselId = mission.VesselId;
                evt.VoyageId = mission.VoyageId;
                evt.Payload = JsonSerializer.Serialize(new { missionId = mission.Id, reason, holdingEntityId = entityId, persona = mission.Persona });
                await _Database.Events.CreateAsync(evt, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not record " + eventType + " for mission " + mission.Id + ": " + ex.Message);
            }
        }


        private static string BuildMissionBranchName(Captain captain, Mission mission)
        {
            return Constants.BranchPrefix + SanitizeBranchPathSegment(captain.Name) + "/" + mission.Id
                + (String.IsNullOrEmpty(mission.ResearchReplayId) ? String.Empty : "/" + mission.ResearchReplayId);
        }

        private static string SanitizeBranchPathSegment(string? value)
        {
            if (String.IsNullOrWhiteSpace(value)) return "captain";

            System.Text.StringBuilder builder = new System.Text.StringBuilder(value.Length);
            bool previousDash = false;

            foreach (char current in value.Trim().ToLowerInvariant())
            {
                bool isAsciiLetter = current >= 'a' && current <= 'z';
                bool isAsciiDigit = current >= '0' && current <= '9';
                bool isSafeSeparator = current == '-' || current == '_';

                if (isAsciiLetter || isAsciiDigit || isSafeSeparator)
                {
                    builder.Append(current);
                    previousDash = false;
                }
                else if (!previousDash)
                {
                    builder.Append('-');
                    previousDash = true;
                }
            }

            string sanitized = builder.ToString().Trim('-', '_');
            if (String.IsNullOrEmpty(sanitized)) return "captain";

            const int maxSegmentLength = 64;
            if (sanitized.Length > maxSegmentLength)
            {
                sanitized = sanitized.Substring(0, maxSegmentLength).Trim('-', '_');
                if (String.IsNullOrEmpty(sanitized)) return "captain";
            }

            return sanitized;
        }

        private async Task CleanupArchitectBranchAsync(Mission mission, Dock? dock, CancellationToken token)
        {
            if (_Git == null)
            {
                _Logging.Debug(_Header + "git service unavailable -- skipping architect branch cleanup for mission " + mission.Id);
                return;
            }

            string? branchName = mission.BranchName ?? dock?.BranchName;
            if (String.IsNullOrEmpty(branchName) || String.IsNullOrEmpty(mission.VesselId))
            {
                return;
            }

            Vessel? vessel = !String.IsNullOrEmpty(mission.TenantId)
                ? await _Database.Vessels.ReadAsync(mission.TenantId, mission.VesselId, token).ConfigureAwait(false)
                : await _Database.Vessels.ReadAsync(mission.VesselId, token).ConfigureAwait(false);

            BindOwnedVesselPaths(vessel, dock);
            if (vessel == null || String.IsNullOrEmpty(vessel.LocalPath))
            {
                _Logging.Warn(_Header + "unable to clean architect branch " + branchName +
                    " for mission " + mission.Id + " because vessel metadata is incomplete");
                return;
            }

            BranchCleanupPolicyEnum cleanupPolicy = vessel.BranchCleanupPolicy ?? _Settings.BranchCleanupPolicy;
            if (cleanupPolicy == BranchCleanupPolicyEnum.None)
            {
                _Logging.Info(_Header + "branch cleanup policy is None - retaining architect branch " + branchName + " after handoff");
                return;
            }

            try
            {
                await RunOwnedGitMutationAsync(dock, "architect-local:" + mission.Id, vessel.LocalPath!,
                    () => _Git.DeleteLocalBranchAsync(vessel.LocalPath, branchName, token), token).ConfigureAwait(false);
                _Logging.Info(_Header + "deleted architect branch " + branchName + " from bare repo after successful handoff");
            }
            catch (Exception branchEx)
            {
                _Logging.Warn(_Header + "failed to delete architect branch " + branchName + " from bare repo: " + branchEx.Message);
            }

            if (cleanupPolicy == BranchCleanupPolicyEnum.LocalAndRemote)
            {
                if (String.IsNullOrEmpty(vessel.WorkingDirectory))
                {
                    _Logging.Warn(_Header + "cannot delete remote architect branch " + branchName +
                        " because vessel working directory is not configured");
                    return;
                }

                try
                {
                    await RunOwnedGitMutationAsync(dock, "architect-remote:" + mission.Id, vessel.WorkingDirectory!,
                        () => _Git.DeleteRemoteBranchAsync(vessel.WorkingDirectory, branchName, token), token).ConfigureAwait(false);
                    _Logging.Info(_Header + "deleted remote architect branch " + branchName + " after successful handoff");
                }
                catch (Exception remoteBranchEx)
                {
                    _Logging.Warn(_Header + "failed to delete remote architect branch " + branchName + ": " + remoteBranchEx.Message);
                }
            }
        }

        /// <summary>
        /// Reap (delete) the captain branch for a mission that has reached a terminal Failed or
        /// Cancelled state and has no active rescue or retry depending on that branch. A successful
        /// land runs <c>MergeQueueService.CleanupLandedBranchesAsync</c>, but terminally failed or
        /// cancelled missions never reach that path, so their branches accumulate. This mirrors that
        /// cleanup: it honors the resolved BranchCleanupPolicy (None = retain; LocalOnly = bare repo
        /// only; LocalAndRemote = bare repo + remote). Git failures are logged at warning level but
        /// are NOT emitted as retriable <c>merge_queue.branch_cleanup_failed</c> events, because the
        /// land itself failed and preserving the branch for retry is expected, not a surfaced failure.
        /// Missions in any non-terminal status are ignored.
        /// </summary>
        /// <param name="mission">The mission whose captain branch should be reaped.</param>
        /// <param name="token">Cancellation token.</param>
        public async Task ReapTerminalMissionBranchAsync(Mission mission, CancellationToken token = default)
        {
            if (mission == null) throw new ArgumentNullException(nameof(mission));

            if (_Git == null)
            {
                _Logging.Debug(_Header + "git service unavailable -- skipping terminal branch reap for mission " + mission.Id);
                return;
            }

            if (mission.Status != MissionStatusEnum.Failed && mission.Status != MissionStatusEnum.Cancelled)
            {
                return;
            }

            string? branchName = mission.BranchName;
            if (String.IsNullOrEmpty(branchName) || String.IsNullOrEmpty(mission.VesselId))
            {
                return;
            }

            // CRITICAL GUARD: never reap while an autonomous rescue / retry for this mission is still
            // active. A rescue reuses or branches from the same captain branch, so deleting it would
            // strand the recovery. Only reap a genuinely terminal mission with no pending recovery.
            if (await HasActiveRecoveryForBranchAsync(mission, branchName, token).ConfigureAwait(false))
            {
                _Logging.Info(_Header + "skipping terminal branch reap for mission " + mission.Id +
                    " because an active rescue/retry still depends on branch " + branchName);
                return;
            }

            Vessel? vessel = !String.IsNullOrEmpty(mission.TenantId)
                ? await _Database.Vessels.ReadAsync(mission.TenantId, mission.VesselId, token).ConfigureAwait(false)
                : await _Database.Vessels.ReadAsync(mission.VesselId, token).ConfigureAwait(false);

            Dock? cleanupDock = await ReadMissionDockAsync(mission, token).ConfigureAwait(false);
            BindOwnedVesselPaths(vessel, cleanupDock);
            if (vessel == null || String.IsNullOrEmpty(vessel.LocalPath))
            {
                _Logging.Warn(_Header + "unable to reap terminal branch " + branchName +
                    " for mission " + mission.Id + " because vessel metadata is incomplete");
                return;
            }

            BranchCleanupPolicyEnum cleanupPolicy = vessel.BranchCleanupPolicy ?? _Settings.BranchCleanupPolicy;
            if (cleanupPolicy == BranchCleanupPolicyEnum.None)
            {
                _Logging.Info(_Header + "branch cleanup policy is None - retaining terminal mission branch " + branchName);
                return;
            }

            // Park the branch under refs/armada-preserved/ before deleting it. A terminal mission's
            // branch is frequently UNMERGED, so the delete would otherwise leave its commit as a
            // dangling object -- recoverable only by someone who wrote the SHA down first. Preserving
            // to a ref keeps the work reachable by name while removing it from the branch list, which
            // is what makes reaping unlanded work safe rather than destructive.
            //
            // Best-effort and ordered first: if preservation fails, the reap is skipped rather than
            // risking the only pointer to a captain's commit.
            bool preserved = false;
            string preservedRef = "refs/armada-preserved/" + branchName;
            try
            {
                await RunOwnedGitMutationAsync(cleanupDock, "preserve:" + mission.Id, vessel.LocalPath!,
                    () => _Git.CopyRefAsync(vessel.LocalPath, "refs/heads/" + branchName, preservedRef, token), token).ConfigureAwait(false);
                preserved = true;
                _Logging.Info(_Header + "preserved terminal mission branch " + branchName + " as " + preservedRef + " for mission " + mission.Id);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception preserveEx)
            {
                _Logging.Warn(_Header + "could not preserve terminal mission branch " + branchName +
                    " as " + preservedRef + " for mission " + mission.Id + ": " + preserveEx.Message +
                    " -- retaining the branch rather than reaping unpreserved work");
            }

            if (!preserved)
            {
                return;
            }

            try
            {
                await RunOwnedGitMutationAsync(cleanupDock, "reap-local:" + mission.Id, vessel.LocalPath!,
                    () => _Git.DeleteLocalBranchAsync(vessel.LocalPath, branchName, token), token).ConfigureAwait(false);
                _Logging.Info(_Header + "reaped captain branch " + branchName + " from bare repo after terminal " + mission.Status + " for mission " + mission.Id);
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not reap captain branch " + branchName + " from bare repo after terminal " + mission.Status + " for mission " + mission.Id + ": " + ex.Message);
            }

            if (cleanupPolicy == BranchCleanupPolicyEnum.LocalAndRemote && !String.IsNullOrEmpty(vessel.WorkingDirectory))
            {
                try
                {
                    await RunOwnedGitMutationAsync(cleanupDock, "reap-remote:" + mission.Id, vessel.WorkingDirectory!,
                    () => _Git.DeleteRemoteBranchAsync(vessel.WorkingDirectory, branchName, token), token).ConfigureAwait(false);
                    _Logging.Info(_Header + "reaped remote captain branch " + branchName + " after terminal " + mission.Status + " for mission " + mission.Id);
                }
                catch (Exception ex)
                {
                    _Logging.Warn(_Header + "could not reap remote captain branch " + branchName + ": " + ex.Message);
                }
            }
        }

        /// <summary>
        /// Determine whether any active (non-terminal) mission still depends on the given captain
        /// branch -- either an autonomous rescue child (ParentMissionId links back to this mission)
        /// or a sibling stage stamped with the same branch. Used to guard terminal branch reaping so
        /// an in-flight recovery is never stranded. Scoped to the vessel so cross-voyage rescues are
        /// caught.
        /// </summary>
        private async Task<bool> HasActiveRecoveryForBranchAsync(Mission mission, string branchName, CancellationToken token)
        {
            if (String.IsNullOrEmpty(mission.VesselId)) return false;

            List<Mission> vesselMissions = !String.IsNullOrEmpty(mission.TenantId)
                ? await _Database.Missions.EnumerateByVesselAsync(mission.TenantId, mission.VesselId, token).ConfigureAwait(false)
                : await _Database.Missions.EnumerateByVesselAsync(mission.VesselId, token).ConfigureAwait(false);

            foreach (Mission other in vesselMissions)
            {
                if (String.Equals(other.Id, mission.Id, StringComparison.Ordinal)) continue;

                // A mission still capable of using the branch is anything not yet terminal.
                if (other.Status == MissionStatusEnum.Complete ||
                    other.Status == MissionStatusEnum.Failed ||
                    other.Status == MissionStatusEnum.Cancelled)
                {
                    continue;
                }

                bool isRescueChild = !String.IsNullOrEmpty(other.ParentMissionId) &&
                    String.Equals(other.ParentMissionId, mission.Id, StringComparison.Ordinal);
                bool sharesBranch = !String.IsNullOrEmpty(other.BranchName) &&
                    String.Equals(other.BranchName, branchName, StringComparison.Ordinal);

                if (isRescueChild || sharesBranch)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// After a mission produces work, check if any missions in the same voyage depend on it
        /// and prepare them for assignment (inject prior stage context into description).
        /// </summary>
        private Task<bool> TryHandoffToNextStageAsync(Mission completedMission, CancellationToken token)
        {
            return TryHandoffToNextStageAsync(completedMission, null, token);
        }

        /// <summary>
        /// Hand a finished stage off to its pending dependents. With <paramref name="heldRelease"/> set,
        /// the handoff ends a handoff-outcome hold: the decision is not consulted again, and the unmet
        /// criteria are Mailed to the next stage only when the release asks for it.
        /// </summary>
        private async Task<bool> TryHandoffToNextStageAsync(Mission completedMission, HandoffHoldRelease? heldRelease, CancellationToken token)
        {
            if (!String.IsNullOrEmpty(completedMission.VoyageId)
                && String.Equals(completedMission.Persona, "Architect", StringComparison.OrdinalIgnoreCase))
            {
                string graphVoyageId = completedMission.VoyageId;
                using (await _ArchitectGraphBoundaries.AcquireAsync(graphVoyageId, token).ConfigureAwait(false))
                {
                    Mission? current = await _Database.Missions.ReadAsync(completedMission.Id, token).ConfigureAwait(false);
                    if (current == null || !String.Equals(current.VoyageId, graphVoyageId, StringComparison.Ordinal)) return false;
                    return await TryHandoffToNextStageCoreAsync(current, heldRelease, token).ConfigureAwait(false);
                }
            }
            return await TryHandoffToNextStageCoreAsync(completedMission, heldRelease, token).ConfigureAwait(false);
        }

        // Architect callers already own the graph boundary, including recovery's normal-path fallback.
        private async Task<bool> TryHandoffToNextStageCoreAsync(Mission completedMission, HandoffHoldRelease? heldRelease, CancellationToken token)
        {
            if (String.IsNullOrEmpty(completedMission.VoyageId) || completedMission.Status == MissionStatusEnum.Cancelled) return false;
            if (!await CanAdmitAutomaticWorkAsync(completedMission, MissionAutomaticActionEnum.DependentAdmission, token).ConfigureAwait(false)) return false;
            if (!await EnsureGeneratedReviewBeforeHandoffAsync(completedMission, token).ConfigureAwait(false)) return false;

            // Find missions that depend on this completed mission
            List<Mission> voyageMissions = await _Database.Missions.EnumerateByVoyageAsync(completedMission.VoyageId, token).ConfigureAwait(false);
            Mission? storedUpstream = voyageMissions.FirstOrDefault(m => m.Id == completedMission.Id);
            if (storedUpstream?.Status == MissionStatusEnum.Cancelled) return false;
            if (GeneratedArtifactReviewRule.IsAwaitingApproval(storedUpstream ?? completedMission))
            {
                _Logging.Info(_Header + "handoff waits for generated candidate approval on mission " + completedMission.Id);
                return false;
            }
            List<Mission> dependentMissions = voyageMissions.Where(m =>
                m.DependsOnMissionId == completedMission.Id &&
                m.Status == MissionStatusEnum.Pending &&
                (String.Equals(completedMission.Persona, "Architect", StringComparison.OrdinalIgnoreCase)
                    || !HasIntegrationBarrierRecord(m))).ToList();

            if (String.Equals(completedMission.Persona, "Architect", StringComparison.OrdinalIgnoreCase))
            {
                if (IsArchitectFanOutComplete(completedMission)) return true;
                if (voyageMissions.Any(m => IsArchitectSliceRoot(m) && BelongsToArchitect(voyageMissions, m, completedMission.Id)))
                    return await TryRecoverArchitectFanOutCoreAsync(completedMission, token, allowOwnCompletion: true).ConfigureAwait(false);
            }
            if (dependentMissions.Count == 0) return false;

            // Load unread mailbox signals once for all downstream missions in this handoff batch
            List<Signal> unreadMailboxSignals = await LoadUnreadMailboxSignalsAsync(token).ConfigureAwait(false);
            HashSet<string> appliedSignalIds = new HashSet<string>(StringComparer.Ordinal);

            // A planner stage emits a plan. When it commits behaviour instead, every fan-out
            // worker below it is stranded by construction -- they are cut without that commit --
            // and the failure surfaces two stages later as stage_base_missing, read as a captain
            // fault. Stop it at the planner, name the files, and preserve the work for an operator.
            if (IsPlannerPersona(completedMission.Persona)
                && await FailPlannerThatCommittedCodeAsync(completedMission, token).ConfigureAwait(false))
            {
                return false;
            }

            // Fan-out workers are cut fresh, without the planner's branch. A planner that did not
            // start from the target branch (a recovery tip, a pinned commit, a predecessor's work)
            // passes its start commit on, so the workers build on what the planner planned against.
            string? fanOutStartRef = IsPlannerPersona(completedMission.Persona)
                ? await ResolvePlannerFanOutStartRefAsync(completedMission, token).ConfigureAwait(false)
                : null;

            // Special handling for Architect stage: parse output into new missions
            if (String.Equals(completedMission.Persona, "Architect", StringComparison.OrdinalIgnoreCase))
            {
                ArchitectAsyncParseResult parseResult = await ParseArchitectOutputAsync(completedMission, token).ConfigureAwait(false);
                List<ParsedArchitectMission> parsed = parseResult.Missions;
                if (parseResult.FallbackReason != null && parsed.Count > 0)
                    await RecordArchitectPlanFallbackAsync(completedMission, parsed.Count, parseResult.FallbackReason, token).ConfigureAwait(false);
                if (parseResult.InvalidPlanReason != null)
                    _Logging.Warn(_Header + "architect " + completedMission.Id + " plan rejected: " + parseResult.InvalidPlanReason);
                if (parsed.Count > 0 && parseResult.SliceCapExceeded
                    && await HandleArchitectSliceOverCapAsync(completedMission, parseResult.SliceCount, parseResult.MaxSlices, token).ConfigureAwait(false))
                    return false;
                if (parsed.Count > 0)
                {
                    await ProjectArchitectMissionsToLogAsync(completedMission, parsed, token).ConfigureAwait(false);
                    await RecordArchitectPlanGateInputsAsync(completedMission, parsed, token).ConfigureAwait(false);
                    _Logging.Info(_Header + "architect produced " + parsed.Count + " mission definitions");

                    List<Mission> roots = new List<Mission>();
                    foreach (Mission nextMission in dependentMissions)
                    {
                if (String.Equals(nextMission.Persona, "Worker", StringComparison.OrdinalIgnoreCase))
                {
                    // Update the first parsed mission into this existing Worker mission slot
                    ParsedArchitectMission first = parsed[0];
                    if (first.WaitForOtherMissions && !await EnsurePreparingIntegrationBarrierAsync(
                        completedMission, nextMission, parsed, token).ConfigureAwait(false))
                    {
                        await HoldUnsafeArchitectRecoveryAsync(completedMission, "the single-slice integration barrier could not be initialized", token).ConfigureAwait(false);
                        return false;
                    }
                    nextMission.Title = first.Title + " [Worker]";
                    string architectFirstDesc = ArchitectHandoffMarker + "\n" + first.Description;
                    List<Signal> firstApplicable = GetApplicableMailboxSignals(unreadMailboxSignals, nextMission.Id, nextMission.VoyageId);
                    if (firstApplicable.Count > 0)
                    {
                        architectFirstDesc = BuildMailboxNotesBlock(firstApplicable) + "\n\n" + architectFirstDesc;
                        foreach (Signal s in firstApplicable) appliedSignalIds.Add(s.Id);
                    }
                    nextMission.Description = architectFirstDesc;
                    nextMission.BranchName = null;
                    nextMission.StartFromRef = fanOutStartRef;
                    nextMission.OwnedPaths = first.OwnedPaths;
                    nextMission.ReadsPaths = first.ReadsPaths;
                    nextMission.LastUpdateUtc = DateTime.UtcNow;
                    await _Database.Missions.UpdateAsync(nextMission, token).ConfigureAwait(false);
                    await RetitleDependentChainAsync(voyageMissions, nextMission, first.Title, first.Description, token).ConfigureAwait(false);
                    roots.Add(nextMission);

                    // Find what depends on this worker mission (Judge, TestEngineer stages)
                    // Create additional worker missions for remaining parsed items
                    for (int i = 1; i < parsed.Count; i++)
                    {
                                string additionalDesc = ArchitectHandoffMarker + "\n" + parsed[i].Description;
                                // Additional workers share the same voyageId; voyage-level signals apply to them too
                                List<Signal> additionalApplicable = GetApplicableMailboxSignals(unreadMailboxSignals, null, completedMission.VoyageId);
                                if (additionalApplicable.Count > 0)
                                {
                                    additionalDesc = BuildMailboxNotesBlock(additionalApplicable) + "\n\n" + additionalDesc;
                                    foreach (Signal s in additionalApplicable) appliedSignalIds.Add(s.Id);
                                }
                                Mission additionalWorker = new Mission(parsed[i].Title + " [Worker]", additionalDesc);
                                additionalWorker.Id = ArchitectSliceId(completedMission.Id, nextMission.Id, i);
                                additionalWorker.TenantId = completedMission.TenantId;
                                additionalWorker.UserId = completedMission.UserId;
                                additionalWorker.VoyageId = completedMission.VoyageId;
                                additionalWorker.VesselId = completedMission.VesselId;
                        additionalWorker.Persona = "Worker";
                        additionalWorker.DependsOnMissionId = completedMission.Id;
                        additionalWorker.BranchName = null;
                        additionalWorker.StartFromRef = fanOutStartRef;
                        additionalWorker.OwnedPaths = parsed[i].OwnedPaths;
                        additionalWorker.ReadsPaths = parsed[i].ReadsPaths;
                        // A read-only voyage must stay read-only end to end: missions spawned from an
                        // Architect's plan inherit the Architect mission's mode, so an audit or research
                        // voyage never silently turns its plan blocks into implementing missions.
                        additionalWorker.Mode = completedMission.Mode;
                        additionalWorker.IsEvaluation = completedMission.IsEvaluation;
                        if (parsed[i].WaitForOtherMissions)
                            additionalWorker.IntegrationBarrier = CreatePreparingIntegrationBarrier(completedMission, additionalWorker, parsed);
                        additionalWorker = await _Database.Missions.CreateAsync(additionalWorker, token).ConfigureAwait(false);
                        await CopyPlaybookSnapshotsAsync(nextMission.Id, additionalWorker.Id, token).ConfigureAwait(false);
                        roots.Add(additionalWorker);
                        _Logging.Info(_Header + "architect created additional worker mission " + additionalWorker.Id + ": " + parsed[i].Title);

                        await CloneDependentChainAsync(voyageMissions, nextMission, additionalWorker, parsed[i].Title, parsed[i].Description, token).ConfigureAwait(false);
                    }
                }
            }

                    voyageMissions = await _Database.Missions.EnumerateByVoyageAsync(completedMission.VoyageId!, token).ConfigureAwait(false);
                    List<Mission> acceptedTerminals = GetArchitectBarrierTerminals(voyageMissions, roots);
                    await ApplyArchitectMissionDependenciesAsync(completedMission, parsed, roots, token).ConfigureAwait(false);
                    if (parsed[parsed.Count - 1].WaitForOtherMissions)
                        await AcceptArchitectIntegrationBarrierAsync(completedMission, parsed, roots, acceptedTerminals, token).ConfigureAwait(false);
                    foreach (string signalId in appliedSignalIds)
                        await _Database.Signals.MarkReadAsync(signalId, token).ConfigureAwait(false);
                    await MarkArchitectFanOutCompleteAsync(completedMission, token).ConfigureAwait(false);
                    return true; // Architect special handling complete, skip normal handoff
                }

                bool hadArchitectMarkers = ArchitectMissionBlocks.ContainsAnyMarker(completedMission.AgentOutput);

                string failureReason = parseResult.InvalidPlanReason != null
                    ? "Architect plan was rejected: " + parseResult.InvalidPlanReason
                    : hadArchitectMarkers
                    ? "Architect produced no valid [ARMADA:MISSION] definitions in output: it carries a mission marker but no block that opens with [ARMADA:MISSION] at the start of a line and holds a title"
                    : "Architect produced no [ARMADA:MISSION] markers in output";

                _Logging.Warn(_Header + "architect mission " + completedMission.Id +
                    " produced no valid mission definitions -- marking as failed");
                completedMission.Status = MissionStatusEnum.Failed;
                completedMission.FailureReason = failureReason;
                completedMission.CompletedUtc = DateTime.UtcNow;
                completedMission.LastUpdateUtc = DateTime.UtcNow;
                await MissionStatusWrites.WriteAsync(_Database.Missions, completedMission, _Logging, token).ConfigureAwait(false);
                return false;
            }

            // D20 handoff outcome. Before the next stage's brief is frozen, ask whether this finished
            // stage actually did its job. A blocked or off-premise outcome halts the voyage now (cancel
            // the pending stages, open one incident, preserve the branch) instead of passing the block
            // down to fail at the Judge; a partial outcome Mails the next stage the unmet criteria and
            // lets it run, or holds it for an operator choice when the handoff-outcome hold is on. When
            // the adapter is not wired the deterministic handoff below stands unchanged, which is the
            // operationally-off state. A released hold already has its decision: it Mails as the operator
            // or the timeout chose and hands off without asking again.
            if (heldRelease != null)
            {
                if (heldRelease.Mail)
                {
                    await MailPartialUnmetCriteriaAsync(completedMission, dependentMissions,
                        HandoffOutcomeVerdict.MailPartial(heldRelease.UnmetCriterionIndices), token).ConfigureAwait(false);
                }
            }
            else if (HandoffOutcomeAdapter != null
                && await ApplyHandoffOutcomeDecisionAsync(completedMission, dependentMissions, voyageMissions, token).ConfigureAwait(false))
            {
                return false;
            }

            // D22 test_covers. When a TestEngineer stage hands off, ask whether each added test actually
            // covers the reported symptom; a doubted test becomes a Judge instruction prepended to the
            // next brief. It never fails the stage, so the handoff proceeds normally afterwards.
            if (TestCoversAdapter != null && IsPersona(completedMission.Persona, PersonaCatalog.TestEngineer))
            {
                await ApplyTestCoversHandoffAsync(completedMission, dependentMissions, token).ConfigureAwait(false);
            }

            // D24 lint_finding. When a Linter stage hands off, route its findings so only correctness or
            // safety findings at must_fix or above reach the Judge as blocking and style preferences
            // become evidence notes. The Linter's own result is unchanged; only the next brief's routing
            // note is added, so the handoff proceeds normally afterwards.
            if (LintFindingAdapter != null && IsPersona(completedMission.Persona, PersonaCatalog.Linter))
            {
                await ApplyLintFindingHandoffAsync(completedMission, dependentMissions, token).ConfigureAwait(false);
            }

            // D26 prior_art (Judge seam). When a Worker stage hands off, retrieve prior-art candidates for
            // the diff's added types and, when the model reads the diff as re-implementing a candidate,
            // prepend a Judge review instruction to the next brief. It is a review instruction, never a
            // verdict: the Judge still judges. The handoff proceeds normally afterwards.
            if (PriorArtAdapter != null && IsPersona(completedMission.Persona, PersonaCatalog.Worker))
            {
                await ApplyPriorArtJudgeHandoffAsync(completedMission, dependentMissions, token).ConfigureAwait(false);
            }

            // Custom decisions (MissionDiff surface). When a Worker stage hands off, every operator-defined
            // MissionDiff decision that is not Off reads the diff; each bound decision that flags becomes a
            // Judge review instruction prepended to the next brief. A flag is never a verdict and never
            // fails the stage, so the handoff proceeds normally afterwards.
            if (CustomDecisionAdapter != null && IsPersona(completedMission.Persona, PersonaCatalog.Worker))
            {
                await ApplyCustomDecisionsHandoffAsync(completedMission, dependentMissions, token).ConfigureAwait(false);
            }

            foreach (Mission nextMission in dependentMissions)
            {
                if (HasIntegrationBarrierRecord(nextMission)) continue;
                await PrepareSingleDependentHandoffAsync(completedMission, nextMission, unreadMailboxSignals, appliedSignalIds, voyageMissions, true, token).ConfigureAwait(false);
            }

            // Mark drained signals as read after all downstream missions are updated
            foreach (string signalId in appliedSignalIds)
                await _Database.Signals.MarkReadAsync(signalId, token).ConfigureAwait(false);

            return true;
        }

        /// <summary>
        /// Consult the D20 handoff-outcome decision for a finished stage and apply its verdict. A
        /// blocked or off-premise outcome halts the voyage: the pending dependents are cancelled with
        /// <c>handoff_blocked:&lt;outcome&gt;</c>, one incident is opened carrying the block and the
        /// finished stage's output tail as the question text, and the finished stage's branch is left untouched (preserved).
        /// A partial outcome does not halt: the unmet acceptance criteria are prepended to each
        /// dependent's brief as an orchestrator note, and the caller continues the normal handoff. When
        /// the handoff-outcome hold is enabled and the partial confidence is at least
        /// <see cref="HandoffOutcomeHold.MinimumConfidence"/>, the finished stage is held for an operator
        /// choice instead and the caller skips the handoff. The decision never approves work, never
        /// lands, and never bypasses the Judge — a halt opens an incident rather than passing work
        /// through. Never throws into the handoff.
        /// </summary>
        /// <param name="completedMission">The finished stage.</param>
        /// <param name="dependentMissions">The pending dependents about to receive the handoff.</param>
        /// <param name="voyageMissions">Every mission of the voyage, for the finished stage's pipeline position.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>True when the voyage was halted or the handoff is held and the caller must skip the normal handoff; false otherwise.</returns>
        private async Task<bool> ApplyHandoffOutcomeDecisionAsync(Mission completedMission, List<Mission> dependentMissions, List<Mission> voyageMissions, CancellationToken token)
        {
            if (HandoffOutcomeAdapter == null) return false;

            // Cheap pre-check: when the decision is Off the adapter returns the rule without a call, so
            // skip building the state (which enumerates objectives to read acceptance criteria) entirely.
            if (_Settings.TypedDecisions.For("handoff_outcome").Mode == TypedDecisionModeEnum.Off) return false;

            HandoffOutcomeVerdict verdict;
            try
            {
                bool markerPresent = ProgressParser.HasSignal(completedMission.AgentOutput, "result", "verdict");
                DescribeStagePosition(completedMission, voyageMissions, out int stagePosition, out List<string> laterStages);

                HandoffOutcomeDecisionInput input = new HandoffOutcomeDecisionInput
                {
                    Mission = completedMission,
                    OutputTail = LastOutputLines(completedMission.AgentOutput, 40),
                    DiffStat = SummarizeDiffStat(completedMission.DiffSnapshot),
                    AcceptanceCriteria = await ReadObjectiveAcceptanceCriteriaAsync(completedMission, token).ConfigureAwait(false),
                    Persona = completedMission.Persona ?? String.Empty,
                    MarkerPresent = markerPresent,
                    StagePosition = stagePosition,
                    StageCount = stagePosition + laterStages.Count,
                    LaterStages = laterStages
                };

                verdict = await HandoffOutcomeAdapter.DecideAsync(input, HandoffOutcomeVerdict.Proceed(), token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // The adapter is contracted never to throw; guard anyway so a decision can never break
                // the handoff. The deterministic handoff stands.
                _Logging.Warn(_Header + "handoff-outcome decision failed for mission " + completedMission.Id + ", handoff proceeds: " + ex.Message);
                return false;
            }

            if (verdict.Action == HandoffOutcomeAction.Halt)
            {
                await HaltVoyageForBlockedHandoffAsync(completedMission, verdict, token).ConfigureAwait(false);
                return true;
            }

            if (verdict.Action == HandoffOutcomeAction.MailPartial)
            {
                if (await TryEngageHandoffOutcomeHoldAsync(completedMission, verdict, token).ConfigureAwait(false))
                    return true;

                await MailPartialUnmetCriteriaAsync(completedMission, dependentMissions, verdict, token).ConfigureAwait(false);
            }

            return false;
        }

        /// <summary>
        /// The finished stage's place in its pipeline: its 1-based position along the dependency chain
        /// from the root stage, and the personas of the stages that still follow it (the earliest-created
        /// dependent at each step). A stage outside a chain is position 1 with no later stages.
        /// </summary>
        /// <param name="completedMission">The finished stage.</param>
        /// <param name="voyageMissions">Every mission of the voyage.</param>
        /// <param name="position">The 1-based position.</param>
        /// <param name="laterStages">The later stages' personas, in order.</param>
        internal static void DescribeStagePosition(Mission completedMission, List<Mission> voyageMissions, out int position, out List<string> laterStages)
        {
            position = 1;
            laterStages = new List<string>();
            if (completedMission == null) return;

            Dictionary<string, Mission> byId = new Dictionary<string, Mission>(StringComparer.Ordinal);
            foreach (Mission m in voyageMissions ?? new List<Mission>())
            {
                if (m != null && !String.IsNullOrEmpty(m.Id)) byId[m.Id] = m;
            }

            HashSet<string> visited = new HashSet<string>(StringComparer.Ordinal) { completedMission.Id };
            Mission current = completedMission;
            while (!String.IsNullOrEmpty(current.DependsOnMissionId)
                && byId.TryGetValue(current.DependsOnMissionId!, out Mission? parent)
                && parent != null && visited.Add(parent.Id))
            {
                position++;
                current = parent;
            }

            current = completedMission;
            while (true)
            {
                string currentId = current.Id;
                Mission? next = byId.Values
                    .Where(m => String.Equals(m.DependsOnMissionId, currentId, StringComparison.Ordinal) && !visited.Contains(m.Id))
                    .OrderBy(m => m.CreatedUtc)
                    .FirstOrDefault();
                if (next == null) break;
                visited.Add(next.Id);
                laterStages.Add(String.IsNullOrWhiteSpace(next.Persona) ? "Worker" : next.Persona!);
                current = next;
            }
        }

        /// <summary>
        /// Read the finished stage's objective acceptance criteria for the D20 handoff state, best
        /// effort. An objective references its voyages (not the reverse), so the objective is found by
        /// the voyage-id membership; a miss returns an empty list. The criteria only feed the partial
        /// Mail's unmet-criterion list, so an empty list simply yields a generic partial note.
        /// </summary>
        private async Task<IReadOnlyList<string>> ReadObjectiveAcceptanceCriteriaAsync(Mission completedMission, CancellationToken token)
        {
            if (String.IsNullOrEmpty(completedMission.VoyageId)) return new List<string>();

            Objective? objective = await VoyageObjectiveResolver.ResolveAsync(_Database, completedMission.VoyageId, token).ConfigureAwait(false);
            if (objective?.AcceptanceCriteria == null) return new List<string>();
            return objective.AcceptanceCriteria.Where(item => !String.IsNullOrWhiteSpace(item)).ToList();
        }

        /// <summary>
        /// Halt a voyage whose finished stage the D20 decision found blocked or off premise: cancel the
        /// pending dependents (which cascade-cancels their own dependents), open one incident carrying
        /// the block and the finished stage's output as the question text. The finished stage's branch is left untouched, so the
        /// work is preserved for the operator. Never throws into the handoff.
        /// </summary>
        private async Task HaltVoyageForBlockedHandoffAsync(Mission completedMission, HandoffOutcomeVerdict verdict, CancellationToken token)
        {
            string reason = verdict.HaltReason ?? "handoff_blocked:unclear";
            try
            {
                // Cancel the pending dependents so no downstream captain runs on a blocked handoff. The
                // completed mission's branch is preserved (not modified here) for the operator.
                await CancelDependentPipelineStagesAsync(completedMission, token).ConfigureAwait(false);
                foreach (Mission dependent in await _Database.Missions.EnumerateByVoyageAsync(completedMission.VoyageId ?? String.Empty, token).ConfigureAwait(false))
                {
                    if (dependent.DependsOnMissionId == completedMission.Id
                        && dependent.Status == MissionStatusEnum.Cancelled
                        && (dependent.FailureReason == null || dependent.FailureReason.StartsWith(MissionDependentCancellation.BlockedByFailedDependencyPrefix, StringComparison.Ordinal)))
                    {
                        dependent.FailureReason = reason;
                        dependent.LastUpdateUtc = DateTime.UtcNow;
                        await _Database.Missions.UpdateAsync(dependent, token).ConfigureAwait(false);
                    }
                }

                await OpenHandoffBlockedIncidentAsync(completedMission, verdict, reason, token).ConfigureAwait(false);

                await UpdateVoyageTerminalStatusAsync(completedMission.VoyageId, token).ConfigureAwait(false);
                _Logging.Warn(_Header + "handoff halted voyage " + completedMission.VoyageId + " at " + reason
                    + "; pending stages cancelled, branch preserved, incident opened");
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "handoff halt for mission " + completedMission.Id + " partly failed (" + reason + "): " + ex.Message);
            }
        }

        /// <summary>
        /// Put a blocked stage's question in front of its dispatching operator: one open incident for the mission.
        /// Idempotent per mission: an open blocked-question incident for the same mission is not duplicated. Never throws into completion.
        /// </summary>
        /// <param name="mission">The blocked mission, already failed with its captain_blocked reason.</param>
        /// <param name="question">The captain's question.</param>
        /// <param name="token">Cancellation token.</param>
        private async Task RaiseBlockedQuestionAsync(Mission mission, string question, CancellationToken token)
        {
            string stage = mission.Persona ?? "Worker";
            try
            {
                IncidentService incidents = new IncidentService(_Database);
                AuthContext auth = AuthContext.Authenticated(
                    mission.TenantId ?? Constants.DefaultTenantId,
                    mission.UserId ?? Constants.DefaultUserId,
                    false,
                    true,
                    "MissionCompletion",
                    principalDisplay: "Armada Mission Completion");

                List<Incident> existing = await incidents.EnumerateActiveAsync(auth, new IncidentQuery
                {
                    MissionId = mission.Id
                }, token).ConfigureAwait(false);
                if (!existing.Any(item => CaptainBlockedResult.IsBlockedFailure(item.RootCause)))
                {
                    string title = mission.Title ?? mission.Id;
                    if (title.Length > 96) title = title.Substring(0, 96);
                    await incidents.CreateAutomaticallyAsync(auth, new IncidentUpsertRequest
                    {
                        Title = "Blocked stage question: " + title,
                        Summary = "The " + stage + " stage of " + mission.Mode + " mission " + mission.Id
                            + " ended with [ARMADA:RESULT] BLOCKED. It needs operator triage; it was not completed, handed off, or retried.",
                        Status = IncidentStatusEnum.Open,
                        Severity = IncidentSeverityEnum.High,
                        VesselId = mission.VesselId,
                        MissionId = mission.Id,
                        VoyageId = mission.VoyageId,
                        Impact = "The voyage stops at this stage and does not complete as a success.",
                        RootCause = CaptainBlockedResult.FailureReasonPrefix + " " + stage + " stage blocked on a question requiring operator triage",
                        RecoveryNotes = "Answer the captain's question, then re-dispatch the stage with the answer in its brief.\n\n"
                            + CaptainBlockedResult.QuestionHeading + "\n" + question,
                        DetectedUtc = DateTime.UtcNow
                    }, token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not raise the blocked question for mission " + mission.Id + ": " + ex.Message);
            }
        }

        /// <summary>
        /// Open one incident for a D20 handoff halt, carrying the block and the finished stage's output
        /// tail as the question text. Idempotent per mission: an open incident for the same mission is
        /// not duplicated.
        /// </summary>
        private async Task OpenHandoffBlockedIncidentAsync(Mission completedMission, HandoffOutcomeVerdict verdict, string reason, CancellationToken token)
        {
            IncidentService incidents = new IncidentService(_Database);
            AuthContext auth = AuthContext.Authenticated(
                completedMission.TenantId ?? Constants.DefaultTenantId,
                completedMission.UserId ?? Constants.DefaultUserId,
                false,
                true,
                "MissionHandoff",
                principalDisplay: "Armada Mission Handoff");

            List<Incident> existing = await incidents.EnumerateActiveAsync(auth, new IncidentQuery
            {
                MissionId = completedMission.Id
            }, token).ConfigureAwait(false);
            if (existing.Any(item => item.RootCause != null && item.RootCause.StartsWith("handoff_blocked:", StringComparison.Ordinal)))
            {
                return;
            }

            string title = completedMission.Title ?? completedMission.Id;
            if (title.Length > 96) title = title.Substring(0, 96);
            string questionText = LastOutputLines(completedMission.AgentOutput, 20);

            await incidents.CreateAutomaticallyAsync(auth, new IncidentUpsertRequest
            {
                Title = "Handoff blocked: " + title,
                Summary = "The " + (completedMission.Persona ?? "Worker") + " stage of mission " + completedMission.Id
                    + " was held at handoff (" + reason + "); the pending stages were cancelled before the next stage ran.",
                Status = IncidentStatusEnum.Open,
                Severity = IncidentSeverityEnum.High,
                VesselId = completedMission.VesselId,
                MissionId = completedMission.Id,
                VoyageId = completedMission.VoyageId,
                Impact = "The voyage is held after one stage instead of failing later at the Judge; the finished stage's branch is preserved.",
                RootCause = reason,
                RecoveryNotes = "Read the finished stage's question text below, supply the missing context or owner ruling, then re-dispatch from the preserved branch.\n\nStage output tail:\n" + questionText,
                DetectedUtc = DateTime.UtcNow
            }, token).ConfigureAwait(false);
        }

        /// <summary>
        /// Builds the orchestrator note that lists the acceptance criteria a partial stage left unmet. A stage that
        /// does the work (an Implementation Worker or TestEngineer) is told to complete them. A report-producing
        /// Worker in a read-only mode (a Research or Audit Worker, including a revising Worker) is told to complete
        /// the missing report work inside its read-only boundary: no product edits, builds, tests, commits or pushes.
        /// Every other stage, including every Judge and every read-only reviewer, is told to check them and report
        /// each one still unmet as a finding, never to do the prior stage's work itself.
        /// </summary>
        /// <param name="dependent">The pending stage that receives the note.</param>
        /// <param name="criteria">The objective's acceptance criteria, in order; may be empty.</param>
        /// <param name="unmetIndices">One-based indices of the unmet criteria; may be empty.</param>
        /// <returns>The note, including its markers.</returns>
        internal static string BuildPartialUnmetCriteriaNote(Mission dependent, IReadOnlyList<string> criteria, IReadOnlyList<int> unmetIndices)
        {
            bool doesTheWork = dependent != null && !dependent.IsReadOnlyMode
                && (IsPersona(dependent.Persona ?? "Worker", "Worker") || IsPersona(dependent.Persona, PersonaCatalog.TestEngineer));
            bool writesTheReport = dependent != null && dependent.IsReadOnlyMode && IsPersona(dependent.Persona ?? "Worker", "Worker");
            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            sb.AppendLine("[ORCHESTRATOR NOTES]");
            if (doesTheWork)
                sb.AppendLine("The prior stage's work is PARTIAL: the handoff-outcome check found acceptance criteria not yet met. "
                    + "Complete these before you finish, and treat any you cannot as a finding:");
            else if (writesTheReport)
                sb.AppendLine("The prior stage's report is PARTIAL: the handoff-outcome check found acceptance criteria not yet met. "
                    + "You produce the report, so complete the missing report work for these before you finish. "
                    + "Your read-only boundary is unchanged: do not edit product files, build, run tests, commit, or push. "
                    + "Report any you cannot complete as a finding:");
            else
                sb.AppendLine("The prior stage's work may be PARTIAL: the handoff-outcome check found acceptance criteria that look unmet. "
                    + "Check each one against the prior stage's work and report each one still unmet as a finding. "
                    + "Do not do the prior stage's work yourself:");
            if (unmetIndices != null && unmetIndices.Count > 0 && criteria != null && criteria.Count > 0)
            {
                foreach (int index in unmetIndices)
                {
                    if (index >= 1 && index <= criteria.Count)
                        sb.AppendLine("- " + criteria[index - 1]);
                    else
                        sb.AppendLine("- Acceptance criterion " + index + " (see the objective).");
                }
            }
            else
            {
                sb.AppendLine("- One or more acceptance criteria (see the objective) are not yet satisfied.");
            }
            sb.Append("[/ORCHESTRATOR NOTES]");
            return sb.ToString();
        }

        /// <summary>
        /// Prepend an orchestrator note listing the unmet acceptance criteria to each pending dependent's
        /// brief, for a D20 partial outcome. The handoff then proceeds normally, so the next stage runs
        /// with the unmet criteria in front of it. Never throws into the handoff.
        /// </summary>
        private async Task MailPartialUnmetCriteriaAsync(Mission completedMission, List<Mission> dependentMissions, HandoffOutcomeVerdict verdict, CancellationToken token)
        {
            try
            {
                IReadOnlyList<string> criteria = await ReadObjectiveAcceptanceCriteriaAsync(completedMission, token).ConfigureAwait(false);

                foreach (Mission dependent in dependentMissions)
                {
                    if (dependent.Description != null && dependent.Description.Contains("[ORCHESTRATOR NOTES]", StringComparison.Ordinal)
                        && dependent.Description.Contains("handoff-outcome check", StringComparison.Ordinal))
                    {
                        continue;
                    }
                    string note = BuildPartialUnmetCriteriaNote(dependent, criteria, verdict.UnmetCriterionIndices);
                    dependent.Description = note + "\n\n" + (dependent.Description ?? String.Empty);
                    dependent.LastUpdateUtc = DateTime.UtcNow;
                    await _Database.Missions.UpdateAsync(dependent, token).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "handoff partial-Mail for mission " + completedMission.Id + " failed, handoff proceeds without the note: " + ex.Message);
            }
        }

        /// <summary>
        /// Whether a mission's persona matches a catalogue persona, ignoring case and spaces. "Test
        /// Engineer" is canonical and older builds wrote "TestEngineer", so the comparison normalises
        /// both to the same token.
        /// </summary>
        private static bool IsPersona(string? persona, string catalogPersona)
        {
            if (String.IsNullOrWhiteSpace(persona)) return false;
            string a = persona.Replace(" ", String.Empty, StringComparison.Ordinal);
            string b = catalogPersona.Replace(" ", String.Empty, StringComparison.Ordinal);
            return String.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Consult the D21 <c>revision_kind</c> decision for a Judge NEEDS_REVISION and, when the model
        /// reads every revision item as non-behavioural at or above threshold, HOLD the rescue: the
        /// failure reason is marked <see cref="RevisionCommentOnlyRescueBlockMarker"/> so autonomous
        /// recovery blocks the rescue with reason <c>revision_comment_only</c>, and an incident is opened
        /// tagged for operator landing. The model never lands the work; a behavioural or test item, or a
        /// below-threshold reading, leaves the deterministic rescue path unchanged. Never throws into the
        /// caller.
        /// </summary>
        private async Task ApplyRevisionKindDecisionAsync(Mission mission, CancellationToken token)
        {
            if (RevisionKindAdapter == null) return;

            // Cheap pre-check: when the decision is Off the adapter returns the rule without a call, so
            // skip building the state (which reads the objective and parses the review) entirely.
            if (_Settings.TypedDecisions.For("revision_kind").Mode == TypedDecisionModeEnum.Off) return;

            try
            {
                IReadOnlyList<string> items = ExtractRevisionItems(mission.AgentOutput, mission.ReviewComment);
                if (items.Count == 0) return;

                RevisionKindDecisionInput input = new RevisionKindDecisionInput
                {
                    Mission = mission,
                    RevisionItems = items,
                    Symptom = await ReadObjectiveSymptomAsync(mission, token).ConfigureAwait(false)
                };

                RevisionKindVerdict verdict = await RevisionKindAdapter
                    .DecideAsync(input, RevisionKindVerdict.Proceed(), token).ConfigureAwait(false);

                if (verdict.Action != RevisionKindAction.BlockRescue) return;

                // Mark the failure so autonomous recovery blocks the rescue, and record the hold on the
                // mission. The work stays on its branch for the operator; nothing is landed here.
                if (mission.FailureReason == null
                    || !mission.FailureReason.Contains(RevisionCommentOnlyRescueBlockMarker, StringComparison.Ordinal))
                {
                    mission.FailureReason = (mission.FailureReason ?? "Judge verdict: NEEDS_REVISION")
                        + " " + RevisionCommentOnlyRescueBlockMarker;
                    mission.LastUpdateUtc = DateTime.UtcNow;
                    await _Database.Missions.UpdateAsync(mission, token).ConfigureAwait(false);
                }

                await AppendMissionActivityAsync(mission.Id,
                    "revision_kind: every NEEDS_REVISION item is non-behavioural wording; the rescue is held for an operator landing", token).ConfigureAwait(false);
                await OpenRevisionCommentOnlyIncidentAsync(mission, items, token).ConfigureAwait(false);
                _Logging.Info(_Header + "judge mission " + mission.Id
                    + " NEEDS_REVISION held for operator landing by revision_kind (rescue blocked, not landed)");
            }
            catch (Exception ex)
            {
                // The adapter is contracted never to throw; guard anyway so a decision can never break
                // Judge verdict handling. The deterministic rescue path stands.
                _Logging.Warn(_Header + "revision_kind decision failed for mission " + mission.Id + ", rescue path stands: " + ex.Message);
            }
        }

        /// <summary>
        /// Hold a Judge NEEDS_REVISION or FAIL for an operator ruling when the review declares that a required fix
        /// conflicts with a stated acceptance criterion (<see cref="JudgeCriterionConflicts"/>). The mission stays
        /// WorkProduced with the operator-review hold flag set and a hold reason that names the criterion-review
        /// incident, so neither the mission nor its voyage reads as failed while the ruling is pending, and no handoff,
        /// landing or rescue runs. The Judge's review is kept as the review comment, the incident names each conflict,
        /// and a <see cref="JudgeCriterionConflicts.HeldEventType"/> event is recorded. A review with no conflict line
        /// returns false and leaves the verdict to be recorded as usual.
        /// </summary>
        /// <param name="mission">The Judge mission, still WorkProduced.</param>
        /// <param name="verdict">The Judge verdict, NEEDS_REVISION or FAIL.</param>
        /// <param name="verdictFailureReason">The verdict's failure reason, if the verdict check wrote one.</param>
        /// <param name="token">Cancellation token.</param>
        /// <param name="completionWrites">Opted-in completion snapshot owner; null preserves other callers.</param>
        /// <returns>True when the verdict was held for criterion review.</returns>
        private async Task<bool> TryHoldForCriterionConflictAsync(Mission mission, JudgeVerdict verdict, string? verdictFailureReason, CancellationToken token, CompletionWriteState? completionWrites = null)
        {
            List<string> conflicts = JudgeCriterionConflicts.Extract(mission.AgentOutput);
            if (conflicts.Count == 0) return false;

            string verdictText = verdictFailureReason
                ?? (verdict == JudgeVerdict.Fail ? "Judge verdict: FAIL" : "Judge verdict: NEEDS_REVISION");

            string? incidentId = null;
            try
            {
                incidentId = await OpenCriterionConflictIncidentAsync(mission, conflicts, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // The hold stands without the incident: the hold reason says no incident was opened, and the
                // operator still rules with armada_review_hold.
                _Logging.Warn(_Header + "could not open the criterion-conflict incident for mission " + mission.Id
                    + "; the hold reason names no incident: " + ex.Message);
            }

            mission.HeldForOperatorReview = true;
            mission.HeldForOperatorReviewReason = JudgeCriterionConflicts.BuildHoldReason(incidentId, conflicts.Count);
            mission.ReviewComment = BuildJudgeReviewComment(mission.AgentOutput, verdictText);
            mission.LastUpdateUtc = DateTime.UtcNow;
            if (completionWrites == null) await _Database.Missions.UpdateAsync(mission, token).ConfigureAwait(false);
            else await completionWrites.SaveOrAbandonAsync(mission, token).ConfigureAwait(false);

            string summary = JudgeCriterionConflicts.ReasonCode + ": the Judge's required fix conflicts with "
                + conflicts.Count + " acceptance criteri" + (conflicts.Count == 1 ? "on" : "a")
                + "; the verdict is held for an operator ruling" + (incidentId == null ? String.Empty : " on incident " + incidentId);
            await AppendMissionActivityAsync(mission.Id, summary, token).ConfigureAwait(false);
            _Logging.Warn(_Header + "judge mission " + mission.Id + " " + verdict + " " + summary);

            try
            {
                ArmadaEvent evt = new ArmadaEvent(JudgeCriterionConflicts.HeldEventType,
                    "Judge mission " + mission.Id + " declared " + conflicts.Count
                    + " criterion conflict(s); the verdict is held for an operator ruling.");
                EventOwnerScope.ApplyFromMission(evt, mission);
                evt.EntityType = "mission";
                evt.EntityId = mission.Id;
                evt.MissionId = mission.Id;
                evt.VesselId = mission.VesselId;
                evt.VoyageId = mission.VoyageId;
                evt.Payload = JsonSerializer.Serialize(new
                {
                    missionId = mission.Id,
                    reason = JudgeCriterionConflicts.ReasonCode,
                    incidentId = incidentId,
                    conflicts = conflicts
                });
                await _Database.Events.CreateAsync(evt, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not record " + JudgeCriterionConflicts.HeldEventType + " for mission " + mission.Id + ": " + ex.Message);
            }

            return true;
        }

        /// <summary>
        /// Record the ruling and close its criterion-review incident only when a distinct cause is known.
        /// An incident kept active does not undo the ruling and remains available for the operator to resolve.
        /// </summary>
        private async Task CloseCriterionReviewIncidentAsync(Mission mission, string incidentId, string ruling, CancellationToken token)
        {
            try
            {
                IncidentService incidents = new IncidentService(_Database);
                AuthContext auth = AuthContext.Authenticated(
                    mission.TenantId ?? Constants.DefaultTenantId,
                    mission.UserId ?? Constants.DefaultUserId,
                    false,
                    true,
                    "MissionHandoff",
                    principalDisplay: "Armada Mission Handoff");
                Incident updatedIncident = await incidents.UpdateAutomaticallyAsync(auth, incidentId, new IncidentUpsertRequest
                {
                    Status = IncidentStatusEnum.Closed,
                    Postmortem = ruling,
                    ClosedUtc = DateTime.UtcNow
                }, token).ConfigureAwait(false);
                if (updatedIncident.Status != IncidentStatusEnum.Closed)
                    _Logging.Warn(_Header + "the ruling on mission " + mission.Id + " stands, but incident " + incidentId
                        + " remains " + updatedIncident.Status + ": automatic close held; "
                        + (updatedIncident.Status == IncidentStatusEnum.RolledBack ? "incident already RolledBack"
                            : IncidentRootCauseRule.Evaluate(updatedIncident.RootCause, updatedIncident.OpenedReason) ?? "incident status changed") + ".");
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "the ruling on mission " + mission.Id + " stands, but criterion-review incident " + incidentId
                    + " could not be closed; close it by hand: " + ex.Message);
            }
        }

        /// <summary>
        /// Open one incident for a Judge verdict held for operator criterion review. Idempotent per
        /// mission: an active incident whose root cause already names the reason is not duplicated, and
        /// autonomous recovery reuses this incident for its own block note.
        /// </summary>
        private async Task<string> OpenCriterionConflictIncidentAsync(Mission mission, IReadOnlyList<string> conflicts, CancellationToken token)
        {
            IncidentService incidents = new IncidentService(_Database);
            AuthContext auth = AuthContext.Authenticated(
                mission.TenantId ?? Constants.DefaultTenantId,
                mission.UserId ?? Constants.DefaultUserId,
                false,
                true,
                "MissionHandoff",
                principalDisplay: "Armada Mission Handoff");

            List<Incident> existing = await incidents.EnumerateActiveAsync(auth, new IncidentQuery
            {
                MissionId = mission.Id
            }, token).ConfigureAwait(false);
            Incident? open = existing.FirstOrDefault(item => item.RootCause != null && item.RootCause.Contains(JudgeCriterionConflicts.ReasonCode, StringComparison.Ordinal));
            if (open != null) return open.Id;

            string title = mission.Title ?? mission.Id;
            if (title.Length > 96) title = title.Substring(0, 96);
            System.Text.StringBuilder lines = new System.Text.StringBuilder();
            foreach (string conflict in conflicts) lines.AppendLine("- " + conflict);

            Incident created = await incidents.CreateAutomaticallyAsync(auth, new IncidentUpsertRequest
            {
                Title = "Criterion review: a required fix conflicts with an acceptance criterion on " + title,
                Summary = "The Judge for mission " + mission.Id + " requires a fix that cannot be made without breaking a stated "
                    + "acceptance criterion. The verdict is held for an operator ruling, so no rescue runs and the voyage stays open until the ruling.",
                Status = IncidentStatusEnum.Open,
                Severity = IncidentSeverityEnum.Medium,
                VesselId = mission.VesselId,
                MissionId = mission.Id,
                VoyageId = mission.VoyageId,
                Impact = "A rescue would build the fix and fail the next Judge against the unchanged criterion, so none is dispatched.",
                RootCause = JudgeCriterionConflicts.ReasonCode,
                RecoveryNotes = "Review each criterion below and rule on mission " + mission.Id + " with armada_review_hold. Clear lands the work as "
                    + "it stands (the criterion was wrong, or the required fix is out of scope). Fail ends the mission Failed with no rescue; correct "
                    + "the criterion on the objective and dispatch the work again. The ruling is recorded; this incident stays active until its cause is determined.\n\nConflicts (criterion -- conflict):\n" + lines,
                DetectedUtc = DateTime.UtcNow
            }, token).ConfigureAwait(false);
            return created.Id;
        }

        /// <summary>
        /// Open one incident for a D21 comment-only NEEDS_REVISION, tagged for operator landing.
        /// Idempotent per mission: an open incident whose root cause already names the marker is not
        /// duplicated. Autonomous recovery's own block path reuses this incident rather than opening a
        /// second one.
        /// </summary>
        private async Task OpenRevisionCommentOnlyIncidentAsync(Mission mission, IReadOnlyList<string> items, CancellationToken token)
        {
            IncidentService incidents = new IncidentService(_Database);
            AuthContext auth = AuthContext.Authenticated(
                mission.TenantId ?? Constants.DefaultTenantId,
                mission.UserId ?? Constants.DefaultUserId,
                false,
                true,
                "MissionHandoff",
                principalDisplay: "Armada Mission Handoff");

            List<Incident> existing = await incidents.EnumerateActiveAsync(auth, new IncidentQuery
            {
                MissionId = mission.Id
            }, token).ConfigureAwait(false);
            if (existing.Any(item => item.RootCause != null && item.RootCause.Contains(RevisionKindVerdict.RevisionCommentOnlyReason, StringComparison.Ordinal)))
            {
                return;
            }

            string title = mission.Title ?? mission.Id;
            if (title.Length > 96) title = title.Substring(0, 96);
            System.Text.StringBuilder revisions = new System.Text.StringBuilder();
            foreach (string item in items) revisions.AppendLine("- " + item);

            await incidents.CreateAutomaticallyAsync(auth, new IncidentUpsertRequest
            {
                Title = "Operator landing: comment-only NEEDS_REVISION on " + title,
                Summary = "The Judge returned NEEDS_REVISION for mission " + mission.Id
                    + " whose every revision item is comment, documentation, or boundary wording. The rescue is held; this is an operator landing, not a rescue.",
                Status = IncidentStatusEnum.Open,
                Severity = IncidentSeverityEnum.Medium,
                VesselId = mission.VesselId,
                MissionId = mission.Id,
                VoyageId = mission.VoyageId,
                Impact = "A full rescue chain is avoided; the finished work stays on its branch for an operator to land after applying the wording revisions.",
                RootCause = RevisionKindVerdict.RevisionCommentOnlyReason,
                RecoveryNotes = "Apply the wording revisions below to the finished branch and land it as operator; do not dispatch a rescue.\n\nRevision items:\n" + revisions,
                DetectedUtc = DateTime.UtcNow
            }, token).ConfigureAwait(false);
        }

        /// <summary>
        /// Extract the Judge's revision items from its output, best effort: bullet or numbered lines,
        /// preferring those under a revisions-style heading. Falls back to the review comment's non-empty
        /// prose lines when no list is present. Bounded in count and per-item length so the state stays
        /// small.
        /// </summary>
        private static IReadOnlyList<string> ExtractRevisionItems(string? agentOutput, string? reviewComment)
        {
            const int maxItems = 12;
            const int maxLen = 240;
            List<string> items = new List<string>();

            foreach (string source in new[] { agentOutput ?? String.Empty, reviewComment ?? String.Empty })
            {
                if (items.Count > 0) break;
                foreach (string raw in source.Split('\n'))
                {
                    string line = raw.Trim();
                    if (line.Length == 0) continue;
                    bool bullet = line.StartsWith("- ", StringComparison.Ordinal)
                        || line.StartsWith("* ", StringComparison.Ordinal)
                        || (line.Length > 2 && Char.IsDigit(line[0]) && (line[1] == '.' || line[1] == ')'));
                    if (!bullet) continue;
                    string item = line.TrimStart('-', '*', ' ');
                    int dot = item.IndexOf('.');
                    if (dot >= 0 && dot <= 2 && item.Length > dot + 1 && Char.IsDigit(item[0])) item = item.Substring(dot + 1).Trim();
                    if (item.Length == 0) continue;
                    if (item.Length > maxLen) item = item.Substring(0, maxLen);
                    items.Add(item);
                    if (items.Count >= maxItems) break;
                }
            }

            return items;
        }

        /// <summary>
        /// Read the objective's reported-symptom sentence for a mission's voyage, best effort: the first
        /// sentence of the objective description, else its title. A miss returns an empty string.
        /// </summary>
        private async Task<string> ReadObjectiveSymptomAsync(Mission mission, CancellationToken token)
        {
            if (String.IsNullOrEmpty(mission.VoyageId)) return String.Empty;
            Objective? objective = await VoyageObjectiveResolver.ResolveAsync(_Database, mission.VoyageId, token).ConfigureAwait(false);
            if (objective == null) return String.Empty;

            string text = !String.IsNullOrWhiteSpace(objective.Description) ? objective.Description! : (objective.Title ?? String.Empty);
            text = text.Trim();
            int stop = text.IndexOf('.');
            if (stop > 0) text = text.Substring(0, stop + 1);
            if (text.Length > 240) text = text.Substring(0, 240);
            return text;
        }

        /// <summary>
        /// Consult the D22 <c>test_covers</c> decision for a finished TestEngineer stage and, when the
        /// model doubts an added test, prepend the Judge instructions to each pending dependent's brief.
        /// It never fails the stage; the handoff proceeds normally afterwards. Never throws into the
        /// handoff.
        /// </summary>
        private async Task ApplyTestCoversHandoffAsync(Mission completedMission, List<Mission> dependentMissions, CancellationToken token)
        {
            if (TestCoversAdapter == null) return;
            if (_Settings.TypedDecisions.For("test_covers").Mode == TypedDecisionModeEnum.Off) return;

            try
            {
                IReadOnlyList<TestCoversMethod> addedTests = ExtractAddedTestMethods(completedMission.DiffSnapshot);
                if (addedTests.Count == 0) return;

                TestCoversDecisionInput input = new TestCoversDecisionInput
                {
                    Mission = completedMission,
                    AddedTests = addedTests,
                    Symptom = await ReadObjectiveSymptomAsync(completedMission, token).ConfigureAwait(false)
                };

                TestCoversVerdict verdict = await TestCoversAdapter
                    .DecideAsync(input, TestCoversVerdict.NoInstructions(), token).ConfigureAwait(false);
                if (!verdict.HasInstructions) return;

                System.Text.StringBuilder sb = new System.Text.StringBuilder();
                sb.AppendLine("[ORCHESTRATOR NOTES]");
                sb.AppendLine("The test_covers check doubts one or more added tests actually exercise the reported symptom. "
                    + "As the Judge, verify each instruction below and treat a test that stays green without the change as a finding:");
                foreach (string instruction in verdict.JudgeInstructions) sb.AppendLine("- " + instruction);
                sb.Append("[/ORCHESTRATOR NOTES]");
                string note = sb.ToString();

                await PrependOrchestratorNoteAsync(dependentMissions, "test_covers check", note, token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "test_covers handoff for mission " + completedMission.Id + " failed, handoff proceeds without the note: " + ex.Message);
            }
        }

        /// <summary>
        /// Consult the D24 <c>lint_finding</c> decision for a finished Linter stage and, when the model
        /// routes any finding, prepend a routing note to each pending dependent's brief: correctness and
        /// safety findings at must_fix or above are marked blocking and style preferences become evidence
        /// notes. The Linter's own result is unchanged; the handoff proceeds normally afterwards. Never
        /// throws into the handoff.
        /// </summary>
        private async Task ApplyLintFindingHandoffAsync(Mission completedMission, List<Mission> dependentMissions, CancellationToken token)
        {
            if (LintFindingAdapter == null) return;
            if (_Settings.TypedDecisions.For("lint_finding").Mode == TypedDecisionModeEnum.Off) return;

            try
            {
                IReadOnlyList<string> findings = ExtractLintFindings(completedMission.AgentOutput);
                if (findings.Count == 0) return;

                LintFindingDecisionInput input = new LintFindingDecisionInput
                {
                    Mission = completedMission,
                    Findings = findings
                };

                LintFindingVerdict verdict = await LintFindingAdapter
                    .DecideAsync(input, LintFindingVerdict.Unrouted(), token).ConfigureAwait(false);
                if (!verdict.HasRouting) return;

                System.Text.StringBuilder sb = new System.Text.StringBuilder();
                sb.AppendLine("[ORCHESTRATOR NOTES]");
                sb.AppendLine("The lint_finding check routed the Linter's findings. The Linter's own report is unchanged; treat the "
                    + "routing below as guidance on which findings block:");
                if (verdict.BlockingFindings.Count > 0)
                {
                    sb.AppendLine("Blocking (correctness/safety at must_fix or above) — treat as required:");
                    foreach (string blocking in verdict.BlockingFindings) sb.AppendLine("- " + blocking);
                }
                if (verdict.EvidenceNotes.Count > 0)
                {
                    sb.AppendLine("Evidence only (style preference) — do not block on these:");
                    foreach (string evidence in verdict.EvidenceNotes) sb.AppendLine("- " + evidence);
                }
                sb.Append("[/ORCHESTRATOR NOTES]");
                string note = sb.ToString();

                await PrependOrchestratorNoteAsync(dependentMissions, "lint_finding check", note, token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "lint_finding handoff for mission " + completedMission.Id + " failed, handoff proceeds without the note: " + ex.Message);
            }
        }

        /// <summary>
        /// Consult the D26 <c>prior_art</c> decision for a finished Worker stage and, when the model reads
        /// the diff as re-implementing a capability already present in a candidate, prepend a Judge review
        /// instruction to each pending dependent's brief. It is a review instruction, never a verdict: the
        /// Judge still judges. Never throws into the handoff.
        /// </summary>
        private async Task ApplyPriorArtJudgeHandoffAsync(Mission completedMission, List<Mission> dependentMissions, CancellationToken token)
        {
            if (PriorArtAdapter == null) return;
            if (_Settings.TypedDecisions.For(TypedPriorArtAdapter.DecisionPoint).Mode == TypedDecisionModeEnum.Off) return;

            try
            {
                string addedDeclarations = ExtractAddedDeclarations(completedMission.DiffSnapshot);
                if (String.IsNullOrWhiteSpace(addedDeclarations)) return;
                if (String.IsNullOrWhiteSpace(completedMission.VesselId)) return;

                Vessel? vessel = await _Database.Vessels.ReadAsync(completedMission.VesselId!, token).ConfigureAwait(false);
                if (vessel == null) return;

                string? instruction = await PriorArtAdapter
                    .EvaluateJudgeInstructionAsync(completedMission, vessel, addedDeclarations, token).ConfigureAwait(false);
                if (String.IsNullOrWhiteSpace(instruction)) return;

                System.Text.StringBuilder sb = new System.Text.StringBuilder();
                sb.AppendLine("[ORCHESTRATOR NOTES]");
                sb.AppendLine(instruction);
                sb.Append("[/ORCHESTRATOR NOTES]");

                await PrependOrchestratorNoteAsync(dependentMissions, "prior_art check", sb.ToString(), token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "prior_art handoff for mission " + completedMission.Id + " failed, handoff proceeds without the note: " + ex.Message);
            }
        }

        /// <summary>
        /// The phrase that marks a custom-decision note in a brief, so a repeated handoff adds it once.
        /// </summary>
        public const string CustomDecisionNotePhrase = "custom decision check";

        /// <summary>
        /// Run the operator's MissionDiff custom decisions over a finished Worker stage and, when any
        /// bound decision flags, prepend one Judge review instruction per flag to each pending
        /// dependent's brief. Every call records its own event whether or not it flags. Never throws
        /// into the handoff.
        /// </summary>
        private async Task ApplyCustomDecisionsHandoffAsync(Mission completedMission, List<Mission> dependentMissions, CancellationToken token)
        {
            if (CustomDecisionAdapter == null) return;

            try
            {
                string? vesselName = null;
                if (!String.IsNullOrWhiteSpace(completedMission.VesselId))
                {
                    Vessel? vessel = await _Database.Vessels.ReadAsync(completedMission.VesselId!, token).ConfigureAwait(false);
                    vesselName = vessel?.Name;
                }
                List<CustomDecisionOutcome> outcomes = await CustomDecisionAdapter
                    .RunMissionDiffAsync(completedMission, vesselName, token).ConfigureAwait(false);
                List<CustomDecisionOutcome> flags = outcomes.Where(o => o.DidFlag).ToList();
                if (flags.Count == 0) return;

                System.Text.StringBuilder sb = new System.Text.StringBuilder();
                sb.AppendLine("[ORCHESTRATOR NOTES]");
                sb.AppendLine("The " + CustomDecisionNotePhrase + " flagged this change. A flag is a review instruction, "
                    + "not a verdict: as the Judge, verify each item below against the diff and treat a confirmed one as a finding.");
                foreach (CustomDecisionOutcome flag in flags)
                {
                    string about = String.IsNullOrWhiteSpace(flag.Description) ? String.Empty : " (" + flag.Description.Trim() + ")";
                    string questions = flag.FlaggedQuestions.Count > 0 ? " on " + String.Join(", ", flag.FlaggedQuestions) : String.Empty;
                    string confidence = flag.Confidence.HasValue
                        ? " at " + flag.Confidence.Value.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)
                        : String.Empty;
                    sb.AppendLine("- " + flag.Name + about + ": flagged" + questions + confidence + ".");
                }
                sb.Append("[/ORCHESTRATOR NOTES]");

                await PrependOrchestratorNoteAsync(dependentMissions, CustomDecisionNotePhrase, sb.ToString(), token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "custom decision handoff for mission " + completedMission.Id + " failed, handoff proceeds without the note: " + ex.Message);
            }
        }

        /// <summary>
        /// Extract added type and method declarations from a unified diff snapshot, best effort: added
        /// (<c>+</c>) lines that declare a type or a method, bounded in count and total length so the
        /// retrieval state stays small. The retriever mines the type and method NAMES from these lines.
        /// </summary>
        private static string ExtractAddedDeclarations(string? diffSnapshot)
        {
            const int maxLines = 120;
            const int maxChars = 8000;
            if (String.IsNullOrEmpty(diffSnapshot)) return String.Empty;

            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            int count = 0;
            foreach (string raw in diffSnapshot.Split('\n'))
            {
                if (count >= maxLines || sb.Length >= maxChars) break;
                if (raw.Length == 0 || raw[0] != '+') continue;
                if (raw.StartsWith("+++", StringComparison.Ordinal)) continue;
                string content = raw.Substring(1).Trim();
                if (content.Length == 0) continue;
                bool declaresType = content.Contains("class ", StringComparison.Ordinal)
                    || content.Contains("record ", StringComparison.Ordinal)
                    || content.Contains("interface ", StringComparison.Ordinal)
                    || content.Contains("struct ", StringComparison.Ordinal)
                    || content.Contains("enum ", StringComparison.Ordinal);
                bool declaresMethod = content.Contains('(') && (content.Contains("public ", StringComparison.Ordinal)
                    || content.Contains("private ", StringComparison.Ordinal)
                    || content.Contains("internal ", StringComparison.Ordinal)
                    || content.Contains("protected ", StringComparison.Ordinal));
                if (!declaresType && !declaresMethod) continue;
                sb.AppendLine(content);
                count++;
            }
            return sb.ToString();
        }

        /// <summary>
        /// Add an orchestrator note to each pending dependent's brief, idempotent on a distinctive
        /// phrase so a repeated handoff does not add the block twice. The brief renders the note before the
        /// description.
        /// </summary>
        private async Task PrependOrchestratorNoteAsync(List<Mission> dependentMissions, string idempotencyPhrase, string note, CancellationToken token)
        {
            foreach (Mission dependent in dependentMissions)
            {
                if (dependent.Description != null && dependent.Description.Contains(idempotencyPhrase, StringComparison.Ordinal))
                    continue;
                // The note goes into a typed row keyed by its check; the first note of a check is kept.
                if (_Database.MissionNotes != null)
                {
                    await _Database.MissionNotes.AddIfAbsentAsync(new MissionNote(dependent.Id, MissionNoteKindEnum.OrchestratorNote,
                        idempotencyPhrase, note), token).ConfigureAwait(false);
                    continue;
                }

                dependent.Description = note + "\n\n" + (dependent.Description ?? String.Empty);
                dependent.LastUpdateUtc = DateTime.UtcNow;
                await _Database.Missions.UpdateAsync(dependent, token).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Extract added test methods from a unified diff snapshot, best effort: a test method is an
        /// added (<c>+</c>) attributed method or a recognized Armada RunTest registration, with a bounded
        /// body of the following added lines. Bounded in count, name length, and body length so the state
        /// stays small.
        /// </summary>
        private static IReadOnlyList<TestCoversMethod> ExtractAddedTestMethods(string? diffSnapshot)
        {
            const int maxTests = 12;
            const int maxBodyLines = 60;

            static bool ContainsTestAttribute(string attributeList)
            {
                if (attributeList.Length > 512) return false;

                int nesting = 0;
                int start = 0;
                bool found = false;
                for (int i = 0; i <= attributeList.Length; i++)
                {
                    if (i < attributeList.Length)
                    {
                        if (attributeList[i] == '(') nesting++;
                        else if (attributeList[i] == ')') nesting--;
                    }

                    if (i < attributeList.Length && (attributeList[i] != ',' || nesting != 0)) continue;

                    string attribute = attributeList.Substring(start, i - start).Trim();
                    int argumentList = attribute.IndexOf('(');
                    if (argumentList >= 0) attribute = attribute.Substring(0, argumentList).Trim();
                    int qualifier = attribute.LastIndexOf('.');
                    if (qualifier >= 0) attribute = attribute.Substring(qualifier + 1);
                    if (attribute.EndsWith("Attribute", StringComparison.Ordinal))
                    {
                        attribute = attribute.Substring(0, attribute.Length - "Attribute".Length);
                    }

                    if (attribute.Equals("Fact", StringComparison.OrdinalIgnoreCase)
                        || attribute.Equals("Theory", StringComparison.OrdinalIgnoreCase)
                        || attribute.Equals("Test", StringComparison.OrdinalIgnoreCase)
                        || attribute.Equals("TestCase", StringComparison.OrdinalIgnoreCase)
                        || attribute.Equals("TestCaseSource", StringComparison.OrdinalIgnoreCase)
                        || attribute.Equals("TestMethod", StringComparison.OrdinalIgnoreCase)
                        || attribute.Equals("DataTestMethod", StringComparison.OrdinalIgnoreCase))
                    {
                        found = true;
                    }

                    start = i + 1;
                }

                return found;
            }

            static bool TryGetRunTestName(string registration, out string name)
            {
                const int maxRegistrationLength = 512;
                name = String.Empty;
                if (registration.Length > maxRegistrationLength) return false;

                string call = registration.StartsWith("await ", StringComparison.Ordinal)
                    ? registration.Substring("await ".Length)
                    : registration;
                const string callPrefix = "RunTest(\"";
                if (!call.StartsWith(callPrefix, StringComparison.Ordinal)) return false;

                System.Text.StringBuilder parsedName = new System.Text.StringBuilder();
                int i = callPrefix.Length;
                bool closed = false;
                while (i < call.Length)
                {
                    char current = call[i++];
                    if (current == '\\' && i < call.Length)
                    {
                        char escaped = call[i++];
                        if (escaped == '\\' || escaped == '"') parsedName.Append(escaped);
                        else
                        {
                            parsedName.Append('\\');
                            parsedName.Append(escaped);
                        }
                        continue;
                    }
                    if (current == '"')
                    {
                        closed = true;
                        break;
                    }
                    parsedName.Append(current);
                }

                if (!closed || parsedName.Length == 0 || parsedName.Length > 120) return false;
                string remaining = call.Substring(i).TrimStart();
                if (!remaining.Equals(", async () =>", StringComparison.Ordinal)
                    && !remaining.Equals(", () =>", StringComparison.Ordinal))
                {
                    return false;
                }

                name = parsedName.ToString();
                return true;
            }

            List<TestCoversMethod> tests = new List<TestCoversMethod>();
            if (String.IsNullOrEmpty(diffSnapshot)) return tests;

            string[] lines = diffSnapshot.Split('\n');
            bool testAttributePending = false;
            for (int i = 0; i < lines.Length && tests.Count < maxTests; i++)
            {
                string line = lines[i];
                if (line.StartsWith("@@", StringComparison.Ordinal))
                {
                    testAttributePending = false;
                    continue;
                }
                if (line.Length == 0) continue;
                char prefix = line[0];
                if (prefix != '+' && prefix != ' ')
                {
                    if (prefix == '-') testAttributePending = false;
                    continue;
                }

                string content = line.Substring(1).Trim();
                bool addedLine = prefix == '+';
                if (addedLine && TryGetRunTestName(content, out string registeredTestName))
                {
                    System.Text.StringBuilder registeredTestBody = new System.Text.StringBuilder();
                    int registeredBodyLines = 0;
                    bool hasAddedBodyContent = false;
                    for (int j = i + 1; j < lines.Length && registeredBodyLines < maxBodyLines; j++)
                    {
                        string bodyLine = lines[j];
                        if (bodyLine.Length == 0) continue;
                        if (bodyLine.StartsWith("@@", StringComparison.Ordinal) || bodyLine[0] == '@') break;
                        if (bodyLine[0] != '+') continue;

                        string bodyContent = bodyLine.Substring(1).TrimStart();
                        if (TryGetRunTestName(bodyContent, out _)
                            || bodyContent.StartsWith("[", StringComparison.Ordinal)) break;
                        int bodyParen = bodyContent.IndexOf('(');
                        if (bodyParen > 0)
                        {
                            string bodyBeforeParen = bodyContent.Substring(0, bodyParen);
                            if (bodyBeforeParen.Contains("public ", StringComparison.Ordinal)
                                || bodyBeforeParen.Contains("private ", StringComparison.Ordinal)
                                || bodyBeforeParen.Contains("protected ", StringComparison.Ordinal)
                                || bodyBeforeParen.Contains("internal ", StringComparison.Ordinal))
                            {
                                break;
                            }
                        }

                        registeredTestBody.AppendLine(bodyLine.Substring(1));
                        registeredBodyLines++;
                        if (bodyContent.Length > 0
                            && !bodyContent.Equals("{", StringComparison.Ordinal)
                            && !bodyContent.Equals("}", StringComparison.Ordinal)
                            && !bodyContent.Equals("});", StringComparison.Ordinal))
                        {
                            hasAddedBodyContent = true;
                        }
                    }

                    if (hasAddedBodyContent)
                    {
                        tests.Add(new TestCoversMethod(registeredTestName, registeredTestBody.ToString()));
                    }
                    continue;
                }

                int paren = content.IndexOf('(');
                if (content.StartsWith("[", StringComparison.Ordinal))
                {
                    int closingBracket = content.IndexOf(']');
                    if (closingBracket < 0) continue;
                    testAttributePending |= ContainsTestAttribute(content.Substring(1, closingBracket - 1));
                    content = content.Substring(closingBracket + 1).Trim();
                    if (content.Length == 0) continue;
                    paren = content.IndexOf('(');
                }

                if (paren <= 0)
                {
                    if (content.Length > 0
                        && !content.StartsWith("//", StringComparison.Ordinal)
                        && !content.StartsWith("/*", StringComparison.Ordinal))
                    {
                        testAttributePending = false;
                    }
                    continue;
                }

                string beforeParen = content.Substring(0, paren);
                int lastSpace = beforeParen.LastIndexOf(' ');
                string name = lastSpace >= 0 ? beforeParen.Substring(lastSpace + 1) : beforeParen;
                if (name.Length == 0 || name.Length > 120) continue;
                bool isMemberDeclaration = beforeParen.Contains("public ", StringComparison.Ordinal)
                    || beforeParen.Contains("private ", StringComparison.Ordinal)
                    || beforeParen.Contains("protected ", StringComparison.Ordinal)
                    || beforeParen.Contains("internal ", StringComparison.Ordinal);
                if (!isMemberDeclaration)
                {
                    testAttributePending = false;
                    continue;
                }

                bool isTest = testAttributePending;
                testAttributePending = false;
                if (!addedLine || !isTest || !content.Contains(name + "(", StringComparison.Ordinal)) continue;

                System.Text.StringBuilder body = new System.Text.StringBuilder();
                int bodyLines = 0;
                for (int j = i + 1; j < lines.Length && bodyLines < maxBodyLines; j++)
                {
                    string bl = lines[j];
                    if (bl.Length == 0) continue;
                    if (bl.StartsWith("@@", StringComparison.Ordinal) || bl[0] == '@')
                        break;
                    if (bl[0] == '+')
                    {
                        string bodyContent = bl.Substring(1).TrimStart();
                        if (bodyContent.StartsWith("[", StringComparison.Ordinal)) break;
                        int bodyParen = bodyContent.IndexOf('(');
                        if (bodyParen > 0)
                        {
                            string bodyBeforeParen = bodyContent.Substring(0, bodyParen);
                            if (bodyBeforeParen.Contains("public ", StringComparison.Ordinal)
                                || bodyBeforeParen.Contains("private ", StringComparison.Ordinal)
                                || bodyBeforeParen.Contains("protected ", StringComparison.Ordinal)
                                || bodyBeforeParen.Contains("internal ", StringComparison.Ordinal))
                            {
                                break;
                            }
                        }
                        body.AppendLine(bl.Substring(1));
                        bodyLines++;
                    }
                    else if (bl[0] == '-')
                    {
                        continue;
                    }
                }

                tests.Add(new TestCoversMethod(name, body.ToString()));
            }

            return tests;
        }

        /// <summary>
        /// Extract the Linter's findings from its output, best effort: bullet or numbered lines under the
        /// Linter's finding sections (<c>## Code Style</c>, <c>## Code Correctness</c>,
        /// <c>## Documentation</c>, <c>## Residual Issues</c>). Bounded in count and per-item length.
        /// </summary>
        private static IReadOnlyList<string> ExtractLintFindings(string? agentOutput)
        {
            const int maxFindings = 20;
            const int maxLen = 240;
            List<string> findings = new List<string>();
            if (String.IsNullOrEmpty(agentOutput)) return findings;

            bool inFindingSection = false;
            foreach (string raw in agentOutput.Split('\n'))
            {
                string line = raw.Trim();
                if (line.StartsWith("#", StringComparison.Ordinal))
                {
                    string heading = line.TrimStart('#', ' ');
                    inFindingSection = heading.StartsWith("Code Style", StringComparison.OrdinalIgnoreCase)
                        || heading.StartsWith("Code Correctness", StringComparison.OrdinalIgnoreCase)
                        || heading.StartsWith("Documentation", StringComparison.OrdinalIgnoreCase)
                        || heading.StartsWith("Residual Issues", StringComparison.OrdinalIgnoreCase);
                    continue;
                }
                if (!inFindingSection || line.Length == 0) continue;
                bool bullet = line.StartsWith("- ", StringComparison.Ordinal)
                    || line.StartsWith("* ", StringComparison.Ordinal)
                    || (line.Length > 2 && Char.IsDigit(line[0]) && (line[1] == '.' || line[1] == ')'));
                if (!bullet) continue;
                string item = line.TrimStart('-', '*', ' ');
                int dot = item.IndexOf('.');
                if (dot >= 0 && dot <= 2 && item.Length > dot + 1 && Char.IsDigit(item[0])) item = item.Substring(dot + 1).Trim();
                if (item.Length == 0) continue;
                if (item.Length > maxLen) item = item.Substring(0, maxLen);
                findings.Add(item);
                if (findings.Count >= maxFindings) break;
            }

            return findings;
        }

        /// <summary>
        /// Build the persona preamble injected at the top of a downstream handoff brief. The preamble is
        /// mode-aware: an Audit or Research downstream stage produces a report, so its Worker and
        /// TestEngineer preambles must say "validate and report" rather than "implement and write tests",
        /// or the same brief would order a captain to do the opposite of its own output contract.
        /// </summary>
        /// <param name="persona">Persona of the downstream mission.</param>
        /// <param name="mode">Mode of the downstream mission.</param>
        /// <returns>The persona preamble, or an empty string for a persona without one.</returns>
        internal static string BuildPersonaPreamble(string? persona, MissionModeEnum mode)
        {
            return BuildPersonaPreamble(persona, mode, 0);
        }

        /// <summary>
        /// Build the persona preamble for a downstream stage, aware of report revision. In a report-only
        /// pipeline a Worker stage that follows an earlier Worker revises the root report rather than
        /// writing a new one, and every stage after that revision reviews the revised report, which
        /// replaces the root report as the deliverable.
        /// </summary>
        /// <param name="persona">Persona of the downstream mission.</param>
        /// <param name="mode">Mode of the downstream mission.</param>
        /// <param name="earlierWorkers">Worker stages of the same voyage ordered before this stage.</param>
        /// <returns>The persona preamble, or an empty string for a persona without one.</returns>
        internal static string BuildPersonaPreamble(string? persona, MissionModeEnum mode, int earlierWorkers)
        {
            bool reportOnly = (mode == MissionModeEnum.Audit || mode == MissionModeEnum.Research);
            if (reportOnly && earlierWorkers > 0)
            {
                if (persona == "Worker")
                {
                    return "## Your Role: Worker (Revise the Report)\n\n" +
                        "This is a report-only " + mode + " mission: your deliverable is the revised report, not a code change. " +
                        "Do not edit, commit, or push. Earlier Stage Reports holds the root report and every reviewer's findings, and the prior stage output below is the last review. " +
                        "Revise the root report: address every reviewer finding, or state with evidence why you reject it. " +
                        "Publish the complete revised report, not a list of changes, because the next stage judges your report alone as the deliverable. " +
                        "End with a standalone `[ARMADA:RESULT] COMPLETE` line and a short summary of what you changed and rejected.\n\n";
                }

                if (earlierWorkers > 1)
                {
                    if (persona == "Judge")
                    {
                        return "## Your Role: Judge (Review the Revised Report)\n\n" +
                            "This is a report-only " + mode + " mission: validate the report and its evidence, not a code change. " +
                            "Do not edit, commit, or push, and do not order or run implementation tests. The prior stage output below is the revised report, and it is the deliverable you judge; it replaces the root report. " +
                            "Earlier Stage Reports holds the root report and every reviewer's findings, so check that each finding was addressed or rejected with evidence. " +
                            "Judge against the current mission description only, not sibling missions in the same voyage. " +
                            "Verify that every claim is backed by exact evidence and that cited paths resolve. " +
                            "Your response must include " + JudgeReviewSections.Headings(true) + " sections. " +
                            AcceptanceCriteriaWalkInstruction + " " +
                            "End with a standalone line `[ARMADA:VERDICT] PASS`, `[ARMADA:VERDICT] FAIL`, or `[ARMADA:VERDICT] NEEDS_REVISION`.\n\n";
                    }

                    string basePreamble = BuildPersonaPreamble(persona, mode, 0);
                    if (basePreamble.Length > 0)
                    {
                        return basePreamble +
                            "The prior stage revised the root report. Its output below is the deliverable under review; the root report in Earlier Stage Reports is the earlier version.\n\n";
                    }
                }
            }

            switch (persona)
            {
                case "Worker":
                    if (reportOnly)
                    {
                        return "## Your Role: Worker (Investigate and Report)\n\n" +
                            "This is a report-only " + mode + " mission: your deliverable is a report, not a code change. " +
                            "Do not edit, commit, or push. Investigate the scope below, gather exact evidence for every claim, " +
                            "and state plainly when the evidence does not settle a question.\n\n";
                    }

                    return "## Your Role: Worker (Implement)\n\n" +
                        "You are implementing code changes based on the Architect's plan. " +
                        "Review the prior stage output below and implement the described changes.\n\n";

                case "TestEngineer":
                    if (reportOnly)
                    {
                        return "## Your Role: TestEngineer (Validate the Report)\n\n" +
                            "This is a report-only " + mode + " mission: your deliverable is a verified report, not tests. " +
                            "Do not write tests, and do not edit, commit, or push. Review the prior stage output below, and the root report in Earlier Stage Reports when present, and validate " +
                            "that the evidence supports every claim, that cited paths and source references resolve, and that the " +
                            "report is complete and internally consistent. Call out anything the prior stage asserts without evidence. " +
                            "End with a standalone `[ARMADA:RESULT] COMPLETE` line and a short summary.\n\n";
                    }

                    return "## Your Role: TestEngineer (Write Tests)\n\n" +
                        "Objective Scope, including its acceptance criteria and non-goals, controls whether test changes are in scope. " +
                        "If it excludes test work, do not write tests; run any validation that Objective Scope requires and permits, " +
                        "and explain why no tests were needed. Otherwise, when tests are in scope: Review the diff below and write unit tests, integration tests, " +
                        "or test harness updates that cover the changes. Follow existing test patterns in the repository. " +
                        "Scope yourself only to this mission, not sibling missions in the same voyage. Cover the " +
                        "happy path, but also add negative or edge-path coverage for validation, timeout, cancellation, " +
                        "retry, cleanup, and error-handling branches when they are in scope. Include short " +
                        "`## Coverage Added`, `## Negative Paths`, and `## Residual Risks` sections. " +
                        "End with a standalone `[ARMADA:RESULT] COMPLETE` line and a short summary.\n\n";

                case PersonaCatalog.Linter:
                    if (reportOnly)
                    {
                        return "## Your Role: Linter (Report Style and Correctness Findings)\n\n" +
                            "This is a report-only " + mode + " mission: do not edit, commit, or push. Evaluate the prior stage " +
                            "output below, and the root report in Earlier Stage Reports when present, for style and correctness in code and documentation, and report every finding with its " +
                            "file. Include `## Code Style`, `## Code Correctness`, `## Documentation`, `## Fixes Applied` (write " +
                            "\"None\"), and `## Residual Issues` sections, then end with a standalone `[ARMADA:RESULT] COMPLETE` " +
                            "line and a short summary.\n\n";
                    }

                    return "## Your Role: Linter (Style and Correctness)\n\n" +
                        "You are evaluating the completed work, code and documentation, for style and correctness. " +
                        "Review the diff below against this mission only, not sibling missions in the same voyage. " +
                        "Stay strictly inside the files this mission changed: tidy and flag, do not redesign or change " +
                        "behavior. Fix clear, safe, in-scope violations (formatting, obvious typos, broken links, stale " +
                        "references, missing doc comments) and report every judgment call as a finding. Include " +
                        "`## Code Style`, `## Code Correctness`, `## Documentation`, `## Fixes Applied`, and " +
                        "`## Residual Issues` sections, then end with a standalone `[ARMADA:RESULT] COMPLETE` line and a " +
                        "short summary.\n\n";

                case "Judge":
                    if (reportOnly)
                    {
                        return "## Your Role: Judge (Review the Report)\n\n" +
                            "This is a report-only " + mode + " mission: validate the report and its evidence, not a code change. " +
                            "Do not edit, commit, or push, and do not order or run implementation tests. Examine the root report in Earlier Stage Reports when present, every earlier reviewer's findings, and the prior stage output " +
                            "against the current mission description only, not sibling missions in the same voyage. " +
                            "Verify that every claim is backed by exact evidence and that cited paths resolve. " +
                            "Your response must include " + JudgeReviewSections.Headings(true) + " sections. " +
                            AcceptanceCriteriaWalkInstruction + " " +
                            "End with a standalone line `[ARMADA:VERDICT] PASS`, `[ARMADA:VERDICT] FAIL`, or `[ARMADA:VERDICT] NEEDS_REVISION`.\n\n";
                    }

                    return "## Your Role: Judge (Review)\n\n" +
                        "You are reviewing the completed work for correctness, completeness, scope compliance, " +
                        "test adequacy, and failure-mode safety. Examine the diff below against the current mission " +
                        "description only, not sibling missions in the same voyage. Assume there may be at least " +
                        "one hidden bug. Your response must include " + JudgeReviewSections.Headings(false) +
                        " sections. " + AcceptanceCriteriaWalkInstruction + " A PASS is only allowed when tests are adequate, " +
                        "negative-path coverage for validation, timeout, cancellation, retry, cleanup, and error-handling " +
                        "changes is present or justified, and failure modes were explicitly reviewed. End with a standalone line " +
                        "`[ARMADA:VERDICT] PASS`, `[ARMADA:VERDICT] FAIL`, or `[ARMADA:VERDICT] NEEDS_REVISION`.\n\n";

                default:
                    return "";
            }
        }

        /// <summary>
        /// Prepare a single downstream pipeline dependent for assignment by stamping it with the
        /// upstream stage's branch and injecting the persona preamble plus the prior-stage context
        /// (agent output, diff) into its description. Applicable unread mailbox signals are prepended
        /// at the top of the brief and their ids accumulated into <paramref name="appliedSignalIds"/>
        /// for the caller to mark read once the batch (or single lazy handoff) is complete. This is
        /// the shared core used by both the batch handoff (<see cref="TryHandoffToNextStageAsync(Mission, CancellationToken)"/>)
        /// and the lazy self-heal path in <see cref="TryAssignAsync"/>, so a handoff missed by the
        /// creation-order race is reconstructed identically rather than duplicated.
        /// </summary>
        /// <param name="completedMission">The upstream stage that produced the work.</param>
        /// <param name="nextMission">The downstream dependent to prepare; mutated and persisted.</param>
        /// <param name="unreadMailboxSignals">Unread mailbox signals loaded once by the caller.</param>
        /// <param name="appliedSignalIds">Accumulator of signal ids applied to a brief.</param>
        /// <param name="voyageMissions">Missions of the voyage, used to carry earlier stage reports into a report-only dependent; null when not loaded.</param>
        /// <param name="token">Cancellation token.</param>
        private async Task PrepareSingleDependentHandoffAsync(
            Mission completedMission,
            Mission nextMission,
            List<Signal> unreadMailboxSignals,
            HashSet<string> appliedSignalIds,
            List<Mission>? voyageMissions,
            bool generatedReviewPrepared,
            CancellationToken token = default)
        {
            if (!await CanAdmitAutomaticWorkAsync(completedMission, MissionAutomaticActionEnum.DependentAdmission, token).ConfigureAwait(false)) return;
            if (!generatedReviewPrepared && !await EnsureGeneratedReviewBeforeHandoffAsync(completedMission, token).ConfigureAwait(false)) return;
            Mission? currentUpstream = await _Database.Missions.ReadAsync(completedMission.Id, token).ConfigureAwait(false);
            if (GeneratedArtifactReviewRule.IsAwaitingApproval(currentUpstream ?? completedMission))
            {
                await HoldForAssignmentAsync(nextMission, "generated_candidate_review_pending", completedMission.Id,
                    "Predecessor Judge must approve the exact regenerated candidate before handoff.", token).ConfigureAwait(false);
                return;
            }

            for (int handoffAttempt = 1; ; handoffAttempt++)
            {
                MissionWriteOutcomeEnum? handoffWrite = await WriteDependentHandoffAsync(
                    completedMission, nextMission, unreadMailboxSignals, appliedSignalIds, voyageMissions, token).ConfigureAwait(false);
                if (handoffWrite == null) return;
                if (handoffWrite == MissionWriteOutcomeEnum.Written) break;
                if (handoffWrite == MissionWriteOutcomeEnum.NotFound)
                {
                    _Logging.Warn(_Header + "pipeline handoff: mission " + nextMission.Id + " is gone; the handoff from " + completedMission.Id + " is not applied");
                    return;
                }

                if (handoffAttempt >= MissionCheckedWrite.Attempts)
                {
                    _Logging.Warn(_Header + "pipeline handoff: " + MissionStaleWriteException.ReasonCode + ": mission " + nextMission.Id
                        + " changed while the handoff from " + completedMission.Id + " was saved, again after one retry; the handoff is not applied");
                    // A later save of this copy, such as an assignment hold, must carry the latest stored brief.
                    Mission? latest = await _Database.Missions.ReadAsync(nextMission.Id, token).ConfigureAwait(false);
                    if (latest != null)
                    {
                        CopyMissionHandoffSnapshot(latest, nextMission);
                    }

                    return;
                }

                _Logging.Info(_Header + "pipeline handoff: mission " + nextMission.Id + " changed during the handoff save; rebuilding from a fresh read");
            }

            // Stage-lag hardening: a prior stage whose dock is detached (a reviewer persona that
            // commits anyway) commits on a detached HEAD, so its produced commit
            // may never reach the shared mission branch ref -- it only lands in
            // refs/armada-preserved/<branch> when the dock is reclaimed. Without this, the next
            // attached stage (TestEngineer, Judge) cuts its dock from the stale branch head and
            // silently loses the prior stage's source-fidelity work. Force the shared branch ref
            // (and its origin twin) forward to the dependency's actual produced commit while its
            // dock is still alive, so every downstream stage starts from it.
            await AdvanceHandoffBranchToProducedCommitAsync(completedMission, token).ConfigureAwait(false);

            _Logging.Info(_Header + "pipeline handoff: prepared mission " + nextMission.Id +
                " (" + nextMission.Persona + ") with context from " + completedMission.Id +
                " (" + completedMission.Persona + ")");
        }

        /// <summary>
        /// Build the handoff brief for a dependent from a fresh read and save it with a compare-and-swap on the
        /// stored update stamp.
        /// </summary>
        /// <returns>The save outcome, or null when the dependent is no longer Pending.</returns>
        private async Task<MissionWriteOutcomeEnum?> WriteDependentHandoffAsync(
            Mission completedMission,
            Mission nextMission,
            List<Signal> unreadMailboxSignals,
            HashSet<string> appliedSignalIds,
            List<Mission>? voyageMissions,
            CancellationToken token)
        {
            // The caller loaded the dependent before the handoff decisions ran, and they can take minutes.
            // The write below replaces the whole row, so rebuild from the stored description and save only
            // while the row still carries the update stamp of that read. A dependent that left Pending is not handed off.
            Mission? storedNext = await _Database.Missions.ReadAsync(nextMission.Id, token).ConfigureAwait(false);
            if (storedNext == null || storedNext.Status != MissionStatusEnum.Pending)
            {
                _Logging.Warn(_Header + "pipeline handoff: mission " + nextMission.Id + " is "
                    + (storedNext == null ? "gone" : storedNext.Status.ToString()) + ", not Pending; the handoff from "
                    + completedMission.Id + " is not applied");
                return null;
            }

            // Build persona-specific preamble for the next stage
            int earlierWorkers = storedNext.IsReadOnlyMode ? CountEarlierWorkerStages(completedMission, storedNext, voyageMissions) : 0;
            string personaPreamble = BuildPersonaPreamble(storedNext.Persona, storedNext.Mode, earlierWorkers);

            // Inject context from the completed stage into the next stage's description.
            // The block opens with a per-upstream marker so a repeated handoff for the same
            // completed mission REPLACES the previous block instead of appending a second copy.
            string handoffContext = "\n\n---\n" +
                BuildHandoffMarker(completedMission.Id) + "\n" +
                "## Prior Stage Output\n" +
                "The previous pipeline stage (" + (completedMission.Persona ?? "Worker") + ") " +
                "completed mission \"" + completedMission.Title + "\" (" + completedMission.Id + ").\n" +
                "Branch: " + (completedMission.BranchName ?? "unknown") + "\n";

            // Use the canonical persisted AgentOutput for handoff instead of reparsing
            // the mission log file. AgentOutput is captured from accumulated stdout by
            // HandleCompletionAsync and is the single source of truth for agent output.
            MissionOutputArtifactPage outputArtifact = MissionOutputArtifact.Build(completedMission, 0, 1);
            if (!String.IsNullOrEmpty(completedMission.AgentOutput))
            {
                string agentOutput = RuntimeLogFormatter.RedactSecrets(completedMission.AgentOutput);

                // A report-only stage reviews a report, so the report itself is the evidence: it is
                // inlined at a larger size before it falls back to a head-and-tail preview.
                int maxOutputChars = storedNext.IsReadOnlyMode ? _MaxReportOnlyStageOutputChars : 8000;
                if (agentOutput.Length > maxOutputChars)
                {
                    agentOutput = BuildBoundedMissionOutputPreview(agentOutput, storedNext.IsReadOnlyMode ? _MaxReportOnlyStageOutputChars / 2 : 3400)
                        + BuildMissionOutputArtifactInstructions(outputArtifact);
                }
                else if (!outputArtifact.Complete)
                {
                    agentOutput += BuildMissionOutputArtifactInstructions(outputArtifact);
                }
                handoffContext += "\n### Agent Output (from " + completedMission.Persona + " stage)\n```\n" + agentOutput + "\n```\n";
            }
            else
            {
                handoffContext += "\n### Agent Output Evidence Gap\nNo persisted agent output is available."
                    + BuildMissionOutputArtifactInstructions(outputArtifact) + "\n";
            }

            // Include the diff snapshot if available, scoped so a large generated-output diff (e.g. a
            // regenerated data-file snapshot) cannot overflow the reviewing model's context.
            // The diff goes in through a slot, so an over-budget description can bound this diff before
            // the budget cut reaches the text outside the generated blocks.
            string fullDiffSection = String.Empty;
            if (!String.IsNullOrEmpty(completedMission.DiffSnapshot))
            {
                fullDiffSection = BuildDiffSection(BuildReviewDiff(completedMission.DiffSnapshot!, _MaxReviewDiffChars), null);
                handoffContext += _HandoffDiffSlot;
            }
            else
            {
                handoffContext += "\n*No diff available from prior stage. The work is on the branch above.*\n";
            }

            // The report's essentials go last: every later size cap keeps the end of the brief, and the
            // preview above can drop the middle of a long report, where verdicts and findings sit.
            handoffContext += "\n" + StageReportEssentials.Build(
                completedMission.Persona,
                completedMission.Id,
                String.IsNullOrEmpty(completedMission.AgentOutput) ? null : RuntimeLogFormatter.RedactSecrets(completedMission.AgentOutput),
                outputArtifact);

            // Idempotency: strip any prior handoff block for this same upstream mission, and do not
            // re-prepend a persona preamble that is already present. Without this, a handoff that runs
            // twice for the same pair (batch path plus the lazy self-heal path, or a rescue re-prepare)
            // duplicates the entire block, which can multiply a brief several times over.
            // Strip this upstream's own previous block first, so a repeated handoff replaces rather than
            // duplicates it. Then shrink every OTHER handoff block that is already present. What remains
            // is the base brief plus short references to earlier stages, and the new block below is the
            // only one carried in full. Without the second step the total cap is spent on the oldest
            // stage's diff, and the newest stage's diff is what gets cut.
            string existingDescription = CompactOlderHandoffBlocks(
                StripHandoffBlock(RemoveStageChainSection(storedNext.Description ?? ""), completedMission.Id));

            // Every stage of a report-only pipeline reviews the same root report, but a handoff block
            // only carries the stage the dependent names. The earlier stages (the root report and every
            // reviewer before the prior stage, parallel siblings included) go in one rebuilt section.
            if (storedNext.IsReadOnlyMode && voyageMissions != null)
            {
                existingDescription = InsertStageChainSection(
                    existingDescription,
                    BuildStageChainSection(completedMission, storedNext, voyageMissions));
            }

            string handoffDescription = personaPreamble.Length > 0 && !ContainsPersonaPreamble(existingDescription, personaPreamble)
                ? personaPreamble + existingDescription + handoffContext
                : existingDescription + handoffContext;

            // Drain unread mailbox signals and prepend at the absolute top of the brief
            List<Signal> applicableSignals = GetApplicableMailboxSignals(unreadMailboxSignals, storedNext.Id, storedNext.VoyageId);
            if (applicableSignals.Count > 0)
            {
                handoffDescription = BuildMailboxNotesBlock(applicableSignals) + "\n\n" + handoffDescription;
                foreach (Signal s in applicableSignals) appliedSignalIds.Add(s.Id);
            }

            // Close every new block after all owned content. Plain text
            // appended later belongs to the operator, not to a replaceable generated section.
            handoffDescription += "\n" + BuildHandoffEndMarker(completedMission.Id);

            int descriptionBudget = storedNext.IsReadOnlyMode ? _MaxReportOnlyDescriptionChars : _MaxMissionDescriptionChars;
            string fullHandoffDescription = handoffDescription.Replace(_HandoffDiffSlot, fullDiffSection, StringComparison.Ordinal);
            string? boundedDiffDescription = fullHandoffDescription.Length > descriptionBudget && fullDiffSection.Length > 0
                ? BoundNewestDiff(handoffDescription, completedMission.DiffSnapshot!, descriptionBudget, completedMission.BranchName)
                : null;
            handoffDescription = fullHandoffDescription;
            if (boundedDiffDescription != null)
            {
                // Shrinking the newest diff keeps the brief and any operator text whole. The complete text,
                // with the whole diff, is kept for the dock, and the bounded block names that file.
                _Logging.Info(_Header + "pipeline handoff: mission " + storedNext.Id + " description of " +
                    handoffDescription.Length + " chars exceeds the " + descriptionBudget +
                    " char budget; bounding the newest diff and keeping the full text for the dock");
                bool keptFull = await StoreFullHandoffAsync(storedNext.Id, handoffDescription, token).ConfigureAwait(false);
                handoffDescription = keptFull
                    ? boundedDiffDescription
                    : boundedDiffDescription.Replace(HandoffFullTextFirstFile, "the branch only (the full text could not be kept)", StringComparison.Ordinal);
            }
            else if (handoffDescription.Length > descriptionBudget)
            {
                _Logging.Warn(_Header + "pipeline handoff: mission " + storedNext.Id + " description of " +
                    handoffDescription.Length + " chars exceeds the " + descriptionBudget +
                    " char budget; truncating the middle and keeping the full text for the dock. The full change remains on branch " +
                    (completedMission.BranchName ?? "unknown"));
                // The cut keeps the brief inside its budget; the complete text is kept beside the mission record
                // and staged into the dock, and the marker names the dock file, so the next stage can always
                // read what the cut removed.
                bool kept = await StoreFullHandoffAsync(storedNext.Id, handoffDescription, token).ConfigureAwait(false);
                List<string> readContract = MissionPromptBuilder.ExtractReadContractLines(handoffDescription);
                handoffDescription = KeepReadContractLines(
                    TruncateMissionDescription(handoffDescription, descriptionBudget, completedMission.BranchName, kept ? HandoffFullTextFirstFile : null),
                    readContract);
            }
            else
            {
                DeleteStoredFullHandoff(storedNext.Id);
            }

            storedNext.Description = handoffDescription;
            storedNext.BranchName = completedMission.BranchName;
            storedNext.PrestagedFiles = MergePrestagedFiles(completedMission.PrestagedFiles, storedNext.PrestagedFiles);
            storedNext.LastUpdateUtc = DateTime.UtcNow;
            MissionWriteOutcomeEnum outcome = await _Database.Missions.TryUpdateIfUnchangedAsync(storedNext, token).ConfigureAwait(false);
            if (outcome == MissionWriteOutcomeEnum.Written)
            {
                CopyMissionHandoffSnapshot(storedNext, nextMission);
            }

            return outcome;
        }

        private static void CopyMissionHandoffSnapshot(Mission source, Mission target)
        {
            target.Title = source.Title;
            target.Description = source.Description;
            target.Persona = source.Persona;
            target.Mode = source.Mode;
            target.Priority = source.Priority;
            target.BranchName = source.BranchName;
            target.PrUrl = source.PrUrl;
            target.DependsOnMissionId = source.DependsOnMissionId;
            target.ParentMissionId = source.ParentMissionId;
            target.PrestagedFiles = source.PrestagedFiles;
            target.LastUpdateUtc = source.LastUpdateUtc;
            target.AutomaticWorkPermissionWriteStamp = source.AutomaticWorkPermissionWriteStamp;
            target.AutomaticWorkPermissionWriteRevision = source.AutomaticWorkPermissionWriteRevision;
            target.AutomaticWorkPermissionRawJson = source.AutomaticWorkPermissionRawJson;
        }

        private static string BuildMissionOutputArtifactInstructions(MissionOutputArtifactPage artifact)
        {
            // A captain reaches Armada only through its MCP connection. A REST route here has no host or
            // port the captain knows, so a captain guesses the MCP port and fails. The field names
            // match the MCP result, which keeps the model's property casing.
            return "\n\nAuthoritative safe artifact: " + artifact.ArtifactRef
                + "\nTotal characters: " + artifact.TotalLength
                + "\nTotal UTF-8 bytes: " + artifact.TotalUtf8Bytes
                + "\nUTF-8 SHA-256: " + artifact.Sha256
                + "\nFinalized: " + artifact.Finalized
                + "\nComplete: " + artifact.Complete
                + (artifact.TruncationReason == null ? String.Empty : "\nTruncation reason: " + artifact.TruncationReason)
                + (artifact.MissingReportSections.Count == 0 ? String.Empty : "\nMissing report sections: " + String.Join(", ", artifact.MissingReportSections))
                + "\nFull text: `" + HandoffOutputPath(artifact.MissionId) + "` in your checkout. Read it whole, or page the "
                + "armada_mission_output MCP tool (missionId " + artifact.MissionId + ") and follow NextOffset until HasMore is false. "
                + "Verify the digest before review; a missing page, incomplete artifact, or digest mismatch is an evidence gap and must not pass review.";
        }

        private static string BuildBoundedMissionOutputPreview(string output, int sectionLength)
        {
            if (String.IsNullOrEmpty(output) || output.Length <= sectionLength * 2) return output;

            int headEnd = sectionLength;
            if (headEnd < output.Length && Char.IsHighSurrogate(output[headEnd - 1])) headEnd++;
            int tailStart = output.Length - sectionLength;
            if (tailStart > 0 && tailStart < output.Length && Char.IsLowSurrogate(output[tailStart])) tailStart--;

            return output.Substring(0, headEnd)
                + "\n\n...(bounded head/tail preview; middle omitted)...\n\n"
                + output.Substring(tailStart);
        }

        /// <summary>
        /// Advances the shared mission branch ref (and its origin twin) to the produced commit of a
        /// completed pipeline stage whose dock is detached, so downstream attached stages never start
        /// from a stale branch head that predates the stage's work.
        /// </summary>
        /// <remarks>
        /// A stage whose persona returns <c>false</c> from
        /// <see cref="PersonaRequiresBranchAttachment"/> (a reviewer persona that commits anyway) is
        /// provisioned a DETACHED worktree. Its captain commits on a detached HEAD, so a plain
        /// <c>git push origin HEAD</c> cannot advance the mission branch; the produced commit is only
        /// captured to <c>refs/armada-preserved/&lt;branch&gt;</c> when the dock is reclaimed. The
        /// next attached stage (TestEngineer, Judge) then cuts its dock from the stale branch ref and
        /// silently loses the prior stage's source-fidelity work. This method resolves the produced
        /// commit from the still-alive dock HEAD and force-advances the branch ref in the vessel bare
        /// to it, so the next stage's dock, cut from that bare, starts at the complete work. The
        /// branch is not pushed to the bare's remote.
        /// </remarks>
        /// <param name="completedMission">The upstream stage that produced the work.</param>
        /// <param name="token">Cancellation token.</param>
        private async Task AdvanceHandoffBranchToProducedCommitAsync(Mission completedMission, CancellationToken token)
        {
            if (completedMission == null) throw new ArgumentNullException(nameof(completedMission));
            if (_Git == null) return;
            if (String.IsNullOrEmpty(completedMission.BranchName)) return;
            if (String.IsNullOrEmpty(completedMission.VesselId)) return;

            Dock? dock = await ReadMissionDockAsync(completedMission, token).ConfigureAwait(false);
            if (dock == null) return;
            if (String.IsNullOrEmpty(dock.WorktreePath) || (dock.HostCheckout == null && !Directory.Exists(dock.WorktreePath))) return;

            string? producedCommit = await _Git.GetHeadCommitHashAsync(dock.WorktreePath, token).ConfigureAwait(false);
            if (String.IsNullOrEmpty(producedCommit)) return;

            Vessel? vessel = !String.IsNullOrEmpty(completedMission.TenantId)
                ? await _Database.Vessels.ReadAsync(completedMission.TenantId, completedMission.VesselId, token).ConfigureAwait(false)
                : await _Database.Vessels.ReadAsync(completedMission.VesselId, token).ConfigureAwait(false);
            BindOwnedVesselPaths(vessel, dock);
            if (vessel == null || String.IsNullOrEmpty(vessel.LocalPath)) return;

            try
            {
                string branchRef = "refs/heads/" + completedMission.BranchName;
                string? currentTip = await _Git.GetRevisionShaAsync(vessel.LocalPath, branchRef, token).ConfigureAwait(false);

                // Only advance when the produced commit is actually ahead of the current branch tip.
                // An already-pushed stage (attached personas that did push) is left untouched, and a
                // produced commit behind or equal to the tip (for example an empty or reverted dock)
                // must never move the branch backwards.
                if (!String.IsNullOrEmpty(currentTip)
                    && String.Equals(currentTip, producedCommit, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                // Local only: the next stage's dock is cut from the vessel bare. The bare's origin is
                // the hosted remote, and a mission branch never goes there outside the PR landing path.
                await RunOwnedGitMutationAsync(dock, "handoff:" + completedMission.Id, vessel.LocalPath!,
                    () => _Git.ForceUpdateBranchRefAsync(vessel.LocalPath, completedMission.BranchName, producedCommit, token), token).ConfigureAwait(false);

                _Logging.Info(_Header + "stage-lag hardening: advanced branch " + completedMission.BranchName +
                    " to produced commit " + producedCommit + " from stage " + completedMission.Id +
                    " (" + completedMission.Persona + ") before downstream handoff");
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // The handoff must not fail because the branch could not be advanced; the downstream
                // stage still proceeds and the operator log records the failure to inspect.
                _Logging.Warn(_Header + "stage-lag hardening could not advance branch " +
                    completedMission.BranchName + " to " + producedCommit + " from stage " +
                    completedMission.Id + ": " + ex.Message);
            }
        }

        // Max characters of prior-stage diff embedded into the next stage's brief. A large generated-output diff
        // (e.g. a regenerated data-file snapshot with hundreds of files) can otherwise overflow the reviewing
        // model's context ("Prompt is too long"). The full change always remains on the branch for inspection.
        private const int _MaxReviewDiffChars = 60000;

        // Narrative limit on a persisted mission description. Base prose, stage output, and diffs
        // share this bound. Complete acceptance criteria and report references remain intact even
        // when they exceed it; prompt-budget telemetry reports any excess in the generated brief.
        private const int _MaxMissionDescriptionChars = 20000;

        // Narrative limit for a report-only stage. Its evidence is the reports of the stages before it,
        // which are text rather than a diff on a branch, so the bound is larger. The captain brief still
        // embeds a bounded copy; the full description is written into the dock as files it reads.
        private const int _MaxReportOnlyDescriptionChars = 80000;

        // Largest stage report inlined whole into a report-only dependent before the head-and-tail
        // preview applies. The same bound applies to the root report in the earlier-stages section.
        private const int _MaxReportOnlyStageOutputChars = 24000;

        // Most parallel siblings carried per stage level in the earlier-stages section.
        private const int _MaxStageChainSiblingsPerLevel = 8;

        // Markers around the earlier-stages section of a report-only dependent. The section sits before
        // every handoff block, so stripping or compacting a handoff block never reaches it.
        private const string _StageChainStartMarker = "<!-- ARMADA:STAGE-CHAIN -->";

        private const string _StageChainEndMarker = "<!-- /ARMADA:STAGE-CHAIN -->";

        private const string _StageChainHeading = "## Earlier Stage Reports";

        // Cap on the description embedded in the mission.metadata module. The module also carries the
        // persona prompt and the mission header, so the embedded description is capped well below the
        // total captain-instruction budget. Head and tail are both preserved: the head holds the base
        // brief, and the tail holds the newest handoff block, which carries the diff a reviewing stage
        // needs. Middle content is elided with a visible marker.
        // Bounds on the git anchors module. The module exists to SAVE a captain context, so it must
        // stay small enough that it never competes with the source the captain came to read: a few
        // commits per path is enough to show who last worked there, and a few sample locations is
        // enough to decide whether to open a file.
        internal const int MaxAnchorCommitsPerPath = 5;
        internal const int MaxAnchorSampleLocations = 3;
        internal const int MaxGitAnchorsSectionChars = 4000;

        internal const int _MaxMetadataDescriptionChars = 12000;
        internal const int _MaxMetadataDescriptionHeadChars = 4000;

        // Mission context the metadata copy keeps beside pinned criteria and report references, so a criteria
        // block near the description cap cannot leave the captain with criteria and no role or task text.
        internal const int _MinMetadataContextChars = 8000;

        // Opening marker of a prior-stage handoff block, keyed by the upstream mission id. Present so a
        // repeated handoff replaces its own previous block rather than appending a duplicate.
        private const string _HandoffMarkerPrefix = "<!-- ARMADA:HANDOFF:";

        private const string _HandoffMarkerSuffix = " -->";

        private const string _HandoffEndMarkerPrefix = "<!-- ARMADA:HANDOFF-END:";

        private static List<PrestagedFile>? MergePrestagedFiles(
            List<PrestagedFile>? inherited,
            List<PrestagedFile>? existing)
        {
            if ((inherited == null || inherited.Count == 0) && (existing == null || existing.Count == 0))
                return null;

            List<PrestagedFile> merged = new List<PrestagedFile>();
            HashSet<string> destinations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (existing != null)
            {
                foreach (PrestagedFile entry in existing)
                {
                    if (entry == null) continue;
                    merged.Add(ClonePrestagedFile(entry));
                    destinations.Add(NormalizePrestagedDestination(entry.DestPath));
                }
            }

            if (inherited != null)
            {
                foreach (PrestagedFile entry in inherited)
                {
                    if (entry == null) continue;
                    string destination = NormalizePrestagedDestination(entry.DestPath);
                    if (destinations.Contains(destination)) continue;
                    merged.Add(ClonePrestagedFile(entry));
                    destinations.Add(destination);
                }
            }

            return merged;
        }

        private static PrestagedFile ClonePrestagedFile(PrestagedFile entry)
        {
            return new PrestagedFile(entry.SourcePath ?? "", entry.DestPath ?? "")
            {
                Content = entry.Content,
                ReadOnly = entry.ReadOnly
            };
        }

        private static string NormalizePrestagedDestination(string destination)
        {
            return (destination ?? "").Replace('\\', '/').TrimStart('/');
        }

        /// <summary>
        /// Counts the Worker stages in a dependent's own chain: the prior stage and every earlier stage
        /// <see cref="CollectEarlierStages"/> reaches. In a report-only pipeline the first Worker writes
        /// the root report and a later Worker revises it, so the count tells a stage whether it writes,
        /// revises, or reviews a revised report. Other chains of the same voyage are never counted.
        /// </summary>
        /// <param name="completedMission">The prior stage, named by the dependent.</param>
        /// <param name="nextMission">The dependent being prepared.</param>
        /// <param name="voyageMissions">Missions of the voyage; null counts only the prior stage.</param>
        /// <returns>The number of Worker stages before the dependent.</returns>
        internal static int CountEarlierWorkerStages(Mission? completedMission, Mission? nextMission, List<Mission>? voyageMissions)
        {
            if (completedMission == null || nextMission == null) return 0;
            int count = String.Equals(completedMission.Persona, "Worker", StringComparison.Ordinal) ? 1 : 0;
            if (voyageMissions == null) return count;
            foreach (Mission stage in CollectEarlierStages(completedMission, nextMission, voyageMissions))
            {
                if (String.Equals(stage.Persona, "Worker", StringComparison.Ordinal)) count++;
            }
            return count;
        }

        /// <summary>
        /// Lists the stages that ran before the prior stage of a dependent, oldest first: each ancestor
        /// reached through <see cref="Mission.DependsOnMissionId"/>, and at each level the parallel siblings
        /// that shared its upstream. The prior stage itself is excluded, because its own handoff block
        /// carries it. Root-level missions have no shared upstream, so other chains of the same voyage
        /// are never read as siblings.
        /// </summary>
        /// <param name="completedMission">The prior stage, named by the dependent.</param>
        /// <param name="nextMission">The dependent being prepared.</param>
        /// <param name="voyageMissions">Missions of the voyage.</param>
        /// <returns>The earlier stages, oldest first; the first entry is the root when one was reached.</returns>
        internal static List<Mission> CollectEarlierStages(Mission completedMission, Mission nextMission, List<Mission> voyageMissions)
        {
            List<Mission> result = new List<Mission>();
            if (completedMission == null || voyageMissions == null) return result;

            Dictionary<string, Mission> byId = new Dictionary<string, Mission>(StringComparer.Ordinal);
            foreach (Mission m in voyageMissions)
            {
                if (m != null && !String.IsNullOrEmpty(m.Id)) byId[m.Id] = m;
            }

            HashSet<string> visited = new HashSet<string>(StringComparer.Ordinal) { completedMission.Id };
            if (nextMission != null && !String.IsNullOrEmpty(nextMission.Id)) visited.Add(nextMission.Id);

            List<List<Mission>> levels = new List<List<Mission>>();
            Mission current = completedMission;
            for (int depth = 0; depth < 64; depth++)
            {
                List<Mission> level = new List<Mission>();
                if (!ReferenceEquals(current, completedMission)) level.Add(current);

                if (!String.IsNullOrEmpty(current.DependsOnMissionId))
                {
                    foreach (Mission sibling in voyageMissions.OrderBy(m => m.CreatedUtc))
                    {
                        if (level.Count >= _MaxStageChainSiblingsPerLevel + 1) break;
                        if (sibling == null || visited.Contains(sibling.Id)) continue;
                        if (!IsParallelStageSibling(sibling, current)) continue;
                        if (!IsDependencySatisfyingStatus(sibling.Status) || GeneratedArtifactReviewRule.IsAwaitingApproval(sibling)) continue;
                        visited.Add(sibling.Id);
                        level.Add(sibling);
                    }
                }

                levels.Add(level);

                if (String.IsNullOrEmpty(current.DependsOnMissionId)) break;
                if (!byId.TryGetValue(current.DependsOnMissionId!, out Mission? parent) || parent == null) break;
                if (visited.Contains(parent.Id)) break;
                visited.Add(parent.Id);
                current = parent;
            }

            levels.Reverse();
            foreach (List<Mission> level in levels) result.AddRange(level);
            return result;
        }

        /// <summary>
        /// Builds the earlier-stages section of a report-only dependent: the root report inlined whole up
        /// to <see cref="_MaxReportOnlyStageOutputChars"/> (a head-and-tail preview past that, with the
        /// verifiable artifact reference), followed by the report essentials of every earlier stage.
        /// Returns an empty string when no earlier stage exists.
        /// </summary>
        /// <param name="completedMission">The prior stage, named by the dependent.</param>
        /// <param name="nextMission">The dependent being prepared.</param>
        /// <param name="voyageMissions">Missions of the voyage.</param>
        /// <returns>The section, including its markers, or an empty string.</returns>
        internal static string BuildStageChainSection(Mission completedMission, Mission nextMission, List<Mission> voyageMissions)
        {
            List<Mission> earlier = CollectEarlierStages(completedMission, nextMission, voyageMissions);
            if (earlier.Count == 0) return String.Empty;

            Mission first = earlier[0];
            bool rootReached = String.IsNullOrEmpty(first.DependsOnMissionId);

            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            sb.Append("\n\n---\n").Append(_StageChainStartMarker).Append('\n');
            sb.Append(_StageChainHeading).Append('\n');
            int earlierWorkers = CountEarlierWorkerStages(completedMission, nextMission, voyageMissions);
            if (earlierWorkers > 1)
            {
                sb.Append("The prior stage revised the root report, and its output is the deliverable under review. The stages before it are listed here, oldest first: ");
                sb.Append("the root report as first written and each reviewer's findings, so this stage can check that every finding was addressed or rejected with evidence.\n");
            }
            else if (earlierWorkers == 1 && nextMission != null && nextMission.Persona == "Worker")
            {
                sb.Append("This stage revises the root report. The stages before the prior stage are listed here, oldest first: ");
                sb.Append("the root report itself and each reviewer's findings, so the revision can address every finding, not only the prior stage's.\n");
            }
            else
            {
                sb.Append("Every stage of this report-only pipeline reviews the same root report. The stages before the prior stage are listed here, oldest first, ");
                sb.Append("so this stage reviews the root report itself and each earlier reviewer's findings, not only the prior stage's summary of them.\n");
            }

            foreach (Mission stage in earlier)
            {
                string persona = String.IsNullOrWhiteSpace(stage.Persona) ? "Worker" : stage.Persona!;
                MissionOutputArtifactPage artifact = MissionOutputArtifact.Build(stage, 0, 1);
                string? output = String.IsNullOrEmpty(stage.AgentOutput) ? null : RuntimeLogFormatter.RedactSecrets(stage.AgentOutput);

                if (rootReached && ReferenceEquals(stage, first))
                {
                    sb.Append("\n### Root report (").Append(persona).Append(' ').Append(stage.Id).Append(")\n");
                    if (output == null)
                    {
                        sb.Append("No persisted agent output is available.").Append(BuildMissionOutputArtifactInstructions(artifact)).Append('\n');
                    }
                    else
                    {
                        string body = output;
                        bool previewed = body.Length > _MaxReportOnlyStageOutputChars;
                        if (previewed) body = BuildBoundedMissionOutputPreview(body, _MaxReportOnlyStageOutputChars / 2);
                        sb.Append("```\n").Append(body).Append("\n```\n");
                        if (previewed || !artifact.Complete) sb.Append(BuildMissionOutputArtifactInstructions(artifact).TrimStart('\n')).Append('\n');
                    }
                }

                sb.Append('\n').Append(StageReportEssentials.Build(persona, stage.Id, output, artifact));
            }

            sb.Append('\n').Append(_StageChainEndMarker).Append('\n');
            return sb.ToString();
        }

        /// <summary>
        /// Removes the earlier-stages section from a description, so a repeated handoff rebuilds it rather
        /// than adding a second copy. A description without the section is returned unchanged; a start
        /// marker without an end marker is left in place rather than guessing where the section ends.
        /// </summary>
        /// <param name="description">Existing mission description; may be null or empty.</param>
        /// <returns>The description without the section.</returns>
        internal static string RemoveStageChainSection(string? description)
        {
            if (String.IsNullOrEmpty(description)) return description ?? "";
            int start = description.IndexOf(_StageChainStartMarker, StringComparison.Ordinal);
            if (start < 0) return description;
            int end = description.IndexOf(_StageChainEndMarker, start, StringComparison.Ordinal);
            if (end < 0) return description;
            end += _StageChainEndMarker.Length;

            const string separator = "\n\n---\n";
            if (start >= separator.Length &&
                String.CompareOrdinal(description, start - separator.Length, separator, 0, separator.Length) == 0)
            {
                start -= separator.Length;
            }

            return description.Substring(0, start) + description.Substring(end);
        }

        /// <summary>
        /// Places the earlier-stages section before the first handoff block, or at the end when the
        /// description has none. An empty section leaves the description unchanged.
        /// </summary>
        /// <param name="description">Description without an earlier-stages section.</param>
        /// <param name="section">Section built by <see cref="BuildStageChainSection"/>.</param>
        /// <returns>The description with the section in place.</returns>
        internal static string InsertStageChainSection(string description, string section)
        {
            if (String.IsNullOrEmpty(section)) return description ?? "";
            string text = description ?? "";
            int markerIndex = text.IndexOf(_HandoffMarkerPrefix, StringComparison.Ordinal);
            if (markerIndex < 0) return text.TrimEnd() + section.TrimEnd('\n');

            const string separator = "\n\n---\n";
            int blockStart = markerIndex;
            if (markerIndex >= separator.Length &&
                String.CompareOrdinal(text, markerIndex - separator.Length, separator, 0, separator.Length) == 0)
            {
                blockStart = markerIndex - separator.Length;
            }

            return text.Substring(0, blockStart).TrimEnd() + section.TrimEnd('\n') + text.Substring(blockStart);
        }

        /// <summary>
        /// Builds the idempotency marker that opens a prior-stage handoff block for one upstream mission.
        /// </summary>
        /// <param name="completedMissionId">Id of the upstream mission that produced the work.</param>
        /// <returns>The marker text.</returns>
        internal static string BuildHandoffMarker(string completedMissionId)
        {
            return _HandoffMarkerPrefix + (completedMissionId ?? "") + _HandoffMarkerSuffix;
        }

        /// <summary>Build the closing boundary of one generated prior-stage block.</summary>
        /// <param name="completedMissionId">The upstream mission id.</param>
        /// <returns>The mission-specific closing marker.</returns>
        internal static string BuildHandoffEndMarker(string completedMissionId)
        {
            return _HandoffEndMarkerPrefix + (completedMissionId ?? "") + _HandoffMarkerSuffix;
        }

        /// <summary>Find the end of a complete owned block without crossing another opening marker.</summary>
        /// <param name="description">The complete description.</param>
        /// <param name="markerIndex">Opening marker position.</param>
        /// <param name="missionId">Id read from a complete opening marker.</param>
        /// <param name="bodyEnd">Position of the matching closing marker.</param>
        /// <returns>End-exclusive position, or -1 for an ambiguous legacy or malformed block.</returns>
        private static int FindHandoffBlockEnd(string description, int markerIndex, out string missionId, out int bodyEnd)
        {
            missionId = String.Empty;
            bodyEnd = -1;
            int idStart = markerIndex + _HandoffMarkerPrefix.Length;
            int nextMarker = description.IndexOf(_HandoffMarkerPrefix, idStart, StringComparison.Ordinal);
            int suffix = description.IndexOf(_HandoffMarkerSuffix, idStart, StringComparison.Ordinal);
            if (suffix < 0 || (nextMarker >= 0 && suffix >= nextMarker)) return -1;

            missionId = description.Substring(idStart, suffix - idStart);
            if (missionId.Length == 0) return -1;
            string endMarker = BuildHandoffEndMarker(missionId);
            bodyEnd = description.IndexOf(endMarker, suffix + _HandoffMarkerSuffix.Length, StringComparison.Ordinal);
            if (bodyEnd < 0 || (nextMarker >= 0 && bodyEnd >= nextMarker)) return -1;
            return bodyEnd + endMarker.Length;
        }

        /// <summary>Include the generated separator when it immediately precedes an opening marker.</summary>
        /// <param name="description">The complete description.</param>
        /// <param name="markerIndex">Opening marker position.</param>
        /// <returns>The beginning of the owned range.</returns>
        private static int HandoffBlockStart(string description, int markerIndex)
        {
            const string separator = "\n\n---\n";
            return markerIndex >= separator.Length
                && String.CompareOrdinal(description, markerIndex - separator.Length, separator, 0, separator.Length) == 0
                ? markerIndex - separator.Length : markerIndex;
        }

        /// <summary>
        /// Removes a previously injected handoff block for one upstream mission from a description, so the
        /// caller can re-append a fresh block without duplicating it. The block runs from the "\n\n---\n"
        /// separator that precedes its marker (or the marker itself) through its matching closing marker.
        /// Unclosed legacy blocks and text outside complete blocks are preserved verbatim.
        /// </summary>
        /// <param name="description">Existing mission description; may be null or empty.</param>
        /// <param name="completedMissionId">Id of the upstream mission whose block should be removed.</param>
        /// <returns>The description without that upstream mission's handoff block.</returns>
        internal static string StripHandoffBlock(string? description, string completedMissionId)
        {
            if (String.IsNullOrEmpty(description)) return description ?? "";
            if (String.IsNullOrEmpty(completedMissionId)) return description;

            string marker = BuildHandoffMarker(completedMissionId);
            System.Text.StringBuilder builder = new System.Text.StringBuilder();
            int cursor = 0;
            int searchFrom = 0;
            while (true)
            {
                int markerIndex = description.IndexOf(marker, searchFrom, StringComparison.Ordinal);
                if (markerIndex < 0) break;
                int blockEnd = FindHandoffBlockEnd(description, markerIndex, out _, out _);
                if (blockEnd < 0)
                {
                    // Legacy text has no recoverable operator-note boundary. Leave it intact,
                    // but keep looking so a later complete block of this same mission is replaced.
                    searchFrom = markerIndex + marker.Length;
                    continue;
                }

                int blockStart = HandoffBlockStart(description, markerIndex);
                builder.Append(description, cursor, blockStart - cursor);
                cursor = blockEnd;
                searchFrom = blockEnd;
            }
            builder.Append(description.Substring(cursor));
            return builder.ToString();
        }

        /// <summary>
        /// Shrinks every handoff block already present in a description down to a short reference.
        ///
        /// A pipeline of four stages leaves three handoff blocks in the last stage's description. Each one
        /// can hold thousands of characters of agent output and tens of thousands of characters of diff.
        /// Only the newest block is worth carrying in full: it holds the work the next stage must act on.
        /// The older blocks describe work that is already on the branch, where the captain can read it in
        /// full and at no cost to its context.
        ///
        /// Without this, the total cap is still respected, but it is spent on the OLDEST content, and the
        /// newest block is what gets cut. That is the wrong way round.
        ///
        /// The caller runs this before it appends the new block, so the result is: newest block in full,
        /// every older block a reference line. A block that is already compact is left alone, so running
        /// this twice changes nothing.
        /// </summary>
        /// <param name="description">Existing mission description; may be null or empty.</param>
        /// <param name="keepNewestFull">
        /// When true, the last block in the description is left at full size and only the ones before it
        /// are reduced. The pipeline handoff passes false, because it is about to append a newer block of
        /// its own. A rescue passes true, because no newer block is coming and the last block is the most
        /// recent context the rescued mission had.
        /// </param>
        /// <returns>The description with existing handoff blocks reduced to references.</returns>
        public static string CompactOlderHandoffBlocks(string? description, bool keepNewestFull = false)
        {
            if (String.IsNullOrEmpty(description)) return description ?? "";
            if (!description.Contains(_HandoffMarkerPrefix, StringComparison.Ordinal)) return description;

            int newestMarker = -1;
            if (keepNewestFull)
            {
                int scan = 0;
                while ((scan = description.IndexOf(_HandoffMarkerPrefix, scan, StringComparison.Ordinal)) >= 0)
                {
                    if (FindHandoffBlockEnd(description, scan, out _, out _) >= 0) newestMarker = scan;
                    scan += _HandoffMarkerPrefix.Length;
                }
            }

            System.Text.StringBuilder builder = new System.Text.StringBuilder();
            int cursor = 0;
            while (true)
            {
                int markerIndex = description.IndexOf(_HandoffMarkerPrefix, cursor, StringComparison.Ordinal);
                if (markerIndex < 0)
                {
                    builder.Append(description.Substring(cursor));
                    break;
                }

                int blockEnd = FindHandoffBlockEnd(description, markerIndex, out string missionId, out _);
                if (blockEnd < 0)
                {
                    int nextMarker = description.IndexOf(_HandoffMarkerPrefix,
                        markerIndex + _HandoffMarkerPrefix.Length, StringComparison.Ordinal);
                    if (nextMarker < 0)
                    {
                        builder.Append(description.Substring(cursor));
                        break;
                    }
                    int nextBlockStart = HandoffBlockStart(description, nextMarker);
                    builder.Append(description, cursor, nextBlockStart - cursor);
                    cursor = nextBlockStart;
                    continue;
                }

                int blockStart = HandoffBlockStart(description, markerIndex);
                builder.Append(description, cursor, blockStart - cursor);
                string block = description.Substring(blockStart, blockEnd - blockStart);
                builder.Append(markerIndex == newestMarker ? block : BuildCompactHandoffBlock(missionId, block));
                cursor = blockEnd;
            }
            return builder.ToString();
        }

        /// <summary>
        /// Builds the short reference that replaces one older handoff block. It keeps the facts a later
        /// stage needs to FIND the work — the upstream mission id and the branch — and drops the pasted
        /// agent output and diff, which are both still on the branch.
        /// </summary>
        /// <param name="missionId">Upstream mission id taken from the block marker.</param>
        /// <param name="block">The full block text, including its leading separator when present.</param>
        /// <returns>The compact replacement block, or the original when it is already compact.</returns>
        private static string BuildCompactHandoffBlock(string missionId, string block)
        {
            if (block.Contains(_CompactedHandoffHeading, StringComparison.Ordinal)) return block;
            string endMarker = BuildHandoffEndMarker(missionId);
            int bodyEnd = block.LastIndexOf(endMarker, StringComparison.Ordinal);
            if (bodyEnd < 0) return block;
            string body = block.Substring(0, bodyEnd);

            string branch = "unknown";
            string persona = "prior";

            string[] lines = body.Split('\n');
            foreach (string line in lines)
            {
                if (line.StartsWith("Branch: ", StringComparison.Ordinal))
                {
                    branch = line.Substring("Branch: ".Length).Trim();
                }
                else if (line.StartsWith("The previous pipeline stage (", StringComparison.Ordinal))
                {
                    int open = line.IndexOf('(');
                    int close = line.IndexOf(')', open + 1);
                    if (open >= 0 && close > open) persona = line.Substring(open + 1, close - open - 1);
                }
            }

            // The stage's report essentials (verdict, blocking findings, follow-ups, added tests and the
            // complete-output reference) survive compaction; only the pasted output and diff are dropped.
            string essentials = StageReportEssentials.ExtractLast(body);
            string compacted = "\n\n---\n" +
                BuildHandoffMarker(missionId) + "\n" +
                _CompactedHandoffHeading + "\n" +
                "Stage: " + persona + ". Mission: " + missionId + ". Branch: " + branch + ".\n" +
                "Its full output and diff are not repeated here. They are on that branch, " +
                "and the mission record holds the complete log. Read them only if this stage needs them.\n" +
                (essentials.Length > 0 ? "\n" + essentials : String.Empty) + "\n" + endMarker;

            // A stage that produced very little leaves a block smaller than this reference. Replacing it
            // would add bytes to save bytes, and would also throw away real content to do it. Keep
            // whichever is shorter; the point of this method is a smaller brief, not a compacted one.
            return compacted.Length < block.Length ? compacted : block;
        }

        // Heading that marks an already-compacted handoff block. Present so compaction is idempotent and
        // so a reader can tell a shortened block from a stage that simply produced little output.
        private const string _CompactedHandoffHeading = "## Prior Stage (compacted)";

        /// <summary>
        /// Reports whether a description already carries a persona preamble, so a repeated handoff does not
        /// prepend a second copy. Matching is on the preamble's heading line, because the body below it can
        /// be reworded between releases while the heading stays stable.
        /// </summary>
        /// <param name="description">Existing mission description.</param>
        /// <param name="personaPreamble">Persona preamble that the caller is about to prepend.</param>
        /// <returns>True when the preamble heading is already present.</returns>
        internal static bool ContainsPersonaPreamble(string? description, string? personaPreamble)
        {
            if (String.IsNullOrEmpty(description) || String.IsNullOrEmpty(personaPreamble)) return false;

            int headingEnd = personaPreamble.IndexOf('\n');
            string heading = headingEnd > 0 ? personaPreamble.Substring(0, headingEnd).TrimEnd() : personaPreamble.TrimEnd();
            if (String.IsNullOrEmpty(heading)) return false;

            return description.Contains(heading, StringComparison.Ordinal);
        }

        /// <summary>
        /// Remove every persona role section (a <c>## Your Role:</c> heading and the paragraph under it) from a
        /// mission description. A stage description carries the role of the stage it was written for; a brief
        /// built from it for another role, such as a rescue Worker built from a failed Judge, must not inherit that
        /// role. The follow-on paragraph a revised-report preamble adds is removed with its role section.
        /// </summary>
        /// <param name="description">Mission description; may be null or empty.</param>
        /// <returns>The description without role sections.</returns>
        public static string StripPersonaPreambles(string? description)
        {
            if (String.IsNullOrEmpty(description)) return String.Empty;

            string[] lines = description.Replace("\r\n", "\n").Split('\n');
            List<string> kept = new List<string>(lines.Length);
            int i = 0;
            while (i < lines.Length)
            {
                if (!lines[i].StartsWith(_PersonaPreambleHeadingPrefix, StringComparison.Ordinal))
                {
                    kept.Add(lines[i]);
                    i++;
                    continue;
                }

                i++;
                i = SkipBlankLines(lines, i);
                i = SkipParagraph(lines, i);
                int next = SkipBlankLines(lines, i);
                if (next < lines.Length && lines[next].StartsWith(_RevisedReportPreambleFollowOn, StringComparison.Ordinal))
                    i = SkipParagraph(lines, next);
                i = SkipBlankLines(lines, i);
            }

            return String.Join("\n", kept);
        }

        private const string _PersonaPreambleHeadingPrefix = "## Your Role: ";
        private const string _RevisedReportPreambleFollowOn = "The prior stage revised the root report.";

        private static int SkipBlankLines(string[] lines, int index)
        {
            while (index < lines.Length && String.IsNullOrWhiteSpace(lines[index])) index++;
            return index;
        }

        private static int SkipParagraph(string[] lines, int index)
        {
            while (index < lines.Length && !String.IsNullOrWhiteSpace(lines[index]) && !lines[index].StartsWith("#", StringComparison.Ordinal)) index++;
            return index;
        }

        /// <summary>
        /// Slot the handoff writes where the prior stage's diff goes, so the diff can be bounded after the rest of
        /// the description is known.
        /// </summary>
        private const string _HandoffDiffSlot = "\u0001armada-handoff-diff-slot\u0001";

        /// <summary>The smallest bounded diff worth carrying inline; below it the general budget cut applies.</summary>
        private const int _MinBoundedHandoffDiffChars = 2000;

        /// <summary>The first words of the line a bounded handoff diff carries.</summary>
        internal const string BoundedHandoffDiffPhrase = "Diff bounded to fit the brief:";

        private static string BuildDiffSection(string diff, string? boundedNote)
        {
            return "\n### Diff from prior stage\n" + (boundedNote != null ? boundedNote + "\n" : String.Empty) + "```diff\n" + diff + "\n```\n";
        }

        /// <summary>
        /// Bound the newest handoff diff so the description fits its budget with every other part whole. Returns
        /// null when the parts outside the diff leave less than the smallest useful diff; the caller then applies
        /// the general budget cut, which names the dock file that holds the complete text.
        /// </summary>
        /// <param name="slotted">The composed description, holding the diff slot.</param>
        /// <param name="diff">The prior stage's complete diff.</param>
        /// <param name="budget">Description budget in characters.</param>
        /// <param name="branchName">Branch holding the full change, or null.</param>
        /// <returns>The description with a bounded diff and a line naming the full text, or null.</returns>
        internal static string? BoundNewestDiff(string slotted, string diff, int budget, string? branchName)
        {
            int slot = slotted.IndexOf(_HandoffDiffSlot, StringComparison.Ordinal);
            if (slot < 0) return null;
            string note = "*" + BoundedHandoffDiffPhrase + " this shows part of a " + diff.Length + "-character diff; the complete diff is in `"
                + HandoffFullTextFirstFile + "` and the numbered files after it, and on branch " + (branchName ?? "unknown") + ".*";
            int fixedChars = slotted.Length - _HandoffDiffSlot.Length + BuildDiffSection(String.Empty, note).Length;
            int room = budget - fixedChars;
            if (room < _MinBoundedHandoffDiffChars) return null;
            string bounded = BuildReviewDiff(diff, room);
            if (bounded.Length > room) bounded = bounded.Substring(0, room);
            return slotted.Replace(_HandoffDiffSlot, BuildDiffSection(bounded, note), StringComparison.Ordinal);
        }

        /// <summary>
        /// Truncates an over-budget mission description, preserving the head (the base brief) and the tail
        /// (the newest handoff block, which carries the diff a reviewing stage needs) and eliding the middle
        /// with a visible marker. Returns the input unchanged when it fits. A tail-only cut would drop the
        /// newest prior-stage block, which is exactly the content the downstream stage must review.
        /// </summary>
        /// <param name="description">Description to bound.</param>
        /// <param name="maxChars">Maximum characters allowed.</param>
        /// <param name="branchName">Branch holding the full change, or null.</param>
        /// <param name="fullTextPath">Dock file holding the complete text before the cut, or null when none is staged.</param>
        /// <returns>The bounded description.</returns>
        /// <summary>
        /// Put back at the top of a cut description every read-contract line the cut removed. Each stage's
        /// launch prompt lifts these lines from its own description, so a cut that dropped one would let a
        /// later stage read its instruction file in a form the mission forbids.
        /// </summary>
        /// <param name="truncated">Description after the budget cut.</param>
        /// <param name="readContract">Read-contract lines of the description before the cut.</param>
        /// <returns>The cut description, with any removed read-contract line restored at the top.</returns>
        internal static string KeepReadContractLines(string truncated, List<string> readContract)
        {
            if (readContract.Count == 0) return truncated;
            HashSet<string> present = new HashSet<string>(MissionPromptBuilder.ExtractReadContractLines(truncated), StringComparer.Ordinal);
            List<string> missing = readContract.Where(line => !present.Contains(line)).ToList();
            if (missing.Count == 0) return truncated;
            return String.Join("\n", missing) + "\n\n" + truncated;
        }

        internal static string TruncateMissionDescription(string description, int maxChars, string? branchName = null, string? fullTextPath = null)
        {
            if (String.IsNullOrEmpty(description) || description.Length <= maxChars) return description;

            string branchNote = String.IsNullOrEmpty(branchName)
                ? " the full change is on the branch"
                : " the full change is on branch " + branchName;
            string fullTextNote = String.IsNullOrEmpty(fullTextPath)
                ? ""
                : "; full text: `" + fullTextPath + "` and the numbered files after it in your checkout, read them in order";
            string marker = "\n\n...(mission brief truncated to fit the budget; the middle of the prior-stage diff is elided;" + branchNote + fullTextNote + ")\n";
            return BoundDescriptionWithCriteria(description, maxChars, Math.Max(0, (maxChars - marker.Length) / 3), marker);
        }

        /// <summary>
        /// Bounds the narrative embedded in the mission.metadata module. Complete criteria and report
        /// references can exceed this bound. Preserves the head (the base brief) and the tail (the newest handoff block, which carries the diff a
        /// reviewing stage needs) and elides the middle with a visible marker. Returns the input unchanged
        /// when it fits, and a default string when the description is null or empty so the module never
        /// renders a blank Description section.
        /// </summary>
        /// <param name="description">Persisted mission description.</param>
        /// <returns>A bounded copy fit for the metadata module.</returns>
        internal static string BoundMetadataDescription(string? description)
        {
            return BoundMetadataDescription(description, null);
        }

        /// <summary>
        /// Bounds the description embedded in the mission.metadata module, naming the dock files that hold
        /// the full text when there are any.
        /// </summary>
        /// <param name="description">Persisted mission description.</param>
        /// <param name="fullTextFiles">Dock files holding the full description, in order; null or empty when none were written.</param>
        /// <returns>A bounded copy fit for the metadata module.</returns>
        internal static string BoundMetadataDescription(string? description, List<ContextBriefFile>? fullTextFiles)
        {
            return BoundMetadataDescription(description, fullTextFiles, null);
        }

        /// <summary>
        /// Bounds the description embedded in the mission.metadata module, naming the dock files that hold
        /// the full description and, when the handoff cut the description, the first file of its complete text.
        /// </summary>
        /// <param name="description">Persisted mission description.</param>
        /// <param name="fullTextFiles">Dock files holding the full description, in order; null or empty when none were written.</param>
        /// <param name="fullHandoffFirstFile">First dock file of the complete handoff text, or null when none is staged.</param>
        /// <returns>A bounded copy fit for the metadata module.</returns>
        internal static string BoundMetadataDescription(string? description, List<ContextBriefFile>? fullTextFiles, string? fullHandoffFirstFile)
        {
            if (String.IsNullOrEmpty(description)) return "No additional description provided.";

            if (description.Length <= _MaxMetadataDescriptionChars) return description;

            string marker = "\n\n...(middle of the mission description elided to fit the captain brief; the full description is in the mission record)\n";
            if (fullTextFiles != null && fullTextFiles.Count > 0)
            {
                string files = fullTextFiles.Count == 1
                    ? "`" + fullTextFiles[0].RelativePath + "`"
                    : "`" + fullTextFiles[0].RelativePath + "` to `" + fullTextFiles[fullTextFiles.Count - 1].RelativePath + "` ("
                        + fullTextFiles.Count + " files)";
                marker = "\n\n...(middle of the mission description elided here. The full description is in " + files
                    + " in your working directory. Read them in full, in order, before you start; each fits one read.)\n";
            }
            if (!String.IsNullOrEmpty(fullHandoffFirstFile))
            {
                marker = marker.TrimEnd('\n', ')') + ". The complete handoff text, before the handoff cut, starts at `"
                    + fullHandoffFirstFile + "`; read it and the numbered files after it in order.)\n";
            }
            return BoundDescriptionWithCriteria(description, _MaxMetadataDescriptionChars, _MaxMetadataDescriptionHeadChars, marker, _MinMetadataContextChars);
        }

        /// <summary>
        /// Shared head-and-tail elision: keeps the first <paramref name="headChars"/> characters and the
        /// newest tail of the description on line boundaries, joined by a visible marker. The head holds
        /// the base brief; the tail holds the newest handoff block. Returns the input unchanged when it
        /// already fits within <paramref name="maxChars"/>.
        /// </summary>
        /// <param name="description">Description to bound; assumed non-null and over budget.</param>
        /// <param name="maxChars">Maximum characters allowed in the result.</param>
        /// <param name="headChars">Characters kept from the head before eliding.</param>
        /// <param name="marker">Visible elision marker placed between head and tail.</param>
        /// <param name="minContextChars">Characters of mission context kept beside the pinned lines even when that
        /// exceeds <paramref name="maxChars"/>; 0 keeps the strict bound. The metadata copy sets it so large criteria
        /// never push out the role text at the head and the newest handoff at the tail; the total brief budget still
        /// applies afterwards.</param>
        /// <returns>The bounded description.</returns>
        private static string BoundDescriptionWithCriteria(string description, int maxChars, int headChars, string marker, int minContextChars = 0)
        {
            if (description.Length <= maxChars) return description;
            string? criteria = JudgeAcceptanceWalk.FormatPinnedBlock(description);
            List<string> reportReferences = ExtractReportReferences(description);
            if (criteria == null && reportReferences.Count == 0)
                return BuildBoundedDescription(description, maxChars, headChars, marker);

            System.Text.StringBuilder pinned = new System.Text.StringBuilder();
            if (!String.IsNullOrEmpty(criteria)) pinned.Append(criteria.TrimEnd()).Append('\n');
            foreach (string reference in reportReferences)
                pinned.Append(reference).Append('\n');

            // Keep the complete criteria and each report reference outside the elided narrative. A budget
            // smaller than these required lines cannot be met safely; retain them and let the brief budget
            // report the excess rather than silently removing the only route to a full stage report.
            const string contextHeading = "\n## Mission Context\n";

            // A description bounded before already holds the pinned lines ahead of its narrative. Bound only
            // that narrative, or the pinned lines become the head again and push out the role text.
            string narrative = description;
            string boundedPrefix = pinned.ToString() + contextHeading;
            if (description.StartsWith(boundedPrefix, StringComparison.Ordinal))
                narrative = description.Substring(boundedPrefix.Length);

            int contextBudget = maxChars - pinned.Length - marker.Length - contextHeading.Length;
            if (contextBudget < minContextChars) contextBudget = minContextChars;
            if (contextBudget <= 0) return pinned.ToString() + marker;
            if (narrative.Length <= contextBudget) return boundedPrefix + narrative;
            string bounded = BuildBoundedDescription(narrative, contextBudget + marker.Length,
                Math.Min(headChars, contextBudget / 3), marker);
            return boundedPrefix + bounded;
        }

        private static List<string> ExtractReportReferences(string description)
        {
            List<string> references = new List<string>();
            HashSet<string> seen = new HashSet<string>(System.StringComparer.Ordinal);
            string[] lines = description.Split('\n');
            for (int index = 0; index < lines.Length; index++)
            {
                string line = lines[index];
                string comparable = line.TrimEnd('\r');
                System.Text.RegularExpressions.Match headingMatch = System.Text.RegularExpressions.Regex.Match(
                    comparable,
                    @"^### Report essentials \((?<persona>[^\r\n]+) (?<missionId>msn_[A-Za-z0-9_-]+)\)$",
                    System.Text.RegularExpressions.RegexOptions.CultureInvariant);
                if (index + 1 >= lines.Length) continue;

                string referenceComparable = lines[index + 1].TrimEnd('\r');
                System.Text.RegularExpressions.Match referenceMatch = System.Text.RegularExpressions.Regex.Match(
                    referenceComparable,
                    @"^Complete output: mission-output:(?<missionId>msn_[A-Za-z0-9_-]+) \((?<length>[0-9]+) chars, UTF-8 SHA-256 (?<sha256>[0-9A-Fa-f]{64})\)\. Read it with armada_mission_output before acting on anything this summary leaves out\.$",
                    System.Text.RegularExpressions.RegexOptions.CultureInvariant);
                bool reportEssentialsReference = headingMatch.Success
                    && referenceMatch.Success
                    && System.String.Equals(headingMatch.Groups["missionId"].Value, referenceMatch.Groups["missionId"].Value, System.StringComparison.Ordinal);
                bool rescueOutputReference = IsGeneratedRescueOutputReference(comparable, referenceComparable);
                if (reportEssentialsReference || rescueOutputReference)
                {
                    string reference = comparable + "\n" + referenceComparable;
                    if (seen.Add(reference)) references.Add(reference);
                }
            }
            return references;
        }

        private static bool IsGeneratedRescueOutputReference(string referenceLine, string noticeLine)
        {
            System.Text.RegularExpressions.Match match = System.Text.RegularExpressions.Regex.Match(
                referenceLine,
                @"^(?:Complete Judge review output|Complete failed mission output|Persisted Judge output \(empty\)): mission-output:(?<missionId>msn_[A-Za-z0-9_-]+) \((?<length>[0-9]+) chars, UTF-8 SHA-256 (?<sha256>[0-9A-Fa-f]{64})\)\.$",
                System.Text.RegularExpressions.RegexOptions.CultureInvariant);
            if (!match.Success) return false;

            const string incompleteOutputNote = @"(?: The stored output is incomplete \((?:stream_capture_limit|output_unavailable|mission_not_finalized)\); the embedded review is incomplete\.)?";
            bool fallback = referenceLine.StartsWith("Persisted Judge output (empty):", System.StringComparison.Ordinal);
            string noticePattern = fallback
                ? @"^The stored output is empty; ReviewComment is only a fallback and is not the complete review\. Read and verify the source mission record before editing\." + incompleteOutputNote + "$"
                : @"^Read all pages with armada_mission_output; continue until hasMore is false, then verify complete and sha256 before treating the review as complete\.(?: The stored output is incomplete \((?:stream_capture_limit|output_unavailable|mission_not_finalized)\); the embedded review is incomplete\.| More output pages remain; the embedded review is incomplete until all pages are read\.)?$";
            return System.Text.RegularExpressions.Regex.IsMatch(
                noticeLine,
                noticePattern,
                System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        }

        private static string BuildBoundedDescription(string description, int maxChars, int headChars, string marker)
        {
            int tailBudget = Math.Max(0, maxChars - marker.Length - headChars);
            int head = Math.Min(headChars, description.Length);
            int tail = Math.Min(tailBudget, description.Length - head);

            // Snap the head cut to a line boundary so the elision never splits a sentence mid-line.
            int headCut = description.LastIndexOf('\n', Math.Min(head, description.Length - 1)) + 1;
            if (headCut <= 0 || headCut > head) headCut = head;
            head = headCut;

            int tailStart = Math.Max(head, description.Length - tail);
            if (tailStart < description.Length && tailStart > 0)
            {
                // Snap the tail start forward to the next line boundary.
                int newline = description.IndexOf('\n', tailStart);
                if (newline > 0 && newline < description.Length) tailStart = newline + 1;
            }

            // Never begin the visible tail in the middle of a diff hunk: a `diff --git ` line opens a
            // file section, so snap forward to the next one when it exists. Without this an elided brief
            // opens mid-file inside a hunk, which reads as a truncated review even though the marker names
            // where the full change lives. The handoff diff is the last thing in the description, so this
            // mainly applies when the cut lands between two file sections of the same diff.
            if (tailStart < description.Length)
            {
                int diffHeader = description.IndexOf("\ndiff --git ", tailStart, StringComparison.Ordinal);
                if (diffHeader >= 0 && diffHeader + 1 < description.Length)
                {
                    tailStart = diffHeader + 1;
                }
            }

            if (tailStart <= head)
            {
                return description.Substring(0, head).TrimEnd() + marker + "(tail unavailable; see the mission record)";
            }

            return description.Substring(0, head).TrimEnd()
                + marker
                + description.Substring(tailStart).TrimStart();
        }

        // Modules that carry vessel or mission context and may be elided by the total-budget backstop
        // when a brief exceeds the captain instruction budget. Never includes the persona prompt, the
        // rules, or the metadata skeleton -- those are the mission itself.
        private static readonly string[] _ElidableBriefModules =
        {
            "mission.objective_scope",
            "mission.existing_instructions_wrapper",
            "mission.project_context_wrapper",
            "mission.code_style_wrapper",
            "mission.model_context_wrapper",
            "mission.playbooks_wrapper"
        };

        // Per-module cap applied by the total-budget backstop, in characters. A single module is never
        // elided below this floor: a module that cannot fit within its share is dropped entirely by the
        // caller instead of shredding it into unreadable fragments.
        private const int _MinElidedModuleChars = 800;

        // Head budget used when eliding a content module, in characters.
        private const int _ElidedModuleHeadChars = 600;

        /// <summary>
        /// Total-budget backstop: when the assembled brief still exceeds the captain instruction budget
        /// after every per-module cap, elides the largest content-bearing modules in place -- smallest
        /// first, so the highest-signal modules survive whole -- until the file fits the budget. Modules
        /// are elided head+tail on line boundaries with a visible marker, and the ledger is updated so
        /// the budget telemetry reports what was actually written. Returns the bounded content.
        /// </summary>
        /// <param name="content">Assembled brief content.</param>
        /// <param name="ledger">Ledger holding the assembled module texts and sizes.</param>
        /// <param name="budgetBytes">Captain instruction byte budget; 0 or negative disables the backstop.</param>
        /// <returns>The bounded content, identical when already within budget.</returns>
        internal static string EnforceTotalBriefBudget(string content, PromptModuleLedger ledger, int budgetBytes, string? embeddedDescription = null)
        {
            if (String.IsNullOrEmpty(content)) return content ?? "";
            if (budgetBytes <= 0) return content;

            int currentBytes = System.Text.Encoding.UTF8.GetByteCount(content);
            if (currentBytes <= budgetBytes) return content;

            // First the modules that repeat vessel or mission context, then the reference-only modules
            // (skills, git anchors, code-index guidance) that a captain can re-derive from the checkout.
            string working = ElideModules(content, ledger, budgetBytes, _ElidableBriefModules);
            if (System.Text.Encoding.UTF8.GetByteCount(working) <= budgetBytes) return working;

            // The embedded mission description is the one unbounded input left in the brief's skeleton:
            // the metadata module carries it, and a persona template that restates the objective carries
            // it again. Its character cap cannot bound bytes (multi-byte text) or the sum of its copies,
            // so shrink every copy together, keeping the head brief and the newest handoff block.
            working = ShrinkEmbeddedDescription(working, ledger, budgetBytes, embeddedDescription);
            if (System.Text.Encoding.UTF8.GetByteCount(working) <= budgetBytes) return working;

            return ElideModules(working, ledger, budgetBytes, _ReferenceBriefModules, dropSmallCodeIndex: true);
        }

        // Reference-only modules elided after the content modules and the embedded description. They
        // point at material the captain can read from the checkout; losing them costs a lookup, never
        // the mission's rules or its output contract.
        private static readonly string[] _ReferenceBriefModules =
        {
            "mission.skills",
            "mission.git_anchors",
            "mission.code_index"
        };

        // Smallest embedded description the budget backstop will shrink to, in characters. Below this
        // the head brief and the newest handoff block cannot both survive.
        internal const int _MinEmbeddedDescriptionChars = 2000;

        private static string ElideModules(string content, PromptModuleLedger ledger, int budgetBytes, string[] moduleNames, bool dropSmallCodeIndex = false)
        {
            string working = content;
            bool changed = true;

            while (changed && System.Text.Encoding.UTF8.GetByteCount(working) > budgetBytes)
            {
                changed = false;
                List<KeyValuePair<string, int>> largestFirst = ledger.GetModulesLargestFirst();

                foreach (KeyValuePair<string, int> entry in largestFirst)
                {
                    if (System.Text.Encoding.UTF8.GetByteCount(working) <= budgetBytes) break;

                    string name = entry.Key;
                    if (Array.IndexOf(moduleNames, name) < 0) continue;
                    bool dropLookup = dropSmallCodeIndex && name == "mission.code_index" && entry.Value <= _MinElidedModuleChars;
                    if (entry.Value <= _MinElidedModuleChars && !dropLookup) continue;

                    string? moduleText = ledger.GetModuleText(name);
                    if (String.IsNullOrEmpty(moduleText)) continue;

                    // Elide the module down to fit its share of the remaining budget: head + tail with
                    // a marker, sized so the module no longer exceeds its proportional allotment.
                    int overBytes = System.Text.Encoding.UTF8.GetByteCount(working) - budgetBytes;
                    int currentChars = moduleText.Length;
                    int targetChars = Math.Max(_MinElidedModuleChars, currentChars - overBytes - 64);

                    string marker = "\n\n...(content elided to fit the captain brief budget; see the mission record)\n";
                    string bounded = dropLookup ? String.Empty
                        : BoundDescriptionWithCriteria(moduleText, targetChars, _ElidedModuleHeadChars, marker);
                    if (bounded.Length >= moduleText.Length) continue;

                    // Replace in the assembled content and in the ledger so both stay in lockstep.
                    int idx = working.IndexOf(moduleText, StringComparison.Ordinal);
                    if (idx < 0) continue;

                    working = working.Substring(0, idx) + bounded + working.Substring(idx + moduleText.Length);
                    ledger.ReplaceModuleText(name, bounded);
                    changed = true;
                }
            }

            return working;
        }

        private static string ShrinkEmbeddedDescription(string content, PromptModuleLedger ledger, int budgetBytes, string? embeddedDescription)
        {
            if (String.IsNullOrEmpty(embeddedDescription) || embeddedDescription.Length <= _MinEmbeddedDescriptionChars) return content;

            string? metadata = ledger.GetModuleText("mission.metadata");
            if (String.IsNullOrEmpty(metadata) || !metadata.Contains(embeddedDescription, StringComparison.Ordinal)) return content;

            string current = embeddedDescription;
            string working = content;

            while (System.Text.Encoding.UTF8.GetByteCount(working) > budgetBytes && current.Length > _MinEmbeddedDescriptionChars)
            {
                int copies = CountOrdinal(metadata, current);
                if (copies == 0) break;

                // Bytes per character of the description, so a multi-byte description shrinks by enough
                // characters to remove the excess bytes from every copy at once.
                int currentBytesPerCopy = System.Text.Encoding.UTF8.GetByteCount(current);
                double bytesPerChar = Math.Max(1.0, (double)currentBytesPerCopy / current.Length);
                int overBytes = System.Text.Encoding.UTF8.GetByteCount(working) - budgetBytes;
                int dropChars = (int)Math.Ceiling((overBytes + 256) / bytesPerChar / copies);
                int targetChars = Math.Max(_MinEmbeddedDescriptionChars, current.Length - dropChars);
                if (targetChars >= current.Length) break;

                const string marker = "\n\n...(middle of the mission description elided to fit the captain brief budget; the full description is in the mission record)\n";
                string shrunk = BoundDescriptionWithCriteria(current, targetChars, Math.Min(_MaxMetadataDescriptionHeadChars, targetChars / 3), marker, _ElidedModuleHeadChars);
                if (shrunk.Length >= current.Length) break;

                string newMetadata = metadata.Replace(current, shrunk, StringComparison.Ordinal);
                int idx = working.IndexOf(metadata, StringComparison.Ordinal);
                if (idx < 0) break;

                working = working.Substring(0, idx) + newMetadata + working.Substring(idx + metadata.Length);
                ledger.ReplaceModuleText("mission.metadata", newMetadata);
                metadata = newMetadata;
                current = shrunk;
            }

            return working;
        }

        private static int CountOrdinal(string haystack, string needle)
        {
            int count = 0;
            int index = 0;
            while ((index = haystack.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
            {
                count++;
                index += needle.Length;
            }
            return count;
        }

        /// <summary>
        /// Reports whether a module may be elided by the total-budget backstop. Content-bearing modules
        /// that repeat vessel or mission context are elidable; the persona prompt, rules, and metadata
        /// skeleton are not.
        /// </summary>
        /// <param name="moduleName">Ledger module name.</param>
        /// <returns>True when the module may be elided.</returns>
        internal static bool IsElidableBriefModule(string? moduleName)
        {
            if (String.IsNullOrEmpty(moduleName)) return false;
            foreach (string elidable in _ElidableBriefModules)
            {
                if (String.Equals(moduleName, elidable, StringComparison.Ordinal)) return true;
            }
            return false;
        }

        /// <summary>
        /// Scopes a git diff so it fits a reviewing model's context. Under the budget it is returned unchanged.
        /// Over the budget, per-file sections are kept whole smallest-first (so small CODE diffs survive intact)
        /// and the largest files (typically bulk generated DATA) are elided to their header + a line-count note --
        /// so the reviewer still sees WHICH files changed and by how much, without the overflowing content.
        /// Bulk generated data files (large JSON/CSV/XML under an output/export/bundle path) are ALWAYS elided
        /// to a summary regardless of budget: a snapshot-regeneration voyage changes hundreds of data rows that
        /// carry no review signal, and feeding them to a Judge overflows its context. The reviewer
        /// gets the file list, the line counts, and the manifest/code diffs instead.
        /// </summary>
        internal static string BuildReviewDiff(string diff, int maxChars)
        {
            if (String.IsNullOrEmpty(diff) || diff.Length <= maxChars) return diff;

            const string marker = "diff --git ";
            int first = diff.IndexOf(marker, StringComparison.Ordinal);
            if (first < 0)
            {
                // Not a standard git diff -- hard-truncate as a last resort.
                return diff.Substring(0, Math.Max(0, maxChars - 40)) + "\n...(diff truncated to fit review context)";
            }

            List<string> sections = new List<string>();
            if (first > 0) sections.Add(diff.Substring(0, first));
            int idx = first;
            while (idx >= 0)
            {
                int next = diff.IndexOf("\n" + marker, idx + marker.Length, StringComparison.Ordinal);
                sections.Add(next < 0 ? diff.Substring(idx) : diff.Substring(idx, next + 1 - idx));
                idx = next < 0 ? -1 : next + 1;
            }

            // Greedily keep whole sections, smallest-first, until the budget is exhausted.
            // Bulk generated data files are excluded from the keep-whole pool entirely.
            List<int> order = Enumerable.Range(0, sections.Count).OrderBy(i => sections[i].Length).ToList();
            HashSet<int> keepWhole = new HashSet<int>();
            int used = 0;
            foreach (int i in order)
            {
                if (IsBulkGeneratedDataSection(sections[i])) continue;
                if (used + sections[i].Length <= maxChars) { keepWhole.Add(i); used += sections[i].Length; }
            }

            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            int elided = 0;
            int generatedElided = 0;
            for (int i = 0; i < sections.Count; i++)
            {
                if (keepWhole.Contains(i)) { sb.Append(sections[i]); continue; }
                string section = sections[i];
                int nl = section.IndexOf('\n');
                string header = nl < 0 ? section : section.Substring(0, nl);
                int lines = section.Count(c => c == '\n');
                if (IsBulkGeneratedDataSection(section))
                {
                    sb.Append(header).Append("\n... (generated data file: ").Append(lines)
                        .Append(" lines elided; review the code and manifest, inspect the data rows on the branch)\n");
                    generatedElided++;
                }
                else
                {
                    sb.Append(header).Append("\n... (").Append(lines)
                        .Append(" lines elided to fit review context; full change is on the branch)\n");
                }
                elided++;
            }
            if (elided > 0)
            {
                sb.Append("\n[note] ").Append(elided)
                    .Append(" large file diff(s) were summarized above to keep the review within context; inspect them on the branch if the change is not obvious from the code diffs and file list.");
                if (generatedElided > 0)
                {
                    sb.Append(" ").Append(generatedElided)
                        .Append(" of them are bulk generated data files omitted by policy (snapshot/bundle regeneration); their row content is not review signal.");
                }
                sb.Append("\n");
            }
            return sb.ToString();
        }

        /// <summary>
        /// Whether a diff section is a bulk generated data file: a JSON/CSV/XML/DAT file under a
        /// generated-output path (output, export, bundle, generated) that is large enough to carry
        /// no review signal and to overflow a reviewing model's context when present in bulk.
        /// </summary>
        private static bool IsBulkGeneratedDataSection(string section)
        {
            if (section.Length < _GeneratedDataElideThresholdChars)
            {
                return false;
            }

            // The file name comes from the shared diff reader, which decodes quoted names and reads
            // a name holding " b/" whole. Only the file header (up to the first hunk) is parsed.
            int hunkStart = section.IndexOf("\n@@", StringComparison.Ordinal);
            string fileHeader = hunkStart < 0 ? section : section.Substring(0, hunkStart + 1);
            IReadOnlyList<GitDiffFileChange> headerFiles = GitDiffPaths.ParseFiles(fileHeader);
            string? path = headerFiles.Count > 0 ? headerFiles[0].DisplayPath : null;
            if (String.IsNullOrEmpty(path))
            {
                return false;
            }

            bool dataExtension = false;
            foreach (string ext in _GeneratedDataExtensions)
            {
                if (path.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
                {
                    dataExtension = true;
                    break;
                }
            }
            if (!dataExtension)
            {
                return false;
            }

            foreach (string marker in _GeneratedDataPathMarkers)
            {
                if (path.IndexOf(marker, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Lazily run the pipeline handoff for a single dependent whose upstream dependency already
        /// reached a handoff-eligible status but never had its branch/context propagated (the
        /// creation-order race where the dependent row was created after the upstream completed).
        /// Loads unread mailbox signals, prepares the dependent via
        /// <see cref="PrepareSingleDependentHandoffAsync"/>, and marks the applied signals read.
        /// Idempotent at the caller: once the branch is stamped, IsPipelineHandoffPrepared returns
        /// true and this path is not re-entered.
        /// </summary>
        /// <param name="dependency">The completed upstream stage.</param>
        /// <param name="dependent">The stranded downstream mission to prepare; mutated and persisted.</param>
        /// <param name="token">Cancellation token.</param>
        private async Task SelfHealDependentHandoffAsync(Mission dependency, Mission dependent, CancellationToken token = default)
        {
            List<Signal> unreadMailboxSignals = await LoadUnreadMailboxSignalsAsync(token).ConfigureAwait(false);
            HashSet<string> appliedSignalIds = new HashSet<string>(StringComparer.Ordinal);
            List<Mission>? voyageMissions = dependent.IsReadOnlyMode && !String.IsNullOrEmpty(dependent.VoyageId)
                ? await _Database.Missions.EnumerateByVoyageAsync(dependent.VoyageId, token).ConfigureAwait(false)
                : null;
            await PrepareSingleDependentHandoffAsync(dependency, dependent, unreadMailboxSignals, appliedSignalIds, voyageMissions, false, token).ConfigureAwait(false);
            foreach (string signalId in appliedSignalIds)
                await _Database.Signals.MarkReadAsync(signalId, token).ConfigureAwait(false);
        }

        /// <summary>
        /// Park a dependent whose same-vessel dependency may not be handed off yet: the dependency is held for operator
        /// review, or its definition-of-done gate has no recorded result for its current launch. The second case places
        /// the hold, so the unverified work is visible to the operator instead of waiting silently.
        /// </summary>
        /// <param name="dependent">Dependent mission; parked at WaitingForDependency when deferred.</param>
        /// <param name="dependency">Its dependency, read in this pass.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>True when the dependent was deferred and must not be handed off or assigned.</returns>
        private async Task<bool> DeferForUnverifiedDependencyAsync(Mission dependent, Mission dependency, CancellationToken token)
        {
            string? deferReason = null;
            string? holdReason = null;
            if (dependency.HeldForOperatorReview)
            {
                deferReason = "is held for operator review ("
                    + (dependency.HeldForOperatorReviewReason ?? "no reason recorded") + ")";
                holdReason = MissionAssignmentHold.DependencyHeldForReview;
            }
            else
            {
                string? missingGateResult = await DescribeMissingDefinitionOfDoneResultAsync(dependency, token).ConfigureAwait(false);
                if (missingGateResult != null)
                {
                    await HoldForMissingDefinitionOfDoneResultAsync(dependency, missingGateResult, token).ConfigureAwait(false);
                    deferReason = "has no definition-of-done result: " + missingGateResult;
                    holdReason = MissionAssignmentHold.DependencyGateResultMissing;
                }
            }

            if (deferReason == null || holdReason == null) return false;

            _Logging.Warn(_Header + "mission " + dependent.Id + " depends on " + dependency.Id + " (" + dependency.Status
                + ") which " + deferReason + " -- not handing off; the dependent waits");
            await HoldForAssignmentAsync(dependent, holdReason, dependency.Id,
                "Predecessor stage " + dependency.Id + " " + deferReason + ".", token).ConfigureAwait(false);
            return true;
        }

        /// <summary>
        /// Name why a produced mission may not be handed off for want of a definition-of-done result, or return null
        /// when it may. The evidence is the gate's recorded evaluation: the latest one for the mission must be newer
        /// than the mission's current launch and must be an outcome completion accepts (Passed, Skipped or
        /// NotVerifiable). Mission status alone is not evidence, because WorkProduced is written before the gate runs.
        /// A mission past WorkProduced, or a service with no gate wired, needs no evidence here.
        /// </summary>
        /// <param name="produced">Mission whose work would be handed off.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The reason the result is missing, or null.</returns>
        private async Task<string?> DescribeMissingDefinitionOfDoneResultAsync(Mission produced, CancellationToken token)
        {
            if (_DefinitionOfDoneGate == null) return null;
            if (produced.Status != MissionStatusEnum.WorkProduced) return null;

            EnumerationResult<ArmadaEvent> page;
            try
            {
                page = await _Database.Events.EnumerateAsync(new EnumerationQuery
                {
                    MissionId = produced.Id,
                    EventType = DefinitionOfDoneEvaluationRecord.EventType,
                    Order = EnumerationOrderEnum.CreatedDescending,
                    PageNumber = 1,
                    PageSize = 1
                }, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return "its definition-of-done history could not be read (" + ex.GetType().Name + ")";
            }

            ArmadaEvent? latest = page.Objects.FirstOrDefault();
            if (latest == null) return "no definition-of-done result is recorded for it";

            if (produced.StartedUtc.HasValue && latest.CreatedUtc < produced.StartedUtc.Value)
                return "its latest definition-of-done result belongs to an earlier launch";

            DefinitionOfDoneEvaluationRecord? record = null;
            if (!String.IsNullOrWhiteSpace(latest.Payload)
                && latest.Payload!.Length <= DefinitionOfDoneEvaluationRecord.MaxStoredPayloadLength)
            {
                try
                {
                    record = JsonSerializer.Deserialize<DefinitionOfDoneEvaluationRecord>(latest.Payload);
                }
                catch (JsonException)
                {
                    record = null;
                }
            }

            if (record == null) return "its latest definition-of-done result cannot be read";

            if (record.Outcome != DefinitionOfDoneEvaluationOutcomeEnum.Passed
                && record.Outcome != DefinitionOfDoneEvaluationOutcomeEnum.Skipped
                && record.Outcome != DefinitionOfDoneEvaluationOutcomeEnum.NotVerifiable)
            {
                return "its latest definition-of-done result is " + record.Outcome;
            }

            return null;
        }

        /// <inheritdoc />
        public async Task<bool> AwaitsDefinitionOfDoneResultAsync(Mission mission, CancellationToken token = default)
        {
            if (mission == null) throw new ArgumentNullException(nameof(mission));
            string? missing = await DescribeMissingDefinitionOfDoneResultAsync(mission, token).ConfigureAwait(false);
            return missing != null;
        }

        /// <inheritdoc />
        public Task<int> StartInterruptedDefinitionOfDoneGateRerunsAsync(CancellationToken token = default)
        {
            return StartInterruptedDefinitionOfDoneGateRerunsCoreAsync(token);
        }

        private async Task<int> StartInterruptedDefinitionOfDoneGateRerunsCoreAsync(CancellationToken token)
        {
            if (_DefinitionOfDoneGate == null) return 0;
            int automaticContinuations = await StartAutomaticCompletionContinuationsAsync(token).ConfigureAwait(false);

            List<Mission> produced = await _Database.Missions.EnumerateByStatusAsync(MissionStatusEnum.WorkProduced, token).ConfigureAwait(false);
            List<string> rerun = new List<string>();
            foreach (Mission mission in produced)
            {
                if (!IsDefinitionOfDoneGateRerunHold(mission)) continue;
                if (DefinitionOfDoneGateRuns.IsRunning(mission.Id)) continue;
                if (_GateRerunsRefused.ContainsKey(mission.Id)) continue;
                if (!_GateRerunsInFlight.TryAdd(mission.Id, 0)) continue;
                rerun.Add(mission.Id);
            }

            if (rerun.Count == 0) return automaticContinuations;

            // Each rerun waits for the host-wide command slot like any gate, so the reruns run one after another in
            // the background and never block the health loop that started them.
            foreach (string missionId in rerun)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await RerunInterruptedDefinitionOfDoneGateAsync(missionId, CancellationToken.None).ConfigureAwait(false);
                    }
                    finally
                    {
                        _GateRerunsInFlight.TryRemove(missionId, out byte _);
                    }
                });
            }

            _Logging.Info(_Header + "re-running the definition-of-done gate for " + rerun.Count + " produced mission(s) whose gate was interrupted: "
                + String.Join(", ", rerun));
            return rerun.Count + automaticContinuations;
        }

        /// <summary>
        /// True when a produced mission is held only because its definition-of-done gate never recorded a result.
        /// </summary>
        /// <param name="mission">Mission to test.</param>
        /// <returns>True for a definition_of_done_not_run hold on a WorkProduced mission.</returns>
        internal static bool IsDefinitionOfDoneNotRunHold(Mission mission)
        {
            return mission != null
                && mission.Status == MissionStatusEnum.WorkProduced
                && mission.HeldForOperatorReview
                && !String.IsNullOrEmpty(mission.HeldForOperatorReviewReason)
                && mission.HeldForOperatorReviewReason!.StartsWith(DefinitionOfDoneNotRunHoldPrefix, StringComparison.Ordinal);
        }

        /// <summary>
        /// True when a produced mission is held for a definition-of-done gate re-run: either the gate never
        /// recorded a result, or it failed once as a host fault (Timeout with no failing test, or Infra
        /// signal interruption) and has not yet used its one re-run.
        /// </summary>
        /// <param name="mission">Mission to test.</param>
        /// <returns>True for a gate re-run hold on a WorkProduced mission.</returns>
        internal static bool IsDefinitionOfDoneGateRerunHold(Mission mission)
        {
            if (IsDefinitionOfDoneNotRunHold(mission)) return true;
            return mission != null
                && mission.Status == MissionStatusEnum.WorkProduced
                && mission.HeldForOperatorReview
                && !String.IsNullOrEmpty(mission.HeldForOperatorReviewReason)
                && mission.HeldForOperatorReviewReason!.StartsWith(DefinitionOfDoneHostFaultHoldPrefix, StringComparison.Ordinal);
        }

        /// <summary>
        /// True when a failed definition-of-done result is a host fault that has not yet used its one
        /// gate-only re-run: a Timeout with no failing test, or an Infra interruption by signal, and not a
        /// <see cref="DefinitionOfDoneResult.HostLoadTimeout"/> the gate already re-ran inline.
        /// </summary>
        /// <param name="result">Gate result.</param>
        /// <returns>True when completion should hold the mission for one gate re-run.</returns>
        internal static bool IsFirstHostFaultEligibleForGateRerun(DefinitionOfDoneResult result)
        {
            if (result == null || result.Passed) return false;
            if (result.HostLoadTimeout) return false;
            if (result.FailedTestNames != null && result.FailedTestNames.Count > 0) return false;
            if (result.FailureClass == DefinitionOfDoneFailureClassEnum.Timeout) return true;
            if (result.FailureClass == DefinitionOfDoneFailureClassEnum.Infra
                && (result.TimedOut
                    || DefinitionOfDoneFailureClassifier.WasSignalInterruption(result.ExitCode, result.GateCommandOutput ?? result.OutputTail)))
            {
                return true;
            }

            return false;
        }

        /// <summary>
        /// Run the definition-of-done gate again for a produced mission whose gate was interrupted (an admiral restart
        /// kills a running or queued gate), and act on the result the way completion would have: a passed or skipped
        /// gate releases the hold and runs the handoff or landing it stood in front of; a failed gate fails the mission
        /// with the gate's reason and hands it to recovery. A mission whose dock is gone stays held and says why.
        /// </summary>
        /// <param name="missionId">Held mission identifier.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The gate outcome recorded, or null when no gate ran.</returns>
        internal async Task<DefinitionOfDoneEvaluationOutcomeEnum?> RerunInterruptedDefinitionOfDoneGateAsync(string missionId, CancellationToken token)
        {
            if (_DefinitionOfDoneGate == null) return null;
            try
            {
                Mission? mission = await _Database.Missions.ReadAsync(missionId, token).ConfigureAwait(false);
                if (mission == null || !IsDefinitionOfDoneGateRerunHold(mission)) return null;
                if ((mission.AutomaticWorkPermission != null || mission.AutomaticWorkPermissionInvalid)
                    && !await CanAdmitAutomaticWorkAsync(mission, MissionAutomaticActionEnum.Verification, token).ConfigureAwait(false))
                    return null;

                Dock? dock = await ReadMissionDockAsync(mission, token).ConfigureAwait(false);
                if (dock == null || String.IsNullOrEmpty(dock.WorktreePath) || (dock.HostCheckout == null && !Directory.Exists(dock.WorktreePath)))
                {
                    _GateRerunsRefused.TryAdd(mission.Id, 0);
                    await AppendMissionActivityAsync(mission.Id,
                        "definition-of-done gate not re-run: the mission dock is gone; clear or fail the hold with armada_review_hold", token).ConfigureAwait(false);
                    _Logging.Warn(_Header + "cannot re-run the interrupted definition-of-done gate for mission " + mission.Id + ": its dock is gone");
                    return null;
                }

                Captain? captain = String.IsNullOrEmpty(mission.CaptainId)
                    ? null
                    : await _Database.Captains.ReadAsync(mission.CaptainId!, token).ConfigureAwait(false);

                DateTime startedUtc = DateTime.UtcNow;
                string rerunKind = IsDefinitionOfDoneNotRunHold(mission) ? "after an interrupted run" : "after a host-fault Timeout";
                await AppendMissionActivityAsync(mission.Id, "validation started: definition-of-done gate re-run " + rerunKind, token).ConfigureAwait(false);
                DefinitionOfDoneResult result = await _DefinitionOfDoneGate.EvaluateAsync(mission, dock, token, TryReadDockStartCommit(dock.Id)).ConfigureAwait(false);
                DefinitionOfDoneEvaluationRecord record = DefinitionOfDoneEvaluationRecord.FromResult(result, startedUtc);
                await PersistDefinitionOfDoneOutputCaptureAsync(mission, result, record, token).ConfigureAwait(false);
                await RecordDefinitionOfDoneEvaluationAsync(mission, captain, dock, record, token).ConfigureAwait(false);

                Mission? current = await _Database.Missions.ReadAsync(mission.Id, token).ConfigureAwait(false);
                if (current == null || !IsDefinitionOfDoneGateRerunHold(current))
                {
                    _Logging.Info(_Header + "mission " + mission.Id + " changed while its definition-of-done gate re-ran; the result is recorded and nothing else is done");
                    return record.Outcome;
                }

                if (result.Passed)
                {
                    string previousHold = current.HeldForOperatorReviewReason ?? String.Empty;
                    ClearOperatorReviewHold(current);
                    current.LastUpdateUtc = DateTime.UtcNow;
                    await _Database.Missions.UpdateAsync(current, token).ConfigureAwait(false);
                    string passedText = String.IsNullOrEmpty(result.SkippedReason) ? "passed" : "skipped (" + result.SkippedReason + ")";
                    await AppendMissionActivityAsync(current.Id, "validation " + passedText + ": definition-of-done gate re-run; hold released", token).ConfigureAwait(false);
                    await RecordHoldEventAsync(current, OperatorHoldClearedEventType,
                        "The definition-of-done gate re-ran for mission " + current.Id + " and " + passedText + "; the hold is released (" + previousHold + ")",
                        "armada", "definition-of-done gate re-run " + passedText, previousHold, token).ConfigureAwait(false);
                    _Logging.Info(_Header + "mission " + current.Id + " definition-of-done gate re-run " + passedText + "; hold released");
                    await ContinueReleasedPassAsync(current, "Definition-of-done gate re-run passed", token).ConfigureAwait(false);
                    return record.Outcome;
                }

                ClearOperatorReviewHold(current);
                current.Status = MissionStatusEnum.Failed;
                current.FailureReason = BuildDodFailureReason(result);
                current.CompletedUtc = DateTime.UtcNow;
                current.LastUpdateUtc = DateTime.UtcNow;
                await MissionStatusWrites.WriteAsync(_Database.Missions, current, _Logging, token).ConfigureAwait(false);
                await MissionAttemptFactRecorder.RecordAsync(_Database, current, MissionAttemptFactTypeEnum.Failed,
                    MissionAttemptFactReasonCode.FromDefinitionOfDoneFailure(result.FailureClass), _Logging, token).ConfigureAwait(false);
                await AppendMissionActivityAsync(current.Id, "validation failed: definition-of-done gate re-run: " + current.FailureReason, token).ConfigureAwait(false);
                _Logging.Warn(_Header + "mission " + current.Id + " failed the re-run definition-of-done gate classification=" + result.FailureClass);
                await CancelDependentPipelineStagesAsync(current, token).ConfigureAwait(false);
                await UpdateVoyageTerminalStatusAsync(current.VoyageId, token).ConfigureAwait(false);
                if (OnMissionOutcome != null)
                {
                    try
                    {
                        await OnMissionOutcome.Invoke(current, false).ConfigureAwait(false);
                    }
                    catch (Exception outcomeEx)
                    {
                        _Logging.Warn(_Header + "error in OnMissionOutcome handler for " + current.Id + ": " + outcomeEx.Message);
                    }
                }
                return record.Outcome;
            }
            catch (MissionAutomaticWorkPermissionRequiredException)
            {
                Mission? current = await _Database.Missions.ReadAsync(missionId, token).ConfigureAwait(false);
                if (current != null)
                    await CanAdmitAutomaticWorkAsync(current, MissionAutomaticActionEnum.Verification, token).ConfigureAwait(false);
                return null;
            }
            catch (DefinitionOfDoneGateCancelledException)
            {
                _Logging.Info(_Header + "definition-of-done gate re-run for mission " + missionId + " stopped because the mission was cancelled");
                return null;
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "definition-of-done gate re-run for mission " + missionId + " did not finish; the mission stays held: "
                    + ex.GetType().Name + ": " + ex.Message);
                try
                {
                    await AppendMissionActivityAsync(missionId, "definition-of-done gate re-run did not finish (" + ex.GetType().Name + "); the mission stays held", token).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    _Logging.Warn(_Header + "could not record the unfinished gate re-run on mission " + missionId);
                }
                return null;
            }
        }

        /// <summary>
        /// Hold a produced mission whose definition-of-done gate failed once as a host fault, so the dock stays and
        /// the next stage is not cancelled until one gate-only re-run decides. The captain is not restarted. The
        /// write is conditional on the mission still being WorkProduced.
        /// </summary>
        /// <param name="produced">Mission to hold; mutated on success.</param>
        /// <param name="result">Failed host-fault gate result.</param>
        /// <param name="token">Cancellation token.</param>
        /// <param name="completionWrites">Opted-in completion snapshot owner; null preserves other callers.</param>
        private async Task HoldForHostFaultDefinitionOfDoneAsync(Mission produced, DefinitionOfDoneResult result, CancellationToken token, CompletionWriteState? completionWrites = null)
        {
            if (produced.HeldForOperatorReview) return;

            string className = result.FailureClass?.ToString() ?? "Timeout";
            produced.HeldForOperatorReview = true;
            produced.HeldForOperatorReviewReason = DefinitionOfDoneHostFaultHoldPrefix + className
                + ". The gate failed as a host fault with no failing test. The dock is kept and the next stage is held."
                + " The gate will re-run once; a second host-fault fails the mission.";
            produced.LastUpdateUtc = DateTime.UtcNow;
            bool written;
            if (completionWrites == null) written = await _Database.Missions.TryUpdateIfStatusAsync(produced, MissionStatusEnum.WorkProduced, token).ConfigureAwait(false);
            else { await completionWrites.SaveOrAbandonAsync(produced, token).ConfigureAwait(false); written = true; }
            if (!written)
            {
                ClearOperatorReviewHold(produced);
                _Logging.Info(_Header + "mission " + produced.Id + " left WorkProduced before its host-fault definition-of-done result could be held");
                return;
            }

            await AppendMissionActivityAsync(produced.Id, "held for operator review: " + produced.HeldForOperatorReviewReason, token).ConfigureAwait(false);
            HostLoadReading load = new HostLoadMonitor().Read();
            ArmadaEvent evt = new ArmadaEvent(DefinitionOfDoneHostFaultHoldEventType,
                "Mission " + produced.Id + " held for a definition-of-done gate re-run after a host-fault " + className)
            {
                TenantId = produced.TenantId,
                UserId = produced.UserId,
                EntityType = "mission",
                EntityId = produced.Id,
                MissionId = produced.Id,
                CaptainId = produced.CaptainId,
                VesselId = produced.VesselId,
                VoyageId = produced.VoyageId,
                Payload = System.Text.Json.JsonSerializer.Serialize(new
                {
                    failureClass = className,
                    timedOut = result.TimedOut,
                    hostLoadTimeout = result.HostLoadTimeout,
                    exitCode = result.ExitCode,
                    commandLabel = result.CommandLabel,
                    loadAverage1Min = load.LoadAverage1Min,
                    loadAverage5Min = load.LoadAverage5Min,
                    loadAverage15Min = load.LoadAverage15Min,
                    logicalCores = load.LogicalCores,
                    availableMemoryMb = load.AvailableMemoryMb
                })
            };
            await _Database.Events.CreateAsync(evt, token).ConfigureAwait(false);
            _Logging.Warn(_Header + "mission " + produced.Id + " held for a gate-only re-run after host-fault "
                + className + "; the captain is not restarted and dependents stay held");
        }

        /// <summary>
        /// Hold a produced mission whose definition-of-done gate has no result, so neither handoff nor landing passes
        /// it on unverified. The hold uses the operator review hold: the operator clears it to accept the work as it
        /// stands or fails it to send it to recovery. The write is conditional on the mission still being
        /// WorkProduced, so a concurrent status change is never overwritten.
        /// </summary>
        /// <param name="produced">Mission to hold; mutated on success.</param>
        /// <param name="missingReason">Why the gate result is missing.</param>
        /// <param name="token">Cancellation token.</param>
        private async Task HoldForMissingDefinitionOfDoneResultAsync(Mission produced, string missingReason, CancellationToken token)
        {
            if (produced.HeldForOperatorReview) return;

            produced.HeldForOperatorReview = true;
            produced.HeldForOperatorReviewReason = DefinitionOfDoneNotRunHoldPrefix + missingReason
                + ". The gate was interrupted before it recorded a result for this launch, so the work is unverified."
                + " Clear the hold with armada_review_hold to accept it as it stands, or fail it to send it to recovery.";
            produced.LastUpdateUtc = DateTime.UtcNow;
            bool written = await _Database.Missions.TryUpdateIfStatusAsync(produced, MissionStatusEnum.WorkProduced, token).ConfigureAwait(false);
            if (!written)
            {
                ClearOperatorReviewHold(produced);
                _Logging.Info(_Header + "mission " + produced.Id + " left WorkProduced before its missing definition-of-done result could be held");
                return;
            }

            await AppendMissionActivityAsync(produced.Id, "held for operator review: " + produced.HeldForOperatorReviewReason, token).ConfigureAwait(false);
            _Logging.Warn(_Header + "mission " + produced.Id + " held for operator review: " + missingReason
                + "; its dependents are not handed off until an operator clears or fails the hold");
        }

        // Missions whose interrupted definition-of-done gate is being re-run, from the sweep that starts the re-run
        // until it ends, so a later sweep never starts a second re-run for the same mission.
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _GateRerunsInFlight =
            new System.Collections.Concurrent.ConcurrentDictionary<string, byte>(StringComparer.Ordinal);

        // Missions whose interrupted gate cannot be re-run (the dock is gone). Each is reported once per process and
        // then left to the operator, instead of being retried and reported again on every sweep.
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _GateRerunsRefused =
            new System.Collections.Concurrent.ConcurrentDictionary<string, byte>(StringComparer.Ordinal);

        /// <summary>
        /// Missions whose interrupted definition-of-done gate is being re-run in this process.
        /// </summary>
        /// <returns>The mission identifiers.</returns>
        public static List<string> GateRerunsInFlight()
        {
            return _GateRerunsInFlight.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList();
        }

        private static readonly System.Text.Json.JsonSerializerOptions _MailboxJsonOptions = new System.Text.Json.JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        };

        private async Task<List<Signal>> LoadUnreadMailboxSignalsAsync(CancellationToken token)
        {
            EnumerationQuery nudgeQuery = new EnumerationQuery();
            nudgeQuery.PageSize = 200;
            nudgeQuery.UnreadOnly = true;
            nudgeQuery.SignalType = "Nudge";

            EnumerationQuery mailQuery = new EnumerationQuery();
            mailQuery.PageSize = 200;
            mailQuery.UnreadOnly = true;
            mailQuery.SignalType = "Mail";

            EnumerationResult<Signal> nudgeResult = await _Database.Signals.EnumerateAsync(nudgeQuery, token).ConfigureAwait(false);
            EnumerationResult<Signal> mailResult = await _Database.Signals.EnumerateAsync(mailQuery, token).ConfigureAwait(false);

            List<Signal> all = new List<Signal>();
            all.AddRange(nudgeResult.Objects);
            all.AddRange(mailResult.Objects);
            return all;
        }

        private static List<Signal> GetApplicableMailboxSignals(List<Signal> signals, string? missionId, string? voyageId)
        {
            List<Signal> result = new List<Signal>();
            foreach (Signal signal in signals)
            {
                VoyageMailboxSignalPayload? payload = TryParseMailboxPayload(signal.Payload);
                if (payload == null) continue;

                if (!String.IsNullOrEmpty(payload.MissionId))
                {
                    // Mission-specific: only applies to the targeted mission
                    if (!String.IsNullOrEmpty(missionId) &&
                        String.Equals(payload.MissionId, missionId, StringComparison.Ordinal))
                        result.Add(signal);
                }
                else
                {
                    // Voyage-level: applies to all missions of the target voyage
                    if (!String.IsNullOrEmpty(voyageId) &&
                        !String.IsNullOrEmpty(payload.VoyageId) &&
                        String.Equals(payload.VoyageId, voyageId, StringComparison.Ordinal))
                        result.Add(signal);
                }
            }
            return result;
        }

        private static VoyageMailboxSignalPayload? TryParseMailboxPayload(string? payload)
        {
            if (String.IsNullOrEmpty(payload)) return null;
            try
            {
                return System.Text.Json.JsonSerializer.Deserialize<VoyageMailboxSignalPayload>(payload, _MailboxJsonOptions);
            }
            catch
            {
                return null;
            }
        }

        private static string BuildMailboxNotesBlock(List<Signal> signals)
        {
            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            sb.AppendLine("[ORCHESTRATOR NOTES]");
            foreach (Signal signal in signals)
            {
                VoyageMailboxSignalPayload? payload = TryParseMailboxPayload(signal.Payload);
                if (payload != null && !String.IsNullOrEmpty(payload.Message))
                    sb.AppendLine(payload.Message);
            }
            sb.Append("[/ORCHESTRATOR NOTES]");
            return sb.ToString();
        }

        private async Task CancelDependentPipelineStagesAsync(Mission failedMission, CancellationToken token)
        {
            if (failedMission == null) throw new ArgumentNullException(nameof(failedMission));
            if (String.IsNullOrEmpty(failedMission.VoyageId)) return;

            List<Mission> voyageMissions = await _Database.Missions.EnumerateByVoyageAsync(failedMission.VoyageId, token).ConfigureAwait(false);
            List<Mission> directDependents = voyageMissions.Where(m =>
                m.DependsOnMissionId == failedMission.Id &&
                (m.Status == MissionStatusEnum.Pending ||
                 m.Status == MissionStatusEnum.Assigned ||
                 m.Status == MissionStatusEnum.InProgress ||
                 m.Status == MissionStatusEnum.Testing ||
                 m.Status == MissionStatusEnum.Review)).ToList();

            foreach (Mission dependent in directDependents)
            {
                dependent.Status = MissionStatusEnum.Cancelled;
                dependent.FailureReason = MissionDependentCancellation.BlockedByFailedDependencyPrefix + " " + failedMission.Id;
                dependent.CompletedUtc = DateTime.UtcNow;
                dependent.LastUpdateUtc = DateTime.UtcNow;
                await MissionStatusWrites.WriteAsync(_Database.Missions, dependent, _Logging, token).ConfigureAwait(false);
                _Logging.Info(_Header + "cancelled dependent mission " + dependent.Id +
                    " because upstream mission " + failedMission.Id + " ended in " + failedMission.Status);
                await CancelDependentPipelineStagesAsync(dependent, token).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Apply <see cref="VoyageCompletionRule"/> to a mission's voyage after the mission changed state.
        /// </summary>
        internal async Task UpdateVoyageTerminalStatusAsync(string? voyageId, CancellationToken token)
        {
            // A sibling stage still in completion handling has a verdict this handler has not seen; that
            // handler applies the rule when it finishes.
            VoyageCompletionResult result = await VoyageCompletionRule.ApplyAsync(_Database, voyageId, OnVoyageComplete, IsOtherCompletionInFlight, token).ConfigureAwait(false);
            if (result.HookException != null)
                _Logging.Warn(_Header + "error in OnVoyageComplete callback for voyage " + voyageId + ": " + result.HookException.Message);
            if (result.EventException != null)
                _Logging.Warn(_Header + "could not record voyage.completed for voyage " + voyageId + ": " + result.EventException.Message);
            if (result.Written)
            {
                if (result.Verdict.Reason == VoyageCompletionRule.ReasonCheckFailed)
                    _Logging.Warn(_Header + "voyage " + voyageId + " has a failed Check -- overriding Judge verdict to Failed (real-signal gate)");
                _Logging.Info(_Header + "voyage " + voyageId + " reached terminal status " + result.Voyage!.Status + " during mission completion");
            }
            else if (result.Verdict.Reason == VoyageCompletionRule.ReasonChecksPending)
            {
                _Logging.Info(_Header + "voyage " + voyageId + " missions are done but its Checks are not green yet -- holding completion until Checks resolve (real-signal gate)");
            }
            else if (result.Verdict.Reason == VoyageCompletionRule.ReasonVoyageTerminal)
            {
                _Logging.Debug(_Header + "voyage " + voyageId + " is already " + result.Voyage!.Status + " -- completion does not rewrite a terminal voyage");
            }
            else if (result.Verdict.Reason == VoyageCompletionRule.ReasonCompletionInFlight)
            {
                _Logging.Info(_Header + "voyage " + voyageId + " kept open: another mission's completion is still being handled and will decide it");
            }
            else if (result.Verdict.Reason == VoyageCompletionRule.ReasonLandingRetryInFlight)
            {
                _Logging.Info(_Header + "voyage " + voyageId + " kept open: a landing retry of one of its missions is running and will decide it");
            }
            else if (result.Verdict.Reason == VoyageCompletionRule.ReasonMergeInFlight)
            {
                _Logging.Info(_Header + "voyage " + voyageId + " kept open: a merge entry for one of its missions is still landing and will decide it");
            }
        }

        /// <summary>Outcome of evaluating the independent Checks behind a Judge PASS.</summary>
        internal enum JudgeCheckGate
        {
            /// <summary>All attached Checks are green.</summary>
            GreenChecks,
            /// <summary>At least one attached Check Failed -- PASS is overridden.</summary>
            HasFailed,
            /// <summary>At least one attached Check is Pending/Running -- PASS is held.</summary>
            HasPending,
            /// <summary>No Checks attached, but the Judge documented an environmental exclusion.</summary>
            NoChecksWithExclusion,
            /// <summary>No Checks attached and no documented exclusion -- PASS is rejected.</summary>
            NoChecksNoExclusion
        }

        /// <summary>
        /// Evaluates the independent Checks behind a Judge PASS: the voyage's attached Checks plus
        /// any Checks attached to the Judge mission itself, resolved from real command output the
        /// Judge did not produce. A PASS with no Checks at all is only acceptable when the review
        /// documents an environmental exclusion (rule 31) with the
        /// <see cref="_JudgeCheckExclusionMarker"/> marker.
        /// </summary>
        /// <summary>
        /// Refine a deterministic refusal classification with the D2 <c>refusal</c> adapter, when
        /// wired. The structured marker stays authoritative inside the adapter's Combine; here the
        /// adapter is simply given the rule verdict and the output tail. Never throws into the caller.
        /// </summary>
        private async Task<CaptainRefusal> RefineRefusalAsync(Mission mission, CaptainRefusal ruleVerdict, CancellationToken token)
        {
            if (RefusalAdapter == null) return ruleVerdict;

            try
            {
                RefusalDecisionInput input = new RefusalDecisionInput
                {
                    Mission = mission,
                    AgentOutputTail = LastOutputLines(mission.AgentOutput, 40),
                    MissionTitle = mission.Title ?? String.Empty,
                    MarkerPresent = CaptainRefusalClassifier.HasRefusalMarker(mission.AgentOutput)
                };
                return await RefusalAdapter.DecideAsync(input, ruleVerdict, token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "refusal refinement failed for mission " + mission.Id + ", rule stands: " + ex.Message);
                return ruleVerdict;
            }
        }

        private static string LastOutputLines(string? text, int count)
        {
            if (String.IsNullOrEmpty(text)) return String.Empty;
            string[] lines = text.Replace("\r\n", "\n").Split('\n');
            int first = Math.Max(0, lines.Length - count);
            return String.Join("\n", lines[first..]);
        }

        /// <summary>
        /// Refine the deterministic Judge-PASS structural validation with the D4
        /// <c>review_substance</c> adapter, when wired. The deterministic <paramref name="rule"/> is
        /// the fallback and stands in every case except a gate at or above threshold, and even then the
        /// adapter's Combine may only hold a thin validated PASS for operator review or accept a
        /// heading-form-only rejection into the Check gate. Never throws into the caller.
        /// </summary>
        /// <summary>
        /// The acceptance criteria the Judge-PASS walk measures: the linked objective's LIVE criteria when
        /// the mission belongs to one, read at check time so an operator who narrows the objective's criteria
        /// after dispatch is honoured and a PASS that covers the current criteria is not refused on criteria
        /// the dispatch-time brief still lists. A linked objective always yields the authoritative set (even
        /// when empty, which means no walk is required). Null only when the mission has no linked objective,
        /// so the walk falls back to the criteria in the mission description. Best effort: a resolver miss
        /// returns null and the description snapshot stands. A Judge that reviews an intermediate Architect
        /// slice is measured against that slice's own task-local criteria instead (see
        /// <see cref="ResolveIntermediateSliceCriteria"/>); the linked objective's criteria are owned by the
        /// Judge of the final scope, and any slice whose scope cannot be determined stays on them.
        /// </summary>
        /// <param name="mission">The Judge mission.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The criteria to measure, or null to read the mission description.</returns>
        private async Task<IReadOnlyList<string>?> ReadCurrentAcceptanceCriteriaAsync(Mission mission, CancellationToken token)
        {
            Objective? linked = await FindLinkedObjectiveAsync(mission, token).ConfigureAwait(false);
            if (linked == null) return null;

            IReadOnlyList<string>? sliceCriteria = await ReadIntermediateSliceCriteriaAsync(mission, token).ConfigureAwait(false);
            if (sliceCriteria != null) return sliceCriteria;

            List<string> criteria = new List<string>();
            if (linked.AcceptanceCriteria != null)
            {
                foreach (string item in linked.AcceptanceCriteria)
                {
                    if (!String.IsNullOrWhiteSpace(item)) criteria.Add(item);
                }
            }
            return criteria;
        }

        private async Task<ReviewSubstanceVerdict> RefineReviewSubstanceAsync(Mission mission, JudgePassValidation rule, CancellationToken token)
        {
            ReviewSubstanceVerdict ruleVerdict = ReviewSubstanceVerdict.Rule(rule.Validated, rule.Category, rule.FailureReason);
            if (ReviewSubstanceAdapter == null) return ruleVerdict;

            try
            {
                ReviewSubstanceDecisionInput input = new ReviewSubstanceDecisionInput
                {
                    Mission = mission,
                    Narrative = rule.Narrative,
                    RequiredSections = rule.RequiredSections,
                    DiffStat = SummarizeDiffStat(mission.DiffSnapshot),
                    CheckSummary = await BuildJudgeCheckSummaryAsync(mission, token).ConfigureAwait(false)
                };
                return await ReviewSubstanceAdapter.DecideAsync(input, ruleVerdict, token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "review-substance refinement failed for mission " + mission.Id + ", rule stands: " + ex.Message);
                return ruleVerdict;
            }
        }

        /// <summary>
        /// Resolve the change substance of a rescue's diff for the ineffective-rescue check. The
        /// deterministic, extension-based <see cref="ChangeSubstanceClassifier"/> is the rule and the
        /// fallback. When the D17 <c>change_substance</c> adapter is wired, it may RAISE a
        /// documentation-only reading to Substantive because it read the added hunks as behaviour; it
        /// never lowers a reading, so this can only make the ineffective-rescue verdict less aggressive.
        /// Never throws into the caller.
        /// </summary>
        /// <param name="mission">The rescue mission.</param>
        /// <param name="changedPaths">The rescue's changed repository paths.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The effective change substance.</returns>
        private async Task<ChangeSubstanceEnum> ResolveRescueChangeSubstanceAsync(Mission mission, IReadOnlyList<string> changedPaths, CancellationToken token)
        {
            ChangeSubstanceEnum ruleSubstance = ChangeSubstanceClassifier.Classify(changedPaths);
            if (ChangeSubstanceAdapter == null) return ruleSubstance;

            try
            {
                ChangeSubstanceDecisionInput input = new ChangeSubstanceDecisionInput
                {
                    Mission = mission,
                    ChangedPaths = changedPaths,
                    UnifiedDiff = mission.DiffSnapshot ?? String.Empty,
                    VesselPublicName = mission.VesselId ?? String.Empty
                };
                ChangeSubstanceVerdict verdict = await ChangeSubstanceAdapter.DecideAsync(input, ChangeSubstanceVerdict.Rule(ruleSubstance), token).ConfigureAwait(false);
                return verdict.Substance;
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "change-substance refinement failed for mission " + mission.Id + ", rule stands: " + ex.Message);
                return ruleSubstance;
            }
        }

        /// <summary>
        /// The work text the capacity decision reads for a mission: the linked objective's title and description
        /// when one exists, otherwise the mission's own.
        /// </summary>
        private async Task<CapacityWorkText> ReadCapacityWorkTextAsync(Mission mission, CancellationToken token)
        {
            Objective? objective = await FindLinkedObjectiveAsync(mission, token).ConfigureAwait(false);
            return new CapacityWorkText
            {
                Title = (objective != null ? objective.Title : mission.Title) ?? String.Empty,
                Description = (objective != null ? objective.Description : mission.Description) ?? String.Empty
            };
        }

        /// <summary>
        /// A compact stat of the reviewed diff for the D4 state: files changed and lines added and
        /// removed, never the diff body. The redactor removes any path or id that leaks through.
        /// </summary>
        internal static string SummarizeDiffStat(string? diffSnapshot)
        {
            if (String.IsNullOrWhiteSpace(diffSnapshot)) return "no diff recorded";

            // Counted per hunk by the shared diff reader, so an added line whose content starts with
            // "++" and a removed line whose content starts with "--" are counted.
            IReadOnlyList<GitDiffFileChange> changes = GitDiffPaths.ParseFiles(diffSnapshot);
            int files = changes.Count;
            int added = 0;
            int removed = 0;
            foreach (GitDiffFileChange change in changes)
            {
                added += change.AddedLineCount;
                removed += change.RemovedLineCount;
            }

            return files.ToString(System.Globalization.CultureInfo.InvariantCulture) + " files, +"
                + added.ToString(System.Globalization.CultureInfo.InvariantCulture) + "/-"
                + removed.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// A compact summary of the voyage's independent Checks for the D4 state: label, type, and
        /// status only, capped, and redacted downstream. Never throws; an empty summary keeps the rule.
        /// </summary>
        private async Task<string> BuildJudgeCheckSummaryAsync(Mission mission, CancellationToken token)
        {
            try
            {
                List<CheckRunQuery> queries = new List<CheckRunQuery>();
                if (!String.IsNullOrEmpty(mission.VoyageId)) queries.Add(new CheckRunQuery { VoyageId = mission.VoyageId });
                queries.Add(new CheckRunQuery { MissionId = mission.Id });
                if (queries.Count == 0) return String.Empty;

                Dictionary<string, CheckRun> checks = await CheckRunEnumeration.ReadAllAsync(_Database, mission.TenantId, queries, token).ConfigureAwait(false);
                if (checks.Count == 0) return "no checks";

                List<string> parts = new List<string>();
                foreach (CheckRun check in checks.Values)
                {
                    string label = String.IsNullOrWhiteSpace(check.Label) ? check.Type.ToString() : check.Label!;
                    parts.Add(label + ":" + check.Type + ":" + check.Status);
                    if (parts.Count >= 12) break;
                }

                return String.Join("; ", parts);
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "review-substance check summary failed for mission " + mission.Id + ": " + ex.Message);
                return String.Empty;
            }
        }

        internal async Task<JudgeCheckGate> EvaluateJudgeCheckGateAsync(Mission judgeMission, CancellationToken token)
        {
            List<Mission>? voyageMissions = null;
            if (!String.IsNullOrEmpty(judgeMission.VoyageId))
            {
                voyageMissions = await _Database.Missions.EnumerateByVoyageAsync(judgeMission.VoyageId, token).ConfigureAwait(false);
                if (VoyageReportOnlyClassifier.IsFullyReportOnly(voyageMissions))
                {
                    _LastJudgeGateChecks = new List<CheckRun>();
                    _LastJudgeGatePatterns = null;
                    _LastJudgeReviewedCommit = judgeMission.CommitHash;
                    return JudgeCheckGate.GreenChecks;
                }

                // On a voyage that has split into lanes, bring every lane's records up to date first:
                // a lane with no verdict of its own is armed at its own commit here, so this Judge
                // waits for it instead of reading another lane's records.
                if (VoyageLanes.IsFanOut(VoyageLanes.Resolve(voyageMissions)))
                {
                    Voyage? voyage = await _Database.Voyages.ReadAsync(judgeMission.VoyageId, token).ConfigureAwait(false);
                    if (voyage != null)
                    {
                        StaleCheckSupersessionService supersession = new StaleCheckSupersessionService(_Database, _Logging);
                        await supersession.SupersedeForVoyageAsync(voyage, token).ConfigureAwait(false);
                    }
                }
            }

            List<CheckRunQuery> queries = new List<CheckRunQuery>();
            if (!String.IsNullOrEmpty(judgeMission.VoyageId))
            {
                queries.Add(new CheckRunQuery { VoyageId = judgeMission.VoyageId });
            }
            queries.Add(new CheckRunQuery { MissionId = judgeMission.Id });
            Dictionary<string, CheckRun> checks = await CheckRunEnumeration
                .ReadAllAsync(_Database, judgeMission.TenantId, queries, token).ConfigureAwait(false);

            // The records of this Judge's lane only; on a voyage that has not split, every record.
            List<CheckRun> collected = VoyageLanes.ChecksForLaneOf(judgeMission, voyageMissions, checks.Values);
            await StampArmedChecksAtReviewedCommitAsync(collected, judgeMission, token).ConfigureAwait(false);
            _LastJudgeGateChecks = CheckRunGateRules.SelectLatestPerCheck(collected);
            _LastJudgeGatePatterns = await ReadFailedTestLinePatternsAsync(_LastJudgeGateChecks, token).ConfigureAwait(false);
            _LastJudgeReviewedCommit = judgeMission.CommitHash;
            return ClassifyJudgeCheckGate(collected, judgeMission.AgentOutput, judgeMission.CommitHash);
        }

        /// <summary>
        /// Points every armed, never-run voyage Check at the branch and commit the Judge reviewed,
        /// before the gate classifies them.
        /// </summary>
        /// <remarks>
        /// An armed record is stamped by the executor when it runs. A Judge can finish first, and a
        /// voyage whose stages committed nothing new leaves the record without a subject until then.
        /// Stamping here makes the record measure exactly the reviewed tip when it runs, so the gate
        /// holds the PASS for a verdict about the right commit instead of reading the record as
        /// absent. A record that already names a branch is left alone.
        /// </remarks>
        private async Task StampArmedChecksAtReviewedCommitAsync(List<CheckRun> checks, Mission judgeMission, CancellationToken token)
        {
            if (String.IsNullOrWhiteSpace(judgeMission.BranchName) || String.IsNullOrWhiteSpace(judgeMission.CommitHash)) return;

            foreach (CheckRun run in checks)
            {
                if (!CheckRunGateRules.IsQueuedArmedCheck(run, judgeMission.CommitHash)) continue;
                if (!String.IsNullOrWhiteSpace(run.BranchName)) continue;

                try
                {
                    CheckRun? stamped = await CheckRunService.StampPendingSourceAsync(
                        _Database,
                        run.Id,
                        judgeMission.BranchName,
                        judgeMission.CommitHash,
                        current => CheckRunGateRules.IsQueuedArmedCheck(current, judgeMission.CommitHash),
                        token).ConfigureAwait(false);
                    if (stamped != null && stamped.Status == CheckRunStatusEnum.Pending
                        && String.Equals(stamped.CommitHash, judgeMission.CommitHash, StringComparison.OrdinalIgnoreCase))
                    {
                        _Logging.Info(_Header + "armed check " + run.Id + " stamped at reviewed commit " + judgeMission.CommitHash
                            + " on " + judgeMission.BranchName + " for judge mission " + judgeMission.Id);
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _Logging.Warn(_Header + "could not stamp armed check " + run.Id + " at reviewed commit for judge mission "
                        + judgeMission.Id + ": " + ex.Message);
                }
            }
        }

        /// <summary>
        /// Read the failed-test line pattern of each workflow profile a failed Check recorded. A profile that
        /// cannot be read is logged and skipped, so its Check is read with the built-in matchers and the
        /// rejection still carries the rest of its evidence.
        /// </summary>
        /// <param name="checks">The Checks the gate selected.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>Pattern per workflow profile id; profiles that set none are absent.</returns>
        private async Task<Dictionary<string, string?>> ReadFailedTestLinePatternsAsync(List<CheckRun> checks, CancellationToken token)
        {
            Dictionary<string, string?> patterns = new Dictionary<string, string?>(StringComparer.Ordinal);
            HashSet<string> profileIds = new HashSet<string>(
                checks.Where(c => c != null && c.Status == CheckRunStatusEnum.Failed && !String.IsNullOrWhiteSpace(c.WorkflowProfileId))
                    .Select(c => c.WorkflowProfileId!),
                StringComparer.Ordinal);
            foreach (string profileId in profileIds)
            {
                try
                {
                    WorkflowProfile? profile = await _Database.WorkflowProfiles.ReadAsync(profileId, null, token).ConfigureAwait(false);
                    if (!String.IsNullOrWhiteSpace(profile?.FailedTestLinePattern))
                        patterns[profileId] = profile!.FailedTestLinePattern;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _Logging.Warn(_Header + "could not read workflow profile " + profileId
                        + " for failing-test names in a rejection; built-in matchers apply: " + ex.Message);
                }
            }
            return patterns;
        }

        /// <summary>
        /// The commit the most recent Judge gate evaluation compared its Checks against: the tip the
        /// Judge reviewed. Retained beside <see cref="_LastJudgeGateChecks"/> so a hold message can
        /// say WHICH commit a stale green measured and which one the review is about.
        /// </summary>
        private string? _LastJudgeReviewedCommit = null;

        /// <summary>
        /// The Checks collected by the most recent <see cref="EvaluateJudgeCheckGateAsync"/> call,
        /// retained so a rejection can name the specific records that blocked the PASS. The gate
        /// message previously named only the rule, which left an operator with no way to tell WHICH
        /// Check to inspect - and, when several Checks failed for one environmental cause, no way to
        /// notice that one had been left unresolved.
        /// </summary>
        private List<CheckRun>? _LastJudgeGateChecks = null;

        /// <summary>
        /// Failed-test line pattern per workflow profile id for the failed Checks in
        /// <see cref="_LastJudgeGateChecks"/>, so a rejection names failing tests in each runner's own line shape.
        /// </summary>
        private Dictionary<string, string?>? _LastJudgeGatePatterns = null;

        /// <summary>
        /// The FailureReason for a Judge PASS rejected by a failed independent Check: the rule, the
        /// failed records, and each one's commit and output tail.
        /// </summary>
        /// <param name="checks">The Checks collected by the gate. Null names no records.</param>
        /// <param name="failedTestLinePatterns">Failed-test line pattern per workflow profile id. Null reads every
        /// Check with the built-in matchers.</param>
        /// <returns>The failure reason.</returns>
        internal static string BuildFailedCheckRejectionReason(
            List<CheckRun>? checks,
            Dictionary<string, string?>? failedTestLinePatterns = null)
        {
            string blocking = DescribeBlockingChecks(checks, CheckRunStatusEnum.Failed);
            string blockingEvidence = DescribeRejectingCheckEvidence(checks, CheckRunStatusEnum.Failed, failedTestLinePatterns);
            return "Judge PASS rejected: an independent Check failed (real-signal gate; Judge self-report cannot override real command output)."
                + (String.IsNullOrEmpty(blocking)
                    ? String.Empty
                    : " Failed Checks: " + blocking + ".")
                + (String.IsNullOrEmpty(blockingEvidence)
                    ? String.Empty
                    : " Evidence: " + blockingEvidence + ".")
                + " Resolve or re-run EVERY failed Check on this voyage before the Judge re-runs; a single unresolved record rejects the PASS.";
        }

        /// <summary>
        /// Renders the Checks that block a Judge PASS as a compact, operator-actionable list.
        /// Canceled Checks are excluded because the gate ignores them. Returns an empty string when
        /// nothing matches, so callers can append it unconditionally.
        /// </summary>
        internal static string DescribeBlockingChecks(List<CheckRun>? checks, CheckRunStatusEnum status)
        {
            if (checks == null) return String.Empty;
            List<CheckRun> matching = checks
                .Where(c => c != null && c.Status == status)
                .OrderBy(c => c.Id, StringComparer.Ordinal)
                .ToList();
            if (matching.Count == 0) return String.Empty;

            List<string> parts = new List<string>();
            foreach (CheckRun c in matching)
            {
                string label = String.IsNullOrWhiteSpace(c.Label) ? c.Type.ToString() : c.Label!;
                parts.Add(c.Id + " (" + c.Type + ": " + label + ")");
            }
            return String.Join(", ", parts);
        }

        /// <summary>
        /// Output-tail lines carried per rejecting Check, the same depth an operator reads from a
        /// check record by hand.
        /// </summary>
        private const int _RejectingCheckTailLines = 40;

        /// <summary>Character budget per rejecting Check tail.</summary>
        private const int _RejectingCheckTailChars = 1200;

        /// <summary>How many rejecting Checks carry evidence; the rest are named by id alone.</summary>
        private const int _RejectingCheckEvidenceCount = 3;

        /// <summary>
        /// Character budget per rejecting Check test-outcome digest. The digest lists failing tests first,
        /// so the head is kept: a cut drops trailing skip names, never the failure.
        /// </summary>
        private const int _RejectingCheckOutcomeChars = 1500;

        /// <summary>
        /// Renders, for each Check that rejected a Judge PASS, the commit it measured, the failing tests
        /// read from its whole output, and a bounded tail of that output. The id alone tells an operator
        /// which record to open; the commit, the failing tests and the tail say what failed and against
        /// which tip, so the incident carries the diagnosis instead of a pointer to it. Failing tests come
        /// from the whole log because a runner can print the failure in stderr or far above the tail.
        /// Output is redacted and capped, because it is copied into a record.
        /// </summary>
        /// <param name="checks">The Checks collected by the gate. Null renders as empty.</param>
        /// <param name="status">Status that rejected the PASS.</param>
        /// <param name="failedTestLinePatterns">Failed-test line pattern per workflow profile id, read from the
        /// profile each Check recorded. A Check with no entry is read with the built-in matchers.</param>
        /// <returns>The evidence text, or an empty string when nothing matches.</returns>
        internal static string DescribeRejectingCheckEvidence(
            List<CheckRun>? checks,
            CheckRunStatusEnum status,
            Dictionary<string, string?>? failedTestLinePatterns = null)
        {
            if (checks == null) return String.Empty;
            List<CheckRun> matching = checks
                .Where(c => c != null && c.Status == status)
                .OrderBy(c => c.Id, StringComparer.Ordinal)
                .Take(_RejectingCheckEvidenceCount)
                .ToList();
            if (matching.Count == 0) return String.Empty;

            List<string> parts = new List<string>();
            foreach (CheckRun c in matching)
            {
                string commit = String.IsNullOrWhiteSpace(c.CommitHash) ? "(no commit recorded)" : c.CommitHash!;
                string? pattern = null;
                if (failedTestLinePatterns != null && !String.IsNullOrWhiteSpace(c.WorkflowProfileId))
                    failedTestLinePatterns.TryGetValue(c.WorkflowProfileId!, out pattern);
                CheckRunSummaryView view = CheckRunSummaryView.From(c, _RejectingCheckTailLines, null, pattern);
                string outcomes = RuntimeLogFormatter.RedactSecrets(view.TestOutcomes ?? String.Empty).Trim();
                if (outcomes.Length > _RejectingCheckOutcomeChars)
                    outcomes = outcomes.Substring(0, _RejectingCheckOutcomeChars) + " ...";
                string tail = RuntimeLogFormatter.RedactSecrets(view.OutputTail ?? String.Empty).Trim();
                if (tail.Length > _RejectingCheckTailChars)
                    tail = tail.Substring(tail.Length - _RejectingCheckTailChars);

                parts.Add(c.Id + " measured " + commit
                    + (outcomes.Length == 0 ? String.Empty : ", test outcomes: " + outcomes)
                    + (tail.Length == 0
                        ? ", no output recorded"
                        : ", last output lines: " + tail));
            }
            return String.Join(" | ", parts);
        }

        /// <summary>
        /// Renders the Checks that a Judge PASS is still waiting on as a compact, operator-
        /// actionable list. Only records that participate in the real-signal gate are named, so the
        /// message points at exactly the records the gate is blocked by. Returns an empty string
        /// when nothing is unresolved, so callers can append it unconditionally.
        /// </summary>
        /// <param name="checks">The Checks collected by the gate. Null renders as empty.</param>
        /// <param name="reviewedCommit">The commit under review; a Passed record for a different
        /// commit is stale and is named with both commits. Null names only unresolved records.</param>
        /// <returns>A comma-separated list of id, type and label, or an empty string.</returns>
        internal static string DescribeUnresolvedChecks(List<CheckRun>? checks, string? reviewedCommit = null)
        {
            if (checks == null) return String.Empty;
            List<CheckRun> matching = checks
                .Where(c => CheckRunGateRules.IsUnresolved(c, reviewedCommit) || CheckRunGateRules.IsStale(c, reviewedCommit))
                .OrderBy(c => c.Id, StringComparer.Ordinal)
                .ToList();
            if (matching.Count == 0) return String.Empty;

            List<string> parts = new List<string>();
            foreach (CheckRun c in matching)
            {
                string label = String.IsNullOrWhiteSpace(c.Label) ? c.Type.ToString() : c.Label!;
                string state = CheckRunGateRules.IsStale(c, reviewedCommit)
                    ? "stale: " + c.Status + " at " + (String.IsNullOrWhiteSpace(c.CommitHash) ? "(no commit)" : c.CommitHash) + " but the review is of " + reviewedCommit
                    : c.Status.ToString();
                parts.Add(c.Id + " (" + c.Type + ": " + label + ", " + state + ")");
            }
            return String.Join(", ", parts);
        }

        /// <summary>
        /// Pure classification of the Judge check gate from the collected Checks and the Judge's
        /// review output. Canceled Checks are ignored, and so are Checks that were armed but never
        /// executed: neither carries command output, so neither can decide the PASS. Of the records
        /// for one Check, only the latest decides (<see cref="CheckRunGateRules.SelectLatestPerCheck"/>),
        /// so a retry that is running holds the PASS and a retry that passed clears the failure it
        /// re-ran. Of what
        /// remains, a single Failed Check overrides the PASS; a Pending or Running Check holds it;
        /// so does a Passed or Failed Check that measured a commit other than <paramref name="reviewedCommit"/>,
        /// because a verdict for older work says nothing about the tip under review and the executor
        /// re-arms it (<see cref="StaleCheckSupersessionService"/>) while the PASS is held;
        /// no deciding Checks at all requires the documented-exclusion marker in the review.
        /// </summary>
        internal static JudgeCheckGate ClassifyJudgeCheckGate(List<CheckRun> checks, string? agentOutput, string? reviewedCommit = null)
        {
            List<CheckRun> active = CheckRunGateRules.SelectLatestPerCheck(checks)
                .Where(c => CheckRunGateRules.ParticipatesInRealSignalGate(c, reviewedCommit)).ToList();
            if (active.Count == 0)
            {
                string output = agentOutput ?? String.Empty;
                return output.Contains(_JudgeCheckExclusionMarker, StringComparison.Ordinal)
                    ? JudgeCheckGate.NoChecksWithExclusion
                    : JudgeCheckGate.NoChecksNoExclusion;
            }
            // A failure for the reviewed commit rejects the PASS. A failure for an OLDER commit is
            // stale exactly as a green is: the reviewed commit may be the fix for it, so it holds
            // the PASS while the executor re-arms at the tip, and the new record decides.
            if (active.Any(c => c.Status == CheckRunStatusEnum.Failed && !CheckRunGateRules.IsStale(c, reviewedCommit))) return JudgeCheckGate.HasFailed;
            if (active.Any(c => CheckRunGateRules.IsUnresolved(c, reviewedCommit) || CheckRunGateRules.IsStale(c, reviewedCommit))) return JudgeCheckGate.HasPending;
            return JudgeCheckGate.GreenChecks;
        }

        /// <summary>
        /// Reset a mission for an in-place re-run (used for Judge re-runs: missing verdict, or a
        /// PASS held while independent Checks resolve). Clears the agent-produced state so the
        /// re-dispatch starts fresh on a new dock and captain. When
        /// <paramref name="countRecoveryBudget"/> is false, the mission is re-queued WITHOUT
        /// consuming the autonomous-rescue budget (<see cref="Mission.RecoveryAttempts"/>); the
        /// caller tracks its re-run in its own persisted field instead. Used by the missing-verdict
        /// path so an intermittent provider (a Judge that exits with empty output) never blocks the
        /// rescue that a genuinely failed mission still needs.
        /// </summary>
        /// <summary>
        /// Marker that heads each preserved earlier run in <see cref="Mission.PreservedRunOutput"/>. It
        /// names the run's verdict and the reason the run was re-done, so a reader can tell the runs apart.
        /// </summary>
        internal const string PreservedRunMarker = "[ARMADA:PRIOR-RUN]";

        /// <summary>
        /// Append the output of a run that is about to be re-done to the mission's preserved-run text,
        /// headed by a marker that names the run's verdict and the reason it was re-run. Returns the
        /// existing value unchanged when there is no output to keep.
        /// </summary>
        /// <param name="existing">Already-preserved earlier runs, or null.</param>
        /// <param name="runOutput">The output of the run about to be discarded, or null.</param>
        /// <param name="reasonCode">The reason the run is being re-done.</param>
        /// <returns>The updated preserved-run text.</returns>
        internal static string? AppendPreservedRun(string? existing, string? runOutput, string reasonCode)
        {
            if (String.IsNullOrEmpty(runOutput)) return existing;
            string verdict = DescribeJudgeVerdict(runOutput);
            string header = PreservedRunMarker + " verdict=" + verdict + " rerun_reason=" + reasonCode;
            string block = header + Environment.NewLine + runOutput;
            return String.IsNullOrEmpty(existing) ? block : existing + Environment.NewLine + Environment.NewLine + block;
        }

        private async Task ResetMissionForReRunAsync(Mission mission, string reasonCode, CancellationToken token, bool countRecoveryBudget = true, CompletionWriteState? completionWrites = null)
        {
            await MissionAttemptFactRecorder.RecordAsync(_Database, mission, MissionAttemptFactTypeEnum.Retried, reasonCode, _Logging, token).ConfigureAwait(false);
            if (countRecoveryBudget)
            {
                mission.RecoveryAttempts++;
            }
            mission.Status = MissionStatusEnum.Pending;
            mission.CaptainId = null;
            mission.DockId = null;
            mission.ProcessId = null;
            // Keep the run that is about to be re-done, so a check-hold or in-place re-run does not lose
            // its verdict or the revisions it requested. The mission-output artifact surfaces this before
            // the next run, so an operator can read every run of a mission through the same read path.
            mission.PreservedRunOutput = AppendPreservedRun(mission.PreservedRunOutput, mission.AgentOutput, reasonCode);
            mission.AgentOutput = null;
            mission.DiffSnapshot = null;
            mission.FailureReason = null;
            mission.StartedUtc = null;
            mission.CompletedUtc = null;
            mission.TotalRuntimeMs = null;
            ClearOperatorReviewHold(mission);
            mission.LastUpdateUtc = DateTime.UtcNow;
            if (completionWrites == null) await MissionStatusWrites.WriteAsync(_Database.Missions, mission, _Logging, token).ConfigureAwait(false);
            else await completionWrites.SaveOrAbandonAsync(mission, token).ConfigureAwait(false);
        }

        /// <summary>
        /// A slice or stage created by the Architect fan-out carries the playbooks of the mission it is cloned from.
        /// The voyage's playbook selections are snapshotted per mission at dispatch, and a mission reads only its own
        /// snapshots. Content is copied; where a playbook was materialized is per mission and is resolved again at launch.
        /// </summary>
        private async Task CopyPlaybookSnapshotsAsync(string fromMissionId, string toMissionId, CancellationToken token)
        {
            List<MissionPlaybookSnapshot> snapshots = await _Database.Playbooks.GetMissionSnapshotsAsync(fromMissionId, token).ConfigureAwait(false);
            if (snapshots.Count == 0) return;
            List<MissionPlaybookSnapshot> copies = snapshots.Select(snapshot => new MissionPlaybookSnapshot
            {
                PlaybookId = snapshot.PlaybookId,
                FileName = snapshot.FileName,
                Description = snapshot.Description,
                Content = snapshot.Content,
                DeliveryMode = snapshot.DeliveryMode,
                SourceLastUpdateUtc = snapshot.SourceLastUpdateUtc
            }).ToList();
            await _Database.Playbooks.SetMissionSnapshotsAsync(toMissionId, copies, token).ConfigureAwait(false);
        }

        private async Task CloneDependentChainAsync(
            List<Mission> voyageMissions,
            Mission templateMission,
            Mission newDependency,
            string parsedTitle,
            string parsedDescription,
            CancellationToken token)
        {
            await CloneDependentChainCoreAsync(
                voyageMissions,
                templateMission,
                newDependency,
                parsedTitle,
                parsedDescription,
                new HashSet<string>(StringComparer.Ordinal),
                token).ConfigureAwait(false);
        }

        private async Task CloneDependentChainCoreAsync(
            List<Mission> voyageMissions,
            Mission templateMission,
            Mission newDependency,
            string parsedTitle,
            string parsedDescription,
            HashSet<string> visited,
            CancellationToken token)
        {
            List<Mission> directDependents = voyageMissions
                .Where(m => m.DependsOnMissionId == templateMission.Id)
                .OrderBy(m => m.CreatedUtc)
                .ToList();

            foreach (Mission templateChild in directDependents)
            {
                // A dependent whose persona is the pipeline's first stage (Architect) is the root of
                // another dispatched mission's chain, not a stage of this one. Alias dependencies
                // link a completed chain's terminal stage to the next chain's first stage, and the
                // walk must stop there: following the edge would retitle, clone, or sequence the
                // sibling chains as if they belonged to this plan block.
                if (IsChainBoundaryDependent(templateChild)) continue;
                if (!visited.Add(templateChild.Id)) continue;

                Mission clonedStage = new Mission(
                    parsedTitle + " [" + templateChild.Persona + "]",
                    parsedDescription);
                clonedStage.Id = ArchitectFanOutId(newDependency.Id, templateChild.Id);
                clonedStage.TenantId = templateChild.TenantId;
                clonedStage.UserId = templateChild.UserId;
                clonedStage.VoyageId = templateChild.VoyageId;
                clonedStage.VesselId = templateChild.VesselId;
                clonedStage.Persona = templateChild.Persona;
                clonedStage.DependsOnMissionId = newDependency.Id;
                // Read-only mode propagates with the chain: cloned stages are the same line of
                // work as their template, so an audit template never spawns implementing stages.
                clonedStage.Mode = templateChild.Mode;
                clonedStage.IsEvaluation = templateChild.IsEvaluation;
                // Deliberately NOT inherited. StageOrder identifies a parallel stage group, and every
                // cloned chain is an independent line of work that happens to share the template's
                // shape. Copying it would group the clones together and make each chain's downstream
                // wait on every other chain's stage of the same order -- a fan-out-wide deadlock.
                clonedStage.StageOrder = null;
                clonedStage.BranchName = null;
                clonedStage = await _Database.Missions.CreateAsync(clonedStage, token).ConfigureAwait(false);
                await CopyPlaybookSnapshotsAsync(templateChild.Id, clonedStage.Id, token).ConfigureAwait(false);
                _Logging.Info(_Header + "architect created chained stage " + clonedStage.Id +
                    " (" + clonedStage.Persona + ") depending on " + newDependency.Id);
                await CloneDependentChainCoreAsync(
                    voyageMissions,
                    templateChild,
                    clonedStage,
                    parsedTitle,
                    parsedDescription,
                    visited,
                    token).ConfigureAwait(false);
            }
        }

        private async Task RetitleDependentChainAsync(
            List<Mission> voyageMissions,
            Mission dependency,
            string parsedTitle,
            string parsedDescription,
            CancellationToken token)
        {
            List<Mission> directDependents = voyageMissions
                .Where(m => m.DependsOnMissionId == dependency.Id)
                .OrderBy(m => m.CreatedUtc)
                .ToList();

            foreach (Mission dependent in directDependents)
            {
                if (IsChainBoundaryDependent(dependent)) continue;

                dependent.Title = parsedTitle + " [" + dependent.Persona + "]";
                dependent.Description = parsedDescription;
                dependent.BranchName = null;
                dependent.LastUpdateUtc = DateTime.UtcNow;
                await _Database.Missions.UpdateAsync(dependent, token).ConfigureAwait(false);
                await RetitleDependentChainAsync(voyageMissions, dependent, parsedTitle, parsedDescription, token).ConfigureAwait(false);
            }
        }

        private async Task ApplyArchitectMissionDependenciesAsync(
            Mission architectMission,
            List<ParsedArchitectMission> parsed,
            List<Mission> roots,
            CancellationToken token)
        {
            if (architectMission == null) throw new ArgumentNullException(nameof(architectMission));
            if (String.IsNullOrEmpty(architectMission.VoyageId)) return;
            if (parsed == null || parsed.Count == 0) return;

            List<Mission> voyageMissions = await _Database.Missions.EnumerateByVoyageAsync(architectMission.VoyageId, token).ConfigureAwait(false);
            Dictionary<string, Mission> currentById = voyageMissions.ToDictionary(m => m.Id, StringComparer.Ordinal);
            Dictionary<int, Mission> workerRootsByIndex = new Dictionary<int, Mission>();
            Dictionary<int, Mission> terminalStagesByIndex = new Dictionary<int, Mission>();
            Dictionary<string, Mission> terminalStagesByTitle = new Dictionary<string, Mission>(StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < parsed.Count; i++)
            {
                // The fan-out created plan block i as roots[i]. A chain with a revising stage holds a second
                // Worker with the same title further down, so the root is taken from the fan-out, never from a
                // title match whose winner depends on the provider's row order.
                Mission? workerRoot = null;
                if (roots != null && roots.Count == parsed.Count) currentById.TryGetValue(roots[i].Id, out workerRoot);
                workerRoot ??= FindArchitectSliceRoot(voyageMissions, architectMission.Id, parsed[i].Title + " [Worker]");
                if (workerRoot == null)
                    throw new InvalidDataException("Architect plan root is missing for '" + parsed[i].Title + "'.");

                Mission terminalStage = FindTerminalPipelineStage(voyageMissions, workerRoot);
                workerRootsByIndex[i + 1] = workerRoot;
                terminalStagesByIndex[i + 1] = terminalStage;
                terminalStagesByTitle[parsed[i].Title] = terminalStage;
            }

            for (int i = 0; i < parsed.Count; i++)
            {
                string? dependencyReference = parsed[i].DependsOnReference;
                if (String.IsNullOrWhiteSpace(dependencyReference)) continue;
                if (!workerRootsByIndex.TryGetValue(i + 1, out Mission? workerRoot))
                    throw new InvalidDataException("Architect plan root is missing for '" + parsed[i].Title + "'.");

                Mission? resolvedDependency = ResolveArchitectDependencyTerminalStage(
                    terminalStagesByIndex,
                    terminalStagesByTitle,
                    i + 1,
                    dependencyReference);
                if (resolvedDependency == null || resolvedDependency.Id == workerRoot.Id)
                    throw new InvalidDataException("Architect dependency '" + dependencyReference
                        + "' cannot be resolved safely for '" + parsed[i].Title + "'.");

                workerRoot.DependsOnMissionId = resolvedDependency.Id;
                workerRoot.BranchName = null;
                workerRoot.LastUpdateUtc = DateTime.UtcNow;
                await _Database.Missions.UpdateAsync(workerRoot, token).ConfigureAwait(false);

                _Logging.Info(_Header + "architect sequenced worker mission " + workerRoot.Id +
                    " to depend on terminal stage " + resolvedDependency.Id +
                    " from reference '" + dependencyReference + "'");
            }
        }

        // The slice's first Worker: the one that starts from the Architect, else the earliest of the same title.
        private static Mission? FindArchitectSliceRoot(List<Mission> voyageMissions, string architectId, string workerTitle)
        {
            return voyageMissions
                .Where(m => String.Equals(m.Persona, "Worker", StringComparison.OrdinalIgnoreCase)
                    && String.Equals(m.Title, workerTitle, StringComparison.OrdinalIgnoreCase))
                .OrderBy(m => String.Equals(m.DependsOnMissionId, architectId, StringComparison.Ordinal) ? 0 : 1)
                .ThenBy(m => m.CreatedUtc)
                .FirstOrDefault();
        }

        private static Mission FindTerminalPipelineStage(IEnumerable<Mission> voyageMissions, Mission root)
        {
            if (root == null) throw new ArgumentNullException(nameof(root));

            Mission current = root;
            HashSet<string> visited = new HashSet<string>(StringComparer.Ordinal);

            while (!String.IsNullOrEmpty(current.Id) && visited.Add(current.Id))
            {
                Mission? next = voyageMissions
                    .Where(m => m.DependsOnMissionId == current.Id && !IsChainBoundaryDependent(m))
                    .OrderBy(m => m.CreatedUtc)
                    .FirstOrDefault();
                if (next == null) break;
                current = next;
            }

            return current;
        }

        private static bool IsChainBoundaryDependent(Mission dependent)
        {
            if (dependent == null) return false;
            return String.Equals(dependent.Persona, "Architect", StringComparison.OrdinalIgnoreCase);
        }

        private async Task<bool> HasDependentPipelineStages(string? voyageId, string missionId, CancellationToken token)
        {
            if (String.IsNullOrEmpty(voyageId)) return false;

            List<Mission> voyageMissions = await _Database.Missions.EnumerateByVoyageAsync(voyageId, token).ConfigureAwait(false);
            return voyageMissions.Any(m => m.DependsOnMissionId == missionId);
        }

        /// <summary>
        /// Parse structured mission definitions from an architect's output, its diff snapshot, then its
        /// description, by the shared mission block grammar (<see cref="ArchitectMissionBlocks"/>). The
        /// numbered-line fallback reads a plan written as a list; it runs only when no source carries any
        /// mission marker, because an output that names a block -- even one whose opening line was lost --
        /// is a structured plan, and reading its numbered steps as missions splits one plan into many.
        /// </summary>
        /// <param name="architectMission">Architect mission.</param>
        /// <param name="fallbackReason">Why the numbered-line fallback ran; null when it did not.</param>
        private List<ParsedArchitectMission> ParseArchitectOutput(Mission architectMission, out string? fallbackReason)
        {
            fallbackReason = null;
            List<ParsedArchitectMission> results = new List<ParsedArchitectMission>();
            HashSet<string> seenTitles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            string?[] candidateSources =
            {
                architectMission.AgentOutput,
                architectMission.DiffSnapshot,
                RemoveArchitectFanOutCompletionRecords(architectMission.Description)
            };

            foreach (string? candidateSource in candidateSources.Take(2))
            {
                if (!String.IsNullOrWhiteSpace(candidateSource)
                    && ArchitectVersionedPlanParser.ContainsPlanFence(candidateSource))
                    return ParseVersionedArchitectOutput(candidateSource, Int32.MaxValue, out string? _);
            }

            foreach (string? candidateSource in candidateSources)
            {
                if (String.IsNullOrWhiteSpace(candidateSource)) continue;
                ParseArchitectMissionMarkers(candidateSource, results, seenTitles);
                if (results.Count > 0) return results;
            }

            // Only what the captain produced decides that the plan was structured; the operator's brief
            // may name the marker in prose.
            if (ArchitectMissionBlocks.ContainsAnyMarker(architectMission.AgentOutput)
                || ArchitectMissionBlocks.ContainsAnyMarker(architectMission.DiffSnapshot))
                return results;

            foreach (string? candidateSource in candidateSources)
            {
                if (String.IsNullOrWhiteSpace(candidateSource)) continue;
                ParseArchitectSummaryLines(candidateSource.Replace("\r\n", "\n"), results, seenTitles);
                if (results.Count > 0)
                {
                    fallbackReason = "no_mission_markers: the output carries no [ARMADA:MISSION] block, so its numbered lines were read as missions";
                    return results;
                }
            }

            return results;
        }

        private async Task RecordArchitectPlanFallbackAsync(Mission architect, int missionCount, string reason, CancellationToken token)
        {
            _Logging.Warn(_Header + "architect " + architect.Id + " plan read by the numbered-line fallback (" + missionCount + " missions): " + reason);
            try
            {
                ArmadaEvent evt = new ArmadaEvent("mission.architect_plan_fallback",
                    "Architect " + architect.Id + " plan read by the numbered-line fallback: " + missionCount + " missions. " + reason);
                evt.TenantId = architect.TenantId;
                evt.UserId = architect.UserId;
                evt.EntityType = "mission";
                evt.EntityId = architect.Id;
                evt.MissionId = architect.Id;
                evt.VesselId = architect.VesselId;
                evt.VoyageId = architect.VoyageId;
                evt.Payload = JsonSerializer.Serialize(new { missionCount, reason });
                await _Database.Events.CreateAsync(evt, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                _Logging.Warn(_Header + "could not record architect plan fallback event for " + architect.Id + ": " + ex.Message);
            }
        }

        private void ParseArchitectMissionMarkers(
            string source,
            List<ParsedArchitectMission> results,
            HashSet<string> seenTitles)
        {
            if (String.IsNullOrWhiteSpace(source)) return;

            List<string> blocks = ArchitectMissionBlocks.Split(source).Blocks;
            List<bool> terminated = ReadArchitectBlockTermination(source);
            for (int index = 0; index < blocks.Count; index++)
            {
                string segment = blocks[index];
                // A block with no closing marker runs to the next opening marker or the end of the output, so it
                // can swallow the captain's own closing outcome. That line and everything after it are not plan text.
                if (index >= terminated.Count || !terminated[index]) segment = CutAtArchitectClosingOutcome(segment);
                segment = segment.Trim();
                if (String.IsNullOrEmpty(segment)) continue;

                SplitArchitectMarkerSegment(segment, out string title, out string description);
                TryAddParsedArchitectMission(results, seenTitles, title, description);
            }
        }

        private static readonly System.Text.RegularExpressions.Regex _ArchitectBlockOpen = new System.Text.RegularExpressions.Regex(
            @"(?m)^[ \t]*\[ARMADA:MISSION\]", System.Text.RegularExpressions.RegexOptions.Compiled);

        private static readonly System.Text.RegularExpressions.Regex _ArchitectClosingOutcomeLine = new System.Text.RegularExpressions.Regex(
            @"(?m)^[>*_`\-\s]*\[ARMADA:(?:RESULT|VERDICT)\]", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

        private static readonly System.Text.RegularExpressions.Regex _ArchitectControlLineTitle = new System.Text.RegularExpressions.Regex(
            @"\A[>*_`\-\s]*\[ARMADA:[A-Za-z_-]+\]", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

        // Whether each block of ArchitectMissionBlocks.Split ends at its own closing marker, in block order.
        private static List<bool> ReadArchitectBlockTermination(string source)
        {
            string text = source.Replace("\r\n", "\n");
            System.Text.RegularExpressions.MatchCollection opens = _ArchitectBlockOpen.Matches(text);
            List<bool> terminated = new List<bool>();
            for (int i = 0; i < opens.Count; i++)
            {
                int bodyStart = opens[i].Index + opens[i].Length;
                int limit = i + 1 < opens.Count ? opens[i + 1].Index : text.Length;
                string region = text.Substring(bodyStart, limit - bodyStart);
                terminated.Add(region.Contains(ArchitectMissionBlocks.EndMarker, StringComparison.Ordinal)
                    || region.Contains(ArchitectMissionBlocks.LegacyEndMarker, StringComparison.Ordinal));
            }
            return terminated;
        }

        private static string CutAtArchitectClosingOutcome(string segment)
        {
            System.Text.RegularExpressions.Match outcome = _ArchitectClosingOutcomeLine.Match(segment);
            return outcome.Success ? segment.Substring(0, outcome.Index) : segment;
        }

        private void ParseArchitectSummaryLines(
            string source,
            List<ParsedArchitectMission> results,
            HashSet<string> seenTitles)
        {
            if (String.IsNullOrWhiteSpace(source)) return;

            string[] lines = source.Split('\n');

            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].Trim();
                if (String.IsNullOrEmpty(line)) continue;
                if (IsAgentTelemetryLine(line)) continue;
                if (IsArchitectSummaryPreambleOrFooter(line)) continue;

                if (TryParseArchitectSummaryLine(line, out string? title, out string? description))
                {
                    List<string> descriptionLines = new List<string>();
                    if (!String.IsNullOrWhiteSpace(description))
                    {
                        descriptionLines.Add(description);
                    }

                    int nextIndex = i + 1;
                    while (nextIndex < lines.Length)
                    {
                        string nextLine = lines[nextIndex].Trim();
                        if (String.IsNullOrEmpty(nextLine))
                        {
                            nextIndex++;
                            continue;
                        }

                        if (IsAgentTelemetryLine(nextLine) || IsArchitectSummaryPreambleOrFooter(nextLine))
                        {
                            nextIndex++;
                            continue;
                        }

                        if (TryParseArchitectSummaryLine(nextLine, out _, out _))
                        {
                            break;
                        }

                        descriptionLines.Add(nextLine);
                        nextIndex++;
                    }

                    TryAddParsedArchitectMission(results, seenTitles, title, String.Join("\n", descriptionLines));
                    i = nextIndex - 1;
                }
            }
        }

        private void TryAddParsedArchitectMission(
            List<ParsedArchitectMission> results,
            HashSet<string> seenTitles,
            string? title,
            string? description)
        {
            if (String.IsNullOrWhiteSpace(title)) return;

            string normalizedTitle = title.Trim();
            string normalizedDescription = NormalizeArchitectDescription(description);
            (normalizedDescription, string? yamlDependency) = ExtractArchitectFrontMatter(normalizedDescription);
            (normalizedDescription, string? proseDependency) = ExtractArchitectDependencyReference(normalizedDescription);
            string? dependencyReference = yamlDependency ?? proseDependency;
            if (String.IsNullOrWhiteSpace(normalizedDescription))
            {
                // Title-only architect blocks are still actionable; preserve the title as
                // the downstream mission description so worker/test/judge prompts are not empty.
                normalizedDescription = normalizedTitle;
            }

            if (IsArchitectPlaceholderTitle(normalizedTitle))
                return;

            if (IsArchitectPlaceholderDescription(normalizedDescription))
                return;

            if (seenTitles.Add(normalizedTitle))
            {
                ParsedArchitectMission parsed = new ParsedArchitectMission();
                parsed.Title = normalizedTitle;
                parsed.Description = ArchitectDerivedBriefPreamble + "\n\n" + normalizedDescription;
                parsed.DependsOnReference = dependencyReference;
                results.Add(parsed);
            }
        }

        /// <summary>
        /// The one rule every Architect-derived brief carries, in front of the block's own text.
        /// Block ids (M1, M2, ...) exist so the plan can declare ordering; they mean nothing to a
        /// reader of the repository, and a Judge fails a stage that writes one into committed
        /// content. Without this line the Worker's only name for its work was the block id, and
        /// it copied it into the commit message.
        /// </summary>
        internal const string ArchitectDerivedBriefPreamble =
            "PLAN-BLOCK LABELS ARE DISPATCH ARTIFACTS. The block ids in this plan (M1, M2, ...) exist" +
            " only to order the plan. Never write one into a commit message, source comment, test name," +
            " log string, or document; name the behaviour instead. Do not rewrite, amend or squash an" +
            " earlier stage's commit to remove one -- later stages verify ancestry of that commit.";

        /// <summary>
        /// Splits one <c>[ARMADA:MISSION]</c> segment into its title and description. A segment
        /// that opens with YAML front-matter (<c>id:</c>, <c>title:</c>, <c>preferredModel:</c>, ...)
        /// takes its title from the <c>title:</c> line and leaves the remaining front-matter in
        /// the description for <see cref="ExtractArchitectFrontMatter"/> to consume. A segment
        /// without a <c>title:</c> line keeps the first line as the title, as before. Without the
        /// front-matter case, the first line <c>id: M1</c> became the mission title and the real
        /// title was discarded with the front-matter.
        /// </summary>
        /// <param name="segment">The segment text after the opening marker.</param>
        /// <param name="title">The block title.</param>
        /// <param name="description">The remaining block text.</param>
        internal static void SplitArchitectMarkerSegment(string segment, out string title, out string description)
        {
            string trimmed = (segment ?? "").Trim();
            string[] lines = trimmed.Split('\n');

            int titleLine = -1;
            string? frontMatterTitle = null;
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].Trim();
                if (line.Length == 0) break;
                int colon = line.IndexOf(':');
                if (colon <= 0) break;
                string key = line.Substring(0, colon);
                bool keyShape = true;
                foreach (char ch in key)
                {
                    if (!Char.IsLetterOrDigit(ch) && ch != '_') { keyShape = false; break; }
                }
                if (!keyShape) break;

                if (String.Equals(key, "title", StringComparison.OrdinalIgnoreCase))
                {
                    frontMatterTitle = line.Substring(colon + 1).Trim();
                    titleLine = i;
                }

                // The description key opens the body; nothing after it is front-matter.
                if (String.Equals(key, "description", StringComparison.OrdinalIgnoreCase)) break;
            }

            if (!String.IsNullOrWhiteSpace(frontMatterTitle))
            {
                List<string> rest = new List<string>();
                for (int i = 0; i < lines.Length; i++)
                {
                    if (i == titleLine) continue;
                    rest.Add(lines[i]);
                }
                title = frontMatterTitle!;
                description = String.Join("\n", rest).Trim();
                return;
            }

            int newlineIndex = trimmed.IndexOf('\n');
            if (newlineIndex >= 0)
            {
                title = trimmed.Substring(0, newlineIndex).Trim();
                description = trimmed.Substring(newlineIndex + 1).Trim();
            }
            else
            {
                title = trimmed;
                description = "";
            }
        }

        private static string NormalizeArchitectDescription(string? description)
        {
            if (String.IsNullOrWhiteSpace(description)) return "";

            List<string> descriptionLines = description
                .Split('\n')
                .Select(l => l.Trim('\r'))
                .ToList();

            while (descriptionLines.Count > 0)
            {
                string firstLine = descriptionLines[0].Trim();
                if (IsAgentTelemetryLine(firstLine))
                {
                    descriptionLines.RemoveAt(0);
                    continue;
                }

                break;
            }

            while (descriptionLines.Count > 0)
            {
                string lastLine = descriptionLines[descriptionLines.Count - 1].Trim();
                if (IsAgentTelemetryLine(lastLine))
                {
                    descriptionLines.RemoveAt(descriptionLines.Count - 1);
                    continue;
                }

                break;
            }

            return String.Join("\n", descriptionLines).Trim();
        }

        private static (string Description, string? DependsOnReference) ExtractArchitectDependencyReference(string description)
        {
            if (String.IsNullOrWhiteSpace(description)) return ("", null);

            List<string> keptLines = new List<string>();
            string? dependencyReference = null;

            foreach (string rawLine in description.Replace("\r\n", "\n").Split('\n'))
            {
                string trimmed = rawLine.Trim();
                if (TryExtractArchitectDependency(trimmed, out string? dependencyCandidate, out string? remainingDescription))
                {
                    if (String.IsNullOrWhiteSpace(dependencyReference))
                    {
                        dependencyReference = NormalizeArchitectDependencyReference(dependencyCandidate ?? String.Empty);
                    }

                    if (!String.IsNullOrWhiteSpace(remainingDescription))
                    {
                        keptLines.Add(remainingDescription);
                    }

                    continue;
                }

                keptLines.Add(rawLine.TrimEnd('\r'));
            }

            return (String.Join("\n", keptLines).Trim(), String.IsNullOrWhiteSpace(dependencyReference) ? null : dependencyReference);
        }

        /// <summary>
        /// Consumes the YAML-style front-matter that Architect blocks open with (`title:`, `preferredModel:`,
        /// `dependsOnMissionId:`, `description: |`) and returns the description body with the front-matter
        /// stripped and the block indent removed. A one-line `description: &lt;text&gt;` value is body, so it
        /// leads the returned description. Only known keys at the very top are treated as front-matter,
        /// so a body that happens to start with a `word: value` prose line is left untouched. The declared
        /// `dependsOnMissionId:` dependency is returned so the block's ordering intent reaches the dispatcher.
        /// </summary>
        /// <param name="description">Architect block description, including any front-matter.</param>
        /// <returns>The description body and the declared dependency reference, if any.</returns>
        internal static (string Description, string? DependsOnReference) ExtractArchitectFrontMatter(string? description)
        {
            if (String.IsNullOrWhiteSpace(description)) return ("", null);

            string[] lines = description.Replace("\r\n", "\n").Split('\n');
            string? dependencyReference = null;
            List<string> inlineDescription = new List<string>();
            int index = 0;

            while (index < lines.Length)
            {
                string line = lines[index].TrimEnd('\r');
                if (!TryParseArchitectFrontMatterKey(line, out string key, out string value, out bool bodyFollows))
                {
                    break;
                }

                if (String.Equals(key, "dependsOnMissionId", StringComparison.OrdinalIgnoreCase) &&
                    String.IsNullOrWhiteSpace(dependencyReference))
                {
                    dependencyReference = NormalizeArchitectDependencyReference(value);
                }

                // `description: <text>` carries the brief on the key line itself; it is body, not metadata.
                if (!bodyFollows && String.Equals(key, "description", StringComparison.OrdinalIgnoreCase))
                {
                    inlineDescription.Add(value);
                }

                index++;
                if (!bodyFollows) continue;

                // `description: |` -- the remainder is the body with the YAML block indent removed.
                List<string> bodyLines = new List<string>(inlineDescription);
                while (index < lines.Length)
                {
                    bodyLines.Add(StripArchitectBlockIndent(lines[index]));
                    index++;
                }

                return (String.Join("\n", bodyLines).Trim(), String.IsNullOrWhiteSpace(dependencyReference) ? null : dependencyReference);
            }

            if (index == 0) return (description.Trim(), null);

            // Known front-matter keys were consumed but no `description:` body marker was found; the body is
            // any one-line description followed by whatever follows the front-matter.
            List<string> remainder = new List<string>(inlineDescription);
            for (; index < lines.Length; index++) remainder.Add(lines[index].TrimEnd('\r'));
            return (String.Join("\n", remainder).Trim(), String.IsNullOrWhiteSpace(dependencyReference) ? null : dependencyReference);
        }

        private static bool TryParseArchitectFrontMatterKey(string line, out string key, out string value, out bool bodyFollows)
        {
            key = "";
            value = "";
            bodyFollows = false;

            if (String.IsNullOrWhiteSpace(line)) return false;

            int colonIndex = line.IndexOf(':');
            if (colonIndex <= 0) return false;

            string candidate = line.Substring(0, colonIndex).Trim();
            if (!IsArchitectFrontMatterKey(candidate)) return false;

            key = candidate;
            value = line.Substring(colonIndex + 1).Trim();

            // `description: |` opens the indented YAML body.
            if (String.Equals(key, "description", StringComparison.OrdinalIgnoreCase) &&
                (String.IsNullOrWhiteSpace(value) || String.Equals(value.TrimEnd(' ', '-', '|'), "", StringComparison.Ordinal)))
            {
                bodyFollows = true;
            }

            return true;
        }

        private static bool IsArchitectFrontMatterKey(string key)
        {
            if (String.IsNullOrWhiteSpace(key)) return false;

            return String.Equals(key, "id", StringComparison.OrdinalIgnoreCase) ||
                String.Equals(key, "title", StringComparison.OrdinalIgnoreCase) ||
                String.Equals(key, "preferredModel", StringComparison.OrdinalIgnoreCase) ||
                String.Equals(key, "dependsOnMissionId", StringComparison.OrdinalIgnoreCase) ||
                String.Equals(key, "description", StringComparison.OrdinalIgnoreCase);
        }

        private static string StripArchitectBlockIndent(string line)
        {
            // The YAML body is indented two spaces relative to its keys; strip that common indent.
            if (line.StartsWith("  ", StringComparison.Ordinal))
            {
                return line.Substring(2).TrimEnd('\r');
            }

            return line.TrimEnd('\r');
        }


        private static bool TryExtractArchitectDependency(string line, out string? dependencyReference, out string? remainingDescription)
        {
            dependencyReference = null;
            remainingDescription = null;

            if (String.IsNullOrWhiteSpace(line)) return false;

            string trimmed = line.Trim();
            if (!trimmed.StartsWith("depends on", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            string remainder = trimmed.Substring("depends on".Length).TrimStart();
            if (remainder.StartsWith(":", StringComparison.Ordinal))
            {
                remainder = remainder.Substring(1).TrimStart();
            }

            if (String.IsNullOrWhiteSpace(remainder)) return false;

            int sentenceBoundary = remainder.IndexOf(". ", StringComparison.Ordinal);
            if (sentenceBoundary >= 0)
            {
                dependencyReference = remainder.Substring(0, sentenceBoundary).Trim().TrimEnd('.');
                remainingDescription = remainder.Substring(sentenceBoundary + 2).Trim();
            }
            else
            {
                dependencyReference = remainder.Trim().TrimEnd('.');
                remainingDescription = "";
            }

            return !String.IsNullOrWhiteSpace(dependencyReference);
        }

        private static string NormalizeArchitectDependencyReference(string dependencyReference)
        {
            if (String.IsNullOrWhiteSpace(dependencyReference)) return "";

            string normalized = dependencyReference.Trim().Trim('"', '\'', '`');
            int commentIndex = normalized.IndexOf(" (", StringComparison.Ordinal);
            if (commentIndex > 0)
            {
                normalized = normalized.Substring(0, commentIndex).Trim();
            }

            return normalized.Trim().TrimEnd('.', ';', ',');
        }

        internal static Mission? ResolveArchitectDependencyTerminalStage(
            IReadOnlyDictionary<int, Mission> terminalStagesByIndex,
            IReadOnlyDictionary<string, Mission> terminalStagesByTitle,
            int currentMissionIndex,
            string dependencyReference)
        {
            string normalizedReference = NormalizeArchitectDependencyReference(dependencyReference);
            if (String.IsNullOrWhiteSpace(normalizedReference)) return null;

            if (TryReadArchitectDependencyIndex(normalizedReference, out int dependencyIndex))
            {
                return dependencyIndex > 0 && dependencyIndex < currentMissionIndex
                    && terminalStagesByIndex.TryGetValue(dependencyIndex, out Mission? terminalStage)
                    ? terminalStage : null;
            }

            if (terminalStagesByTitle.TryGetValue(normalizedReference, out Mission? byTitle)
                && terminalStagesByIndex.Any(entry => entry.Key < currentMissionIndex
                    && String.Equals(entry.Value.Id, byTitle.Id, StringComparison.Ordinal)))
            {
                return byTitle;
            }

            return null;
        }

        private static bool TryReadArchitectDependencyIndex(string reference, out int index)
        {
            string numeric = System.Text.RegularExpressions.Regex.IsMatch(reference, @"^[Mm]\d+$")
                ? reference.Substring(1) : reference;
            System.Text.RegularExpressions.Match match = System.Text.RegularExpressions.Regex.Match(
                numeric, @"^(?:mission\s+)?(?<index>\d+)$",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            index = 0;
            if (!match.Success) return false;
            Int32.TryParse(match.Groups["index"].Value, out index);
            return true;
        }

        private static bool TryParseArchitectSummaryLine(string line, out string? title, out string? description)
        {
            title = null;
            description = null;

            if (String.IsNullOrWhiteSpace(line)) return false;

            string trimmedLine = line.Trim();
            System.Text.RegularExpressions.Match missionHeadingMatch =
                System.Text.RegularExpressions.Regex.Match(
                    trimmedLine,
                    @"^(?:\*\*)?Mission\s+\d+\s*:\s*(?<title>.+?)(?:\*\*)?(?<tail>.*)$",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (missionHeadingMatch.Success)
            {
                title = TrimArchitectSummaryMetadata(missionHeadingMatch.Groups["title"].Value.Trim());
                description = ParseArchitectSummaryTail(missionHeadingMatch.Groups["tail"].Value);
                return !String.IsNullOrEmpty(title);
            }

            System.Text.RegularExpressions.Match numberedMatch =
                System.Text.RegularExpressions.Regex.Match(trimmedLine, @"^\d+\.\s+(?<rest>.+)$");
            if (!numberedMatch.Success) return false;

            string rest = numberedMatch.Groups["rest"].Value.Trim();
            if (String.IsNullOrEmpty(rest)) return false;

            if (rest.StartsWith("**", StringComparison.Ordinal))
            {
                System.Text.RegularExpressions.Match boldTitleMatch =
                    System.Text.RegularExpressions.Regex.Match(rest, @"^\*\*(?<title>.+?)\*\*(?<tail>.*)$");
                if (!boldTitleMatch.Success) return false;

                title = boldTitleMatch.Groups["title"].Value.Trim();
                description = ParseArchitectSummaryTail(boldTitleMatch.Groups["tail"].Value);
                return !String.IsNullOrEmpty(title);
            }

            if (TrySplitArchitectSummaryTitleAndDescription(rest, out string? parsedTitle, out string? parsedDescription))
            {
                title = parsedTitle;
                description = parsedDescription;
                return !String.IsNullOrEmpty(title);
            }

            title = rest;
            description = "";
            return true;
        }

        private static bool TrySplitArchitectSummaryTitleAndDescription(
            string summary,
            out string? title,
            out string? description)
        {
            title = null;
            description = null;

            if (String.IsNullOrWhiteSpace(summary)) return false;

            string[] separators = { " -- ", ": " };
            foreach (string separator in separators)
            {
                int separatorIndex = summary.IndexOf(separator, StringComparison.Ordinal);
                if (separatorIndex < 0) continue;

                string titlePart = summary.Substring(0, separatorIndex).Trim();
                string descriptionPart = summary.Substring(separatorIndex + separator.Length).Trim();
                if (String.IsNullOrEmpty(titlePart) || String.IsNullOrEmpty(descriptionPart)) continue;

                title = TrimArchitectSummaryMetadata(titlePart);
                description = descriptionPart;
                return !String.IsNullOrEmpty(title);
            }

            title = TrimArchitectSummaryMetadata(summary.Trim());
            description = "";
            return !String.IsNullOrEmpty(title);
        }

        private static string ParseArchitectSummaryTail(string tail)
        {
            if (String.IsNullOrWhiteSpace(tail)) return "";

            string remaining = tail.Trim();
            while (remaining.StartsWith("(", StringComparison.Ordinal))
            {
                int closingIndex = remaining.IndexOf(')');
                if (closingIndex < 0) break;
                remaining = remaining.Substring(closingIndex + 1).TrimStart();
            }

            if (remaining.StartsWith("--", StringComparison.Ordinal))
            {
                remaining = remaining.Substring(2).TrimStart();
            }
            else if (remaining.StartsWith(":", StringComparison.Ordinal))
            {
                remaining = remaining.Substring(1).TrimStart();
            }

            return remaining.Trim();
        }

        private static string TrimArchitectSummaryMetadata(string title)
        {
            if (String.IsNullOrWhiteSpace(title)) return "";

            string trimmed = title.Trim();
            while (trimmed.EndsWith(")", StringComparison.Ordinal))
            {
                int openIndex = trimmed.LastIndexOf(" (", StringComparison.Ordinal);
                if (openIndex < 0) break;
                trimmed = trimmed.Substring(0, openIndex).TrimEnd();
            }

            return trimmed.Trim();
        }

        private static bool IsArchitectSummaryPreambleOrFooter(string line)
        {
            if (String.IsNullOrWhiteSpace(line)) return true;

            string normalized = line.Trim().Trim('*', '_', '`').ToLowerInvariant();
            return normalized.StartsWith("vessel context updated", StringComparison.Ordinal) ||
                normalized.StartsWith("the architect mission is complete", StringComparison.Ordinal) ||
                normalized.StartsWith("here's a summary of", StringComparison.Ordinal) ||
                normalized.StartsWith("here is a summary of", StringComparison.Ordinal) ||
                normalized.StartsWith("missions ", StringComparison.Ordinal);
        }

        private static bool IsAgentTelemetryLine(string? line)
        {
            if (String.IsNullOrWhiteSpace(line)) return true;

            string trimmed = line.Trim();
            if (ProgressParser.TryParse(trimmed) != null) return true;

            return trimmed.Equals("tokens used", StringComparison.OrdinalIgnoreCase) ||
                System.Text.RegularExpressions.Regex.IsMatch(trimmed, @"^[\d,]+$");
        }

        private static bool IsArchitectPlaceholderTitle(string? title)
        {
            if (String.IsNullOrWhiteSpace(title)) return true;

            string trimmed = title.Trim();
            if (trimmed.Equals("...", StringComparison.Ordinal)) return true;
            // A control line such as [ARMADA:RESULT] COMPLETE is the captain's protocol, never a task title.
            if (_ArchitectControlLineTitle.IsMatch(trimmed)) return true;
            if (trimmed.StartsWith("title:", StringComparison.OrdinalIgnoreCase)) return true;
            if (trimmed.StartsWith("goal:", StringComparison.OrdinalIgnoreCase)) return true;
            if (trimmed.StartsWith("inputs:", StringComparison.OrdinalIgnoreCase)) return true;
            if (trimmed.StartsWith("deliverables:", StringComparison.OrdinalIgnoreCase)) return true;
            if (trimmed.StartsWith("dependencies:", StringComparison.OrdinalIgnoreCase)) return true;
            if (trimmed.StartsWith("risks:", StringComparison.OrdinalIgnoreCase)) return true;
            if (trimmed.StartsWith("done_when:", StringComparison.OrdinalIgnoreCase)) return true;
            if (trimmed.StartsWith("status:", StringComparison.OrdinalIgnoreCase)) return true;
            if (trimmed.StartsWith("reason:", StringComparison.OrdinalIgnoreCase)) return true;

            return false;
        }

        private static bool IsArchitectPlaceholderDescription(string? description)
        {
            if (String.IsNullOrWhiteSpace(description)) return false;

            string[] lines = description
                .Replace("\r\n", "\n")
                .Split('\n')
                .Select(l => l.Trim())
                .Where(l => !String.IsNullOrEmpty(l))
                .ToArray();

            if (lines.Length == 0) return false;

            string[] placeholderPrefixes =
            {
                "goal:",
                "inputs:",
                "deliverables:",
                "dependencies:",
                "risks:",
                "done_when:"
            };

            return lines.All(line =>
                placeholderPrefixes.Any(prefix => line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) &&
                line.Contains("...", StringComparison.Ordinal));
        }

        private async Task<bool> TryFailMissionForScopeViolationAsync(Mission mission, Dock dock, CancellationToken token, CompletionWriteState? completionWrites = null)
        {
            if (_Git == null ||
                String.IsNullOrEmpty(mission.Description) ||
                String.IsNullOrEmpty(dock.Id) ||
                String.IsNullOrEmpty(dock.WorktreePath))
            {
                return false;
            }

            HashSet<string> allowedFiles = MissionScopedFiles.Parse(mission.Description);
            if (allowedFiles.Count < 1)
            {
                return false;
            }

            string? startCommit = dock.HostCheckout?.BaseCommit ?? TryReadDockStartCommit(dock.Id);
            if (String.IsNullOrEmpty(startCommit))
            {
                _Logging.Warn(_Header + "scope validation skipped for mission " + mission.Id +
                    " because dock start commit metadata is missing for " + dock.Id);
                return false;
            }

            IReadOnlyList<string> changedFiles;
            try
            {
                changedFiles = await _Git.GetChangedFilesSinceAsync(dock.WorktreePath, startCommit, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (dock.HostCheckout == null)
            {
                _Logging.Warn(_Header + "scope validation failed for mission " + mission.Id +
                    " while reading changed files: " + ex.Message);
                return false;
            }

            List<string> outOfScopeFiles = new List<string>();
            foreach (string changedFile in changedFiles)
            {
                string normalizedPath = MissionScopedFiles.NormalizePath(changedFile);
                if (normalizedPath.Length == 0 || _IgnoredMissionArtifactFiles.Contains(normalizedPath))
                {
                    continue;
                }

                if (!allowedFiles.Contains(normalizedPath))
                {
                    outOfScopeFiles.Add(normalizedPath);
                }
            }

            if (outOfScopeFiles.Count < 1)
            {
                return false;
            }

            mission.Status = MissionStatusEnum.Failed;
            mission.CompletedUtc = DateTime.UtcNow;
            mission.LastUpdateUtc = DateTime.UtcNow;
            mission.FailureReason = "Mission modified files outside its scoped file list: " + String.Join(", ", outOfScopeFiles);
            if (completionWrites == null) await MissionStatusWrites.WriteAsync(_Database.Missions, mission, _Logging, token).ConfigureAwait(false);
            else await completionWrites.SaveOrAbandonAsync(mission, token).ConfigureAwait(false);
            _Logging.Warn(_Header + "mission " + mission.Id + " failed scope validation: " + mission.FailureReason);
            return true;
        }

        private string? TryReadDockStartCommit(string dockId)
        {
            return MissionStageStartCommitResolver.ReadDockStartRecord(_Settings.LogDirectory, dockId, _Logging);
        }

        /// <summary>
        /// Record, keyed by mission id, the commit the stage's dock sat at when the stage was assigned. The dock's
        /// own evidence is cleared when the dock is reclaimed, so without this record an ended stage cannot name its
        /// start. A dock that names no full commit records nothing, and the stage then answers that its start is
        /// not recorded rather than a guessed commit.
        /// </summary>
        /// <summary>
        /// Captain of the mission's newest attempt, or null when the mission has no attempt on record.
        /// </summary>
        private async Task<string?> ReadPreviousAttemptCaptainIdAsync(Mission mission, CancellationToken token)
        {
            try
            {
                ProductionFactPage<MissionAttemptProvenance> attempts =
                    await _Database.MissionAttempts.EnumerateByMissionAsync(mission.TenantId, mission.Id, 5, token).ConfigureAwait(false);
                MissionAttemptProvenance? newest = attempts.Items.OrderByDescending(a => a.StartedUtc).FirstOrDefault();
                return String.IsNullOrWhiteSpace(newest?.CaptainId) ? null : newest!.CaptainId;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not read the previous attempt of mission " + mission.Id + ": " + ex.Message);
                return null;
            }
        }

        /// <summary>
        /// The reason code of the retry or restart that last returned the mission to Pending, read from its newest
        /// attempt fact. A Judge format re-run whose fact carries no reason code is named by the re-run event recorded
        /// with it. Null when the newest fact is not a retry or restart, or when the facts cannot be read.
        /// </summary>
        private async Task<string?> ReadReassignmentCauseAsync(Mission mission, CancellationToken token)
        {
            try
            {
                ProductionFactPage<MissionAttemptFact> facts = await _Database.MissionAttemptFacts
                    .EnumerateByMissionAsync(mission.TenantId ?? Constants.DefaultTenantId, mission.Id, 1000, token).ConfigureAwait(false);
                MissionAttemptFact? newest = facts.Items
                    .OrderByDescending(item => item.CreatedUtc)
                    .ThenByDescending(item => item.Id, StringComparer.Ordinal)
                    .FirstOrDefault();
                if (newest == null) return null;
                if (newest.FactType != MissionAttemptFactTypeEnum.Retried && newest.FactType != MissionAttemptFactTypeEnum.Restarted) return null;
                if (!String.IsNullOrWhiteSpace(newest.ReasonCode)) return newest.ReasonCode;

                // The re-run event is written right after its retry fact, so only an event at or after that fact names it.
                List<ArmadaEvent> events = await _Database.Events.EnumerateByMissionAsync(mission.Id, 50, token).ConfigureAwait(false);
                ArmadaEvent? rerun = events
                    .Where(item => String.Equals(item.EventType, JudgeReRunRequestedEventType, StringComparison.Ordinal)
                        && item.CreatedUtc >= newest.CreatedUtc && !String.IsNullOrWhiteSpace(item.Payload))
                    .OrderByDescending(item => item.CreatedUtc)
                    .FirstOrDefault();
                if (rerun == null) return null;
                JudgeReRunRequestedPayload? payload = JsonSerializer.Deserialize<JudgeReRunRequestedPayload>(rerun.Payload!);
                return String.IsNullOrWhiteSpace(payload?.ReasonCode) ? null : payload!.ReasonCode;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not read the reassignment cause of mission " + mission.Id + ": " + ex.Message);
                return null;
            }
        }

        /// <summary>
        /// Record that a Judge verdict was refused by a mechanical format check and the Judge re-runs in place:
        /// the refused verdict, the refused captain, the check's reason, and that the re-run does not use the
        /// recovery budget. The event never fails the re-run.
        /// </summary>
        private async Task RecordJudgeReRunRequestedAsync(Mission mission, JudgeVerdict refusedVerdict, string reasonCode, string? refusedCaptainId, string? refusalReason, CancellationToken token)
        {
            try
            {
                string verdictLabel = FormatJudgeVerdictLabel(refusedVerdict);
                string reason = String.IsNullOrWhiteSpace(refusalReason) ? "no reason text recorded" : refusalReason!.Trim();
                ArmadaEvent evt = new ArmadaEvent(JudgeReRunRequestedEventType,
                    verdictLabel + " on mission " + mission.Id + (String.IsNullOrEmpty(refusedCaptainId) ? String.Empty : " from captain " + refusedCaptainId)
                    + " was refused by the " + reasonCode + " check (" + reason + "); the Judge re-runs once and the re-run does not use the recovery budget.");
                evt.TenantId = mission.TenantId;
                evt.UserId = mission.UserId;
                evt.EntityType = "mission";
                evt.EntityId = mission.Id;
                evt.MissionId = mission.Id;
                evt.VesselId = mission.VesselId;
                evt.VoyageId = mission.VoyageId;
                evt.CaptainId = refusedCaptainId;
                evt.Payload = JsonSerializer.Serialize(new
                {
                    ReasonCode = reasonCode,
                    RefusedVerdict = verdictLabel,
                    RefusalReason = reason,
                    RefusedCaptainId = refusedCaptainId,
                    UsesRecoveryBudget = false
                });
                await _Database.Events.CreateAsync(evt, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not record the Judge re-run event of mission " + mission.Id + " (" + reasonCode + "): " + ex.Message);
            }
        }

        private static string FormatJudgeVerdictLabel(JudgeVerdict verdict)
        {
            switch (verdict)
            {
                case JudgeVerdict.Pass:
                    return "Judge PASS";
                case JudgeVerdict.NeedsRevision:
                    return "Judge NEEDS_REVISION";
                case JudgeVerdict.Fail:
                    return "Judge FAIL";
                default:
                    return "Judge review";
            }
        }

        /// <summary>
        /// After a mission launches on a captain: move the unread mail addressed to the mission to that captain,
        /// and record a <c>mission.reassigned</c> event when the mission moved away from a different captain. The event
        /// names the retry or restart reason that returned the mission to Pending, or <c>unknown</c> when none was recorded.
        /// Neither step fails the assignment.
        /// </summary>
        private async Task FollowMissionToCaptainAsync(Mission mission, Captain captain, string? previousCaptainId, string? reassignmentCause, CancellationToken token)
        {
            try
            {
                int moved = await MissionMailRouting.ReaddressAsync(_Database, mission.Id, captain.Id, token).ConfigureAwait(false);
                if (moved > 0)
                    _Logging.Info(_Header + "moved " + moved + " unread mail signal(s) of mission " + mission.Id + " to captain " + captain.Id);

                if (String.IsNullOrEmpty(previousCaptainId) || String.Equals(previousCaptainId, captain.Id, StringComparison.Ordinal)) return;

                string cause = String.IsNullOrWhiteSpace(reassignmentCause) ? "unknown" : reassignmentCause!;
                string message = "Mission " + mission.Id + " moved from captain " + previousCaptainId + " to captain " + captain.Id
                    + " (cause: " + cause + "). Mail sent to the mission follows it; mail sent to the previous captain does not.";
                ArmadaEvent evt = new ArmadaEvent("mission.reassigned", message);
                evt.TenantId = mission.TenantId;
                evt.UserId = mission.UserId;
                evt.EntityType = "mission";
                evt.EntityId = mission.Id;
                evt.MissionId = mission.Id;
                evt.VesselId = mission.VesselId;
                evt.VoyageId = mission.VoyageId;
                evt.CaptainId = captain.Id;
                evt.Payload = JsonSerializer.Serialize(new
                {
                    FromCaptainId = previousCaptainId,
                    ToCaptainId = captain.Id,
                    Cause = cause,
                    CauseKnown = !String.IsNullOrWhiteSpace(reassignmentCause)
                });
                await _Database.Events.CreateAsync(evt, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not follow mission " + mission.Id + " to captain " + captain.Id + ": " + ex.Message);
            }
        }

        /// <summary>
        /// Applies the uncommitted work a mission's previous checkout held to its new checkout, when a git service
        /// that can apply it is configured. An applied or skipped restore is recorded as an event.
        /// Neither outcome fails the assignment.
        /// </summary>
        private async Task<bool> ResumeSavedDockWorkAsync(Mission mission, Dock dock, Captain captain, CancellationToken token)
        {
            if (_Git is not IDockWorkSnapshotApplier applier || String.IsNullOrWhiteSpace(dock.WorktreePath)) return false;
            bool applied = false;

            try
            {
                DockWorkRestore restore = await applier.ApplyDockWorkAsync(dock.WorktreePath!, mission.Id, token).ConfigureAwait(false);
                if (restore.Status == DockWorkRestoreStatusEnum.NothingSaved) return false;

                applied = restore.Status == DockWorkRestoreStatusEnum.Applied;
                // A saved ref already applied or reported for this mission is not reported again: the work it
                // holds was restored or announced once, and a later assignment finds the same ref.
                if (!applied && await HasWorkSnapshotEventAsync(mission.Id, restore.RefName, token).ConfigureAwait(false))
                {
                    _Logging.Info(_Header + "saved work " + restore.RefName + " of mission " + mission.Id + " was already applied or reported; not reported again");
                    return false;
                }
                string message = applied
                    ? "Uncommitted work of mission " + mission.Id + " was applied to the new checkout from " + restore.RefName + "."
                    : "Uncommitted work of mission " + mission.Id + " saved in " + restore.RefName + " was not applied to the new checkout: " + restore.Message + ".";
                _Logging.Info(_Header + message);

                ArmadaEvent evt = applied
                    ? new ArmadaEvent("mission.work_snapshot_applied", message)
                    : new ArmadaEvent("mission.work_snapshot_skipped", message);
                evt.TenantId = mission.TenantId;
                evt.UserId = mission.UserId;
                evt.EntityType = "mission";
                evt.EntityId = mission.Id;
                evt.MissionId = mission.Id;
                evt.VesselId = mission.VesselId;
                evt.VoyageId = mission.VoyageId;
                evt.CaptainId = captain.Id;
                evt.Payload = JsonSerializer.Serialize(new
                {
                    DockId = dock.Id,
                    WorktreePath = dock.WorktreePath,
                    RefName = restore.RefName,
                    Reason = applied ? null : restore.Message
                });
                await _Database.Events.CreateAsync(evt, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not resume the saved dock work of mission " + mission.Id + ": " + ex.Message);
            }
            return applied;
        }

        private async Task<bool> HasWorkSnapshotEventAsync(string missionId, string? refName, CancellationToken token)
        {
            if (String.IsNullOrWhiteSpace(refName)) return false;
            List<ArmadaEvent> events = await _Database.Events.EnumerateByMissionAsync(missionId, 500, token).ConfigureAwait(false);
            foreach (ArmadaEvent evt in events)
            {
                if (evt.EventType != "mission.work_snapshot_applied" && evt.EventType != "mission.work_snapshot_skipped") continue;
                if (String.IsNullOrWhiteSpace(evt.Payload)) continue;
                try
                {
                    using (JsonDocument payload = JsonDocument.Parse(evt.Payload))
                    {
                        if (payload.RootElement.ValueKind == JsonValueKind.Object
                            && payload.RootElement.TryGetProperty("RefName", out JsonElement recorded)
                            && recorded.ValueKind == JsonValueKind.String
                            && String.Equals(recorded.GetString(), refName, StringComparison.Ordinal))
                            return true;
                    }
                }
                catch (JsonException)
                {
                    _Logging.Warn(_Header + "unreadable payload on event " + evt.Id + " of mission " + missionId + "; it is not counted as an earlier report");
                }
            }
            return false;
        }

        private async Task RecordStageStartAsync(Mission mission, Dock dock, CancellationToken token)
        {
            DockGitAnchorSnapshot? snapshot = dock.GitAnchorsSnapshot;
            string? commit = snapshot != null && String.Equals(snapshot.MissionId, mission.Id, StringComparison.Ordinal)
                ? snapshot.ProvisionedCommit
                : dock.HostCheckout?.BaseCommit ?? TryReadDockStartCommit(dock.Id);
            if (!MissionStageStartCommitResolver.IsFullCommitId(commit))
            {
                _Logging.Warn(_Header + "mission " + mission.Id + " dock " + dock.Id + " names no full start commit; the stage start is not recorded");
                return;
            }

            try
            {
                try { await RecordOriginalStageBaseAsync(mission, commit!.Trim(), token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception ex)
                { _Logging.Warn(_Header + "original stage base unavailable for operator rerun: " + ex.GetType().Name); }
                await MissionStageStartCommitResolver.WriteStageStartRecordAsync(_Settings.LogDirectory, mission.Id, commit!.Trim(), token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not write the stage start record for mission " + mission.Id + ": " + ex.Message);
            }
        }

        /// <summary>
        /// Prove that a dock produced no commit: its current head commit equals the commit recorded when
        /// the dock was provisioned. Returns a short description of the matching commit when proven, and
        /// null when the dock moved or either commit cannot be read.
        /// </summary>
        private async Task<string?> DescribeReadOnlyNoCommitAsync(Dock dock, CancellationToken token)
        {
            if (String.IsNullOrWhiteSpace(dock.WorktreePath)) return null;

            string? startCommit = dock.HostCheckout?.BaseCommit ?? TryReadDockStartCommit(dock.Id);
            if (String.IsNullOrWhiteSpace(startCommit))
            {
                _Logging.Warn(_Header + "no dock start commit metadata for " + dock.Id
                    + "; the read-only no-commit skip cannot be proven, so the definition-of-done gate runs");
                return null;
            }

            if (_Git == null)
            {
                _Logging.Warn(_Header + "no git service; the read-only no-commit skip cannot be proven for dock " + dock.Id
                    + ", so the definition-of-done gate runs");
                return null;
            }

            string? headCommit;
            try
            {
                headCommit = await _Git.GetHeadCommitHashAsync(dock.WorktreePath, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not read head commit for dock " + dock.Id + ": " + ex.Message
                    + "; the read-only no-commit skip cannot be proven, so the definition-of-done gate runs");
                return null;
            }

            if (String.IsNullOrWhiteSpace(headCommit)) return null;
            if (!String.Equals(headCommit.Trim(), startCommit.Trim(), StringComparison.OrdinalIgnoreCase)) return null;
            return "head equals dock start commit " + startCommit.Trim();
        }

        /// <summary>
        /// Describe the commits the dock's start commit holds that the vessel's landing target branch does not, or
        /// return null when it holds none or the answer cannot be read. A stage that starts from such a ref (an
        /// objective whose start ref carries reviewed work not yet landed) begins with the deliverable already on
        /// its branch. The landing merges the whole branch into the target, so those commits land with it. An
        /// unreadable start commit, vessel or count is null, so the no-op rule keeps failing an empty result it
        /// cannot explain.
        /// </summary>
        /// <param name="mission">The completing mission.</param>
        /// <param name="dock">The mission's dock.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>A short description naming the start commit, the target branch and the commit count, or null.</returns>
        internal async Task<string?> DescribeStartRefAheadOfTargetAsync(Mission mission, Dock? dock, CancellationToken token)
        {
            if (mission == null || dock == null || _Git == null || String.IsNullOrWhiteSpace(mission.VesselId)) return null;
            string? startCommit = dock.HostCheckout?.BaseCommit ?? TryReadDockStartCommit(dock.Id);
            if (String.IsNullOrWhiteSpace(startCommit)) return null;

            Vessel? vessel = await _Database.Vessels.ReadAsync(mission.VesselId, token).ConfigureAwait(false);
            if (vessel == null) return null;
            string target = String.IsNullOrWhiteSpace(vessel.DefaultBranch) ? "main" : vessel.DefaultBranch;
            string? repository = dock.HostCheckout != null ? HarborCheckoutAddress.ForDock(dock.Id) + "/repository"
                : !String.IsNullOrWhiteSpace(vessel.LocalPath) && Directory.Exists(vessel.LocalPath) ? vessel.LocalPath : dock.WorktreePath;
            if (String.IsNullOrWhiteSpace(repository)) return null;

            int? ahead;
            try
            {
                ahead = await _Git.TryCountCommitsBetweenAsync(repository, target, startCommit.Trim(), token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not count the commits dock start " + startCommit.Trim() + " holds beyond " + target
                    + " for mission " + mission.Id + ": " + ex.Message + "; the no-op rule judges the stage without it");
                return null;
            }

            if (ahead == null || ahead.Value <= 0) return null;
            return "dock start commit " + startCommit.Trim() + " holds " + ahead.Value + " commit(s) that landing target " + target + " does not have";
        }

        /// <summary>
        /// Reads whether files changed since the dock was provisioned. Returns null when the dock start
        /// commit cannot be read and the captured branch diff is empty: that is an unknown, not proof that
        /// nothing changed, so a completion gate must not fail a mission on it.
        /// </summary>
        private async Task<bool?> HasChangesSinceDockStartAsync(Dock? dock, int fallbackDiffLineCount, CancellationToken token)
        {
            if (dock == null || String.IsNullOrWhiteSpace(dock.WorktreePath))
            {
                return FallbackDockChanges(fallbackDiffLineCount);
            }

            string? startCommit = dock.HostCheckout?.BaseCommit ?? TryReadDockStartCommit(dock.Id);
            if (String.IsNullOrWhiteSpace(startCommit))
            {
                _Logging.Warn(_Header + "no dock start commit metadata for " + dock.Id +
                    "; falling back to the captured branch diff for no-op validation");
                return FallbackDockChanges(fallbackDiffLineCount);
            }

            try
            {
                IReadOnlyList<string> changedFiles = await _Git.GetChangedFilesSinceAsync(
                    dock.WorktreePath,
                    startCommit,
                    token).ConfigureAwait(false);
                return changedFiles.Count > 0;
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not compare mission changes with dock start commit for " +
                    dock.Id + ": " + ex.Message + "; falling back to the captured branch diff");
                return FallbackDockChanges(fallbackDiffLineCount);
            }
        }

        /// <summary>
        /// The dock-change reading when the dock start commit is unavailable: a captured branch diff
        /// proves changes, and an empty one proves nothing, because the diff may be absent for its own
        /// reasons. Null carries that unknown to the caller instead of reading as "nothing changed".
        /// </summary>
        private static bool? FallbackDockChanges(int fallbackDiffLineCount)
        {
            return fallbackDiffLineCount > 0 ? true : (bool?)null;
        }

        /// <summary>
        /// Whether the root instruction file is tracked by the repository. A tracked file is repo
        /// content that must not be overwritten; an untracked file at the root was written by an
        /// earlier generation pass and is the canonical mission-brief location for runtimes that
        /// auto-load it. Falls back to false when the path is not a git worktree (unit tests), so
        /// the brief lands at the root and existing tests keep their behavior.
        /// </summary>
        /// <param name="worktreePath">Dock worktree path.</param>
        /// <param name="instructionsFileName">Runtime instruction filename, e.g. "CLAUDE.md".</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>True when the root instruction file is tracked by git.</returns>
        private async Task<bool> IsRootInstructionsTrackedAsync(string worktreePath, string instructionsFileName, CancellationToken token)
        {
            try
            {
                return await _Git.IsPathTrackedAsync(worktreePath, instructionsFileName, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (!HarborCheckoutAddress.IsHarbor(worktreePath))
            {
                _Logging.Warn(_Header + "could not resolve tracked status of root instructions at " +
                    worktreePath + ": " + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// Ensure the generated mission instructions exist in the worktree, restoring them from the
        /// log snapshot when the dock lost them. Internal for the unit suite: the double-write
        /// regression (brief duplicated at root and under .armada/instructions/) is only provable by
        /// calling generation and restore back to back.
        /// </summary>
        internal async Task EnsureMissionInstructionsPresentAsync(
            string worktreePath,
            Mission mission,
            Captain captain,
            CancellationToken token)
        {
            if (String.IsNullOrEmpty(worktreePath)) throw new ArgumentNullException(nameof(worktreePath));
            if (mission == null) throw new ArgumentNullException(nameof(mission));
            if (captain == null) throw new ArgumentNullException(nameof(captain));

            string runtimeName = captain.Runtime.ToString();
            string instructionsFileName = MissionPromptBuilder.GetInstructionsFileName(runtimeName);
            string rootInstructionsPath = Path.Combine(worktreePath, instructionsFileName);
            bool rootInstructionsTracked = await IsRootInstructionsTrackedAsync(worktreePath, instructionsFileName, token).ConfigureAwait(false);
            // Restore-side rule: a TRACKED root file is repo content and the brief belongs under
            // .armada/instructions/. An untracked root file was either generated by an earlier pass
            // (the brief already lives at the root for an auto-load runtime) or is a local artifact;
            // either way the root is the canonical location. Deciding by tracked status instead of
            // mere existence keeps this path from duplicating a brief that generation wrote at the
            // root, which was the 2026-08-09 probe papercut (AGENTS.md byte-identical at both paths).
            string instructionsRelativePath = rootInstructionsTracked
                ? MissionPromptBuilder.GetGeneratedInstructionsRelativePath(runtimeName)
                : instructionsFileName;
            string instructionsPath = Path.Combine(worktreePath, instructionsRelativePath);
            if (await WorkspaceFileExistsAsync(instructionsPath, token).ConfigureAwait(false)) return;

            string snapshotPath = Path.Combine(_Settings.LogDirectory, "instructions", mission.Id + "." + instructionsFileName);
            if (!File.Exists(snapshotPath))
            {
                _Logging.Warn(_Header + "mission instructions missing at " + instructionsPath +
                    " and no snapshot exists at " + snapshotPath);
                return;
            }

            await WriteWorkspaceTextAsync(instructionsPath, await File.ReadAllTextAsync(snapshotPath, token).ConfigureAwait(false), token).ConfigureAwait(false);
            _Logging.Warn(_Header + "restored missing mission instructions from snapshot to " + instructionsPath);
        }

        /// <summary>
        /// Extracts the body of the Judge's "## Suggested Follow-ups" section, trimmed.
        /// Returns null when the section is missing, empty, or contains only the
        /// `(none)` sentinel. The body is everything between this heading and the next
        /// `## ` heading (or end of output). Used by the audit-flag wiring to decide
        /// whether to surface the Judge request to the orchestrator's audit drain.
        /// </summary>
        private static string? ExtractSuggestedFollowUps(string? agentOutput)
        {
            return JudgeOutputParser.ParseSuggestedFollowUps(agentOutput).Body;
        }

        private async Task ReplayJudgeFollowUpCaptureAsync(Mission mission, CancellationToken token)
        {
            if (!String.Equals(mission.Persona, "Judge", StringComparison.OrdinalIgnoreCase)) return;

            string? followUps = ExtractSuggestedFollowUps(mission.AgentOutput);
            JudgeVerdict verdict = ParseJudgeVerdict(mission.AgentOutput);
            JudgeFindingTriageResult? applied = await ReadAppliedJudgeFindingsAsync(mission, token).ConfigureAwait(false);
            if (applied != null)
            {
                followUps = CombineFindingFollowUps(followUps, applied);
                if (Enum.TryParse(applied.EffectiveVerdict, out JudgeVerdict effective)) verdict = effective;
            }
            if (verdict == JudgeVerdict.Pass && mission.Status == MissionStatusEnum.Failed)
            {
                verdict = mission.FailureReason?.StartsWith("Judge PASS verdict", StringComparison.Ordinal) == true
                    ? JudgeVerdict.NeedsRevision
                    : JudgeVerdict.Fail;
            }

            if (verdict != JudgeVerdict.NeedsRevision && String.IsNullOrEmpty(followUps)) return;
            await CaptureJudgeFollowUpAsync(mission, verdict, followUps, token).ConfigureAwait(false);
        }

        private Task<JudgeFollowUp> CaptureJudgeFollowUpAsync(
            Mission mission,
            JudgeVerdict verdict,
            string? followUps,
            CancellationToken token)
        {
            string verdictLabel = verdict switch
            {
                JudgeVerdict.NeedsRevision => "NEEDS_REVISION",
                JudgeVerdict.Fail => "FAIL",
                _ => "PASS"
            };
            return _JudgeFollowUps.CaptureAsync(mission, verdictLabel, followUps, token);
        }

        /// <summary>
        /// Decide whether a Judge mission that produced no parseable verdict should be re-run in
        /// place. A missing verdict is treated as an operational miss (retryable) and is distinct
        /// from an explicit FAIL / NEEDS_REVISION verdict, which is terminal and never retried.
        /// Retries are bounded by <paramref name="priorRetryCount"/>.
        /// </summary>
        /// <param name="hasParseableVerdict">True when a PASS / FAIL / NEEDS_REVISION verdict was extracted.</param>
        /// <param name="priorRetryCount">Number of in-place re-runs already consumed for this mission.</param>
        /// <returns>True when the mission should be re-dispatched in place.</returns>
        private static bool ShouldRetryMissingJudgeVerdict(bool hasParseableVerdict, int priorRetryCount)
        {
            if (hasParseableVerdict) return false;
            return priorRetryCount < _MaxMissingJudgeVerdictRetries;
        }

        /// <summary>
        /// Returns true when a rejected Judge PASS failed only the acceptance-criteria line shape: the walk
        /// refused it for a missing section, an unlisted criterion or missing evidence, and not because it
        /// marked a criterion NOT MET.
        /// </summary>
        /// <param name="category">Rule category of the PASS validation.</param>
        /// <param name="failureReason">Rule failure reason.</param>
        /// <returns>True for a format-only acceptance-criteria miss.</returns>
        internal static bool IsAcceptanceFormatMiss(ReviewSubstanceRuleCategory category, string? failureReason)
        {
            if (category != ReviewSubstanceRuleCategory.AcceptanceCriteria) return false;
            if (String.IsNullOrEmpty(failureReason)) return false;
            return !String.Equals(failureReason, JudgeAcceptanceWalk.NotMetReason, StringComparison.Ordinal);
        }

        /// <summary>
        /// Returns true when the brief already carries the acceptance-criteria format correction, which
        /// means the one format re-run has been used.
        /// </summary>
        /// <param name="description">Mission description.</param>
        /// <returns>True when the correction section is present.</returns>
        internal static bool HasAcceptanceFormatCorrection(string? description)
        {
            return !String.IsNullOrEmpty(description)
                && description.Contains(_AcceptanceFormatCorrectionHeading, StringComparison.Ordinal);
        }

        /// <summary>
        /// Appends the acceptance-criteria format correction to a Judge brief: the check's reason, the exact
        /// accepted line form, and the previous review indented so none of its headings or bullets read as
        /// brief sections or criteria.
        /// </summary>
        /// <param name="description">Mission description.</param>
        /// <param name="failureReason">The walk's failure reason.</param>
        /// <param name="priorReview">The rejected review output.</param>
        /// <param name="sliceCriteria">The slice-local criteria the review is measured against, or null when it is
        /// measured against the criteria the brief lists.</param>
        /// <returns>The description with the correction section at its end.</returns>
        internal static string AppendAcceptanceFormatCorrection(string? description, string? failureReason, string priorReview,
            IReadOnlyList<string>? sliceCriteria = null)
        {
            System.Text.StringBuilder sb = new System.Text.StringBuilder((description ?? String.Empty).TrimEnd());
            sb.Append("\n\n").Append(_AcceptanceFormatCorrectionHeading).Append('\n');
            sb.Append("Your previous review of this mission ended in PASS, but Armada's mechanical acceptance-criteria check refused its format: ")
                .Append(String.IsNullOrEmpty(failureReason) ? "the section did not match the accepted form" : failureReason)
                .Append(". Review again and give your verdict. If you still find PASS, write the acceptance criteria exactly in this form.\n\n");
            sb.Append(AcceptanceCriteriaLineForm).Append("\n\n");
            if (sliceCriteria != null && sliceCriteria.Count > 0)
            {
                sb.Append("This review is measured against exactly these criteria of this slice, each copied exactly:\n");
                foreach (string criterion in sliceCriteria) sb.Append("- ").Append(criterion).Append('\n');
                sb.Append('\n');
            }
            sb.Append("Do not use a table, do not put the evidence on the next line, and do not put the criterion in backticks or quotes. ")
                .Append("The heading line is exactly `## ").Append(JudgeAcceptanceWalk.SectionName).Append("`, at the start of the line, and appears once in your response.\n");

            string review = RuntimeLogFormatter.RedactSecrets(priorReview ?? String.Empty).Replace("\r\n", "\n");
            if (review.Length > _MaxReportOnlyStageOutputChars)
                review = BuildBoundedMissionOutputPreview(review, _MaxReportOnlyStageOutputChars / 2);
            if (review.Trim().Length > 0)
            {
                sb.Append("\nYour previous review, indented, for reference:\n\n");
                foreach (string line in review.Split('\n'))
                    sb.Append("    ").Append(line).Append('\n');
            }

            return sb.ToString();
        }

        /// <summary>
        /// The accepted acceptance-criteria line form. Every Judge prompt that asks for the section states
        /// it, and the format correction repeats it.
        /// </summary>
        public const string AcceptanceCriteriaLineForm =
            "Under `## Acceptance Criteria`, write one line per criterion in the brief. Start the line with `- `, then the criterion's text copied exactly " +
            "as the brief lists it, then ` -- MET.` or ` -- NOT MET.`, then on the SAME line at least one piece of evidence: a location written " +
            "`path/File.ext:LINE`, or a command written `command: `the exact command`` followed by its result. " +
            "Example: `- The parser rejects a truncated frame. -- MET. src/Parser/FrameParser.cs:88 returns Truncated; " +
            "command: `dotnet test --filter FrameParserTests` gave 0 failed.`";

        /// <summary>
        /// The acceptance-criteria walk instruction every Judge brief and prompt carries: the heading the
        /// verdict check requires when the brief lists criteria, and its line form.
        /// </summary>
        internal const string AcceptanceCriteriaWalkInstruction =
            "When the brief lists acceptance criteria, also include `## Acceptance Criteria`. " + AcceptanceCriteriaLineForm + " " + JudgeFindingTriage.OutputInstruction;

        // Heading of the acceptance-criteria format correction. Deliberately not prefixed with the
        // criteria heading, so the criteria section of the brief never extends into it.
        private const string _AcceptanceFormatCorrectionHeading = "## Judge Format Correction";

        /// <summary>
        /// Count the captain ids already skipped from in-place re-runs for a mission. Each
        /// missing-verdict re-run appends the failing captain, so the count doubles as the
        /// missing-verdict retry budget. It is deliberately NOT
        /// <see cref="Mission.RecoveryAttempts"/>, which gates the autonomous-rescue pipeline:
        /// an intermittent Judge provider must not consume the recovery budget a genuinely failed
        /// mission still needs.
        /// </summary>
        private static int CountRetrySkipCaptains(string? retrySkipCaptainIds)
        {
            if (String.IsNullOrWhiteSpace(retrySkipCaptainIds)) return 0;
            int count = 0;
            foreach (string part in retrySkipCaptainIds.Split(','))
            {
                if (!String.IsNullOrWhiteSpace(part)) count++;
            }
            return count;
        }

        /// <summary>
        /// Append a captain id to the mission's in-place re-run skip list. Deduplicates, so a
        /// captain that produced empty output more than once is still counted once.
        /// </summary>
        private static void AppendRetrySkipCaptain(Mission mission, string? captainId)
        {
            if (mission == null || String.IsNullOrWhiteSpace(captainId)) return;
            string existing = mission.RetrySkipCaptainIds ?? String.Empty;
            bool alreadyPresent = false;
            foreach (string part in existing.Split(','))
            {
                if (String.Equals(part.Trim(), captainId, StringComparison.Ordinal))
                {
                    alreadyPresent = true;
                    break;
                }
            }
            if (alreadyPresent) return;
            mission.RetrySkipCaptainIds = String.IsNullOrEmpty(existing)
                ? captainId
                : existing + "," + captainId;
        }

        /// <summary>
        /// Whether a captain id sits on a mission's in-place re-run skip list.
        /// </summary>
        internal static bool IsExcludedForAssignment(Mission? mission, Captain? captain)
        {
            if (mission == null || captain == null) return false;
            if (!PolicyRefusalContinuationService.IsContinuation(mission)) return false;

            // A refusal continuation must never return to the runtime that refused it. Unlike an ordinary
            // retry skip list, this exclusion has no fall-back-to-any-captain: the mission waits for an
            // approved alternate captain rather than repeating the blocked path.
            return IsCaptainOnRetrySkipList(mission.RetrySkipCaptainIds, captain.Id);
        }

        /// <summary>
        /// Whether a captain id sits on a mission's in-place re-run skip list.
        /// </summary>
        internal static bool IsCaptainOnRetrySkipList(string? retrySkipCaptainIds, string? captainId)
        {
            if (String.IsNullOrWhiteSpace(captainId) || String.IsNullOrWhiteSpace(retrySkipCaptainIds)) return false;
            foreach (string part in retrySkipCaptainIds.Split(','))
            {
                if (String.Equals(part.Trim(), captainId, StringComparison.Ordinal)) return true;
            }
            return false;
        }

        /// <summary>
        /// Whether a Judge output's verdict is PASS, read by the same rule the Judge-completion seam uses.
        /// </summary>
        /// <param name="agentOutput">The Judge output.</param>
        /// <returns>True for a PASS verdict.</returns>
        internal static bool IsJudgePass(string? agentOutput)
        {
            return ParseJudgeVerdict(agentOutput) == JudgeVerdict.Pass;
        }

        /// <summary>
        /// Whether a Judge output's verdict is FAIL or NEEDS_REVISION, read by the same rule the Judge-completion
        /// seam uses. An output with no verdict, or a PASS, is not a rejection.
        /// </summary>
        /// <param name="agentOutput">The Judge output.</param>
        /// <returns>True for a FAIL or NEEDS_REVISION verdict.</returns>
        internal static bool IsJudgeRejection(string? agentOutput)
        {
            JudgeVerdict verdict = ParseJudgeVerdict(agentOutput);
            return verdict == JudgeVerdict.Fail || verdict == JudgeVerdict.NeedsRevision;
        }

        /// <summary>
        /// The verdict label of a Judge output: PASS, FAIL, NEEDS_REVISION, or none when it states no verdict.
        /// </summary>
        /// <param name="agentOutput">The Judge output.</param>
        /// <returns>The verdict label.</returns>
        internal static string DescribeJudgeVerdict(string? agentOutput)
        {
            return ParseJudgeVerdict(agentOutput) switch
            {
                JudgeVerdict.Pass => "PASS",
                JudgeVerdict.Fail => "FAIL",
                JudgeVerdict.NeedsRevision => "NEEDS_REVISION",
                _ => "none"
            };
        }

        internal static JudgeVerdict ParseJudgeVerdict(string? agentOutput)
        {
            string activeOutput = OutputRepairService.StripArchivedOriginal(agentOutput);
            if (String.IsNullOrEmpty(activeOutput)) return JudgeVerdict.None;

            string[] lines = activeOutput.Replace("\r\n", "\n").Split('\n');

            // The FIRST canonical [ARMADA:VERDICT] line is the verdict. A reviewer whose process
            // outlives its verdict can be prompted into reviewing again, and a later verdict produced
            // that way must never replace the one it already delivered.
            foreach (string rawLine in lines)
            {
                ProgressParser.ProgressSignal? signal = ProgressParser.TryParse(rawLine);
                if (signal == null || !String.Equals(signal.Type, "verdict", StringComparison.Ordinal)) continue;

                JudgeVerdict? canonicalVerdict = ParseStructuredJudgeVerdictSignal(rawLine.Trim());
                if (canonicalVerdict.HasValue) return canonicalVerdict.Value;
            }

            // Fallback when no canonical line exists: the runtime's [verdict] echo or a labelled
            // prose verdict, read from the end so the concluding statement wins.
            for (int i = lines.Length - 1; i >= 0; i--)
            {
                string line = lines[i].Trim().Trim('\r');
                if (String.IsNullOrEmpty(line)) continue;

                JudgeVerdict? signalVerdict = ParseStructuredJudgeVerdictSignal(line);
                if (signalVerdict.HasValue) return signalVerdict.Value;

                if (IsAgentTelemetryLine(line)) continue;

                string normalized = line.Trim().Trim('*', '_', '`', '#', '>', '-', ' ');
                JudgeVerdict? explicitVerdict = ParseExplicitJudgeVerdictLine(normalized);
                if (explicitVerdict.HasValue) return explicitVerdict.Value;
            }

            return JudgeVerdict.None;
        }

        /// <summary>
        /// The deterministic Judge-PASS structural validation, categorized. This is the single source
        /// of truth for the required-heading regex and the narrative-length floor: the Judge-completion
        /// seam and the D4 <c>review_substance</c> adapter both read it, so the rule has exactly one
        /// definition. The category lets the adapter tell a heading-FORM rejection (which it may accept
        /// when the substance is present) from a real ground (empty output, too-short narrative) it
        /// never overturns. When the brief lists acceptance criteria, a missing walk or a NOT MET
        /// line is the same class of real ground.
        /// </summary>
        /// <param name="agentOutput">The Judge mission output.</param>
        /// <param name="reportOnly">True for a read-only (Audit or Research) mission.</param>
        /// <param name="missionDescription">The mission description the Judge was given, used to extract expected criteria.</param>
        /// <param name="currentCriteria">The linked objective's LIVE acceptance criteria, which win over the
        /// dispatch-time snapshot in <paramref name="missionDescription"/> so a criterion an operator removed
        /// after dispatch is not measured. Null for a mission with no linked objective, so the walk reads the
        /// description.</param>
        /// <returns>The categorized validation result.</returns>
        private JudgePassValidation EvaluateJudgePassValidation(string? agentOutput, bool reportOnly, string? missionDescription = null, IReadOnlyList<string>? currentCriteria = null)
        {
            IReadOnlyList<string> required = JudgeReviewSections.Required(reportOnly);

            if (String.IsNullOrWhiteSpace(agentOutput))
            {
                return new JudgePassValidation(
                    ReviewSubstanceRuleCategory.EmptyOutput,
                    "Judge PASS verdict missing review output",
                    String.Empty,
                    required);
            }

            // The required set comes from the same source the briefs and prompts render, so a Judge
            // that follows its instructions can never fail this validation for the wrong section set.
            // The walk is checked separately below, so a missing walk keeps its own rule category.
            List<string> missingSections = JudgeReviewSections.Missing(agentOutput, reportOnly, null);

            string substantiveReview = ExtractJudgeNarrative(agentOutput);

            if (missingSections.Count > 0)
            {
                return new JudgePassValidation(
                    ReviewSubstanceRuleCategory.MissingSections,
                    "Judge PASS verdict missing required review sections: " + String.Join(", ", missingSections),
                    substantiveReview,
                    required);
            }

            if (substantiveReview.Length < 120)
            {
                return new JudgePassValidation(
                    ReviewSubstanceRuleCategory.ShortNarrative,
                    "Judge PASS verdict review is too short to justify approval",
                    substantiveReview,
                    required);
            }

            string? walk = JudgeAcceptanceWalk.ValidatePass(agentOutput, missionDescription, currentCriteria);
            if (walk != null)
            {
                return new JudgePassValidation(
                    ReviewSubstanceRuleCategory.AcceptanceCriteria,
                    walk,
                    substantiveReview,
                    required);
            }

            return new JudgePassValidation(ReviewSubstanceRuleCategory.Valid, null, substantiveReview, required);
        }

        /// <summary>
        /// The categorized result of the deterministic Judge-PASS structural validation. Carries the
        /// extracted narrative and required section set so the D4 adapter builds its state without
        /// re-parsing the output.
        /// </summary>
        private readonly struct JudgePassValidation
        {
            /// <summary>The rejection category, or <see cref="ReviewSubstanceRuleCategory.Valid"/>.</summary>
            public ReviewSubstanceRuleCategory Category { get; }

            /// <summary>The deterministic failure reason, or null when validated.</summary>
            public string? FailureReason { get; }

            /// <summary>The extracted Judge narrative.</summary>
            public string Narrative { get; }

            /// <summary>The required review section set for the mission mode, in order.</summary>
            public IReadOnlyList<string> RequiredSections { get; }

            /// <summary>Whether the structural validation passed.</summary>
            public bool Validated => Category == ReviewSubstanceRuleCategory.Valid;

            /// <summary>Create a categorized validation result.</summary>
            public JudgePassValidation(ReviewSubstanceRuleCategory category, string? failureReason, string narrative, IReadOnlyList<string> requiredSections)
            {
                Category = category;
                FailureReason = failureReason;
                Narrative = narrative ?? String.Empty;
                RequiredSections = requiredSections ?? new List<string>();
            }
        }

        internal static string ExtractJudgeNarrative(string agentOutput)
        {
            string activeOutput = OutputRepairService.StripArchivedOriginal(agentOutput);
            if (String.IsNullOrWhiteSpace(activeOutput)) return String.Empty;

            List<string> lines = new List<string>();
            string[] split = activeOutput.Replace("\r\n", "\n").Split('\n');

            foreach (string rawLine in split)
            {
                string line = rawLine.Trim();
                if (String.IsNullOrWhiteSpace(line)) continue;
                if (IsAgentTelemetryLine(line)) continue;
                if (ParseStructuredJudgeVerdictSignal(line).HasValue) continue;

                string normalized = line.Trim('*', '_', '`', '#', '>', '-', ' ');
                if (ParseExplicitJudgeVerdictLine(normalized).HasValue) continue;

                lines.Add(line);
            }

            return String.Join(" ", lines);
        }

        private static JudgeVerdict? ParseStructuredJudgeVerdictSignal(string line)
        {
            if (String.IsNullOrWhiteSpace(line)) return null;

            // Accept both the canonical standalone line ([ARMADA:VERDICT] PASS) and the progress-
            // signal form the runtime echoes for an in-flight verdict ([verdict] PASS). The latter
            // is the extraction fallback: when the final standalone line is dropped (for example a
            // mid-review wakeup terminated the mission) but a verdict was reached and surfaced as a
            // progress signal, honor it rather than failing the mission for a missing verdict.
            System.Text.RegularExpressions.Match signal = System.Text.RegularExpressions.Regex.Match(
                line.Trim(),
                @"^\[(?:ARMADA:)?VERDICT\]\s+(?<verdict>PASS|FAIL|NEEDS_REVISION)\s*$",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (!signal.Success) return null;

            return signal.Groups["verdict"].Value.ToUpperInvariant() switch
            {
                "PASS" => JudgeVerdict.Pass,
                "FAIL" => JudgeVerdict.Fail,
                "NEEDS_REVISION" => JudgeVerdict.NeedsRevision,
                _ => null
            };
        }

        private static JudgeVerdict? ParseExplicitJudgeVerdictLine(string normalizedLine)
        {
            if (String.IsNullOrEmpty(normalizedLine)) return null;

            const System.Text.RegularExpressions.RegexOptions options = System.Text.RegularExpressions.RegexOptions.IgnoreCase;
            string candidate = normalizedLine.Trim();
            const string verdictSuffixPattern = @"(?:\s*$|\s*[\.,:;!?](?:\s+.+)?$|\s*-(?!-)\s+.+$)";

            System.Text.RegularExpressions.Match labeledVerdict = System.Text.RegularExpressions.Regex.Match(
                candidate,
                @"^VERDICT\s*(?::|=|-|IS)?\s*(?:\*\*|__|`)?(?<verdict>PASS|FAIL|NEEDS_REVISION)(?:\*\*|__|`)?"
                + verdictSuffixPattern,
                options);
            if (labeledVerdict.Success)
                return labeledVerdict.Groups["verdict"].Value.ToUpperInvariant() switch
                {
                    "PASS" => JudgeVerdict.Pass,
                    "FAIL" => JudgeVerdict.Fail,
                    "NEEDS_REVISION" => JudgeVerdict.NeedsRevision,
                    _ => null
                };

            System.Text.RegularExpressions.Match inlineLabeledVerdict = System.Text.RegularExpressions.Regex.Match(
                candidate,
                @"\bVERDICT\s*(?::|=|-|IS)?\s*(?:\*\*|__|`)?(?<verdict>PASS|FAIL|NEEDS_REVISION)(?:\*\*|__|`)?"
                + verdictSuffixPattern,
                options);
            if (inlineLabeledVerdict.Success)
                return inlineLabeledVerdict.Groups["verdict"].Value.ToUpperInvariant() switch
                {
                    "PASS" => JudgeVerdict.Pass,
                    "FAIL" => JudgeVerdict.Fail,
                    "NEEDS_REVISION" => JudgeVerdict.NeedsRevision,
                    _ => null
                };

            System.Text.RegularExpressions.Match bareVerdict = System.Text.RegularExpressions.Regex.Match(
                candidate,
                @"^(?:\*\*|__|`)?(?<verdict>PASS|FAIL|NEEDS_REVISION)(?:\*\*|__|`)?"
                + verdictSuffixPattern,
                options);
            if (bareVerdict.Success)
                return bareVerdict.Groups["verdict"].Value.ToUpperInvariant() switch
                {
                    "PASS" => JudgeVerdict.Pass,
                    "FAIL" => JudgeVerdict.Fail,
                    "NEEDS_REVISION" => JudgeVerdict.NeedsRevision,
                    _ => null
                };

            return null;
        }

        /// <summary>
        /// Title suffix for an evaluation whose commands ran over uncommitted tracked changes, so a reader of the
        /// title alone does not take the result as proof for the mission commit.
        /// </summary>
        private static string UnboundEvaluationSuffix(DefinitionOfDoneEvaluationRecord record)
        {
            if (!record.UncommittedTrackedChanges) return "";
            string commit = String.IsNullOrWhiteSpace(record.CommitHash)
                ? "the mission commit"
                : "commit " + (record.CommitHash!.Length > 12 ? record.CommitHash.Substring(0, 12) : record.CommitHash);
            return " (uncommitted tracked changes; not bound to " + commit + ")";
        }

        /// <summary>
        /// Record one definition-of-done evaluation as a scoped event. A failed write is logged and counted as
        /// a recording failure only; it never changes the gate outcome or the mission decision.
        /// </summary>
        private async Task RecordDefinitionOfDoneEvaluationAsync(
            Mission mission,
            Captain? captain,
            Dock dock,
            DefinitionOfDoneEvaluationRecord record,
            CancellationToken token)
        {
            record.CaptainId = captain?.Id ?? mission.CaptainId;
            record.DockId = dock.Id;
            record.BranchName = !String.IsNullOrWhiteSpace(mission.BranchName) ? mission.BranchName : dock.BranchName;
            record.CommitHash = mission.CommitHash;
            record.RecoveryAttempts = mission.RecoveryAttempts;

            try
            {
                ArmadaEvent evaluationEvent = new ArmadaEvent(
                    DefinitionOfDoneEvaluationRecord.EventType,
                    "Definition-of-done evaluation: " + record.Outcome + UnboundEvaluationSuffix(record));
                EventOwnerScope.ApplyFromMission(evaluationEvent, mission);
                evaluationEvent.EntityType = "mission";
                evaluationEvent.EntityId = mission.Id;
                evaluationEvent.CaptainId = captain.Id;
                evaluationEvent.MissionId = mission.Id;
                evaluationEvent.VesselId = mission.VesselId;
                evaluationEvent.VoyageId = mission.VoyageId;
                evaluationEvent.Payload = JsonSerializer.Serialize(record);
                await _Database.Events.CreateAsync(evaluationEvent, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not record definition-of-done evaluation for mission " + mission.Id
                    + " outcome=" + record.Outcome + " exceptionType=" + ex.GetType().Name + ": " + ex.Message);
            }
        }

        private async Task PersistDefinitionOfDoneOutputCaptureAsync(
            Mission mission,
            DefinitionOfDoneResult result,
            DefinitionOfDoneEvaluationRecord record,
            CancellationToken token)
        {
            if (result.GateCommandOutput == null) return;
            try
            {
                MissionLogCaptureMetadata capture = await MissionLogCaptureArtifact.WriteAsync(
                    _Settings.LogDirectory,
                    mission.Id,
                    result.GateCommandOutput,
                    result.RunnerOutputTruncated,
                    result.RunnerOutputOmittedBytes,
                    result.RunnerOutputIncomplete,
                    token).ConfigureAwait(false);
                record.OutputCaptureId = capture.CaptureId;
                record.OutputCaptureTotalUtf8Bytes = capture.TotalUtf8Bytes;
                record.OutputCaptureSha256 = capture.Sha256;
                record.OutputCaptureAvailable = true;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                record.OutputCaptureAvailable = false;
                record.OutputCaptureUnavailableReason = "capture_write_failed";
                _Logging.Warn(_Header + "could not persist DoD output capture for mission " + mission.Id
                    + " exceptionType=" + ex.GetType().Name);
                await AppendMissionActivityAsync(mission.Id,
                    "validation output capture unavailable: capture_write_failed", token).ConfigureAwait(false);
            }
            finally
            {
                result.GateCommandOutput = null;
            }
        }

        private async Task EmitMissionOutcomeTelemetryAsync(Mission mission, Captain captain, CancellationToken token, string? failureReasonCode = null)
        {
            if (mission == null) throw new ArgumentNullException(nameof(mission));
            if (captain == null) throw new ArgumentNullException(nameof(captain));

            (string eventType, string eventMessage) = BuildMissionOutcomeEvent(mission);
            if (mission.Status == MissionStatusEnum.Failed || mission.Status == MissionStatusEnum.LandingFailed)
                await MissionAttemptFactRecorder.RecordAsync(_Database, mission, MissionAttemptFactTypeEnum.Failed,
                    failureReasonCode, _Logging, token).ConfigureAwait(false);

            try
            {
                ArmadaEvent outcomeEvent = new ArmadaEvent(eventType, eventMessage);
                EventOwnerScope.ApplyFromMission(outcomeEvent, mission);
                outcomeEvent.EntityType = "mission";
                outcomeEvent.EntityId = mission.Id;
                outcomeEvent.CaptainId = captain.Id;
                outcomeEvent.MissionId = mission.Id;
                outcomeEvent.VesselId = mission.VesselId;
                outcomeEvent.VoyageId = mission.VoyageId;
                await _Database.Events.CreateAsync(outcomeEvent, token).ConfigureAwait(false);
            }
            catch (Exception evtEx)
            {
                _Logging.Warn(_Header + "error emitting mission outcome event for " + mission.Id + ": " + evtEx.Message);
            }
        }

        private static (SignalTypeEnum Type, string Payload) BuildMissionOutcomeSignal(Mission mission)
        {
            if (mission == null) throw new ArgumentNullException(nameof(mission));

            return mission.Status switch
            {
                MissionStatusEnum.Complete => (SignalTypeEnum.Completion, "Mission completed: " + mission.Title),
                MissionStatusEnum.PullRequestOpen => (SignalTypeEnum.Completion, "Pull request open: " + mission.Title),
                MissionStatusEnum.Failed => (SignalTypeEnum.Error, BuildFailurePayload("Mission failed: ", mission)),
                MissionStatusEnum.LandingFailed => (SignalTypeEnum.Error, BuildFailurePayload("Landing failed: ", mission)),
                MissionStatusEnum.Cancelled => (SignalTypeEnum.Error, BuildFailurePayload("Mission cancelled: ", mission)),
                _ => (SignalTypeEnum.Completion, "Work produced: " + mission.Title)
            };
        }

        private static (string EventType, string EventMessage) BuildMissionOutcomeEvent(Mission mission)
        {
            if (mission == null) throw new ArgumentNullException(nameof(mission));

            return mission.Status switch
            {
                MissionStatusEnum.Failed => ("mission.failed", BuildFailurePayload("Mission failed: ", mission)),
                MissionStatusEnum.LandingFailed => ("mission.landing_failed", BuildFailurePayload("Landing failed: ", mission)),
                MissionStatusEnum.Cancelled => ("mission.cancelled", BuildFailurePayload("Mission cancelled: ", mission)),
                _ => ("mission.work_produced", "Work produced: " + mission.Title)
            };
        }

        private static string BuildFailurePayload(string prefix, Mission mission)
        {
            if (mission == null) throw new ArgumentNullException(nameof(mission));

            string payload = prefix + mission.Title;
            if (!String.IsNullOrWhiteSpace(mission.FailureReason))
            {
                payload += " (" + mission.FailureReason + ")";
            }

            return payload;
        }

        /// <summary>
        /// Ensure parsed architect mission definitions are visible in the mission log even when
        /// the source was a diff snapshot or other non-stdout artifact.
        /// </summary>
        private async Task ProjectArchitectMissionsToLogAsync(Mission architectMission, List<ParsedArchitectMission> parsed, CancellationToken token)
        {
            if (architectMission == null) throw new ArgumentNullException(nameof(architectMission));
            if (parsed == null || parsed.Count == 0) return;

            try
            {
                string missionLogDir = Path.Combine(_Settings.LogDirectory, "missions");
                Directory.CreateDirectory(missionLogDir);
                string logFilePath = Path.Combine(missionLogDir, architectMission.Id + ".log");

                string existing = File.Exists(logFilePath)
                    ? await File.ReadAllTextAsync(logFilePath, token).ConfigureAwait(false)
                    : String.Empty;

                if (existing.Contains("[ARMADA:MISSION]"))
                {
                    return;
                }

                using (StreamWriter writer = new StreamWriter(logFilePath, append: true))
                {
                    await writer.WriteLineAsync(String.Empty).ConfigureAwait(false);
                    await writer.WriteLineAsync("[Armada] Parsed architect mission definitions:").ConfigureAwait(false);
                    foreach (ParsedArchitectMission mission in parsed)
                    {
                        await writer.WriteLineAsync("[ARMADA:MISSION] " + mission.Title).ConfigureAwait(false);
                        if (!String.IsNullOrEmpty(mission.DependsOnReference))
                        {
                            await writer.WriteLineAsync("Depends on: " + mission.DependsOnReference).ConfigureAwait(false);
                        }
                        if (!String.IsNullOrEmpty(mission.Description))
                        {
                            await writer.WriteLineAsync(mission.Description).ConfigureAwait(false);
                        }
                        await writer.WriteLineAsync(String.Empty).ConfigureAwait(false);
                    }
                }
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not project architect mission definitions into log for " + architectMission.Id + ": " + ex.Message);
            }
        }

        /// <summary>
        /// Whether the persona's minimum tier excludes the captain. The minimum holds for every captain that
        /// takes the persona, whatever model the mission pins and whichever captain it requests.
        /// </summary>
        /// <param name="captain">Captain being considered.</param>
        /// <param name="missionPersona">Mission persona, if any.</param>
        /// <param name="modelTierSettings">Settings naming the persona minimum tiers; null applies no minimum.</param>
        /// <returns>True when the captain's effective tier is below the persona's minimum tier.</returns>
        internal static bool FailsPersonaMinimumTier(Captain captain, string? missionPersona, ModelTierSettings? modelTierSettings)
        {
            if (captain == null) throw new ArgumentNullException(nameof(captain));
            if (modelTierSettings == null) return false;
            return !PreferredModelTierSelector.TierOrder(modelTierSettings.MinimumTierForPersona(missionPersona), null)
                .Contains(CaptainTierSelector.EffectiveTier(captain));
        }

        /// <summary>
        /// Whether a captain may work a mission of the supplied tenant. A mission is worked only by a captain
        /// of its own tenant; a record with no tenant belongs to the default tenant. Assignment, the claim and
        /// the dispatch preview all ask this rule.
        /// </summary>
        /// <param name="captain">Captain being considered.</param>
        /// <param name="missionTenantId">The mission's tenant, or null for the default tenant.</param>
        /// <returns>True when the captain belongs to the mission's tenant.</returns>
        public static bool CaptainServesTenant(Captain captain, string? missionTenantId)
        {
            if (captain == null) throw new ArgumentNullException(nameof(captain));
            return String.Equals(
                Armada.Core.Authorization.OwnershipPolicy.TenantOfRecord(captain.TenantId),
                Armada.Core.Authorization.OwnershipPolicy.TenantOfRecord(missionTenantId),
                StringComparison.Ordinal);
        }

        /// <summary>
        /// Whether a captain may take a mission of the supplied persona. An empty allow-list means the
        /// captain accepts any persona.
        /// </summary>
        /// <remarks>
        /// Matching is normalized rather than literal. Persona names have two spellings in persisted
        /// data -- "Test Engineer" is canonical and "TestEngineer" is what older builds wrote -- and a
        /// substring test against the raw JSON treats those as different personas. A captain carrying the
        /// legacy spelling was then eligible for nothing: it stayed Idle while its mission queued for
        /// ever, which reads as a capacity problem and is really a spelling one.
        /// </remarks>
        /// <param name="captain">Captain being considered.</param>
        /// <param name="persona">Persona the mission runs as.</param>
        /// <returns>True when the captain may take the persona.</returns>
        internal static bool CaptainAllowsPersona(Captain captain, string? persona)
        {
            if (captain == null) throw new ArgumentNullException(nameof(captain));
            if (String.IsNullOrEmpty(persona)) return true;

            // Capability is asked before permission, and it cannot be overridden by an allow-list: a
            // captain whose runtime cannot run commands is not eligible for a persona that must run them,
            // however its record reads. Leaving this to the launch guard alone made the dispatcher assign
            // the mission and the launch refuse it, which turns "pick another captain" into a failed
            // mission and a rescue.
            if (!AgentRuntimeCapability.CanServePersona(captain.Runtime, persona)) return false;

            if (String.IsNullOrEmpty(captain.AllowedPersonas)) return true;

            try
            {
                List<string>? allowedPersonas = JsonSerializer.Deserialize<List<string>>(captain.AllowedPersonas);
                if (allowedPersonas != null)
                {
                    foreach (string allowedPersona in allowedPersonas)
                    {
                        if (PersonaCatalog.Matches(allowedPersona, persona)) return true;
                    }

                    return false;
                }
            }
            catch (JsonException)
            {
                // Fall through to the substring form below: an allow-list that is not a JSON array is
                // malformed, and refusing every persona for it would bench the captain silently.
            }

            string normalized = PersonaCatalog.NormalizeName(persona);
            return captain.AllowedPersonas.Contains("\"" + persona + "\"", StringComparison.OrdinalIgnoreCase)
                || captain.AllowedPersonas.Contains("\"" + normalized + "\"", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// The tenant whose captains may work a mission. A mission with no tenant belongs to the default
        /// tenant, matching how a captain with no tenant is claimed.
        /// </summary>
        private static string AssignmentTenantOf(Mission mission)
        {
            return Armada.Core.Authorization.OwnershipPolicy.TenantOfRecord(mission.TenantId);
        }

        /// <summary>
        /// Name a mission that no captain can ever serve. Waiting for an idle captain is normal capacity
        /// pressure; waiting when no captain of the mission's tenant accepts its persona and tier is a
        /// permanent state that otherwise logs one Warn per tick forever. The first pass that sees it emits
        /// one named event; after <see cref="UnassignableIncidentTickThreshold"/> consecutive passes one
        /// incident opens. The mission itself is not changed.
        /// </summary>
        /// <returns>True when the mission is unassignable by construction.</returns>
        private async Task<bool> TrackUnassignableByConstructionAsync(Mission mission, CancellationToken token)
        {
            string? reason;
            try
            {
                reason = await DescribeUnassignableByConstructionAsync(mission, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not evaluate whether mission " + mission.Id + " is unassignable by construction: " + ex.Message);
                return false;
            }

            if (reason == null)
            {
                _UnassignableTicks.TryRemove(mission.Id, out int _);
                return false;
            }

            int ticks = _UnassignableTicks.AddOrUpdate(mission.Id, 1, (_, count) => count + 1);
            if (ticks == 1)
            {
                _Logging.Warn(_Header + "mission " + mission.Id + " is unassignable by construction: " + reason);
                try
                {
                    ArmadaEvent evt = new ArmadaEvent("mission.unassignable_by_construction",
                        "Mission " + mission.Id + " cannot be assigned by any captain: " + reason);
                    EventOwnerScope.ApplyFromMission(evt, mission);
                    evt.EntityType = "mission";
                    evt.EntityId = mission.Id;
                    evt.MissionId = mission.Id;
                    evt.VesselId = mission.VesselId;
                    evt.VoyageId = mission.VoyageId;
                    evt.Payload = JsonSerializer.Serialize(new { missionId = mission.Id, persona = mission.Persona, preferredModel = mission.PreferredModel, reason });
                    await _Database.Events.CreateAsync(evt, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _Logging.Warn(_Header + "could not record mission.unassignable_by_construction for " + mission.Id + ": " + ex.Message);
                }
            }

            if (ticks != UnassignableIncidentTickThreshold) return true;

            try
            {
                IncidentService incidents = new IncidentService(_Database);
                AuthContext auth = AuthContext.Authenticated(
                    mission.TenantId ?? Constants.DefaultTenantId,
                    mission.UserId ?? Constants.DefaultUserId,
                    false,
                    true,
                    "MissionAssignment",
                    principalDisplay: "Armada Mission Assignment");
                List<Incident> existing = await incidents.EnumerateActiveAsync(auth, new IncidentQuery
                {
                    MissionId = mission.Id
                }, token).ConfigureAwait(false);
                if (existing.Count > 0)
                    return true;

                string title = mission.Title ?? mission.Id;
                if (title.Length > 96) title = title.Substring(0, 96);
                await incidents.CreateAutomaticallyAsync(auth, new IncidentUpsertRequest
                {
                    Title = "Mission unassignable: " + title,
                    Summary = "Mission " + mission.Id + " stayed unassignable for " + ticks + " assignment passes: " + reason,
                    Status = IncidentStatusEnum.Open,
                    Severity = IncidentSeverityEnum.High,
                    VesselId = mission.VesselId,
                    MissionId = mission.Id,
                    VoyageId = mission.VoyageId,
                    Impact = "The mission waits forever while captains sit idle; this is not a capacity problem.",
                    RootCause = reason,
                    RecoveryNotes = "Give a captain of this tenant the mission's persona and tier, or cancel the mission and re-dispatch it at a tier a captain serves.",
                    DetectedUtc = DateTime.UtcNow
                }, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not open the unassignable-mission incident for " + mission.Id + ": " + ex.Message);
            }
            return true;
        }

        /// <summary>
        /// Name why a mission that some captain could serve still has no idle captain. The wait is recorded as
        /// one <c>mission.waiting_for_captain</c> event when it is first seen and again only when the reason
        /// changes, so a mission that waits for a busy captain says which captains could take it and why each
        /// idle captain cannot.
        /// </summary>
        private async Task RecordCaptainWaitAsync(Mission mission, CancellationToken token)
        {
            try
            {
                List<Captain> roster = await _Database.Captains.EnumerateAsync(token).ConfigureAwait(false);
                string reason = DescribeCaptainWait(_Settings.ModelTier, mission, roster, DateTime.UtcNow);
                if (_CaptainWaitReasons.TryGetValue(mission.Id, out string? previous)
                    && String.Equals(previous, reason, StringComparison.Ordinal))
                    return;
                _CaptainWaitReasons[mission.Id] = reason;

                _Logging.Info(_Header + "mission " + mission.Id + " waits for a captain: " + reason);
                ArmadaEvent evt = new ArmadaEvent(CaptainWaitEventType, "Mission " + mission.Id + " waits for a captain: " + reason);
                EventOwnerScope.ApplyFromMission(evt, mission);
                evt.EntityType = "mission";
                evt.EntityId = mission.Id;
                evt.MissionId = mission.Id;
                evt.VesselId = mission.VesselId;
                evt.VoyageId = mission.VoyageId;
                evt.Payload = JsonSerializer.Serialize(new { missionId = mission.Id, persona = mission.Persona, preferredModel = mission.PreferredModel, reason });
                await _Database.Events.CreateAsync(evt, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not record why mission " + mission.Id + " waits for a captain: " + ex.Message);
            }
        }

        /// <summary>Event recorded when an assignable mission finds no idle captain, naming why.</summary>
        public const string CaptainWaitEventType = "mission.waiting_for_captain";

        /// <summary>
        /// Why a mission has no idle captain: the captains of its tenant the eligibility layer would admit that are
        /// busy, and for each idle captain the eligibility reason that excludes it. Idle captains the eligibility
        /// layer admits but assignment still passed over are counted as held by quarantine, reservation, retry
        /// exclusion or Smart Routing.
        /// </summary>
        /// <param name="tiers">Model tier settings.</param>
        /// <param name="mission">The waiting mission.</param>
        /// <param name="roster">Every captain, in any state.</param>
        /// <param name="nowUtc">The evaluation time.</param>
        /// <returns>One line naming the wait.</returns>
        public static string DescribeCaptainWait(ModelTierSettings tiers, Mission mission, IReadOnlyList<Captain> roster, DateTime nowUtc)
        {
            if (tiers == null) throw new System.ArgumentNullException(nameof(tiers));
            if (mission == null) throw new System.ArgumentNullException(nameof(mission));
            List<Captain> tenant = (roster ?? new List<Captain>())
                .Where(captain => captain != null && CaptainServesTenant(captain, mission.TenantId))
                .ToList();
            List<Captain> idle = tenant.Where(captain => captain.State == CaptainStateEnum.Idle).ToList();
            List<Captain> busy = tenant
                .Where(captain => captain.State != CaptainStateEnum.Idle
                    && PersonaModelListHealth.CanTakeWork(captain, nowUtc)
                    && LegacyCaptainSelector.CouldSelect(tiers, mission, captain))
                .OrderBy(captain => captain.Name, StringComparer.Ordinal)
                .ToList();
            Dictionary<string, string> exclusions = LegacyCaptainSelector.ExplainExclusions(tiers, mission, idle);

            string persona = String.IsNullOrWhiteSpace(mission.Persona) ? "(none)" : mission.Persona!;
            string floor = String.Join(" or ", LegacyCaptainSelector.TierOrderFor(tiers, mission));
            string text = "no idle captain may take persona " + persona + " at tier " + floor
                + (String.IsNullOrWhiteSpace(mission.PreferredModel) ? String.Empty : " (preferredModel " + mission.PreferredModel + ")")
                + "; " + busy.Count + " captain(s) that may take it are busy";
            if (busy.Count > 0)
                text += " (" + String.Join(", ", busy.Take(5).Select(captain => captain.Name + " " + captain.State))
                    + (busy.Count > 5 ? ", ..." : String.Empty) + ")";
            List<string> idleParts = exclusions.Values
                .GroupBy(value => value, StringComparer.Ordinal)
                .OrderBy(group => group.Key, StringComparer.Ordinal)
                .Select(group => group.Count() + " " + group.Key)
                .ToList();
            int held = idle.Count - exclusions.Count;
            if (held > 0) idleParts.Add(held + " admitted but held by quarantine, reservation, retry exclusion or Smart Routing");
            text += "; idle captains: " + (idleParts.Count == 0 ? "none" : String.Join(", ", idleParts));
            // An evaluation never takes a substitute for its requested captain, so name that as the cause.
            if (mission.IsEvaluation && !String.IsNullOrWhiteSpace(mission.RequestedCaptainId))
                text += "; this evaluation waits for its requested captain " + mission.RequestedCaptainId!.Trim();
            return text;
        }

        /// <summary>
        /// Returns why no captain of the mission's tenant, in any state, can ever serve the mission, or null
        /// when at least one could. Quarantine, benching and busy captains are temporary and do not count.
        /// A captain counts when the assignment selector could choose it, so a pinned model is a tier floor and
        /// the persona minimum tier holds even for a captain that runs the pinned model. When Smart Routing is enabled the persona routes apply first, as they do in assignment; the usage
        /// filter is temporary and does not count, so the verdict holds with Smart Routing enabled.
        /// </summary>
        private async Task<string?> DescribeUnassignableByConstructionAsync(Mission mission, CancellationToken token)
        {
            return await DescribeUnassignableByConstructionAsync(_Database, _Settings, mission, token).ConfigureAwait(false);
        }

        /// <summary>
        /// Returns why no captain of the mission's tenant, in any state, can ever serve the mission, or null
        /// when at least one could. Temporary capacity and provider filters do not make work impossible.
        /// </summary>
        /// <param name="database">Database that owns the captain roster.</param>
        /// <param name="settings">Current routing settings.</param>
        /// <param name="mission">Mission to evaluate using its effective persona, preference and assignment request.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The stable configuration reason, or null when assignment can become possible.</returns>
        public static async Task<string?> DescribeUnassignableByConstructionAsync(
            DatabaseDriver database,
            ArmadaSettings settings,
            Mission mission,
            CancellationToken token = default)
        {
            if (database == null) throw new System.ArgumentNullException(nameof(database));
            if (settings == null) throw new System.ArgumentNullException(nameof(settings));
            if (mission == null) throw new System.ArgumentNullException(nameof(mission));

            List<Captain> all = await database.Captains.EnumerateAsync(token).ConfigureAwait(false);
            List<Captain> tenantCaptains = all
                .Where(item => CaptainServesTenant(item, mission.TenantId))
                .ToList();
            if (tenantCaptains.Count == 0)
                return "no captain belongs to the mission's tenant";

            List<Captain> personaCaptains = tenantCaptains.Where(item => CaptainAllowsPersona(item, mission.Persona)).ToList();
            if (personaCaptains.Count == 0)
                return "no captain of the tenant allows persona " + (mission.Persona ?? "(none)");

            personaCaptains = personaCaptains.Where(item => !JudgeChallenge.IsCaptainExcluded(mission, item)).ToList();
            if (personaCaptains.Count == 0)
                return LegacyCaptainSelector.ReasonChallengerExcluded
                    + ": no captain of the tenant that allows Challenger is outside its same-model exclusions";

            UsageRoutingSettings usagePolicy = settings.ModelTier.UsageRouting;
            if (usagePolicy.Enabled)
            {
                personaCaptains = personaCaptains
                    .Where(item => UsageRoutingService.PersonaRoutesAdmit(usagePolicy, mission.Persona, item))
                    .ToList();
                if (personaCaptains.Count == 0)
                    return "the Smart Routing routes for persona " + (mission.Persona ?? "(none)") + " admit no captain of the tenant that allows it";
            }

            // A stored requested captain or fallback tier narrows the pool exactly as assignment does: a requested
            // captain that can take the persona takes the mission once it is free; otherwise only captains at or
            // above the fallback tier may take it, so a floor no captain of the persona reaches is permanent.
            if (RequestedCaptainAssignmentRule.HasRequest(mission))
            {
                string? requestedId = String.IsNullOrWhiteSpace(mission.RequestedCaptainId) ? null : mission.RequestedCaptainId.Trim();
                Captain? requested = requestedId == null ? null : all.FirstOrDefault(item => String.Equals(item.Id, requestedId, StringComparison.Ordinal));
                string? ineligible = requested == null ? null : RequestedCaptainAssignmentRule.DescribeIneligibility(requested, mission.Persona, settings.ModelTier);
                if (requested != null && ineligible == null && CaptainServesTenant(requested, mission.TenantId))
                    return null;

                CaptainTierEnum? floor = mission.Tier ?? (requested != null ? (CaptainTierEnum?)CaptainTierSelector.EffectiveTier(requested) : null);
                if (floor.HasValue)
                {
                    personaCaptains = personaCaptains.Where(item => CaptainTierSelector.EffectiveTier(item) >= floor.Value).ToList();
                    if (personaCaptains.Count == 0)
                    {
                        string requestPart = requestedId == null
                            ? "no captain is requested"
                            : requested == null
                                ? "requested captain " + requestedId + " was not found"
                                : "requested captain " + requestedId + " is " + (ineligible ?? "in another tenant");
                        return requestPart + ", and no captain of the tenant that allows persona " + (mission.Persona ?? "(none)")
                            + " is at or above fallback tier " + floor.Value;
                    }
                }
            }

            if (personaCaptains.Any(item => LegacyCaptainSelector.CouldSelect(settings.ModelTier, mission, item)))
                return null;

            List<CaptainTierEnum> tiers = LegacyCaptainSelector.TierOrderFor(settings.ModelTier, mission);
            return "no captain of the tenant that allows persona " + (mission.Persona ?? "(none)") + " has tier " + String.Join(" or ", tiers);
        }

        private string? ReservationHolderOf(string captainId)
        {
            return _CaptainReservations.TryGetValue(captainId, out string? holder) ? holder : null;
        }

        private async Task<Captain?> FindAvailableCaptainAsync(Mission mission, CancellationToken token, string? requiredCaptainId = null)
        {
            // A stored requested captain or tier goes through RequestedCaptainAssignmentRule, so an empty
            // pool still reaches the rule and the wait is recorded with its reason.
            bool hasRequest = RequestedCaptainAssignmentRule.HasRequest(mission);
            HashSet<string> judgeChainAuthors = await ReadJudgeChainAuthorsAsync(mission, token).ConfigureAwait(false);

            // Only idle captains are eligible for assignment
            List<Captain> idleCaptains = await _Database.Captains.EnumerateByStateAsync(CaptainStateEnum.Idle, token).ConfigureAwait(false);
            if (idleCaptains.Count == 0 && !hasRequest)
                return null;

            List<Captain> assignableCaptains = new List<Captain>();
            Func<Captain, int?> servedContextOf = await ReadServedContextLookupAsync(idleCaptains, token).ConfigureAwait(false);
            foreach (Captain idleCaptain in idleCaptains)
            {
                if (CaptainAssignmentEligibility.Evaluate(mission, idleCaptain, requiredCaptainId, _CaptainQuarantine.IsQuarantined, ReservationHolderOf, servedContextOf) != null)
                    continue;
                assignableCaptains.Add(idleCaptain);
            }

            idleCaptains = assignableCaptains;
            if (idleCaptains.Count == 0 && !hasRequest)
                return null;

            RequestedCaptainAssignmentDecision? request = null;
            UsageRoutingSettings usagePolicy = _Settings.ModelTier.UsageRouting;
            StageSpeedSnapshot? speed = idleCaptains.Count > 1 ? await ReadStageSpeedSnapshotAsync(mission, token).ConfigureAwait(false) : null;
            if (usagePolicy.Enabled)
            {
                // Smart Routing: the Legacy Routing order, filtered by account usage and grouped by the persona's
                // model preference. A requested captain is still honoured unless usage removes it.
                UsageRoutingService usage = UsageRoutingService.For(_Settings);
                if (idleCaptains.Count > 0) await usage.RefreshAsync(usagePolicy, token).ConfigureAwait(false);
                List<Captain> working = await _Database.Captains.EnumerateByStateAsync(CaptainStateEnum.Working, token).ConfigureAwait(false);
                HashSet<string> busy = new HashSet<string>(_CaptainReservations.Keys, StringComparer.OrdinalIgnoreCase);
                foreach (Captain active in working) busy.Add(active.Id);
                DateTime now = DateTime.UtcNow;

                bool narrow = false;
                if (hasRequest)
                {
                    List<Captain> usable = idleCaptains
                        .Where(c => UsageRoutingService.PersonaRoutesAdmit(usagePolicy, mission.Persona, c)
                            && usage.ClassifyCaptain(usagePolicy, mission, c, busy, now).Outcome != UsageRoutingService.OutcomeRemoved)
                        .ToList();
                    request = await DecideRequestedCaptainAsync(mission, usable, "not approved by Smart Routing", token).ConfigureAwait(false);
                    if (request.Outcome == RequestedCaptainOutcomeEnum.AssignRequested)
                    {
                        await RecordRequestedCaptainOutcomeAsync(mission, request, request.Captain, token).ConfigureAwait(false);
                        return request.Captain;
                    }
                    idleCaptains = request.Candidates;
                    narrow = request.Outcome == RequestedCaptainOutcomeEnum.FallbackByTier;
                }

                // The whole roster tells a persona model list waiting for a busy listed captain from one no listed
                // captain can serve; it is read only when the persona names models.
                List<Captain>? roster = UsageRoutingService.FindPersonaModels(usagePolicy, mission.Persona) != null
                    ? await _Database.Captains.EnumerateAsync(token).ConfigureAwait(false)
                    : null;
                UsageRoutingDecision decision = await SmartRoutingSelector.SelectAsync(new SmartRoutingRequest
                {
                    Tiers = _Settings.ModelTier,
                    Policy = usagePolicy,
                    Usage = usage,
                    Mission = mission,
                    Pool = idleCaptains,
                    Roster = roster,
                    BusyCaptainIds = busy,
                    NowUtc = now,
                    NarrowToLowestTier = narrow,
                    Capacity = _CapacityEscalation,
                    WorkText = t => ReadCapacityWorkTextAsync(mission!, t),
                    UseCapacityCache = true,
                    Speed = speed
                }, token).ConfigureAwait(false);

                Captain? usageSelected = PreferNonAuthor(decision.Candidates, judgeChainAuthors);
                await EmitRoutingSpeedAsync(mission, usageSelected, decision.SpeedExplanation, token).ConfigureAwait(false);
                if (usageSelected != null)
                    _Logging.Info(_Header + "smart routing selected captain " + usageSelected.Id + " for mission " + mission.Id + ": " + decision.Reason
                        + (decision.HasPersonaModels ? " (capacity " + decision.Capacity + ", " + decision.CapacitySource + ")" : String.Empty));
                await PersonaModelListHealth.TryEmitAsync(_Database, mission, decision, token).ConfigureAwait(false);
                await RecordRequestedCaptainOutcomeAsync(mission, request ?? new RequestedCaptainAssignmentDecision(),
                    usageSelected, token, decision.Reason).ConfigureAwait(false);
                if (usageSelected == null && decision.LegacyOrder.Count > 0)
                {
                    mission.AssignmentState = MissionAssignmentStateEnum.WaitingForProviderUsage;
                    _Logging.Info(_Header + "smart routing deferred mission " + mission.Id + ": " + decision.Reason);
                }
                return usageSelected;
            }

            if (hasRequest)
            {
                request = await DecideRequestedCaptainAsync(mission, idleCaptains, null, token).ConfigureAwait(false);
                if (request.Outcome == RequestedCaptainOutcomeEnum.AssignRequested)
                {
                    await RecordRequestedCaptainOutcomeAsync(mission, request, request.Captain, token).ConfigureAwait(false);
                    return request.Captain;
                }
                idleCaptains = request.Candidates;
            }

            Captain? selected = idleCaptains.Count == 0
                ? null
                : SelectByModelAndPersona(mission, idleCaptains, request != null && request.Outcome == RequestedCaptainOutcomeEnum.FallbackByTier, judgeChainAuthors, speed);
            if (selected != null && speed != null)
                await EmitRoutingSpeedAsync(mission, selected,
                    LegacyCaptainSelector.ExplainSpeed(_Settings.ModelTier, mission, idleCaptains, selected, speed), token).ConfigureAwait(false);
            await RecordRequestedCaptainOutcomeAsync(mission, request ?? new RequestedCaptainAssignmentDecision(), selected, token).ConfigureAwait(false);
            return selected;
        }

        // Legacy Routing over a gated pool; the selector is shared with Smart Routing's ordering. A Judge prefers an
        // admitted captain that wrote no earlier stage of its chain and takes an author only when none is admitted.
        private Captain? SelectByModelAndPersona(Mission mission, List<Captain> idleCaptains, bool narrowToLowestTier, HashSet<string>? chainAuthors = null, StageSpeedSnapshot? speed = null)
        {
            if (chainAuthors != null && chainAuthors.Count > 0)
            {
                Dictionary<string, string> excluded = LegacyCaptainSelector.ExplainExclusions(_Settings.ModelTier, mission, idleCaptains);
                List<Captain> independent = idleCaptains
                    .Where(item => !excluded.ContainsKey(item.Id) && !chainAuthors.Contains(item.Id))
                    .ToList();
                Captain? preferred = independent.Count == 0 ? null : LegacyCaptainSelector.Select(_Settings.ModelTier, mission, independent, narrowToLowestTier, n => Random.Shared.Next(n), speed);
                if (preferred != null) return preferred;
            }
            return LegacyCaptainSelector.Select(_Settings.ModelTier, mission, idleCaptains, narrowToLowestTier, n => Random.Shared.Next(n), speed);
        }

        // The first candidate that is not a chain author, or the first candidate when every one is an author.
        private static Captain? PreferNonAuthor(List<Captain> candidates, HashSet<string> chainAuthors)
        {
            if (candidates.Count == 0) return null;
            if (chainAuthors.Count == 0) return candidates[0];
            return candidates.FirstOrDefault(item => !chainAuthors.Contains(item.Id)) ?? candidates[0];
        }

        /// <summary>Event recorded when a Judge stage is assigned, naming whether the captain wrote an earlier stage of its chain.</summary>
        public const string JudgeAssignedEventType = "mission.judge_assigned";

        /// <summary>
        /// Event recorded when a Judge verdict is refused by a mechanical format check and the Judge re-runs in place. It names the
        /// refused verdict, the refused captain, the check's reason code and reason text, and that the re-run does not use the recovery budget.
        /// </summary>
        public const string JudgeReRunRequestedEventType = "mission.judge_rerun_requested";

        // Captains that ran an earlier non-Judge stage of the mission's dependency chain. Empty for a mission that is not
        // a Judge, so only a Judge stage is routed by author.
        private async Task<HashSet<string>> ReadJudgeChainAuthorsAsync(Mission mission, CancellationToken token)
        {
            HashSet<string> authors = new HashSet<string>(StringComparer.Ordinal);
            if (!String.Equals(mission.Persona, "Judge", StringComparison.OrdinalIgnoreCase)) return authors;
            HashSet<string> visited = new HashSet<string>(StringComparer.Ordinal) { mission.Id };
            string? nextId = mission.DependsOnMissionId;
            while (!String.IsNullOrWhiteSpace(nextId) && visited.Count <= 64 && visited.Add(nextId))
            {
                Mission? earlier = await _Database.Missions.ReadAsync(nextId, token).ConfigureAwait(false);
                if (earlier == null) break;
                if (!String.Equals(earlier.Persona, "Judge", StringComparison.OrdinalIgnoreCase))
                {
                    if (!String.IsNullOrWhiteSpace(earlier.CaptainId)) authors.Add(earlier.CaptainId);
                    ProductionFactPage<MissionAttemptProvenance> attempts =
                        await _Database.MissionAttempts.EnumerateByMissionAsync(earlier.TenantId, earlier.Id, 100, token).ConfigureAwait(false);
                    foreach (MissionAttemptProvenance attempt in attempts.Items)
                        if (!String.IsNullOrWhiteSpace(attempt.CaptainId)) authors.Add(attempt.CaptainId);
                }
                nextId = earlier.DependsOnMissionId;
            }
            return authors;
        }

        // Records on the assignment whether the Judge captain wrote an earlier stage of its chain.
        private async Task RecordJudgeAssignmentAsync(Mission mission, Captain captain, CancellationToken token)
        {
            if (!String.Equals(mission.Persona, "Judge", StringComparison.OrdinalIgnoreCase)) return;
            try
            {
                HashSet<string> authors = await ReadJudgeChainAuthorsAsync(mission, token).ConfigureAwait(false);
                bool isAuthor = authors.Contains(captain.Id);
                ArmadaEvent evt = new ArmadaEvent(JudgeAssignedEventType,
                    "Judge mission " + mission.Id + " assigned to captain " + captain.Id
                    + (isAuthor ? ", which wrote an earlier stage of its chain." : ", which wrote no earlier stage of its chain."));
                EventOwnerScope.ApplyFromMission(evt, mission);
                evt.EntityType = "mission";
                evt.EntityId = mission.Id;
                evt.MissionId = mission.Id;
                evt.VesselId = mission.VesselId;
                evt.VoyageId = mission.VoyageId;
                evt.CaptainId = captain.Id;
                evt.Payload = JsonSerializer.Serialize(new { missionId = mission.Id, captainId = captain.Id, isChainAuthor = isAuthor, chainAuthorCount = authors.Count });
                await _Database.Events.CreateAsync(evt, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not record the Judge assignment of mission " + mission.Id + ": " + ex.Message);
            }
        }

        private async Task<RequestedCaptainAssignmentDecision> DecideRequestedCaptainAsync(
            Mission mission,
            List<Captain> pool,
            string? poolExclusionLabel,
            CancellationToken token)
        {
            Captain? requested = null;
            string? unavailable = null;
            if (!String.IsNullOrWhiteSpace(mission.RequestedCaptainId))
            {
                requested = await _Database.Captains.ReadAsync(mission.RequestedCaptainId.Trim(), token).ConfigureAwait(false);
                if (requested != null)
                    unavailable = DescribeRequestedCaptainUnavailability(mission, requested, pool, poolExclusionLabel);
            }

            RequestedCaptainAssignmentDecision decision = RequestedCaptainAssignmentRule.Decide(mission, requested, unavailable, pool);
            decision.RequestedCaptainCode = requested == null
                ? (String.IsNullOrWhiteSpace(mission.RequestedCaptainId) ? null : RequestedCaptainAssignmentRule.NotFoundCode)
                : RequestedCaptainAssignmentRule.EvaluateIneligibility(requested, mission.Persona, _Settings.ModelTier)?.Code;
            return decision;
        }

        // Names the gate that keeps a requested captain from this mission, or null when none does. The
        // checks mirror the assignable-pool gates so the recorded reason matches the real exclusion.
        private string? DescribeRequestedCaptainUnavailability(Mission mission, Captain requested, List<Captain> pool, string? poolExclusionLabel)
        {
            string? ineligible = RequestedCaptainAssignmentRule.DescribeIneligibility(
                requested, mission.Persona, _Settings.ModelTier);
            if (ineligible != null) return ineligible;
            if (_CaptainQuarantine.IsQuarantined(requested)) return "quarantined";
            if (requested.State != CaptainStateEnum.Idle) return "busy (" + requested.State + ")";
            if (!CaptainServesTenant(requested, mission.TenantId))
                return "in another tenant";
            if (IsExcludedForAssignment(mission, requested)) return "excluded after a policy refusal";
            if (IsCaptainOnRetrySkipList(mission.RetrySkipCaptainIds, requested.Id)) return "on the mission's retry skip list";
            if (_CaptainReservations.TryGetValue(requested.Id, out string? holder)
                && !String.Equals(holder, mission.Id, StringComparison.Ordinal))
                return "reserved by mission " + holder;
            if (!pool.Any(c => String.Equals(c.Id, requested.Id, StringComparison.Ordinal)))
                return poolExclusionLabel ?? "not assignable";
            return null;
        }

        // Record the selection inputs on the existing choice event. This precedes reservation and launch;
        // mission attempts remain the authority for which captain actually ran. Unchanged waits are deduplicated.
        private async Task RecordRequestedCaptainOutcomeAsync(Mission mission, RequestedCaptainAssignmentDecision decision, Captain? selected, CancellationToken token, string? routingReason = null)
        {
            if (decision.Outcome == RequestedCaptainOutcomeEnum.NotRequested && selected == null) return;
            CaptainRankingFactors? factors = selected == null ? null : LegacyCaptainSelector.RankingFactors(_Settings.ModelTier, mission, selected);
            string routingMode = _Settings.ModelTier.UsageRouting.Enabled ? "Smart" : "Legacy";
            string reason = !String.IsNullOrWhiteSpace(routingReason) ? routingReason!
                : decision.Outcome == RequestedCaptainOutcomeEnum.AssignRequested ? "Eligible requested captain"
                : "Shared tier, capability and preference order";
            string message;
            if (selected != null)
                message = decision.Reason + " Selected captain " + selected.Id + ".";
            else if (decision.Outcome == RequestedCaptainOutcomeEnum.WaitForTier
                || decision.Outcome == RequestedCaptainOutcomeEnum.WaitForRequested)
                message = decision.Reason;
            else
                message = decision.Reason + " No eligible idle captain passed persona and model routing; waiting.";

            message += " Routing=" + routingMode + "; tier=" + (factors?.Tier.ToString() ?? "none")
                + "; hint=" + (mission.CapabilityHint ?? "none") + "; rank=" + (factors?.PreferenceRank.ToString() ?? "none")
                + "; " + reason + ".";
            if (_RequestedCaptainNotices.TryGetValue(mission.Id, out string? previous)
                && String.Equals(previous, message, StringComparison.Ordinal))
                return;
            _RequestedCaptainNotices[mission.Id] = message;

            _Logging.Info(_Header + "mission " + mission.Id + " requested captain: " + message);
            try
            {
                ArmadaEvent evt = new ArmadaEvent(RequestedCaptainAssignmentRule.EventType, message);
                evt.TenantId = mission.TenantId;
                evt.UserId = mission.UserId;
                evt.EntityType = "mission";
                evt.EntityId = mission.Id;
                evt.MissionId = mission.Id;
                evt.VesselId = mission.VesselId;
                evt.VoyageId = mission.VoyageId;
                evt.CaptainId = selected?.Id;
                evt.Payload = JsonSerializer.Serialize(new
                {
                    outcome = decision.Outcome.ToString(),
                    code = decision.RequestedCaptainCode,
                    requestedCaptainId = decision.RequestedCaptainId,
                    persona = mission.Persona,
                    fallbackTier = decision.FallbackTier?.ToString(),
                    selectedCaptainId = selected?.Id,
                    selectedModel = selected?.Model,
                    routingMode,
                    capabilityHint = mission.CapabilityHint,
                    personaMinimumTier = _Settings.ModelTier.MinimumTierForPersona(mission.Persona).ToString(),
                    preferredModel = mission.PreferredModel,
                    ranking = factors,
                    reason = String.IsNullOrWhiteSpace(decision.Reason) ? reason : decision.Reason + " " + reason,
                    selectionOnly = true
                });
                await _Database.Events.CreateAsync(evt, token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _RequestedCaptainNotices.TryRemove(mission.Id, out string? _);
                _Logging.Warn(_Header + "could not record requested-captain event for mission " + mission.Id + ": " + ex.Message);
            }
        }

        /// <summary>
        /// Determine whether a dependent pipeline mission has had upstream handoff context applied.
        /// The handoff path stamps the downstream mission with the dependency's branch name,
        /// so branch equality is used as the minimum readiness signal before launch.
        /// </summary>
        /// <summary>
        /// True for the personas whose deliverable is a plan, never code: the Product Manager and
        /// the Architect.
        /// </summary>
        /// <param name="persona">Persona name.</param>
        /// <returns>True for a planner persona.</returns>
        public static bool IsPlannerPersona(string? persona)
        {
            if (String.IsNullOrWhiteSpace(persona)) return false;
            return String.Equals(persona, "Architect", StringComparison.OrdinalIgnoreCase)
                || String.Equals(persona, "Product Manager", StringComparison.OrdinalIgnoreCase)
                || String.Equals(persona, "ProductManager", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// The reason prefix a planner stage carries when it committed behaviour instead of a plan.
        /// </summary>
        public const string PlannerCommittedCodeReason = "planner_committed_code";

        // Classify what the planner itself changed by the same rule the rescue evaluator applies to a
        // rescue's diff (ChangeSubstanceClassifier over the paths). A documentation-only change is a
        // plan; a substantive one fails the planner here, before any fan-out worker is created
        // against a base that lacks it. Only the planner's own change counts: a planner started from
        // a recovery tip inherits that tip's code, and that code is not planner-authored.
        private async Task<bool> FailPlannerThatCommittedCodeAsync(Mission planner, CancellationToken token)
        {
            PlannerStageChange change = await ReadPlannerStageChangeAsync(planner, token).ConfigureAwait(false);
            IReadOnlyList<string> changedPaths = change.Paths;
            if (ChangeSubstanceClassifier.Classify(changedPaths) != ChangeSubstanceEnum.Substantive)
                return false;

            List<string> named = new List<string>();
            foreach (string path in changedPaths)
            {
                if (named.Count >= 6) break;
                named.Add(path);
            }
            string fileList = String.Join(", ", named) + (changedPaths.Count > named.Count ? " (+" + (changedPaths.Count - named.Count) + " more)" : String.Empty);
            string reason = PlannerCommittedCodeReason + ": the " + planner.Persona + " stage committed " + changedPaths.Count
                + " file(s) that carry behaviour (" + fileList + "). A planner emits a plan; code committed here strands every fan-out worker below it, "
                + "because they are cut without this commit by design. The commit"
                + (String.IsNullOrWhiteSpace(planner.CommitHash) ? String.Empty : " " + planner.CommitHash)
                + " on branch " + (planner.BranchName ?? "(none)")
                + " is preserved for an operator to keep under a recover/ ref and re-dispatch Worker-first."
                + (change.Evidence == PlannerStageStartUnresolved
                    ? " The planner's start commit could not be resolved, so these paths are measured against the target branch and may include changes it inherited."
                    : String.Empty);

            _Logging.Warn(_Header + "mission " + planner.Id + " " + reason);

            planner.Status = MissionStatusEnum.Failed;
            planner.FailureReason = reason;
            planner.CompletedUtc = DateTime.UtcNow;
            planner.LastUpdateUtc = DateTime.UtcNow;
            await MissionStatusWrites.WriteAsync(_Database.Missions, planner, _Logging, token).ConfigureAwait(false);
            await MissionAttemptFactRecorder.RecordAsync(_Database, planner, MissionAttemptFactTypeEnum.Failed,
                PlannerCommittedCodeReason, _Logging, token).ConfigureAwait(false);

            try
            {
                ArmadaEvent evt = new ArmadaEvent("mission.planner_committed_code",
                    "Planner stage " + planner.Id + " (" + planner.Persona + ") committed " + changedPaths.Count + " behaviour-carrying file(s); fan-out stopped.");
                evt.TenantId = planner.TenantId;
                evt.UserId = planner.UserId;
                evt.EntityType = "mission";
                evt.EntityId = planner.Id;
                evt.MissionId = planner.Id;
                evt.VesselId = planner.VesselId;
                evt.VoyageId = planner.VoyageId;
                evt.Payload = JsonSerializer.Serialize(new { persona = planner.Persona, changedFiles = changedPaths, commit = planner.CommitHash, branch = planner.BranchName, stageStartCommit = change.StartCommit, evidence = change.Evidence });
                await _Database.Events.CreateAsync(evt, token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not record planner_committed_code event for mission " + planner.Id + ": " + ex.Message);
            }

            return true;
        }

        // Evidence codes for how a planner's own change was measured.
        private const string PlannerStageUnchanged = "stage_head_equals_start";
        private const string PlannerStageCommitDiff = "stage_start_to_head";
        private const string PlannerStageTargetDiff = "target_branch_diff";
        private const string PlannerStageStartUnresolved = "stage_start_unresolved";

        /// <summary>The part of the Judge re-run event payload that names the re-run cause.</summary>
        private sealed class JudgeReRunRequestedPayload
        {
            /// <summary>The re-run reason code.</summary>
            public string? ReasonCode { get; set; }
        }

        /// <summary>What a planner stage itself changed, and how that was measured.</summary>
        private sealed class PlannerStageChange
        {
            internal IReadOnlyList<string> Paths { get; set; } = Array.Empty<string>();
            internal string Evidence { get; set; } = PlannerStageStartUnresolved;
            internal string? StartCommit { get; set; } = null;
        }

        // Measure the planner's change from the commit its dock was provisioned at to its final
        // commit. A planner cut from the target branch has no inherited change, so its captured diff
        // against the target is already its own. A planner cut from any other start whose start
        // commit cannot be resolved keeps the target diff and fails closed: inherited code is then
        // indistinguishable from planner code, and the reason says so.
        private async Task<PlannerStageChange> ReadPlannerStageChangeAsync(Mission planner, CancellationToken token)
        {
            IReadOnlyList<string> targetDiffPaths = DiffPathExtractor.ExtractChangedPaths(planner.DiffSnapshot);
            string? startCommit = await ResolvePlannerStageStartCommitAsync(planner, token).ConfigureAwait(false);
            string? headCommit = String.IsNullOrWhiteSpace(planner.CommitHash) ? null : planner.CommitHash.Trim();

            if (startCommit != null && headCommit != null)
            {
                if (String.Equals(startCommit, headCommit, StringComparison.OrdinalIgnoreCase))
                    return new PlannerStageChange { Evidence = PlannerStageUnchanged, StartCommit = startCommit };

                string? repoPath = null;
                if (!String.IsNullOrWhiteSpace(planner.VesselId))
                {
                    Vessel? vessel = await _Database.Vessels.ReadAsync(planner.VesselId!, token).ConfigureAwait(false);
                    repoPath = vessel?.LocalPath;
                }
                if (_Git != null && !String.IsNullOrWhiteSpace(repoPath))
                {
                    ChangedPathsRead read = await _Git.ReadChangedPathsBetweenCommitsAsync(repoPath!, startCommit, headCommit, token).ConfigureAwait(false);
                    if (read.Available)
                        return new PlannerStageChange { Paths = read.Paths, Evidence = PlannerStageCommitDiff, StartCommit = startCommit };
                    _Logging.Warn(_Header + "planner " + planner.Id + " stage change unreadable: " + read.FormatReason());
                }
            }

            bool cutFromTarget = String.IsNullOrWhiteSpace(planner.StartFromRef) && String.IsNullOrWhiteSpace(planner.DependsOnMissionId);
            return new PlannerStageChange
            {
                Paths = targetDiffPaths,
                Evidence = cutFromTarget ? PlannerStageTargetDiff : PlannerStageStartUnresolved,
                StartCommit = startCommit
            };
        }

        // The start ref a planner's fan-out workers are cut from: none for a planner cut from the
        // target branch (workers take the current target), otherwise the planner's provisioned
        // start commit, or its own start ref when the commit cannot be resolved.
        private async Task<string?> ResolvePlannerFanOutStartRefAsync(Mission planner, CancellationToken token)
        {
            if (String.IsNullOrWhiteSpace(planner.StartFromRef) && String.IsNullOrWhiteSpace(planner.DependsOnMissionId))
                return null;
            string? startCommit = await ResolvePlannerStageStartCommitAsync(planner, token).ConfigureAwait(false);
            if (startCommit != null) return startCommit;
            return String.IsNullOrWhiteSpace(planner.StartFromRef) ? null : planner.StartFromRef.Trim();
        }

        // The commit a planner's dock was provisioned at, read through the one stage-start rule.
        private async Task<string?> ResolvePlannerStageStartCommitAsync(Mission planner, CancellationToken token)
        {
            MissionStageStartCommit? start = await MissionStageStartCommitResolver.ResolveAsync(
                _Database, _Settings.LogDirectory, planner, _Logging, token).ConfigureAwait(false);
            return start?.Commit;
        }

        private static bool IsPipelineHandoffPrepared(Mission mission, Mission dependency)
        {
            if (mission == null || dependency == null) return false;
            if (String.IsNullOrEmpty(mission.DependsOnMissionId)) return true;

            if (String.Equals(dependency.Persona, "Architect", StringComparison.OrdinalIgnoreCase))
            {
                return !String.IsNullOrEmpty(mission.Description) &&
                    mission.Description.Contains(ArchitectHandoffMarker, StringComparison.Ordinal);
            }

            // If the dependency never had a branch, there is no stronger handoff signal
            // available here; fall back to allowing assignment.
            if (String.IsNullOrEmpty(dependency.BranchName)) return true;

            return String.Equals(mission.BranchName, dependency.BranchName, StringComparison.Ordinal);
        }

        private async Task<bool> ShouldDeferArchitectSequencedMissionAsync(Mission mission, CancellationToken token)
        {
            if (mission == null) return false;
            if (!String.Equals(mission.Persona, "Worker", StringComparison.OrdinalIgnoreCase)) return false;
            if (String.IsNullOrEmpty(mission.VoyageId)) return false;
            if (String.IsNullOrEmpty(mission.Description)) return false;

            string description = mission.Description.ToLowerInvariant();
            bool requestsDeferredExecution =
                description.Contains("after both implementation missions complete") ||
                description.Contains("sequential after both implementation missions") ||
                description.Contains("after the implementation missions land") ||
                description.Contains("after the implementation details are settled") ||
                description.Contains("after implementation details are settled") ||
                description.Contains("after the implementation details are finalized");

            if (!requestsDeferredExecution) return false;

            List<Mission> voyageMissions = await _Database.Missions.EnumerateByVoyageAsync(mission.VoyageId, token).ConfigureAwait(false);
            return voyageMissions.Any(m =>
                m.Id != mission.Id &&
                String.Equals(m.Persona, "Worker", StringComparison.OrdinalIgnoreCase) &&
                m.Status != MissionStatusEnum.Complete &&
                m.Status != MissionStatusEnum.WorkProduced &&
                m.Status != MissionStatusEnum.Failed &&
                m.Status != MissionStatusEnum.Cancelled &&
                m.Status != MissionStatusEnum.LandingFailed);
        }

        /// <summary>
        /// Surface a landing handoff that threw. A mission still WorkProduced with no active merge entry has no
        /// landing path, so it moves to LandingFailed with the reason on the mission, where retry-landing
        /// recovers it. A mission that moved on, or that already has an active entry, is left alone.
        /// </summary>
        private async Task RecordLandingHandoffFailureAsync(string missionId, string failure, CancellationToken token)
        {
            try
            {
                Mission? current = await _Database.Missions.ReadAsync(missionId, token).ConfigureAwait(false);
                if (current == null || current.Status != MissionStatusEnum.WorkProduced) return;

                List<MergeEntry> entries = await _Database.MergeEntries.EnumerateAsync(token).ConfigureAwait(false);
                if (entries.Any(entry => String.Equals(entry.MissionId, missionId, StringComparison.Ordinal) && !MergeStatusRules.IsTerminal(entry.Status))) return;

                current.Status = MissionStatusEnum.LandingFailed;
                current.FailureReason = LandingHandoffFailedPrefix + failure;
                current.CompletedUtc = DateTime.UtcNow;
                current.LastUpdateUtc = DateTime.UtcNow;
                if (!await _Database.Missions.TryUpdateIfStatusAsync(current, MissionStatusEnum.WorkProduced, token).ConfigureAwait(false)) return;

                _Logging.Warn(_Header + "mission " + missionId + " landing handoff failed, status set to LandingFailed: " + failure);
                await MissionAttemptFactRecorder.RecordAsync(_Database, current, MissionAttemptFactTypeEnum.Failed, "landing_handoff_failed", _Logging, token).ConfigureAwait(false);

                ArmadaEvent evt = new ArmadaEvent("mission.landing_failed", "Landing failed: " + current.Title)
                {
                    TenantId = current.TenantId,
                    UserId = current.UserId,
                    EntityType = "mission",
                    EntityId = current.Id,
                    MissionId = current.Id,
                    CaptainId = current.CaptainId,
                    VesselId = current.VesselId,
                    VoyageId = current.VoyageId,
                    Payload = System.Text.Json.JsonSerializer.Serialize(new { missionId = current.Id, reason = current.FailureReason })
                };
                await _Database.Events.CreateAsync(evt, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception recordEx)
            {
                _Logging.Warn(_Header + "could not record the landing handoff failure for mission " + missionId + ": " + recordEx.Message);
            }
        }

        private async Task<Mission> RequireHeldMissionAsync(string missionId, string operatorName, string reason, CancellationToken token)
        {
            if (String.IsNullOrWhiteSpace(missionId)) throw new ArgumentNullException(nameof(missionId));
            if (String.IsNullOrWhiteSpace(operatorName)) throw new ArgumentException("An operator name is required to act on an operator review hold.", nameof(operatorName));
            if (String.IsNullOrWhiteSpace(reason)) throw new ArgumentException("A reason is required to act on an operator review hold.", nameof(reason));

            Mission? mission = await _Database.Missions.ReadAsync(missionId, token).ConfigureAwait(false);
            if (mission == null) throw new InvalidOperationException("Mission not found: " + missionId);
            if (!mission.HeldForOperatorReview)
            {
                throw new InvalidOperationException("Mission " + missionId + " is not held for operator review.");
            }

            return mission;
        }

        private static void ClearOperatorReviewHold(Mission mission)
        {
            mission.HeldForOperatorReview = false;
            mission.HeldForOperatorReviewReason = null;
        }

        private async Task RecordHoldEventAsync(
            Mission mission,
            string eventType,
            string message,
            string operatorName,
            string reason,
            string heldReason,
            CancellationToken token)
        {
            ArmadaEvent evt = new ArmadaEvent
            {
                TenantId = mission.TenantId,
                UserId = mission.UserId,
                EventType = eventType,
                EntityType = "mission",
                EntityId = mission.Id,
                MissionId = mission.Id,
                CaptainId = mission.CaptainId,
                VesselId = mission.VesselId,
                VoyageId = mission.VoyageId,
                Message = message,
                Payload = System.Text.Json.JsonSerializer.Serialize(new
                {
                    missionId = mission.Id,
                    operatorName,
                    reason,
                    heldReason
                })
            };
            await _Database.Events.CreateAsync(evt, token).ConfigureAwait(false);
        }

        private async Task<Mission> RequireReviewMissionAsync(string missionId, CancellationToken token)
        {
            Mission? mission = await _Database.Missions.ReadAsync(missionId, token).ConfigureAwait(false);
            if (mission == null) throw new InvalidOperationException("Mission not found: " + missionId);
            if (!MissionStateMachine.AwaitsReviewDecision(mission))
            {
                throw new InvalidOperationException("Mission " + missionId + " is not waiting for an explicit review decision.");
            }

            return mission;
        }

        private async Task<Dock?> ReadMissionDockAsync(Mission mission, CancellationToken token)
        {
            if (mission == null) throw new ArgumentNullException(nameof(mission));
            if (String.IsNullOrEmpty(mission.DockId)) return null;

            return !String.IsNullOrEmpty(mission.TenantId)
                ? await _Database.Docks.ReadAsync(mission.TenantId, mission.DockId, token).ConfigureAwait(false)
                : await _Database.Docks.ReadAsync(mission.DockId, token).ConfigureAwait(false);
        }

        private async Task ReclaimMissionDockAsync(string dockId, CancellationToken token)
        {
            if (String.IsNullOrEmpty(dockId)) return;

            Dock? expectedDock = null;
            try
            {
                expectedDock = await _Database.Docks.ReadAsync(dockId, token).ConfigureAwait(false);
                await _Docks.ReclaimAsync(dockId, token: token).ConfigureAwait(false);
            }
            catch (Exception reclaimEx)
            {
                _Logging.Warn(_Header + "error reclaiming dock " + dockId + ": " + reclaimEx.Message);
                return;
            }
            if (expectedDock?.HostCheckout == null) return;
            Dock? removedDock = await _Database.Docks.ReadAsync(dockId, token).ConfigureAwait(false);
            if (!HarborRemovalIsConfirmed(expectedDock, removedDock) || removedDock == null) return;
            string? missionId = removedDock.HostCheckoutLifecycle?.MissionId
                ?? removedDock.GitAnchorsSnapshot?.MissionId;
            if (String.IsNullOrWhiteSpace(missionId)) return;
            Mission? mission = !String.IsNullOrWhiteSpace(removedDock.TenantId)
                ? await _Database.Missions.ReadAsync(removedDock.TenantId!, missionId, token).ConfigureAwait(false)
                : null;
            if (mission == null) mission = await _Database.Missions.ReadAsync(missionId, token).ConfigureAwait(false);
            if (mission != null)
                await ClearHarborProvisionAttemptAfterConfirmedReclaimAsync(mission, removedDock, token).ConfigureAwait(false);
        }

        private async Task ApplyConditionalFeedbackToNextStagesAsync(Mission mission, string reviewComment, CancellationToken token)
        {
            if (String.IsNullOrEmpty(mission.VoyageId)) return;

            List<Mission> voyageMissions = await _Database.Missions.EnumerateByVoyageAsync(mission.VoyageId, token).ConfigureAwait(false);
            foreach (Mission next in voyageMissions)
            {
                if (next.DependsOnMissionId != mission.Id) continue;
                if (next.Status != MissionStatusEnum.Pending) continue;

                if (_Database.MissionNotes != null)
                {
                    await _Database.MissionNotes.UpsertAsync(new MissionNote(next.Id, MissionNoteKindEnum.ReviewerGuidance,
                        MissionNoteRenderer.ReviewerGuidanceKey, BuildReviewerGuidanceContent(reviewComment)), token).ConfigureAwait(false);
                    continue;
                }

                next.Description = ApplyReviewerGuidance(next.Description, reviewComment);
                next.LastUpdateUtc = DateTime.UtcNow;
                await _Database.Missions.UpdateAsync(next, token).ConfigureAwait(false);
            }
        }

        private static string BuildReviewerGuidanceContent(string reviewComment)
        {
            return "## Reviewer Guidance (from prior stage approval)\n" +
                reviewComment.Trim() + "\n\n" +
                "The previous stage was conditionally approved with the guidance above. Take it into account as you carry out this stage.\n";
        }

        private static string ApplyReviewerGuidance(string? description, string reviewComment)
        {
            string existing = description ?? String.Empty;
            int markerIndex = existing.IndexOf(ReviewerGuidanceMarker, StringComparison.Ordinal);
            if (markerIndex >= 0)
            {
                existing = existing.Substring(0, markerIndex).TrimEnd();
            }

            string guidanceSection = ReviewerGuidanceMarker + "\n" + BuildReviewerGuidanceContent(reviewComment);

            if (String.IsNullOrWhiteSpace(existing))
            {
                return guidanceSection;
            }

            return existing.TrimEnd() + "\n\n---\n\n" + guidanceSection;
        }

        /// <summary>
        /// Resolve and persist the preferred captain and fallback tier for a mission from (in order) an
        /// explicit value already set, the voyage-level override for the mission's persona, or the persona's
        /// default captain. A dangling captain reference is left as-is and degrades to normal routing at
        /// assignment time. Best-effort: never throws for a missing persona/voyage.
        /// </summary>
        private async Task ResolvePreferredCaptainAsync(Mission mission, CancellationToken token)
        {
            if (mission == null) return;
            if (!String.IsNullOrEmpty(mission.RequestedCaptainId)) return;
            if (String.IsNullOrEmpty(mission.Persona)) return;

            List<CaptainAssignmentOverride> overrides = await ReadVoyageCaptainOverridesAsync(mission.VoyageId, token).ConfigureAwait(false);
            CaptainAssignmentOverride? chosen = SelectCaptainOverride(overrides, mission.Persona);
            string? personaDefaultCaptainId = null;
            if (chosen == null || String.IsNullOrWhiteSpace(chosen.CaptainId))
            {
                Persona? persona = await ReadPersonaByNameAsync(mission, mission.Persona, token).ConfigureAwait(false);
                personaDefaultCaptainId = persona?.DefaultCaptainId;
            }

            RequestedCaptainResolution resolution = RequestedCaptainAssignmentRule.ResolveRequest(chosen, personaDefaultCaptainId);
            string? resolvedCaptainId = resolution.CaptainId;
            CaptainTierEnum? resolvedTier = resolution.FallbackTier;

            if (String.IsNullOrEmpty(resolvedCaptainId) && resolvedTier == null) return;

            bool changed = false;
            if (!String.IsNullOrEmpty(resolvedCaptainId))
            {
                mission.RequestedCaptainId = resolvedCaptainId;
                changed = true;
            }

            if (mission.Tier == null)
            {
                if (resolvedTier != null)
                {
                    mission.Tier = resolvedTier;
                    changed = true;
                }
                else if (!String.IsNullOrEmpty(mission.RequestedCaptainId))
                {
                    CaptainTierEnum? preferredTier = await CaptainEffectiveTierAsync(mission.RequestedCaptainId, token).ConfigureAwait(false);
                    if (preferredTier != null)
                    {
                        mission.Tier = preferredTier;
                        changed = true;
                    }
                }
            }

            if (changed)
            {
                mission.LastUpdateUtc = DateTime.UtcNow;
                await _Database.Missions.UpdateAsync(mission, token).ConfigureAwait(false);
            }
        }

        private async Task<Persona?> ReadPersonaByNameAsync(Mission mission, string personaName, CancellationToken token)
        {
            OwnedRecordLookup<Persona> lookup = await ReadUsablePersonaAsync(
                _Database, mission.TenantId, mission.UserId, personaName, token).ConfigureAwait(false);
            if (lookup.WasRefused)
                _Logging.Warn(_Header + "mission " + mission.Id + " names persona '" + personaName + "' that its owner may not use -- persona not applied");
            return lookup.Record;
        }

        /// <summary>
        /// Read the persona record that applies to a mission's owner: its own tenant's record first, then a
        /// shared one. Another user's private persona never shapes the mission. Assignment and the dispatch
        /// preview both read the persona through this rule.
        /// </summary>
        /// <param name="database">Database driver.</param>
        /// <param name="ownerTenantId">The mission owner's tenant.</param>
        /// <param name="ownerUserId">The mission owner's user.</param>
        /// <param name="personaName">Persona name.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The lookup, which names a refusal when the only record belongs to someone else.</returns>
        public static async Task<OwnedRecordLookup<Persona>> ReadUsablePersonaAsync(
            DatabaseDriver database,
            string? ownerTenantId,
            string? ownerUserId,
            string personaName,
            CancellationToken token = default)
        {
            if (database == null) throw new ArgumentNullException(nameof(database));
            return await OwnedRecordScope.ReadUsableByNameAsync(
                ownerTenantId,
                ownerUserId,
                personaName,
                () => database.Personas.EnumerateAsync(token),
                record => record.Name).ConfigureAwait(false);
        }

        private async Task<CaptainTierEnum?> CaptainEffectiveTierAsync(string captainId, CancellationToken token)
        {
            if (String.IsNullOrEmpty(captainId)) return null;
            Captain? captain = await _Database.Captains.ReadAsync(captainId, token).ConfigureAwait(false);
            if (captain == null) return null;
            return CaptainTierSelector.EffectiveTier(captain);
        }

        private async Task<List<CaptainAssignmentOverride>> ReadVoyageCaptainOverridesAsync(string? voyageId, CancellationToken token)
        {
            if (String.IsNullOrEmpty(voyageId)) return new List<CaptainAssignmentOverride>();
            Voyage? voyage = await _Database.Voyages.ReadAsync(voyageId, token).ConfigureAwait(false);
            if (voyage == null) return new List<CaptainAssignmentOverride>();
            return DeserializeCaptainOverrides(voyage.CaptainOverridesJson);
        }

        /// <summary>
        /// Deserialize a voyage's captain-override JSON into a list. Returns an empty list for null, empty, or
        /// malformed input rather than throwing.
        /// </summary>
        public static List<CaptainAssignmentOverride> DeserializeCaptainOverrides(string? json)
        {
            if (String.IsNullOrWhiteSpace(json)) return new List<CaptainAssignmentOverride>();
            try
            {
                List<CaptainAssignmentOverride>? parsed = JsonSerializer.Deserialize<List<CaptainAssignmentOverride>>(json);
                return parsed ?? new List<CaptainAssignmentOverride>();
            }
            catch (JsonException)
            {
                return new List<CaptainAssignmentOverride>();
            }
        }

        /// <summary>
        /// Serialize a list of captain overrides for voyage persistence. Returns null when the list is
        /// null or empty so the column stays null rather than storing "[]", which would otherwise read
        /// as "overrides were configured" to anyone inspecting the row.
        /// </summary>
        /// <param name="overrides">The overrides to serialize, or null.</param>
        /// <returns>The serialized JSON array, or null when there is nothing to store.</returns>
        public static string? SerializeCaptainOverrides(List<CaptainAssignmentOverride>? overrides)
        {
            if (overrides == null || overrides.Count == 0) return null;
            return JsonSerializer.Serialize(overrides);
        }

        /// <summary>
        /// Select the captain override that applies to a persona. An override naming the persona wins. An override
        /// whose persona is "*" or empty applies to every persona without its own override, so a dispatch can pin one
        /// captain when the pipeline is inherited and its steps are unknown. Mission captain resolution and the
        /// dispatch preview both use this rule.
        /// </summary>
        /// <param name="overrides">Voyage or dispatch captain overrides, or null.</param>
        /// <param name="persona">Persona of the step being resolved.</param>
        /// <returns>The applicable override, or null when none applies.</returns>
        public static CaptainAssignmentOverride? SelectCaptainOverride(IEnumerable<CaptainAssignmentOverride>? overrides, string? persona)
        {
            if (overrides == null) return null;

            CaptainAssignmentOverride? wildcard = null;
            foreach (CaptainAssignmentOverride ov in overrides)
            {
                if (ov == null) continue;
                if (String.IsNullOrWhiteSpace(ov.Persona) || ov.Persona.Trim() == "*")
                {
                    if (wildcard == null) wildcard = ov;
                    continue;
                }

                if (PersonaCatalog.Matches(ov.Persona, persona)) return ov;
            }

            return wildcard;
        }

        private async Task DispatchPendingMissionsAsync(CancellationToken token)
        {
            List<Mission> pendingMissions = await _Database.Missions.EnumerateByStatusAsync(MissionStatusEnum.Pending, token).ConfigureAwait(false);
            if (!pendingMissions.Any()) return;

            Mission nextMission = pendingMissions.OrderBy(m => m.Priority).ThenBy(m => m.CreatedUtc).First();
            if (String.IsNullOrEmpty(nextMission.VesselId)) return;

            Vessel? vessel = await _Database.Vessels.ReadAsync(nextMission.VesselId, token).ConfigureAwait(false);
            if (vessel == null) return;

            await TryAssignAsync(nextMission, vessel, token).ConfigureAwait(false);
        }

        /// <summary>
        /// Append Armada-owned validation lifecycle evidence to the same readable mission log
        /// used by every runtime. This makes a terminal gate failure visible where operators are
        /// already following agent progress instead of leaving it only in FailureReason.
        /// </summary>
        private async Task AppendMissionActivityAsync(string missionId, string message, CancellationToken token)
        {
            if (String.IsNullOrWhiteSpace(missionId) || String.IsNullOrWhiteSpace(message)) return;

            try
            {
                string directory = System.IO.Path.Combine(_Settings.LogDirectory, "missions");
                System.IO.Directory.CreateDirectory(directory);
                Mission? logMission = await _Database.Missions.ReadSummaryAsync(missionId, token).ConfigureAwait(false);
                if (logMission == null) return;
                string path = MissionAttemptArtifacts.LogPath(_Settings.LogDirectory, logMission);
                const int maximumMessageLength = 24000;
                string boundedMessage = message.Length <= maximumMessageLength
                    ? message
                    : message.Substring(0, maximumMessageLength) + "\n...(truncated)";
                string record = "[" + DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss") +
                    "] [ARMADA:ACTIVITY] " + boundedMessage + Environment.NewLine;
                await System.IO.File.AppendAllTextAsync(path, record, token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not append mission activity for " + missionId + ": " + ex.Message);
            }
        }

        private static string? NormalizeReviewComment(string? comment)
        {
            if (String.IsNullOrWhiteSpace(comment)) return null;
            return comment.Trim();
        }

        /// <summary>
        /// Build the ReviewComment stored on a Judge mission that did not pass. The Judge's full
        /// written review (AgentOutput) is the actionable critique; the one-line FailureReason is
        /// only a status. Prefer the review body, fall back to the failure reason, and bound the
        /// length so the downstream rescue brief stays a reasonable size. An over-long review keeps
        /// whole blocking findings; a finding is never cut.
        /// </summary>
        private static string BuildJudgeReviewComment(string? agentOutput, string? failureReason)
        {
            string review = NormalizeReviewComment(agentOutput)
                ?? NormalizeReviewComment(failureReason)
                ?? "Judge requested revision but recorded no written review.";

            const int maxChars = 8000;
            if (review.Length > maxChars)
            {
                // A head cut can drop the findings that sit late in the review. Keep whole blocking findings
                // instead, and let the stored output carry the rest.
                const string findingsHeader = "Blocking findings (the full review is longer than the stored comment; read the complete output):\n";
                string findings = StageReportEssentials.BlockingFindings(review, maxChars - findingsHeader.Length);
                review = findings.Length > 0
                    ? findingsHeader + findings
                    : review.Substring(0, maxChars) + "\n...(truncated)";
            }

            return review;
        }

        private static string BuildReviewDeniedFailureReason(string comment)
        {
            return "Review denied: " + comment;
        }

        /// <summary>
        /// True when the vessel's bare-repo path and the operator's working checkout resolve to the
        /// same directory. Compared on fully-resolved paths so ".." segments, trailing separators and
        /// case differences cannot hide the collision; falls back to a trimmed comparison when the
        /// path cannot be resolved.
        /// </summary>
        private static bool UsesSharedLocalAndWorkingDirectory(Vessel vessel)
        {
            if (vessel == null) return false;
            if (String.IsNullOrWhiteSpace(vessel.LocalPath) || String.IsNullOrWhiteSpace(vessel.WorkingDirectory))
                return false;

            try
            {
                string localPath = Path.GetFullPath(vessel.LocalPath)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string workingDirectory = Path.GetFullPath(vessel.WorkingDirectory)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                return String.Equals(localPath, workingDirectory, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return String.Equals(vessel.LocalPath.Trim(), vessel.WorkingDirectory.Trim(), StringComparison.OrdinalIgnoreCase);
            }
        }

        internal static string BuildDodFailureReason(DefinitionOfDoneResult result)
        {
            string label = result.CommandLabel ?? "unknown";
            string tail = String.IsNullOrWhiteSpace(result.OutputTail) ? "" : "\n" + result.OutputTail.Trim();
            DefinitionOfDoneFailureClassEnum failureClass = result.FailureClass
                ?? DefinitionOfDoneFailureClassEnum.Infra;
            // The time limit is its own fact: a TestFail run can also have hit it, and the reader needs both.
            string timedOut = result.TimedOut && failureClass != DefinitionOfDoneFailureClassEnum.Timeout
                ? " and also hit its time limit, so some tests did not finish"
                : String.Empty;
            // A time limit that reads as host load says so on the first line, where recovery reads it. The reason names a
            // gate re-run only when one ran; a spent declared budget ends the gate without one.
            string hostLoad = result.HostLoadTimeout && failureClass == DefinitionOfDoneFailureClassEnum.Timeout
                ? " (" + DefinitionOfDoneFailureClassifier.HostLoadTimeoutMarker
                    + (result.ExecutionBudgetSpent
                        ? ": the command was still writing output, or shared or overloaded the host, at its time limit; the declared execution budget was spent, so the gate did not re-run)"
                        : ": on the gate's re-run the command was still writing output, or shared or overloaded the host, at its time limit)")
                : String.Empty;
            return "DoD gate failed: classification=" + failureClass + "; " + label +
                " command exited " + result.ExitCode + timedOut + hostLoad + tail;
        }

        private static string ApplyReviewFeedback(string? description, string reviewComment)
        {
            string existing = description ?? String.Empty;
            int markerIndex = existing.IndexOf(ReviewFeedbackMarker, StringComparison.Ordinal);
            if (markerIndex >= 0)
            {
                existing = existing.Substring(0, markerIndex).TrimEnd();
            }

            string feedbackSection =
                ReviewFeedbackMarker + "\n" +
                ReworkPromptBuilder.Build(reviewComment) + "\n";

            if (String.IsNullOrWhiteSpace(existing))
            {
                return feedbackSection;
            }

            return existing.TrimEnd() + "\n\n---\n\n" + feedbackSection;
        }

        #endregion
    }
}
