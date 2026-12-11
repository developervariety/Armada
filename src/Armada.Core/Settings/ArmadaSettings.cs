namespace Armada.Core.Settings
{
    using System.Text.Json;
    using System.Text.Json.Serialization;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using SyslogLogging;

    /// <summary>
    /// Top-level application settings.
    /// </summary>
    public class ArmadaSettings
    {
        #region Public-Members

        /// <summary>Opt-in managed API captain command lease enforcement. Native/Harbor routes refuse this capability.</summary>
        public bool RequireManagedCaptainCommandLease { get; set; } = false;


        /// <summary>
        /// Root data directory for Armada.
        /// </summary>
        public string DataDirectory
        {
            get => _DataDirectory;
            set
            {
                if (String.IsNullOrEmpty(value)) throw new ArgumentNullException(nameof(DataDirectory));
                _DataDirectory = value;
            }
        }

        /// <summary>
        /// Database file path.
        /// </summary>
        public string DatabasePath
        {
            get => _DatabasePath;
            set
            {
                if (String.IsNullOrEmpty(value)) throw new ArgumentNullException(nameof(DatabasePath));
                _DatabasePath = value;
                _DatabasePathConfigured = true;
            }
        }

        /// <summary>
        /// Log directory path.
        /// </summary>
        public string LogDirectory
        {
            get => _LogDirectory;
            set
            {
                if (String.IsNullOrEmpty(value)) throw new ArgumentNullException(nameof(LogDirectory));
                _LogDirectory = value;
            }
        }

        /// <summary>
        /// Directory for git worktree docks.
        /// </summary>
        public string DocksDirectory
        {
            get => _DocksDirectory;
            set
            {
                if (String.IsNullOrEmpty(value)) throw new ArgumentNullException(nameof(DocksDirectory));
                _DocksDirectory = value;
            }
        }

        /// <summary>
        /// Directory for bare repository clones.
        /// </summary>
        public string ReposDirectory
        {
            get => _ReposDirectory;
            set
            {
                if (String.IsNullOrEmpty(value)) throw new ArgumentNullException(nameof(ReposDirectory));
                _ReposDirectory = value;
            }
        }

        /// <summary>
        /// Admiral REST API port.
        /// </summary>
        public int AdmiralPort
        {
            get => _AdmiralPort;
            set
            {
                if (value < 1 || value > 65535) throw new ArgumentOutOfRangeException(nameof(AdmiralPort));
                _AdmiralPort = value;
            }
        }

        /// <summary>
        /// MCP server port.
        /// </summary>
        public int McpPort
        {
            get => _McpPort;
            set
            {
                if (value < 1 || value > 65535) throw new ArgumentOutOfRangeException(nameof(McpPort));
                _McpPort = value;
            }
        }

        /// <summary>
        /// Whether the WebSocket endpoint (/ws) is enabled on the Admiral port.
        /// When true, clients can connect to ws://host:port/ws for real-time events.
        /// </summary>
        public bool WebSocketEnabled { get; set; } = true;

        /// <summary>
        /// Heartbeat check interval in seconds. Must be >= 5.
        /// </summary>
        public int HeartbeatIntervalSeconds
        {
            get => _HeartbeatIntervalSeconds;
            set
            {
                if (value < 5) throw new ArgumentOutOfRangeException(nameof(HeartbeatIntervalSeconds), "Must be >= 5");
                _HeartbeatIntervalSeconds = value;
            }
        }

        /// <summary>
        /// Grace window in seconds for freshly launched active missions whose process ID
        /// has not yet been durably recorded. Clamped to [5, 300].
        /// </summary>
        public int LaunchProcessIdGraceSeconds
        {
            get => _LaunchProcessIdGraceSeconds;
            set => _LaunchProcessIdGraceSeconds = Math.Max(5, Math.Min(300, value));
        }

        /// <summary>
        /// How many times a mission is re-dispatched after its runtime reports an interrupted run (exit code -1
        /// from a stop, shutdown or restart) before the next interruption fails it. Counted per
        /// mission from its <c>mission.interrupted_redispatched</c> events and separate from the
        /// autonomous-rescue budget. Clamped to [0, 10]; 0 fails every interrupted run. Default 2.
        /// </summary>
        public int MaxInterruptedExitRedispatchAttempts
        {
            get => _MaxInterruptedExitRedispatchAttempts;
            set => _MaxInterruptedExitRedispatchAttempts = Math.Max(0, Math.Min(10, value));
        }

        /// <summary>
        /// Stall detection threshold in minutes. Must be >= 1.
        /// </summary>
        public int StallThresholdMinutes
        {
            get => _StallThresholdMinutes;
            set
            {
                if (value < 1) throw new ArgumentOutOfRangeException(nameof(StallThresholdMinutes), "Must be >= 1");
                _StallThresholdMinutes = value;
            }
        }

        /// <summary>
        /// Longest time, in minutes from a quiet captain's last output, that a build or test it started
        /// holds the stall window open. A live descendant of the agent process that started after that
        /// output counts as work; the agent process and its launch-time companions never do. Past the
        /// ceiling the captain is judged on its output, dock and branch alone. Clamped to [0, 1440];
        /// 0 turns the child-process signal off. Default 45.
        /// </summary>
        public int StallChildProcessCeilingMinutes
        {
            get => _StallChildProcessCeilingMinutes;
            set => _StallChildProcessCeilingMinutes = Math.Max(0, Math.Min(1440, value));
        }

        /// <summary>
        /// Stage-level watchdog timeout in minutes for Assigned/WorkProduced missions
        /// that have no captain/process heartbeat. Clamped to [5, 180].
        /// </summary>
        public int StageWatchdogTimeoutMinutes
        {
            get => _StageWatchdogTimeoutMinutes;
            set => _StageWatchdogTimeoutMinutes = Math.Max(5, Math.Min(180, value));
        }

        /// <summary>
        /// Maximum number of automatic landing retries when landing fails due to target-branch drift.
        /// Set to 0 to disable auto-retry. Must be in range [0, 10].
        /// </summary>
        public int MaxLandingRetries
        {
            get => _MaxLandingRetries;
            set
            {
                if (value < 0) value = 0;
                if (value > 10) value = 10;
                _MaxLandingRetries = value;
            }
        }

        /// <summary>
        /// Global landing mode for completed missions. Determines how work is integrated.
        /// When set, takes precedence over the legacy boolean flags (AutoPush, AutoCreatePullRequests, AutoMergePullRequests).
        /// Can be overridden per-vessel or per-voyage.
        /// Resolution order: voyage.LandingMode > vessel.LandingMode > settings.LandingMode > derive from booleans.
        /// </summary>
        public LandingModeEnum? LandingMode { get; set; } = null;

        /// <summary>
        /// Global branch cleanup policy after successful landing.
        /// Can be overridden per-vessel. Default: LocalAndRemote.
        /// </summary>
        public BranchCleanupPolicyEnum BranchCleanupPolicy { get; set; } = BranchCleanupPolicyEnum.LocalAndRemote;

        /// <summary>
        /// Whether to automatically push changes to the remote on mission completion.
        /// Legacy setting — prefer LandingMode when possible.
        /// </summary>
        public bool AutoPush { get; set; } = true;

        /// <summary>
        /// Whether to automatically create pull requests on mission completion.
        /// Legacy setting — prefer LandingMode when possible.
        /// Requires AutoPush to be effective.
        /// </summary>
        public bool AutoCreatePullRequests { get; set; } = false;

        /// <summary>
        /// Whether to automatically merge pull requests after creation.
        /// Legacy setting — prefer LandingMode when possible.
        /// Requires AutoCreatePullRequests to be effective.
        /// </summary>
        public bool AutoMergePullRequests { get; set; } = false;

        /// <summary>
        /// Maximum number of auto-recovery attempts for stalled captains. Must be >= 0.
        /// </summary>
        public int MaxRecoveryAttempts
        {
            get => _MaxRecoveryAttempts;
            set
            {
                if (value < 0) throw new ArgumentOutOfRangeException(nameof(MaxRecoveryAttempts), "Must be >= 0");
                _MaxRecoveryAttempts = value;
            }
        }

        /// <summary>
        /// Maximum log file size in bytes before rotation. Must be >= 1024.
        /// </summary>
        public long MaxLogFileSizeBytes
        {
            get => _MaxLogFileSizeBytes;
            set
            {
                if (value < 1024) throw new ArgumentOutOfRangeException(nameof(MaxLogFileSizeBytes), "Must be >= 1024");
                _MaxLogFileSizeBytes = value;
            }
        }

        /// <summary>
        /// Maximum number of rotated log files to keep per captain. Must be >= 1.
        /// </summary>
        public int MaxLogFileCount
        {
            get => _MaxLogFileCount;
            set
            {
                if (value < 1) throw new ArgumentOutOfRangeException(nameof(MaxLogFileCount), "Must be >= 1");
                _MaxLogFileCount = value;
            }
        }

        /// <summary>
        /// Syslog targets for process-level logging.
        /// Defaults to a local syslog listener on 127.0.0.1:514.
        /// </summary>
        public List<SyslogServer> SyslogServers { get; set; } = new List<SyslogServer>
        {
            new SyslogServer("127.0.0.1", 514)
        };

        /// <summary>
        /// Data retention period in days for completed voyages, missions, signals, and events.
        /// Records older than this are purged by the background expiry task.
        /// Set to 0 to disable automatic expiry. Must be >= 0.
        /// </summary>
        public int DataRetentionDays
        {
            get => _DataRetentionDays;
            set
            {
                if (value < 0) throw new ArgumentOutOfRangeException(nameof(DataRetentionDays), "Must be >= 0");
                _DataRetentionDays = value;
            }
        }

        /// <summary>
        /// Retention period in days for the append-only production metric facts: mission attempt
        /// facts, preparation claim observations and lane state transitions. Facts older than this
        /// are purged by the background expiry task, and production summary windows before it report
        /// those measures as unobserved. Defaults to 365. Set to 0 to keep facts forever. Must be >= 0.
        /// </summary>
        public int ProductionFactRetentionDays
        {
            get => _ProductionFactRetentionDays;
            set
            {
                if (value < 0) throw new ArgumentOutOfRangeException(nameof(ProductionFactRetentionDays), "Must be >= 0");
                _ProductionFactRetentionDays = value;
            }
        }

        /// <summary>
        /// Number of health-check cycles between maintenance sweeps that prune Armada-owned branches
        /// and preserved refs already landed on each vessel's default branch (self-healing ref
        /// accumulation). Defaults to 200 (~100 minutes at the default heartbeat).
        /// </summary>
        public int BranchCleanupSweepIntervalCycles
        {
            get => _BranchCleanupSweepIntervalCycles;
            set => _BranchCleanupSweepIntervalCycles = Math.Max(10, Math.Min(10080, value));
        }

        /// <summary>
        /// Days the branch cleanup sweep keeps a landed recovery ref written at dock reclaim
        /// (refs/armada-preserved/..., refs/armada/docks/... and refs/armada/missions/...), measured
        /// from the committer time of its tip. All three are written by the same reclaim step for the
        /// same purpose, recovering a produced commit, so they share one window. A ref whose tip is
        /// not an ancestor of the default branch is never removed. Zero keeps every such ref.
        /// Defaults to 14; clamped to 0-3650.
        /// </summary>
        public int BranchCleanupPreservedRefRetentionDays
        {
            get => _BranchCleanupPreservedRefRetentionDays;
            set => _BranchCleanupPreservedRefRetentionDays = Math.Max(0, Math.Min(3650, value));
        }

        /// <summary>
        /// Whether HTTP request-history capture is enabled.
        /// </summary>
        public bool RequestHistoryEnabled { get; set; } = true;

        /// <summary>
        /// Retention period in days for stored request history.
        /// Set to 0 to disable automatic request-history expiry.
        /// </summary>
        public int RequestHistoryRetentionDays
        {
            get => _RequestHistoryRetentionDays;
            set
            {
                if (value < 0) throw new ArgumentOutOfRangeException(nameof(RequestHistoryRetentionDays), "Must be >= 0");
                _RequestHistoryRetentionDays = value;
            }
        }

        /// <summary>
        /// Maximum number of request or response body bytes persisted per entry.
        /// Set to 0 to disable body capture.
        /// </summary>
        public int RequestHistoryMaxBodyBytes
        {
            get => _RequestHistoryMaxBodyBytes;
            set
            {
                if (value < 0) throw new ArgumentOutOfRangeException(nameof(RequestHistoryMaxBodyBytes), "Must be >= 0");
                _RequestHistoryMaxBodyBytes = value;
            }
        }

        /// <summary>
        /// Route prefixes or exact paths excluded from request-history capture.
        /// </summary>
        public List<string> RequestHistoryExcludeRoutes { get; set; } = new List<string>
        {
            "/api/v1/status/health",
            "/api/v1/request-history"
        };

        /// <summary>
        /// Whether sanitized request headers should be stored with request history.
        /// </summary>
        public bool RequestHistoryCaptureRequestHeaders { get; set; } = true;

        /// <summary>
        /// Whether sanitized response headers should be stored with request history.
        /// </summary>
        public bool RequestHistoryCaptureResponseHeaders { get; set; } = true;

        /// <summary>
        /// Retention period in days for stopped or failed planning sessions.
        /// Set to 0 to disable automatic planning-session deletion.
        /// </summary>
        public int PlanningSessionRetentionDays
        {
            get => _PlanningSessionRetentionDays;
            set
            {
                if (value < 0) throw new ArgumentOutOfRangeException(nameof(PlanningSessionRetentionDays), "Must be >= 0");
                _PlanningSessionRetentionDays = value;
            }
        }

        /// <summary>
        /// Inactivity timeout in minutes for active planning sessions with no running process.
        /// Set to 0 to disable automatic inactivity stop.
        /// </summary>
        public int PlanningSessionInactivityTimeoutMinutes
        {
            get => _PlanningSessionInactivityTimeoutMinutes;
            set
            {
                if (value < 0) throw new ArgumentOutOfRangeException(nameof(PlanningSessionInactivityTimeoutMinutes), "Must be >= 0");
                _PlanningSessionInactivityTimeoutMinutes = value;
            }
        }

        /// <summary>
        /// Abandonment timeout in minutes for planning sessions with no running process.
        /// Set to 0 to disable abandonment cleanup.
        /// </summary>
        public int PlanningSessionAbandonmentTimeoutMinutes
        {
            get => _PlanningSessionAbandonmentTimeoutMinutes;
            set
            {
                if (value < 0) throw new ArgumentOutOfRangeException(nameof(PlanningSessionAbandonmentTimeoutMinutes), "Must be >= 0");
                _PlanningSessionAbandonmentTimeoutMinutes = value;
            }
        }

        /// <summary>
        /// Minimum number of idle captains to maintain.
        /// When idle count drops below this, new captains are spawned automatically.
        /// Set to 0 to disable auto-scaling. Must be >= 0.
        /// </summary>
        public int MinIdleCaptains
        {
            get => _MinIdleCaptains;
            set
            {
                if (value < 0) throw new ArgumentOutOfRangeException(nameof(MinIdleCaptains), "Must be >= 0");
                _MinIdleCaptains = value;
            }
        }

        /// <summary>
        /// Maximum total captains allowed. Set to 0 for unlimited. Must be >= 0.
        /// </summary>
        public int MaxCaptains
        {
            get => _MaxCaptains;
            set
            {
                if (value < 0) throw new ArgumentOutOfRangeException(nameof(MaxCaptains), "Must be >= 0");
                _MaxCaptains = value;
            }
        }

        /// <summary>
        /// Maximum number of captain workloads (Assigned + InProgress missions) that may run
        /// concurrently across all vessels. Caps the combined memory pressure of running
        /// captain agent processes and the compilers/builds they spawn, preventing host OOM
        /// when many missions dispatch at once. Set to 0 to disable the global gate (unlimited).
        /// Must be >= 0. The per-vessel AllowConcurrentMissions flag still applies underneath
        /// this global cap.
        /// </summary>
        public int MaxConcurrentCaptainWorkloads
        {
            get => _MaxConcurrentCaptainWorkloads;
            set
            {
                if (value < 0) throw new ArgumentOutOfRangeException(nameof(MaxConcurrentCaptainWorkloads), "Must be >= 0");
                _MaxConcurrentCaptainWorkloads = value;
            }
        }

        /// <summary>
        /// Default byte budget for a generated captain instruction file: 64 KiB. Measured briefs run from about
        /// 18 KB (read-only) to about 49 KB (a Judge carrying a stage handoff), so a normal brief never reaches it,
        /// while a brief that has regressed to two or three times that size does.
        /// </summary>
        public const int DefaultCaptainInstructionByteBudget = 65536;

        /// <summary>
        /// Byte budget for a generated captain instruction file. A brief assembled over the budget records a
        /// mission.prompt_over_budget warning event, and the total-budget backstop elides content modules and the
        /// embedded description to fit. Memory and an oversized description are delivered as bounded dock files,
        /// so they never count against it. Every brief's size is recorded in the mission.prompt_budget telemetry
        /// event. The budget is always enforced: 0 selects <see cref="DefaultCaptainInstructionByteBudget"/>.
        /// Must be >= 0.
        /// </summary>
        public int CaptainInstructionByteBudget
        {
            get => _CaptainInstructionByteBudget;
            set
            {
                if (value < 0) throw new ArgumentOutOfRangeException(nameof(CaptainInstructionByteBudget), "Must be >= 0");
                _CaptainInstructionByteBudget = value == 0 ? DefaultCaptainInstructionByteBudget : value;
            }
        }

        /// <summary>
        /// Default largest served context, in tokens, that renders the Compact persona prompt: 32768.
        /// </summary>
        public const int DefaultPromptVariantCompactMaxContextTokens = 32768;

        /// <summary>
        /// Default largest served context, in tokens, that renders the Lean persona prompt: 65536.
        /// </summary>
        public const int DefaultPromptVariantLeanMaxContextTokens = 65536;

        /// <summary>
        /// Largest served context window, in tokens, at which a mission renders the Compact persona prompt when no
        /// operator persona override chooses a variant. A captain whose endpoint's window is unknown keeps the full
        /// prompt. 0 turns automatic Compact selection off. Must be between 0 and 2,097,152.
        /// </summary>
        public int PromptVariantCompactMaxContextTokens
        {
            get => _PromptVariantCompactMaxContextTokens;
            set
            {
                if (value < 0 || value > ModelEndpoint.MaxContextLength)
                    throw new ArgumentOutOfRangeException(nameof(PromptVariantCompactMaxContextTokens), "Must be between 0 and " + ModelEndpoint.MaxContextLength);
                _PromptVariantCompactMaxContextTokens = value;
            }
        }

        /// <summary>
        /// Largest served context window, in tokens, at which a mission renders the Lean persona prompt when no
        /// operator persona override chooses a variant and the window is above
        /// <see cref="PromptVariantCompactMaxContextTokens"/>. 0 turns automatic Lean selection off. Must be between 0
        /// and 2,097,152.
        /// </summary>
        public int PromptVariantLeanMaxContextTokens
        {
            get => _PromptVariantLeanMaxContextTokens;
            set
            {
                if (value < 0 || value > ModelEndpoint.MaxContextLength)
                    throw new ArgumentOutOfRangeException(nameof(PromptVariantLeanMaxContextTokens), "Must be between 0 and " + ModelEndpoint.MaxContextLength);
                _PromptVariantLeanMaxContextTokens = value;
            }
        }

        /// <summary>
        /// Captain that runs the format-only repair turn when a stage's output fails its format contract. Null
        /// disables format-only repair so format misses take their full re-run. The repair is one tool-less
        /// restatement: it is accepted only when it parses and adds no verdict, evidence, finding or mission the
        /// original lacked.
        /// </summary>
        public string? OutputRepairNormalizerCaptainId
        {
            get => _OutputRepairNormalizerCaptainId;
            set => _OutputRepairNormalizerCaptainId = String.IsNullOrWhiteSpace(value) ? null : value.Trim();
        }

        /// <summary>
        /// Names of licensed contexts available to captains, checked by dispatch preview against an
        /// objective's declared execution requirements. Names only; never license values or credentials.
        /// </summary>
        public List<string> AvailableLicensedContexts
        {
            get => _AvailableLicensedContexts;
            set => _AvailableLicensedContexts = value ?? new List<string>();
        }

        private List<string> _AvailableLicensedContexts = new List<string>();

        /// <summary>
        /// Path prefix rewrites applied to operator-written text in captain briefs (the mission description and
        /// the linked objective's scope). Each rewrite replaces a host path prefix with the path a captain resolves,
        /// for example a host volume and its container mount. The list ships empty, so briefs are unchanged until a
        /// deployment adds a rewrite. Hot-reloads in place.
        /// </summary>
        public List<BriefPathRewrite> BriefPathRewrites
        {
            get => _BriefPathRewrites;
            set => _BriefPathRewrites = value ?? new List<BriefPathRewrite>();
        }

        private List<BriefPathRewrite> _BriefPathRewrites = new List<BriefPathRewrite>();

        /// <summary>
        /// Read-only evidence directories that captains read beside their dock, such as an exported source tree the
        /// host mounts into the captain environment. Each applicable root is registered as an extra workspace root
        /// for runtimes that accept one (<c>--add-dir</c>), on a local launch and on a Harbor launch alike. A declared
        /// root that does not exist on the Admiral is left out with a logged warning. The list ships empty and is
        /// read at each launch.
        /// </summary>
        public List<CaptainEvidenceRoot> CaptainEvidenceRoots
        {
            get => _CaptainEvidenceRoots;
            set => _CaptainEvidenceRoots = value ?? new List<CaptainEvidenceRoot>();
        }

        private List<CaptainEvidenceRoot> _CaptainEvidenceRoots = new List<CaptainEvidenceRoot>();

        /// <summary>
        /// Absolute path to the shared AI-Memory root on the host where captains run, or null to omit
        /// the AI-Memory module from captain instructions.
        ///
        /// When set, every generated instruction file names the memory index once, for every runtime.
        /// Only the index path is emitted, never memory content: inlining it would re-create the very
        /// prompt bloat this module is measured against, and the captain can read what it needs.
        /// Set the path as it resolves on the captain's host; a workstation path handed to a server
        /// captain is a path it cannot open. The vessel's own folder under repos/ is matched by name
        /// with case and separators ignored, and is named by its real folder name.
        /// </summary>
        public string? AiMemoryRoot
        {
            get => _AiMemoryRoot;
            set => _AiMemoryRoot = String.IsNullOrWhiteSpace(value) ? null : value.Trim();
        }

        /// <summary>
        /// Client label every Claude Code process Armada starts sends as <c>CLAUDE_CODE_ENTRYPOINT</c>.
        /// Null removes the variable, so <c>claude --print</c> labels its requests <c>sdk-cli</c>. On a Claude
        /// subscription, requests labelled <c>sdk-*</c> count more heavily against the five-hour usage window
        /// than other labels; the weekly limit is unaffected. The label must not start with <c>sdk-</c>, or it
        /// has no effect; such a value is ignored.
        /// </summary>
        public string? ClaudeCodeEntrypoint
        {
            get => _ClaudeCodeEntrypoint;
            set => _ClaudeCodeEntrypoint = String.IsNullOrWhiteSpace(value) || value.Trim().StartsWith("sdk-", StringComparison.OrdinalIgnoreCase)
                ? null
                : value.Trim();
        }

        /// <summary>
        /// Whether to seed runtime MCP client configuration into every dock, pointing captains at the
        /// Armada MCP server.
        ///
        /// Default true. Each supported runtime receives runtime-appropriate dock or launch
        /// configuration; strict runtime isolation can ignore a project file that merely exists in
        /// the dock. Disable only when the deployment intentionally gives captains no Armada tools.
        /// </summary>
        public bool SeedDockRuntimeMcpConfig { get; set; } = true;

        /// <summary>
        /// Default test command for merge queue verification.
        /// Individual merge entries can override this.
        /// </summary>
        public string? MergeQueueTestCommand { get; set; } = null;

        /// <summary>
        /// Longest time, in seconds, a merge-queue test command may run. When it expires the queue
        /// stops the command and its whole process tree and fails the entry. Clamped to [1, 86400].
        /// </summary>
        public int MergeQueueTestTimeoutSeconds
        {
            get => _MergeQueueTestTimeoutSeconds;
            set => _MergeQueueTestTimeoutSeconds = Math.Max(1, Math.Min(86400, value));
        }

        /// <summary>
        /// Path to the GitHub CLI executable (gh). Default: gh (resolved via PATH).
        /// </summary>
        public string GhCliPath { get; set; } = "gh";

        /// <summary>
        /// Path to the GitLab CLI executable (glab). Default: glab (resolved via PATH).
        /// </summary>
        public string GlabCliPath { get; set; } = "glab";

        /// <summary>
        /// Optional API key for Admiral REST API authentication.
        /// Deprecated: retained for backward compatibility, maps to synthetic admin identity.
        /// </summary>
        public string? ApiKey { get; set; } = null;

        /// <summary>
        /// Optional global GitHub token used for Armada-managed GitHub integrations.
        /// A vessel-specific override takes precedence when present.
        /// </summary>
        public string? GitHubToken { get; set; } = null;

        /// <summary>
        /// Path to the external web dashboard directory (React build output).
        /// When set, the server serves static files from this directory at /dashboard.
        /// When null/empty, the server looks for a dashboard directory holding index.html in the data
        /// directory, next to the executable, and in the source React build output.
        /// </summary>
        public string? DashboardPath { get; set; } = null;

        /// <summary>
        /// Whether self-registration via POST /api/v1/onboarding is enabled.
        /// </summary>
        public bool AllowSelfRegistration { get; set; } = true;

        /// <summary>
        /// Whether the Admiral may start on a non-loopback REST hostname while the seeded default credentials (the
        /// default admin password or the well-known "default" bearer token) are still active. False by default: startup
        /// refuses, naming the credentials and how to replace them. Setting this to true is an explicit risk
        /// acceptance for unattended hosts; startup then logs a warning instead of refusing.
        /// </summary>
        public bool AllowDefaultCredentialsOnNetwork { get; set; } = false;

        /// <summary>
        /// Whether POST /api/v1/server/stop and POST /api/v1/server/restart require a global administrator.
        /// True by default, so an unauthenticated caller cannot stop the server. Helm sends its configured
        /// bearer credential (the seeded default credential when none is configured), so local stop and
        /// restart keep working. Set false only for a server that no untrusted client can reach.
        /// </summary>
        public bool RequireAuthForShutdown { get; set; } = true;

        /// <summary>
        /// AES-256 encryption key for session tokens.
        /// Auto-generated if not provided.
        /// </summary>
        public string? SessionTokenEncryptionKey { get; set; } = null;

        /// <summary>
        /// Default agent runtime to use when auto-creating captains.
        /// Null means auto-detect from PATH.
        /// </summary>
        public string? DefaultRuntime { get; set; } = null;

        /// <summary>
        /// Hosted cloud providers an API-endpoint captain may run against. Empty by default: only
        /// operator-hosted Ollama and OpenAI-compatible endpoints run until an operator lists a
        /// provider here explicitly.
        /// </summary>
        public List<ModelProviderEnum> ApiCaptainCloudProviders { get; set; } = new List<ModelProviderEnum>();

        /// <summary>
        /// Enable desktop notifications on mission completion/failure.
        /// </summary>
        public bool Notifications { get; set; } = true;

        /// <summary>
        /// Ring terminal bell on mission completion/failure during watch.
        /// </summary>
        public bool TerminalBell { get; set; } = true;

        /// <summary>
        /// Minimum number of <c>AuditDeepPicked = true</c> entries pending review before
        /// admiral fires a desktop notification on the next health-check cycle. 0 disables
        /// the notification entirely. Default is 1 -- as soon as Judge flags one entry,
        /// the human gets pinged. Bump this when the audit drain is healthy and you want
        /// fewer pings (e.g. only ping when a backlog forms).
        /// </summary>
        public int AuditQueueNotifyThreshold { get; set; } = 1;

        /// <summary>
        /// Debounce window in minutes between consecutive audit-queue notifications. Once a
        /// notification fires, admiral waits at least this many minutes before firing
        /// another even if the queue depth is still above the threshold. Prevents a burst
        /// of landings from spamming the desktop. Default is 30 minutes.
        /// </summary>
        public int AuditQueueNotifyDebounceMinutes { get; set; } = 30;

        /// <summary>
        /// Idle captain timeout in seconds before auto-removal.
        /// 0 = disabled (captains persist indefinitely).
        /// </summary>
        public int IdleCaptainTimeoutSeconds
        {
            get => _IdleCaptainTimeoutSeconds;
            set
            {
                if (value < 0) throw new ArgumentOutOfRangeException(nameof(IdleCaptainTimeoutSeconds), "Must be >= 0");
                _IdleCaptainTimeoutSeconds = value;
            }
        }

        /// <summary>
        /// Per-runtime agent configuration.
        /// </summary>
        public List<AgentSettings> Agents { get; set; } = new List<AgentSettings>();

        /// <summary>
        /// Escalation rules for automated notifications.
        /// </summary>
        public List<EscalationRule> EscalationRules { get; set; } = new List<EscalationRule>();

        /// <summary>
        /// Database connection settings.
        /// When set, takes precedence over DatabasePath for database initialization.
        /// </summary>
        public DatabaseSettings Database
        {
            get => _Database;
            set => _Database = value ?? new DatabaseSettings();
        }

        /// <summary>
        /// REST API listener settings.
        /// </summary>
        public RestSettings Rest { get; set; } = new RestSettings();

        /// <summary>
        /// Message template settings for commit messages and PR descriptions.
        /// </summary>
        public MessageTemplateSettings MessageTemplates { get; set; } = new MessageTemplateSettings();

        /// <summary>
        /// Detached Harbor runner link settings. Harbor is disabled by default.
        /// </summary>
        public HarborSettings Harbor
        {
            get => _Harbor;
            set => _Harbor = value ?? new HarborSettings();
        }

        /// <summary>
        /// Remote-control tunnel settings.
        /// </summary>
        public RemoteControlSettings RemoteControl
        {
            get => _RemoteControl;
            set => _RemoteControl = value ?? new RemoteControlSettings();
        }

        /// <summary>
        /// Credential-login throttling and lockout: failed email and password logins per account and per client
        /// address (429 with Retry-After while locked out).
        /// </summary>
        public LoginRateLimitSettings LoginRateLimit
        {
            get => _LoginRateLimit;
            set => _LoginRateLimit = value ?? new LoginRateLimitSettings();
        }

        /// <summary>
        /// Optional: configuration for admiral-side event-driven orchestrator wakes via Claude Code
        /// Routines /fire API. Null or absent means the feature is disabled; admiral runs as today.
        /// </summary>
        public RemoteTriggerSettings? RemoteTrigger { get; set; }

        /// <summary>
        /// Optional: configuration for outbound CD webhooks. When a release is approved
        /// (transitions to Shipped), the admiral POSTs release evidence to the configured endpoint.
        /// Null or absent means the feature is disabled; admiral runs as today.
        /// </summary>
        public CdWebhookSettings? CdWebhook { get; set; }

        /// <summary>
        /// Armada-native mission failure recovery policy.
        /// </summary>
        public AutonomousRecoverySettings AutonomousRecovery
        {
            get => _AutonomousRecovery;
            set => _AutonomousRecovery = value ?? new AutonomousRecoverySettings();
        }

        /// <summary>
        /// Typed-decision system (TypeSafe Jev) policy. Off by default: no decision point consults
        /// the model until the owner enables it and the change is deployed. In the reference-swap
        /// hot-reload list so the mode flips live and an MCP settings write cannot clobber it.
        /// </summary>
        public TypedDecisionSettings TypedDecisions
        {
            get => _TypedDecisions;
            set => _TypedDecisions = value ?? new TypedDecisionSettings();
        }

        /// <summary>
        /// Operator-configured banned-diff patterns. The banned-diff guard fails a change whose added
        /// lines match any of these; the list ships EMPTY, so the guard is a no-op until a deployment
        /// adds a pattern. Domain-specific bans (a deployment's own forbidden code paths) live here as
        /// configuration, never in this product's source. Hot-reloads in place.
        /// </summary>
        public List<BannedDiffPatternRule> BannedDiffPatterns
        {
            get => _BannedDiffPatterns;
            set => _BannedDiffPatterns = value ?? new List<BannedDiffPatternRule>();
        }

        /// <summary>
        /// Extra environment variable names a captain process must never inherit from the admiral, beyond the
        /// model-provider and typed-decision key variables and the admiral's own credential-named variables,
        /// which are removed already. Names only, never values. Hot-reloads in place.
        /// </summary>
        public List<string> CaptainEnvironmentScrubNames
        {
            get => _CaptainEnvironmentScrubNames;
            set => _CaptainEnvironmentScrubNames = value ?? new List<string>();
        }

        /// <summary>
        /// Shared captain context recall policy: enabled state, optional text byte budget and durable
        /// mission call maximum across every recall tool. Recall changes no source content.
        /// </summary>
        public ContextRetrievalSettings ContextRetrieval
        {
            get => _ContextRetrieval;
            set => _ContextRetrieval = value ?? new ContextRetrievalSettings();
        }

        /// <summary>
        /// WebSocket event hub limits: retained replay history and per-session outbound queue. Read at startup.
        /// </summary>
        public WebSocketSettings WebSocket
        {
            get => _WebSocket;
            set => _WebSocket = value ?? new WebSocketSettings();
        }

        /// <summary>
        /// Near-instant runtime crash-loop detection and captain benching policy.
        /// </summary>
        public CrashLoopDetectionSettings CrashLoopDetection
        {
            get => _CrashLoopDetection;
            set => _CrashLoopDetection = value ?? new CrashLoopDetectionSettings();
        }

        /// <summary>
        /// Provider usage/quota limit quarantine and auto-restore policy.
        /// </summary>
        public CaptainQuarantineSettings CaptainQuarantine
        {
            get => _CaptainQuarantine;
            set => _CaptainQuarantine = value ?? new CaptainQuarantineSettings();
        }

        /// <summary>
        /// Resource-pressure admission policy applied before a captain is launched.
        /// </summary>
        public ResourcePressureAdmissionSettings ResourcePressureAdmission
        {
            get => _ResourcePressureAdmission;
            set => _ResourcePressureAdmission = value ?? new ResourcePressureAdmissionSettings();
        }

        /// <summary>
        /// Armada-native incident mitigation and closure policy.
        /// </summary>
        public IncidentLifecycleSettings IncidentLifecycle
        {
            get => _IncidentLifecycle;
            set => _IncidentLifecycle = value ?? new IncidentLifecycleSettings();
        }

        /// <summary>
        /// Codebase indexing settings.
        /// </summary>
        public CodeIndexSettings CodeIndex
        {
            get => _CodeIndex;
            set => _CodeIndex = value ?? new CodeIndexSettings();
        }

        /// <summary>
        /// Self-deploy settings for rebuilding and supervised restart when the
        /// self-hosted vessel lands to its own default branch.
        /// </summary>
        public SelfDeploySettings SelfDeploy
        {
            get => _SelfDeploy;
            set => _SelfDeploy = value ?? new SelfDeploySettings();
        }

        /// <summary>
        /// Model-tier reservation settings: which personas are reserved for high-tier
        /// captains versus routed to mid/low with high held back as a last resort.
        /// Product defaults are empty and policy-neutral.
        /// </summary>
        public ModelTierSettings ModelTier
        {
            get => _ModelTier;
            set => _ModelTier = value ?? new ModelTierSettings();
        }

        /// <summary>
        /// Dispatch-time validation policy, including the optional stage-persona title
        /// prefix guard. Default off with an empty prefix list.
        /// </summary>
        public VoyageDispatchSettings VoyageDispatch
        {
            get => _VoyageDispatch;
            set => _VoyageDispatch = value ?? new VoyageDispatchSettings();
        }

        /// <summary>
        /// Ask Armada conversation policy, including the native shell and file tool access of CLI runtimes
        /// launched for an Ask turn. Defaults to read-only native tools.
        /// </summary>
        public AskSettings Ask
        {
            get => _Ask;
            set => _Ask = value ?? new AskSettings();
        }

        /// <summary>
        /// Read-only captain-log screening policy. Default off with an empty boundary-pattern
        /// list, so a fresh install reads no captain log and the boundary rule reports nothing
        /// until an operator supplies the terms their deployment treats as private.
        /// </summary>
        public CaptainLogScreeningSettings CaptainLogScreening
        {
            get => _CaptainLogScreening;
            set => _CaptainLogScreening = value ?? new CaptainLogScreeningSettings();
        }

        /// <summary>
        /// Extra prompt templates seeded on startup. Product defaults are empty; a
        /// deployment adds specialist-reviewer templates here instead of baking them
        /// into code. Applied at process start; a change requires a restart.
        /// </summary>
        public List<AdditionalPromptTemplateSettings> AdditionalPromptTemplates
        {
            get => _AdditionalPromptTemplates;
            set => _AdditionalPromptTemplates = value ?? new List<AdditionalPromptTemplateSettings>();
        }

        /// <summary>
        /// Extra personas seeded on startup. Product defaults are empty. Applied at
        /// process start; a change requires a restart.
        /// </summary>
        public List<AdditionalPersonaSettings> AdditionalPersonas
        {
            get => _AdditionalPersonas;
            set => _AdditionalPersonas = value ?? new List<AdditionalPersonaSettings>();
        }

        /// <summary>
        /// Extra pipelines seeded on startup. Product defaults are empty. Applied at
        /// process start; a change requires a restart.
        /// </summary>
        public List<AdditionalPipelineSettings> AdditionalPipelines
        {
            get => _AdditionalPipelines;
            set => _AdditionalPipelines = value ?? new List<AdditionalPipelineSettings>();
        }

        /// <summary>
        /// External model provider registry used to route captain models to
        /// non-native endpoints. A provider is registered by model-id namespace
        /// prefix, for example <c>example-provider</c>.
        /// </summary>
        public ModelProvidersSettings ModelProviders
        {
            get => _ModelProviders;
            set => _ModelProviders = value ?? new ModelProvidersSettings();
        }

        /// <summary>
        /// Server-only credential files for model endpoints, keyed by endpoint id. A mapped endpoint's API key is
        /// read from its file each time a runtime is built, and is never stored on the endpoint record.
        /// </summary>
        public ModelEndpointCredentialSettings ModelEndpointCredentials
        {
            get => _ModelEndpointCredentials;
            set => _ModelEndpointCredentials = value ?? new ModelEndpointCredentialSettings();
        }

        /// <summary>
        /// Optional API-equivalent usage cost from Weathertop public rate cards. Off by default; when on, only the public
        /// rate cards are fetched and every cost is computed locally, so no usage leaves the server.
        /// </summary>
        public WeathertopSettings Weathertop
        {
            get => _Weathertop;
            set => _Weathertop = value ?? new WeathertopSettings();
        }

        /// <summary>
        /// Architect captain decomposition settings.
        /// </summary>
        public ArchitectSettings Architect
        {
            get => _Architect ??= new ArchitectSettings();
            set => _Architect = value ?? throw new ArgumentNullException(nameof(Architect));
        }

        /// <summary>
        /// Server-wide stage time defaults: the first-response timeout, the stage budget and the overrun action used when
        /// no stage, persona, captain or model endpoint sets one.
        /// </summary>
        public StageTimeSettings StageTime
        {
            get => _StageTime ??= new StageTimeSettings();
            set => _StageTime = value ?? new StageTimeSettings();
        }

        /// <summary>
        /// How observed stage duration takes part in captain selection.
        /// </summary>
        public StageSpeedSettings StageSpeed
        {
            get => _StageSpeed ??= new StageSpeedSettings();
            set => _StageSpeed = value ?? new StageSpeedSettings();
        }

        /// <summary>
        /// Slice cap the Architect is given when the pre-Architect probe sizes the request Small. Default 1; clamped
        /// to [1, 50]. A pipeline's MaxArchitectSlices wins over it, and the vessel mission limit stays a hard ceiling.
        /// </summary>
        public int ArchitectSliceCapSmall
        {
            get => _ArchitectSliceCapSmall;
            set => _ArchitectSliceCapSmall = Math.Max(1, Math.Min(50, value));
        }

        /// <summary>
        /// Slice cap for a Medium request. Default 2; clamped to [1, 50].
        /// </summary>
        public int ArchitectSliceCapMedium
        {
            get => _ArchitectSliceCapMedium;
            set => _ArchitectSliceCapMedium = Math.Max(1, Math.Min(50, value));
        }

        /// <summary>
        /// Slice cap for a Large request. Default 4; clamped to [1, 50].
        /// </summary>
        public int ArchitectSliceCapLarge
        {
            get => _ArchitectSliceCapLarge;
            set => _ArchitectSliceCapLarge = Math.Max(1, Math.Min(50, value));
        }

        /// <summary>
        /// Path of the settings file this instance is bound to. The settings-file watcher reads it and the
        /// one-time tier-record migration writes it, so a process that gives its settings their own path
        /// neither reacts to nor overwrites another process's settings file. Blank restores the default.
        /// Bound at startup and excluded from hot reload, like the other path settings.
        /// </summary>
        [JsonIgnore]
        public string SettingsFilePath
        {
            get => _SettingsFilePath;
            set => _SettingsFilePath = String.IsNullOrWhiteSpace(value) ? DefaultSettingsPath : value;
        }

        /// <summary>
        /// Autonomous objective scheduler settings.
        /// </summary>
        public AutonomousObjectiveSchedulerSettings AutonomousObjectiveScheduler
        {
            get => _AutonomousObjectiveScheduler;
            set => _AutonomousObjectiveScheduler = value ?? new AutonomousObjectiveSchedulerSettings();
        }

        /// <summary>
        /// Dock-boundary diff scanning settings. Controls secret scanning, private-identifier
        /// denylist evaluation, and public-repo classification for pre-commit and landing gates.
        /// </summary>
        public DockBoundarySettings DockBoundary
        {
            get => _DockBoundary;
            set => _DockBoundary = value ?? new DockBoundarySettings();
        }

        /// <summary>
        /// Definition-of-done gate settings that control in-dock build and unit-test verification
        /// for Worker missions before they are accepted as complete.
        /// </summary>
        public DefinitionOfDoneSettings DefinitionOfDone
        {
            get => _DefinitionOfDone;
            set => _DefinitionOfDone = value ?? new DefinitionOfDoneSettings();
        }

        /// <summary>
        /// Whether dispatch arms a voyage with its own Build and UnitTest Checks, so a voyage is
        /// never condemned at the Judge stage for carrying none.
        /// </summary>
        public VoyageCheckArmingSettings VoyageCheckArming
        {
            get => _VoyageCheckArming;
            set => _VoyageCheckArming = value ?? new VoyageCheckArmingSettings();
        }

        /// <summary>
        /// Whether a landing validates the actual merged commit against the vessel's required checks
        /// before it advances or publishes the target branch, and which vessels explicitly require none.
        /// </summary>
        public IntegrationValidationSettings IntegrationValidation
        {
            get => _IntegrationValidation;
            set => _IntegrationValidation = value ?? new IntegrationValidationSettings();
        }

        /// <summary>
        /// Disk-lifecycle settings that bound and make observable the reclamation of
        /// Armada-owned storage. Destructive periodic cleanup is off by default (dry-run
        /// observability first, per the direct-edit rollout constraint).
        /// </summary>
        public DiskLifecycleSettings DiskLifecycle
        {
            get => _DiskLifecycle;
            set => _DiskLifecycle = value ?? new DiskLifecycleSettings();
        }

        /// <summary>
        /// Administrator storage inventory settings: the bounds and refresh interval of the read-only
        /// scan of Armada's on-disk data and database.
        /// </summary>
        public StorageSettings Storage
        {
            get => _Storage;
            set => _Storage = value ?? new StorageSettings();
        }

        /// <summary>Allow-listed roots for global-administrator checkout discovery and import.</summary>
        public VesselImportSettings VesselImport
        {
            get => _VesselImport;
            set => _VesselImport = value ?? new VesselImportSettings();
        }

        /// <summary>
        /// History archive settings: the S3-compatible bucket that receives raw history before it is
        /// freed locally, and the retention of raw objects and trace records. Disabled by default;
        /// while it is disabled, history past its retention is kept.
        /// </summary>
        public ArchiveSettings Archive
        {
            get => _Archive;
            set => _Archive = value ?? new ArchiveSettings();
        }

        /// <summary>
        /// Telemetry export settings (OpenTelemetry via Prometheus/Grafana/Loki). Disabled by default,
        /// so a fresh install ships no telemetry surface until an operator opts in.
        /// </summary>
        public TelemetrySettings Telemetry
        {
            get => _Telemetry;
            set => _Telemetry = value ?? new TelemetrySettings();
        }

        #endregion

        #region Private-Members

        private string _DataDirectory = Constants.DefaultDataDirectory;

        private string _DatabasePath = Path.Combine(
            Constants.DefaultDataDirectory,
            Constants.DefaultDatabaseFilename);

        private string _LogDirectory = Path.Combine(
            Constants.DefaultDataDirectory,
            "logs");

        private string _DocksDirectory = Path.Combine(
            Constants.DefaultDataDirectory,
            "docks");

        private string _ReposDirectory = Path.Combine(
            Constants.DefaultDataDirectory,
            "repos");

        private int _AdmiralPort = Constants.DefaultAdmiralPort;
        private int _McpPort = Constants.DefaultMcpPort;
        private int _HeartbeatIntervalSeconds = Constants.DefaultHeartbeatIntervalSeconds;
        private int _LaunchProcessIdGraceSeconds = 30;
        private int _MergeQueueTestTimeoutSeconds = 3600;
        private int _MaxInterruptedExitRedispatchAttempts = 2;
        private int _StallThresholdMinutes = Constants.DefaultStallThresholdMinutes;
        private int _StallChildProcessCeilingMinutes = 45;
        private int _StageWatchdogTimeoutMinutes = 30;
        private int _MaxRecoveryAttempts = Constants.DefaultMaxRecoveryAttempts;
        private long _MaxLogFileSizeBytes = Constants.DefaultMaxLogFileSizeBytes;
        private int _MaxLogFileCount = Constants.DefaultMaxLogFileCount;
        private int _DataRetentionDays = Constants.DefaultDataRetentionDays;
        private int _ProductionFactRetentionDays = Constants.DefaultProductionFactRetentionDays;
        private int _BranchCleanupSweepIntervalCycles = 200;
        private int _BranchCleanupPreservedRefRetentionDays = 14;
        private int _RequestHistoryRetentionDays = Constants.DefaultRequestHistoryRetentionDays;
        private int _RequestHistoryMaxBodyBytes = Constants.DefaultRequestHistoryMaxBodyBytes;
        private int _PlanningSessionRetentionDays = 0;
        private int _PlanningSessionInactivityTimeoutMinutes = 0;
        private int _PlanningSessionAbandonmentTimeoutMinutes = Constants.DefaultPlanningSessionAbandonmentTimeoutMinutes;
        private int _MaxLandingRetries = 3;
        private int _MinIdleCaptains = 0;
        private int _MaxCaptains = 0;
        private int _MaxConcurrentCaptainWorkloads = 0;
        private int _CaptainInstructionByteBudget = DefaultCaptainInstructionByteBudget;
        private int _PromptVariantCompactMaxContextTokens = DefaultPromptVariantCompactMaxContextTokens;
        private int _PromptVariantLeanMaxContextTokens = DefaultPromptVariantLeanMaxContextTokens;
        private string? _OutputRepairNormalizerCaptainId = null;
        private string? _AiMemoryRoot = null;
        private int _IdleCaptainTimeoutSeconds = Constants.DefaultIdleCaptainTimeoutSeconds;
        private RemoteControlSettings _RemoteControl = new RemoteControlSettings();
        private LoginRateLimitSettings _LoginRateLimit = new LoginRateLimitSettings();
        private HarborSettings _Harbor = new HarborSettings();
        private DatabaseSettings _Database = new DatabaseSettings();
        private CodeIndexSettings _CodeIndex = new CodeIndexSettings();
        private SelfDeploySettings _SelfDeploy = new SelfDeploySettings();
        private ModelTierSettings _ModelTier = new ModelTierSettings();
        private VoyageDispatchSettings _VoyageDispatch = new VoyageDispatchSettings();
        private CaptainLogScreeningSettings _CaptainLogScreening = new CaptainLogScreeningSettings();
        private List<AdditionalPromptTemplateSettings> _AdditionalPromptTemplates = new List<AdditionalPromptTemplateSettings>();
        private List<AdditionalPersonaSettings> _AdditionalPersonas = new List<AdditionalPersonaSettings>();
        private List<AdditionalPipelineSettings> _AdditionalPipelines = new List<AdditionalPipelineSettings>();
        private ModelProvidersSettings _ModelProviders = new ModelProvidersSettings();
        private ModelEndpointCredentialSettings _ModelEndpointCredentials = new ModelEndpointCredentialSettings();
        private WeathertopSettings _Weathertop = new WeathertopSettings();
        private string? _ClaudeCodeEntrypoint = null;
        private ArchitectSettings? _Architect;
        private StageTimeSettings? _StageTime;
        private StageSpeedSettings? _StageSpeed;
        private int _ArchitectSliceCapSmall = 1;
        private int _ArchitectSliceCapMedium = 2;
        private int _ArchitectSliceCapLarge = 4;
        private AutonomousRecoverySettings _AutonomousRecovery = new AutonomousRecoverySettings();
        private TypedDecisionSettings _TypedDecisions = new TypedDecisionSettings();
        private List<BannedDiffPatternRule> _BannedDiffPatterns = new List<BannedDiffPatternRule>();
        private List<string> _CaptainEnvironmentScrubNames = new List<string>();
        private ContextRetrievalSettings _ContextRetrieval = new ContextRetrievalSettings();
        private CrashLoopDetectionSettings _CrashLoopDetection = new CrashLoopDetectionSettings();
        private WebSocketSettings _WebSocket = new WebSocketSettings();
        private CaptainQuarantineSettings _CaptainQuarantine = new CaptainQuarantineSettings();
        private AskSettings _Ask = new AskSettings();
        private ResourcePressureAdmissionSettings _ResourcePressureAdmission = new ResourcePressureAdmissionSettings();
        private IncidentLifecycleSettings _IncidentLifecycle = new IncidentLifecycleSettings();
        private AutonomousObjectiveSchedulerSettings _AutonomousObjectiveScheduler = new AutonomousObjectiveSchedulerSettings();
        private DockBoundarySettings _DockBoundary = new DockBoundarySettings();
        private DefinitionOfDoneSettings _DefinitionOfDone = new DefinitionOfDoneSettings();
        private VoyageCheckArmingSettings _VoyageCheckArming = new VoyageCheckArmingSettings();
        private IntegrationValidationSettings _IntegrationValidation = new IntegrationValidationSettings();
        private DiskLifecycleSettings _DiskLifecycle = new DiskLifecycleSettings();
        private StorageSettings _Storage = new StorageSettings();
        private VesselImportSettings _VesselImport = new VesselImportSettings();
        private ArchiveSettings _Archive = new ArchiveSettings();
        private TelemetrySettings _Telemetry = new TelemetrySettings();
        private string _SettingsFilePath = DefaultSettingsPath;
        private bool _DatabasePathConfigured = false;

        #endregion

        #region Constructors-and-Factories

        /// <summary>
        /// Instantiate with defaults.
        /// </summary>
        public ArmadaSettings()
        {
            if (Agents.Count == 0)
            {
                Agents.Add(new AgentSettings(
                    Enums.AgentRuntimeEnum.ClaudeCode,
                    "claude",
                    "--dangerously-skip-permissions --print")
                {
                    SupportsResume = true,
                    Environment = new Dictionary<string, string>
                    {
                        ["CLAUDE_CODE_DISABLE_NONINTERACTIVE_HINT"] = "1"
                    }
                });

                Agents.Add(new AgentSettings(
                    Enums.AgentRuntimeEnum.Codex,
                    "codex",
                    "--approval-mode full-auto"));

                Agents.Add(new AgentSettings(
                    Enums.AgentRuntimeEnum.Gemini,
                    "gemini",
                    "--sandbox none -p"));

                Agents.Add(new AgentSettings(
                    Enums.AgentRuntimeEnum.Cursor,
                    "cursor",
                    "--agent --prompt"));

                Agents.Add(new AgentSettings(
                    Enums.AgentRuntimeEnum.OpenCode,
                    "opencode",
                    "run --format json --dangerously-skip-permissions"));

                Agents.Add(new AgentSettings(
                    Enums.AgentRuntimeEnum.Mux,
                    "mux",
                    "print --yolo"));
            }
        }

        #endregion

        #region Public-Methods

        /// <summary>
        /// Ensure all required directories exist.
        /// </summary>
        public void InitializeDirectories()
        {
            NormalizePaths();
            Directory.CreateDirectory(DataDirectory);
            string? dbDirectory = Path.GetDirectoryName(DatabasePath);
            if (!String.IsNullOrEmpty(dbDirectory))
                Directory.CreateDirectory(dbDirectory);
            Directory.CreateDirectory(LogDirectory);
            Directory.CreateDirectory(DocksDirectory);
            Directory.CreateDirectory(ReposDirectory);
        }

        /// <summary>
        /// Apply the runtime-tunable values from another settings instance into this
        /// one, in place. Used by the settings file watcher so an edit to settings.json
        /// takes effect without a restart, and available to any caller that must update
        /// live settings without swapping the shared instance.
        ///
        /// Only values that are safe to change while the server runs are copied.
        /// Ports, filesystem paths, database settings, API keys, agent runtime
        /// definitions and remote-control settings are deliberately excluded: they are
        /// bound at startup or carry their own change protocol, so changing them here
        /// would leave the process inconsistent with its own bindings. Those still
        /// require a restart.
        ///
        /// Nested sections are merged with CopyFrom rather than reference assignment
        /// where a live service captures the nested object at construction, so the
        /// running service observes the new values.
        /// </summary>
        /// <param name="source">Settings to copy runtime-tunable values from. Null is ignored.</param>
        public void ApplyHotReloadableFrom(ArmadaSettings source)
        {
            if (source == null) return;

            // Capacity and dispatch pacing.
            MinIdleCaptains = source.MinIdleCaptains;
            MaxCaptains = source.MaxCaptains;
            MaxConcurrentCaptainWorkloads = source.MaxConcurrentCaptainWorkloads;
            HeartbeatIntervalSeconds = source.HeartbeatIntervalSeconds;
            LaunchProcessIdGraceSeconds = source.LaunchProcessIdGraceSeconds;
            MaxInterruptedExitRedispatchAttempts = source.MaxInterruptedExitRedispatchAttempts;
            StallThresholdMinutes = source.StallThresholdMinutes;
            StageWatchdogTimeoutMinutes = source.StageWatchdogTimeoutMinutes;
            IdleCaptainTimeoutSeconds = source.IdleCaptainTimeoutSeconds;
            MaxRecoveryAttempts = source.MaxRecoveryAttempts;
            MaxLandingRetries = source.MaxLandingRetries;
            CaptainInstructionByteBudget = source.CaptainInstructionByteBudget;
            ClaudeCodeEntrypoint = source.ClaudeCodeEntrypoint;
            AvailableLicensedContexts = new List<string>(source.AvailableLicensedContexts);

            // Landing behaviour.
            AutoPush = source.AutoPush;
            AutoCreatePullRequests = source.AutoCreatePullRequests;
            AutoMergePullRequests = source.AutoMergePullRequests;

            // Planning-session lifecycle.
            PlanningSessionRetentionDays = source.PlanningSessionRetentionDays;
            PlanningSessionInactivityTimeoutMinutes = source.PlanningSessionInactivityTimeoutMinutes;
            PlanningSessionAbandonmentTimeoutMinutes = source.PlanningSessionAbandonmentTimeoutMinutes;

            // Branch cleanup: the health loop reads the cadence on every cycle and the sweep reads the
            // retention window on every run.
            BranchCleanupSweepIntervalCycles = source.BranchCleanupSweepIntervalCycles;
            BranchCleanupPreservedRefRetentionDays = source.BranchCleanupPreservedRefRetentionDays;

            // Code index: only the staleness-sweep cadence reloads, because the health loop reads it on
            // every cycle. The rest of the section configures clients built at startup and needs a restart.
            CodeIndex.StalenessSweepIntervalCycles = source.CodeIndex.StalenessSweepIntervalCycles;

            // The admission gate is constructed with a reference to this nested object,
            // so it must be mutated in place or the running gate keeps the old limits.
            ResourcePressureAdmission.CopyFrom(source.ResourcePressureAdmission);

            // Read through the shared settings instance today, but merged in place so a
            // future by-reference consumer does not silently go stale.
            ApiCaptainCloudProviders = source.ApiCaptainCloudProviders;
            ModelTier.CopyFrom(source.ModelTier);
            VoyageDispatch.CopyFrom(source.VoyageDispatch);

            // The chat service reads this section through the shared settings instance on every Ask launch;
            // it is copied in place so a reload reaches the next launch.
            Ask.CopyFrom(source.Ask);

            // The log screen is constructed with a reference to this nested object, so it is copied
            // in place: a sub-section left out of this copy is silently ignored on every reload and
            // the feature reads as off however the settings file is edited.
            CaptainLogScreening.CopyFrom(source.CaptainLogScreening);

            // Read through the shared settings instance on every use.
            CaptainQuarantine = source.CaptainQuarantine;
            AutonomousRecovery = source.AutonomousRecovery;
            // Decision points hold this section by reference, so it is copied in place: the reloaded mode
            // reaches them, and a later settings write serializes the reloaded values rather than stale ones.
            TypedDecisions.CopyFrom(source.TypedDecisions);

            // Banned-diff patterns: replaced in place so a running check reads the current list.
            List<BannedDiffPatternRule> patterns = new List<BannedDiffPatternRule>();
            foreach (BannedDiffPatternRule rule in source.BannedDiffPatterns)
                if (rule != null) patterns.Add(rule.Clone());
            BannedDiffPatterns = patterns;
            CaptainEnvironmentScrubNames = new List<string>(source.CaptainEnvironmentScrubNames);
            BriefPathRewrites = new List<BriefPathRewrite>(source.BriefPathRewrites);
            // Read through the shared settings instance on every captain launch.
            List<CaptainEvidenceRoot> evidenceRoots = new List<CaptainEvidenceRoot>();
            foreach (CaptainEvidenceRoot root in source.CaptainEvidenceRoots)
                if (root != null) evidenceRoots.Add(new CaptainEvidenceRoot { Path = root.Path, VesselIds = new List<string>(root.VesselIds) });
            CaptainEvidenceRoots = evidenceRoots;
            // The crash-loop tracker and the definition-of-done gate are constructed with a reference to
            // these sections, so both are copied in place: a replaced object would leave them reading
            // the startup values while the admiral reads the reloaded ones.
            CrashLoopDetection.CopyFrom(source.CrashLoopDetection);
            AutonomousObjectiveScheduler = source.AutonomousObjectiveScheduler;
            IncidentLifecycle = source.IncidentLifecycle;
            DockBoundary = source.DockBoundary;
            DefinitionOfDone.CopyFrom(source.DefinitionOfDone);
            VoyageCheckArming = source.VoyageCheckArming;
            // Read through the shared settings instance on every landing.
            IntegrationValidation = source.IntegrationValidation;
            DiskLifecycle = source.DiskLifecycle;
            // The storage inventory service reads this section on every cycle, so it is copied in place.
            Storage.CopyFrom(source.Storage);
            VesselImport.CopyFrom(source.VesselImport);
            // The archive sink is built from this section at each use.
            Archive = source.Archive;
            Architect = source.Architect;

            // RemoteTriggerService captures this section at startup. Preserve the
            // object and mutate it so AgentWake can be armed or disarmed from the
            // watched settings file without an Admiral restart.
            RemoteTrigger ??= new RemoteTriggerSettings();
            RemoteTrigger.CopyFrom(source.RemoteTrigger);

            // MissionService captures the whole settings instance at construction and reads the
            // ContextRetrieval section at brief-generation time. Merge it in place so the
            // brief-slimming flag and its budgets can be turned on or off from the watched settings
            // file without an Admiral restart.
            ContextRetrieval ??= new ContextRetrievalSettings();
            ContextRetrieval.CopyFrom(source.ContextRetrieval);

            PromptVariantCompactMaxContextTokens = source.PromptVariantCompactMaxContextTokens;
            PromptVariantLeanMaxContextTokens = source.PromptVariantLeanMaxContextTokens;
            OutputRepairNormalizerCaptainId = source.OutputRepairNormalizerCaptainId;

            // StageTimeBudgetService and StageSpeedService hold these nested sections directly on
            // the live settings instance, so copy them in place along with the Architect slice caps.
            StageTime.CopyFrom(source.StageTime);
            StageSpeed.CopyFrom(source.StageSpeed);
            ArchitectSliceCapSmall = source.ArchitectSliceCapSmall;
            ArchitectSliceCapMedium = source.ArchitectSliceCapMedium;
            ArchitectSliceCapLarge = source.ArchitectSliceCapLarge;
            Weathertop.CopyFrom(source.Weathertop);
        }

        /// <summary>
        /// Save settings to a JSON file.
        /// </summary>
        /// <param name="path">File path. Defaults to <see cref="SettingsFilePath"/>, the file this
        /// instance is bound to, so a process never writes another process's settings file.</param>
        public async Task SaveAsync(string? path = null)
        {
            NormalizePaths();
            path ??= SettingsFilePath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string json = JsonSerializer.Serialize(this, _SerializerOptions);
            await File.WriteAllTextAsync(path, json).ConfigureAwait(false);
        }

        /// <summary>
        /// Load settings from a JSON file, or return defaults if file does not exist.
        /// </summary>
        /// <param name="path">File path. Defaults to ~/.armada/settings.json.</param>
        /// <returns>Loaded or default settings.</returns>
        public static async Task<ArmadaSettings> LoadAsync(string? path = null)
        {
            path ??= DefaultSettingsPath;
            if (!File.Exists(path))
            {
                ArmadaSettings defaults = new ArmadaSettings();
                defaults.SettingsFilePath = path;
                defaults.NormalizePaths();
                return defaults;
            }
            string json = await File.ReadAllTextAsync(path).ConfigureAwait(false);
            return FromJson(json, path);
        }

        /// <summary>
        /// Parse settings file content read from <paramref name="path"/>, exactly as <see cref="LoadAsync"/> does.
        /// </summary>
        /// <param name="json">Settings file content.</param>
        /// <param name="path">File the content was read from; the instance is bound to it.</param>
        /// <returns>Parsed settings.</returns>
        /// <exception cref="JsonException">The content is not valid settings JSON.</exception>
        public static ArmadaSettings FromJson(string json, string path)
        {
            ArmadaSettings? settings = JsonSerializer.Deserialize<ArmadaSettings>(json, _SerializerOptions);
            settings ??= new ArmadaSettings();
            // Bind the instance to the file it came from, so a later save, watch, or migration acts on that
            // file rather than on the default one.
            settings.SettingsFilePath = path;
            settings.NormalizePaths();
            return settings;
        }

        /// <summary>
        /// Resolve the effective GitHub token for the supplied vessel.
        /// </summary>
        /// <param name="vessel">Optional vessel context.</param>
        /// <returns>Vessel override first, otherwise the global settings token.</returns>
        public string? ResolveGitHubToken(Vessel? vessel = null)
        {
            if (vessel != null && !String.IsNullOrWhiteSpace(vessel.GitHubTokenOverride))
            {
                return vessel.GitHubTokenOverride!.Trim();
            }

            if (!String.IsNullOrWhiteSpace(GitHubToken))
            {
                return GitHubToken!.Trim();
            }

            return null;
        }

        #endregion

        #region Private-Methods

        private void NormalizePaths()
        {
            _Database ??= new DatabaseSettings();

            if (_Database.Type == DatabaseTypeEnum.Sqlite)
            {
                string sqlitePath = ResolveEffectiveSqlitePath();
                _Database.Filename = sqlitePath;
                _DatabasePath = sqlitePath;
                _DatabasePathConfigured = true;
            }

            _CodeIndex ??= new CodeIndexSettings();
            // An index directory that was never set follows this instance's data directory, so a server
            // given its own data directory never reads or writes another data directory's index.
            _CodeIndex.SetResolvedIndexDirectory(_CodeIndex.IndexDirectoryConfigured
                ? ResolvePathRelativeToDataDirectory(_CodeIndex.IndexDirectory)
                : Path.GetFullPath(Path.Combine(DataDirectory, CodeIndexSettings.DefaultDirectoryName)));

            _ModelTier ??= new ModelTierSettings();
            _ModelProviders ??= new ModelProvidersSettings();
            _ModelEndpointCredentials ??= new ModelEndpointCredentialSettings();
            _Weathertop ??= new WeathertopSettings();
        }

        private string ResolveEffectiveSqlitePath()
        {
            if (_Database.FilenameConfigured)
            {
                return ResolvePathRelativeToDataDirectory(_Database.Filename);
            }

            if (_DatabasePathConfigured)
            {
                return ResolvePathRelativeToDataDirectory(_DatabasePath);
            }

            return ResolvePathRelativeToDataDirectory(_Database.Filename);
        }

        private string ResolvePathRelativeToDataDirectory(string path)
        {
            if (Path.IsPathRooted(path))
                return Path.GetFullPath(path);

            return Path.GetFullPath(Path.Combine(DataDirectory, path));
        }

        #endregion

        #region Private-Static

        /// <summary>
        /// Default settings file path.
        /// </summary>
        public static readonly string DefaultSettingsPath = Path.Combine(
            Constants.DefaultDataDirectory,
            "settings.json");

        private static readonly JsonSerializerOptions _SerializerOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        #endregion
    }
}
