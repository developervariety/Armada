namespace Armada.Core.Models
{
    using System;
    using System.Collections.Generic;
    using System.Text.Json.Serialization;
    using Armada.Core.Enums;

    /// <summary>
    /// A worker agent instance executing missions.
    /// </summary>
    public class Captain : IStageTimeOverride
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
        /// Owning user identifier.
        /// </summary>
        public string? UserId { get; set; } = null;

        /// <summary>
        /// Captain name.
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
        /// Agent runtime type.
        /// </summary>
        public AgentRuntimeEnum Runtime { get; set; } = AgentRuntimeEnum.ClaudeCode;

        /// <summary>
        /// Whether this captain's runtime is currently supported by Armada planning sessions.
        /// </summary>
        public bool SupportsPlanningSessions => Runtime != AgentRuntimeEnum.Custom && Runtime != AgentRuntimeEnum.ApiEndpoint;

        /// <summary>
        /// Reason the captain cannot be used for planning sessions, if any.
        /// </summary>
        public string? PlanningSessionSupportReason => SupportsPlanningSessions
            ? null
            : "Planning sessions currently support only the built-in ClaudeCode, Codex, Gemini, Cursor, OpenCode, and Mux runtimes.";

        /// <summary>
        /// Optional model override for the captain's runtime.
        /// Null means the runtime selects its default model.
        /// </summary>
        public string? Model
        {
            get => _Model;
            set
            {
                if (String.IsNullOrEmpty(value)) _Model = null;
                else _Model = value;
            }
        }

        /// <summary>
        /// Identifier of the inference model endpoint used by an API-endpoint captain.
        /// This value is null for the existing CLI runtimes.
        /// </summary>
        public string? ModelEndpointId
        {
            get => _ModelEndpointId;
            set => _ModelEndpointId = String.IsNullOrEmpty(value) ? null : value;
        }

        /// <summary>
        /// Per-captain provider credential override used when this captain's model is served
        /// by an external provider (for example example-provider). Takes precedence over the
        /// provider's host-level environment variable, so captains on separate subscriptions
        /// can run side by side. Never logged.
        /// </summary>
        public string? ApiKey { get; set; } = null;

        /// <summary>
        /// Per-captain provider base URL override used when this captain's model is served by
        /// an external provider. Null means the provider's default endpoint for the runtime
        /// route. A captain whose model carries no provider prefix routes to this URL when
        /// both it and <see cref="ApiKey"/> are set (custom-endpoint captain).
        /// </summary>
        public string? ApiBaseUrl { get; set; } = null;

        /// <summary>
        /// User-supplied system instructions for this captain. Injected into every mission's
        /// instructions before vessel context and mission details. Use this to specialize
        /// captain behavior, add guardrails, or provide persistent context.
        /// </summary>
        public string? SystemInstructions { get; set; } = null;

        /// <summary>
        /// JSON array of persona names this captain is allowed to fill.
        /// Null means the captain can take on any persona.
        /// Example: ["Worker", "Judge"]
        /// </summary>
        public string? AllowedPersonas { get; set; } = null;

        /// <summary>
        /// Preferred persona for dispatch routing priority.
        /// The Admiral prefers to assign work matching this persona to this captain.
        /// </summary>
        public string? PreferredPersona { get; set; } = null;

        /// <summary>
        /// Runtime-specific configuration serialized as JSON.
        /// Use this for settings that should not be promoted into generic captain fields.
        /// </summary>
        public string? RuntimeOptionsJson { get; set; } = null;

        /// <summary>
        /// Optional capability/cost tier. It is the single source of the captain's routing tier: a mission's
        /// tier floor admits only captains at or above it. Null classifies the tier from the model name.
        /// </summary>
        public CaptainTierEnum? Tier { get; set; } = null;

        /// <summary>
        /// Preference rank among captains of the same tier. A higher rank is tried first; equal ranks are
        /// equal peers. Clamped to [-1000, 1000]. Default 0.
        /// </summary>
        public int PreferenceRank
        {
            get => _PreferenceRank;
            set => _PreferenceRank = Math.Max(-1000, Math.Min(1000, value));
        }

        /// <summary>
        /// Current state of the captain.
        /// </summary>
        public CaptainStateEnum State { get; set; } = CaptainStateEnum.Idle;

        /// <summary>
        /// Currently assigned mission identifier.
        /// </summary>
        public string? CurrentMissionId { get; set; } = null;

        /// <summary>
        /// Currently assigned dock identifier.
        /// </summary>
        public string? CurrentDockId { get; set; } = null;

        /// <summary>
        /// Operating system process identifier. A change of identifier clears <see cref="ProcessStartedUtc"/>, so a start time never outlives the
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
        /// Number of auto-recovery attempts for the current mission.
        /// </summary>
        public int RecoveryAttempts { get; set; } = 0;

        /// <summary>
        /// Last heartbeat timestamp in UTC. Advances only on real agent output, because stall
        /// detection measures its age; refreshing it for a merely-alive process masks a stall.
        /// </summary>
        public DateTime? LastHeartbeatUtc { get; set; } = null;

        /// <summary>
        /// UTC time the captain's OS process was last observed alive by the supervisor. This is
        /// distinct from <see cref="LastHeartbeatUtc"/>, which advances only on real agent output:
        /// stall detection compares output-heartbeat age so a process that is alive but silent is
        /// still detected as stalled, while liveness telemetry stays fresh here.
        /// </summary>
        public DateTime? LastProcessAliveUtc { get; set; } = null;

        /// <summary>
        /// UTC instant after which a quarantined captain may be restored to Idle.
        /// </summary>
        public DateTime? QuarantineUntilUtc { get; set; } = null;

        /// <summary>
        /// Operator-visible reason the captain was quarantined.
        /// </summary>
        public string? QuarantineReason { get; set; } = null;

        /// <summary>
        /// JSON-serialized list of <see cref="Models.SelectedPlaybook"/> entries automatically
        /// merged into every mission this captain runs. Layered last in the
        /// three-way merge (vessel -&gt; persona -&gt; captain), so captain content wins on collision.
        /// Use <see cref="GetDefaultPlaybooks"/> to obtain a parsed list.
        /// </summary>
        public string? DefaultPlaybooks { get; set; } = null;

        /// <summary>
        /// Lazy-parses the <see cref="DefaultPlaybooks"/> JSON string. Returns an empty list when unset or malformed.
        /// </summary>
        /// <returns>List of <see cref="Models.SelectedPlaybook"/> entries.</returns>
        public List<SelectedPlaybook> GetDefaultPlaybooks()
        {
            if (String.IsNullOrWhiteSpace(DefaultPlaybooks)) return new List<SelectedPlaybook>();
            try
            {
                List<SelectedPlaybook>? list = System.Text.Json.JsonSerializer.Deserialize<List<SelectedPlaybook>>(
                    DefaultPlaybooks,
                    new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                return list ?? new List<SelectedPlaybook>();
            }
            catch
            {
                return new List<SelectedPlaybook>();
            }
        }

        /// <summary>
        /// Creation timestamp in UTC.
        /// </summary>
        public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;

        /// <summary>
        /// Last update timestamp in UTC.
        /// </summary>
        public DateTime LastUpdateUtc { get; set; } = DateTime.UtcNow;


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

        private string _Id = Constants.IdGenerator.GenerateKSortable(Constants.CaptainIdPrefix, 24);
        private string _Name = "Captain";
        private string? _Model = null;
        private string? _ModelEndpointId = null;
        private int _PreferenceRank = 0;
        private int? _ProcessId = null;

        private int? _FirstResponseTimeoutMs = null;
        private int? _StageBudgetMinutes = null;

        #endregion

        #region Constructors-and-Factories

        /// <summary>
        /// Instantiate.
        /// </summary>
        public Captain()
        {
        }

        /// <summary>
        /// Instantiate with name and runtime.
        /// </summary>
        /// <param name="name">Captain name.</param>
        /// <param name="runtime">Agent runtime type.</param>
        public Captain(string name, AgentRuntimeEnum runtime = AgentRuntimeEnum.ClaudeCode)
        {
            Name = name;
            Runtime = runtime;
        }

        #endregion
    }
}
