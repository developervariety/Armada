namespace Armada.Server
{
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.IO;
    using System.Linq;
    using System.Net;
    using System.Runtime.InteropServices;
    using System.Text.Json;
    using SyslogLogging;
    using Armada.Core;
    using ArmadaConstants = Armada.Core.Constants;
    using Armada.Core.Database;
    using Armada.Core.Database.Sqlite;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Core.Services.Interfaces;
    using Armada.Core.Settings;
    using Armada.Runtimes;
    using Armada.Server.Mcp;
    using Armada.Server.WebSocket;

    /// <summary>
    /// Request model for partial update of server settings.
    /// </summary>
    public class SettingsUpdateRequest
    {
        /// <summary>
        /// Admiral REST API port (1-65535).
        /// </summary>
        public int? AdmiralPort { get; set; }

        /// <summary>
        /// MCP server port (1-65535).
        /// </summary>
        public int? McpPort { get; set; }

        /// <summary>
        /// Maximum captains allowed (0 = unlimited).
        /// </summary>
        public int? MaxCaptains { get; set; }

        /// <summary>
        /// Maximum concurrent captain workloads across all vessels (0 = unlimited).
        /// Caps combined captain + compiler memory pressure to prevent host OOM.
        /// </summary>
        public int? MaxConcurrentCaptainWorkloads { get; set; }

        /// <summary>
        /// Heartbeat check interval in seconds (>= 5).
        /// </summary>
        public int? HeartbeatIntervalSeconds { get; set; }

        /// <summary>
        /// Stall detection threshold in minutes (>= 1).
        /// </summary>
        public int? StallThresholdMinutes { get; set; }

        /// <summary>
        /// Idle captain timeout in seconds (0 = disabled).
        /// </summary>
        public int? IdleCaptainTimeoutSeconds { get; set; }

        /// <summary>
        /// Idle planning-session timeout in minutes (0 = disabled).
        /// </summary>
        public int? PlanningSessionInactivityTimeoutMinutes { get; set; }

        /// <summary>
        /// Abandonment timeout in minutes for planning sessions without a running process (0 = disabled).
        /// </summary>
        public int? PlanningSessionAbandonmentTimeoutMinutes { get; set; }

        /// <summary>
        /// Retention period in days for stopped or failed planning sessions (0 = disabled).
        /// </summary>
        public int? PlanningSessionRetentionDays { get; set; }

        /// <summary>
        /// Whether to auto-create pull requests on mission completion.
        /// </summary>
        public bool? AutoCreatePr { get; set; }

        /// <summary>
        /// Optional remote-control tunnel settings update.
        /// When supplied, replaces the full remoteControl settings object.
        /// </summary>
        public RemoteControlSettings? RemoteControl { get; set; }

        /// <summary>
        /// Optional resource-pressure admission update. Every member is individually
        /// optional, so a caller may raise maxConcurrentBuilds alone without resetting
        /// the memory floor or the OOM cooldown.
        /// </summary>
        public ResourcePressureAdmissionUpdate? ResourcePressureAdmission { get; set; }

        /// <summary>
        /// Optional model-tier routing update. Every member is individually optional,
        /// so a caller may reorder one tier's preference list without rewriting the
        /// tier membership lists or the capability profiles.
        /// </summary>
        public ModelTierUpdate? ModelTier { get; set; }

        /// <summary>
        /// Optional dispatch-guard update. Every member is individually optional.
        /// </summary>
        public VoyageDispatchUpdate? VoyageDispatch { get; set; }

        /// <summary>
        /// Optional Ask Armada update. Every member is individually optional.
        /// </summary>
        public AskUpdate? Ask { get; set; }

        /// <summary>
        /// Optional extra prompt templates. When supplied, replaces the list outright.
        /// Applied at the next process start for seeding; the in-memory settings
        /// update immediately and persist to settings.json.
        /// </summary>
        public List<AdditionalPromptTemplateSettings>? AdditionalPromptTemplates { get; set; }

        /// <summary>
        /// Optional extra personas. When supplied, replaces the list outright.
        /// Seeding applies at the next process start.
        /// </summary>
        public List<AdditionalPersonaSettings>? AdditionalPersonas { get; set; }

        /// <summary>
        /// Optional extra pipelines. When supplied, replaces the list outright.
        /// Seeding applies at the next process start.
        /// </summary>
        public List<AdditionalPipelineSettings>? AdditionalPipelines { get; set; }

        /// <summary>
        /// Optional model-provider registry. When supplied, replaces the registry
        /// outright. Provider resolution is bound at startup; a change persists but
        /// does not re-bind live runtimes until the Admiral restarts.
        /// </summary>
        public ModelProvidersSettings? ModelProviders { get; set; }

        /// <summary>
        /// Optional Weathertop pricing configuration update. Every member is individually optional.
        /// </summary>
        public WeathertopUpdate? Weathertop { get; set; }

        /// <summary>
        /// Optional largest served context window, in tokens, at which a mission renders the Compact persona prompt.
        /// </summary>
        public int? PromptVariantCompactMaxContextTokens { get; set; }

        /// <summary>
        /// Optional largest served context window, in tokens, at which a mission renders the Lean persona prompt.
        /// </summary>
        public int? PromptVariantLeanMaxContextTokens { get; set; }

        /// <summary>
        /// Optional normalizer captain id for format-only output repair. Supplying an empty or whitespace string clears it to null.
        /// </summary>
        public string? OutputRepairNormalizerCaptainId { get; set; }

        /// <summary>
        /// Optional server-wide stage time defaults update. Every member is individually optional.
        /// </summary>
        public StageTimeUpdate? StageTime { get; set; }

        /// <summary>
        /// Optional stage speed captain selection update. Every member is individually optional.
        /// </summary>
        public StageSpeedUpdate? StageSpeed { get; set; }

        /// <summary>
        /// Optional Architect slice cap for Small requests, clamped to [1, 50].
        /// </summary>
        public int? ArchitectSliceCapSmall { get; set; }

        /// <summary>
        /// Optional Architect slice cap for Medium requests, clamped to [1, 50].
        /// </summary>
        public int? ArchitectSliceCapMedium { get; set; }

        /// <summary>
        /// Optional Architect slice cap for Large requests, clamped to [1, 50].
        /// </summary>
        public int? ArchitectSliceCapLarge { get; set; }
    }

    /// <summary>
    /// Partial update for the resource-pressure admission policy. A null member
    /// leaves the current value in place.
    /// </summary>
    public class ResourcePressureAdmissionUpdate
    {
        /// <summary>
        /// Whether resource-pressure admission gating is active.
        /// </summary>
        public bool? Enabled { get; set; }

        /// <summary>
        /// Minimum available memory in megabytes required to admit a captain launch.
        /// Zero disables the memory gate.
        /// </summary>
        public int? MinAvailableMemoryMb { get; set; }

        /// <summary>
        /// Maximum concurrent captain/build workloads before launches are deferred.
        /// Zero means unlimited. Clamped to [0, 1000].
        /// </summary>
        public int? MaxConcurrentBuilds { get; set; }

        /// <summary>
        /// Seconds that captain launches are deferred after a kernel OOM classification.
        /// Clamped to [1, 7200].
        /// </summary>
        public int? OomCooldownSeconds { get; set; }

        /// <summary>
        /// Apply the supplied members to the live settings object, in place.
        /// </summary>
        /// <param name="target">Live settings object to mutate.</param>
        public void ApplyTo(ResourcePressureAdmissionSettings target)
        {
            if (target == null) return;
            if (Enabled.HasValue) target.Enabled = Enabled.Value;
            if (MinAvailableMemoryMb.HasValue) target.MinAvailableMemoryMb = MinAvailableMemoryMb.Value;
            if (MaxConcurrentBuilds.HasValue) target.MaxConcurrentBuilds = MaxConcurrentBuilds.Value;
            if (OomCooldownSeconds.HasValue) target.OomCooldownSeconds = OomCooldownSeconds.Value;
        }
    }

    /// <summary>
    /// Partial update for model-tier routing policy. A null member leaves the current
    /// value in place; a supplied collection replaces that collection outright. A captain's
    /// tier and preference rank and a persona's minimum tier are edited on those records;
    /// the retired tier keys sent here are ignored.
    /// </summary>
    public class ModelTierUpdate
    {
        /// <summary>When supplied, replaces the complete usage routing policy.</summary>
        public UsageRoutingSettings? UsageRouting { get; set; }

        /// <summary>
        /// Idle Premium captain slots held in reserve for missions with a Premium minimum tier.
        /// Clamped to [0, 10]. Zero disables the reservation.
        /// </summary>
        public int? ReservedHighTierSlots { get; set; }

        /// <summary>
        /// Per-model capability profiles keyed by concrete model name.
        /// </summary>
        public Dictionary<string, ModelCapabilityProfile>? ModelCapabilityProfiles { get; set; }

        /// <summary>
        /// Maps capability hint names to the profile dimension they optimize.
        /// </summary>
        public Dictionary<string, string>? CapabilityHintDimensionMap { get; set; }

        /// <summary>
        /// When true, an external-provider captain is tried before a native one of equal tier and rank.
        /// </summary>
        public bool? PreferNonNativeFirst { get; set; }

        /// <summary>
        /// Apply the supplied members to the live settings object, in place.
        /// </summary>
        /// <param name="target">Live settings object to mutate.</param>
        public void ApplyTo(ModelTierSettings target)
        {
            if (target == null) return;
            if (UsageRouting != null) target.UsageRouting = UsageRouting;
            if (ReservedHighTierSlots.HasValue) target.ReservedHighTierSlots = ReservedHighTierSlots.Value;
            if (ModelCapabilityProfiles != null) target.ModelCapabilityProfiles = ModelCapabilityProfiles;
            if (CapabilityHintDimensionMap != null) target.CapabilityHintDimensionMap = CapabilityHintDimensionMap;
            if (PreferNonNativeFirst.HasValue) target.PreferNonNativeFirst = PreferNonNativeFirst.Value;
        }
    }

    /// <summary>
    /// Partial update for Ask Armada settings. A null member leaves the current value in place.
    /// </summary>
    public class AskUpdate
    {
        /// <summary>
        /// Native shell and file tool access of CLI runtimes launched for an Ask turn.
        /// </summary>
        public NativeToolAccessEnum? NativeToolAccess { get; set; }

        /// <summary>
        /// Whether saved Ask turns on a Claude Code captain send native tool permission requests to the thread owner.
        /// </summary>
        public bool? ApproveNativeToolsInArmada { get; set; }

        /// <summary>
        /// Seconds a native tool permission request waits for a decision before it is denied.
        /// </summary>
        public int? ToolApprovalTimeoutSeconds { get; set; }

        /// <summary>
        /// Apply the supplied members to the live settings object, in place.
        /// </summary>
        /// <param name="target">Live settings object to mutate.</param>
        public void ApplyTo(AskSettings target)
        {
            if (target == null) return;
            if (NativeToolAccess.HasValue)
                target.NativeToolAccess = NativeToolAccess.Value;
            if (ApproveNativeToolsInArmada.HasValue)
                target.ApproveNativeToolsInArmada = ApproveNativeToolsInArmada.Value;
            if (ToolApprovalTimeoutSeconds.HasValue)
                target.ToolApprovalTimeoutSeconds = ToolApprovalTimeoutSeconds.Value;
        }
    }

    /// <summary>
    /// Partial update for voyage dispatch guards. A null member leaves the current
    /// value in place; a supplied prefix list replaces that list outright.
    /// </summary>
    public class VoyageDispatchUpdate
    {
        /// <summary>
        /// When true, reject mission titles that already carry a stage-persona prefix.
        /// </summary>
        public bool? RejectStagePersonaTitlePrefixes { get; set; }

        /// <summary>
        /// Title prefixes treated as materialized pipeline stage tags.
        /// </summary>
        public List<string>? StagePersonaTitlePrefixes { get; set; }

        /// <summary>
        /// Apply the supplied members to the live settings object, in place.
        /// </summary>
        /// <param name="target">Live settings object to mutate.</param>
        public void ApplyTo(VoyageDispatchSettings target)
        {
            if (target == null) return;
            if (RejectStagePersonaTitlePrefixes.HasValue)
                target.RejectStagePersonaTitlePrefixes = RejectStagePersonaTitlePrefixes.Value;
            if (StagePersonaTitlePrefixes != null)
                target.StagePersonaTitlePrefixes = StagePersonaTitlePrefixes;
        }
    }

    /// <summary>
    /// Partial update for Weathertop rate-card pricing settings. A null member leaves the current value in place.
    /// </summary>
    public class WeathertopUpdate
    {
        /// <summary>Whether API-equivalent usage pricing is enabled.</summary>
        public bool? Enabled { get; set; }

        /// <summary>Whether per-model rate history is fetched.</summary>
        public bool? HistoryEnabled { get; set; }

        /// <summary>Weathertop base URL (blank restores default).</summary>
        public string? BaseUrl { get; set; }

        /// <summary>Refresh interval in minutes (clamped to 5..10080).</summary>
        public int? RefreshIntervalMinutes { get; set; }

        /// <summary>Request timeout in seconds (clamped to 1..120).</summary>
        public int? RequestTimeoutSeconds { get; set; }

        /// <summary>
        /// Apply the supplied members to the live settings object in place.
        /// </summary>
        /// <param name="target">Live settings object to mutate.</param>
        public void ApplyTo(WeathertopSettings target)
        {
            if (target == null) return;
            if (Enabled.HasValue) target.Enabled = Enabled.Value;
            if (HistoryEnabled.HasValue) target.HistoryEnabled = HistoryEnabled.Value;
            if (BaseUrl != null) target.BaseUrl = BaseUrl;
            if (RefreshIntervalMinutes.HasValue) target.RefreshIntervalMinutes = RefreshIntervalMinutes.Value;
            if (RequestTimeoutSeconds.HasValue) target.RequestTimeoutSeconds = RequestTimeoutSeconds.Value;
        }
    }

    /// <summary>
    /// Partial update for server-wide stage time defaults. A null member leaves the current value in place.
    /// </summary>
    public class StageTimeUpdate
    {
        /// <summary>Default first-response timeout in milliseconds (clamped to [1000, 3600000]).</summary>
        public int? FirstResponseTimeoutMs { get; set; }

        /// <summary>When true, clears the server-wide first-response timeout back to null.</summary>
        public bool? ClearFirstResponseTimeoutMs { get; set; }

        /// <summary>Default stage budget in minutes (clamped to [1, 1440]).</summary>
        public int? StageBudgetMinutes { get; set; }

        /// <summary>When true, clears the server-wide stage budget back to null.</summary>
        public bool? ClearStageBudgetMinutes { get; set; }

        /// <summary>Default action when a stage budget or first-response timeout is exceeded.</summary>
        public OverrunActionEnum? OverrunAction { get; set; }

        /// <summary>Maximum reroutes for time per stage before escalating tier (clamped to [0, 5]).</summary>
        public int? MaxReroutesPerStage { get; set; }

        /// <summary>Number of first-response latency observations kept per captain and endpoint ([5, 1000]).</summary>
        public int? FirstResponseObservationWindow { get; set; }

        /// <summary>
        /// Apply the supplied members to the live settings object in place.
        /// </summary>
        /// <param name="target">Live settings object to mutate.</param>
        public void ApplyTo(StageTimeSettings target)
        {
            if (target == null) return;
            if (ClearFirstResponseTimeoutMs == true) target.FirstResponseTimeoutMs = null;
            else if (FirstResponseTimeoutMs.HasValue) target.FirstResponseTimeoutMs = FirstResponseTimeoutMs.Value;

            if (ClearStageBudgetMinutes == true) target.StageBudgetMinutes = null;
            else if (StageBudgetMinutes.HasValue) target.StageBudgetMinutes = StageBudgetMinutes.Value;

            if (OverrunAction.HasValue) target.OverrunAction = OverrunAction.Value;
            if (MaxReroutesPerStage.HasValue) target.MaxReroutesPerStage = MaxReroutesPerStage.Value;
            if (FirstResponseObservationWindow.HasValue) target.FirstResponseObservationWindow = FirstResponseObservationWindow.Value;
        }
    }

    /// <summary>
    /// Partial update for stage speed captain selection settings. A null member leaves the current value in place.
    /// </summary>
    public class StageSpeedUpdate
    {
        /// <summary>How stage speed participates in captain selection.</summary>
        public StageSpeedStrategyEnum? Strategy { get; set; }

        /// <summary>Number of completed stage durations included in the observation window ([5, 1000]).</summary>
        public int? ObservationWindow { get; set; }

        /// <summary>Minimum completed samples before a captain's speed counts ([1, 100]).</summary>
        public int? MinimumSamples { get; set; }

        /// <summary>
        /// Apply the supplied members to the live settings object in place.
        /// </summary>
        /// <param name="target">Live settings object to mutate.</param>
        public void ApplyTo(StageSpeedSettings target)
        {
            if (target == null) return;
            if (Strategy.HasValue) target.Strategy = Strategy.Value;
            if (ObservationWindow.HasValue) target.ObservationWindow = ObservationWindow.Value;
            if (MinimumSamples.HasValue) target.MinimumSamples = MinimumSamples.Value;
        }
    }
}
