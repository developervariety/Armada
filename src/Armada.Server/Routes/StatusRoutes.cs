namespace Armada.Server.Routes
{
    using System.Diagnostics;
    using System.IO;
    using System.Runtime.InteropServices;
    using System.Text.Json;
    using WatsonWebserver;
    using WatsonWebserver.Core;
    using WatsonWebserver.Core.OpenApi;
    using Armada.Server;
    using Armada.Core;
    using ArmadaConstants = Armada.Core.Constants;
    using Armada.Core.Database;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services.Interfaces;
    using Armada.Core.Services;
    using Armada.Core.Settings;
    using SyslogLogging;

    /// <summary>
    /// REST API routes for status management.
    /// </summary>
    public class StatusRoutes
    {
        private readonly DatabaseDriver _database;
        private readonly ArmadaSettings _settings;
        private readonly IAdmiralService _admiral;
        private readonly Action _stopCallback;
        private readonly DateTime _startUtc;
        private readonly JsonSerializerOptions _jsonOptions;
        private readonly LoggingModule _logging;
        private readonly IBuildDriftService? _buildDrift;
        private readonly Func<RemoteTunnelStatus>? _getRemoteTunnelStatus;
        private readonly Func<Task>? _onRemoteControlSettingsChanged;
        private readonly Func<TypedCapacityEscalationAdapter?>? _getCapacityAdapter;
        private readonly TypedDecisionKeyStore? _typedDecisionKeys;
        private readonly SettingsReloadService _settingsReload;
        private readonly Action? _onWeathertopSettingsChanged;
        private const int _DoctorDatabaseTimeoutSeconds = 5;

        /// <summary>
        /// Instantiate.
        /// </summary>
        /// <param name="database">Database driver.</param>
        /// <param name="settings">Application settings.</param>
        /// <param name="admiral">Admiral coordination service.</param>
        /// <param name="stopCallback">Server shutdown callback.</param>
        /// <param name="startUtc">Server start timestamp.</param>
        /// <param name="jsonOptions">JSON serializer options.</param>
        /// <param name="logging">Logging module.</param>
        /// <param name="buildDrift">Optional build drift service.</param>
        /// <param name="getRemoteTunnelStatus">Optional callback that returns the current remote tunnel status.</param>
        /// <param name="onRemoteControlSettingsChanged">Optional callback invoked after remote-control settings are updated.</param>
        /// <param name="getCapacityAdapter">Optional accessor returning the capacity-escalation typed decision adapter.</param>
        /// <param name="typedDecisionKeys">Optional typed-decision provider key store.</param>
        /// <param name="settingsReload">Optional settings reload service.</param>
        /// <param name="onWeathertopSettingsChanged">Optional callback invoked after Weathertop settings are updated.</param>
        public StatusRoutes(
            DatabaseDriver database,
            ArmadaSettings settings,
            IAdmiralService admiral,
            Action stopCallback,
            DateTime startUtc,
            JsonSerializerOptions jsonOptions,
            LoggingModule logging,
            IBuildDriftService? buildDrift = null,
            Func<RemoteTunnelStatus>? getRemoteTunnelStatus = null,
            Func<Task>? onRemoteControlSettingsChanged = null,
            Func<TypedCapacityEscalationAdapter?>? getCapacityAdapter = null,
            TypedDecisionKeyStore? typedDecisionKeys = null,
            SettingsReloadService? settingsReload = null,
            Action? onWeathertopSettingsChanged = null)
        {
            _database = database;
            _settings = settings;
            _admiral = admiral;
            _stopCallback = stopCallback;
            _startUtc = startUtc;
            _jsonOptions = jsonOptions;
            _logging = logging;
            _buildDrift = buildDrift;
            _getRemoteTunnelStatus = getRemoteTunnelStatus;
            _onRemoteControlSettingsChanged = onRemoteControlSettingsChanged;
            _getCapacityAdapter = getCapacityAdapter;
            _typedDecisionKeys = typedDecisionKeys;
            _settingsReload = settingsReload ?? new SettingsReloadService(settings, token => database.Captains.EnumerateAsync(token));
            _onWeathertopSettingsChanged = onWeathertopSettingsChanged;
        }

        /// <summary>
        /// Register routes with the application.
        /// </summary>
        /// <param name="app">Webserver.</param>
        /// <param name="authenticate">Authentication middleware.</param>
        /// <param name="authz">Authorization service.</param>
        public void Register(
            Webserver app,
            Func<WatsonWebserver.Core.HttpContextBase, Task<AuthContext>> authenticate,
            IAuthorizationService authz)
        {
            string _Header = "[ArmadaServer] ";

            // Status
            app.Get("/api/v1/status", async (ApiRequest req) =>
            {
                AuthContext ctx = await authenticate(req.Http).ConfigureAwait(false);
                if (!authz.IsAuthorized(ctx, req.Http.Request.Method.ToString(), req.Http.Request.Url.RawWithoutQuery))
                {
                    return RouteAuthRefusal.Refuse(req, ctx);
                }
                ArmadaStatus status = await _admiral.GetStatusAsync().ConfigureAwait(false);
                if (_typedDecisionKeys != null)
                    status.TypedDecisions = TypedDecisionStatusBuilder.Build(_settings.TypedDecisions, _typedDecisionKeys);
                return status;
            },
            api => api
                .WithTag("Status")
                .WithSummary("Get Armada status")
                .WithDescription("Returns aggregate status including captain counts, mission breakdown, active voyages, and recent signals.")
                .WithResponse(200, OpenApiJson.For<ArmadaStatus>("Armada status dashboard"))
                .WithSecurity("ApiKey"));

            app.Get("/api/v1/status/health", async (ApiRequest req) =>
            {
                TimeSpan uptime = DateTime.UtcNow - _startUtc;
                BuildDriftReport? driftReport = null;
                if (_buildDrift != null)
                {
                    try
                    {
                        driftReport = await _buildDrift.GetReportAsync().ConfigureAwait(false);
                    }
                    catch
                    {
                        // health endpoint must not fail due to drift lookup
                    }
                }
                return new
                {
                    Status = "healthy",
                    Timestamp = DateTime.UtcNow,
                    StartUtc = _startUtc,
                    Uptime = uptime.ToString(@"d\.hh\:mm\:ss"),
                    Version = ArmadaConstants.ProductVersion,
                    Ports = new
                    {
                        Admiral = _settings.AdmiralPort,
                        Mcp = _settings.McpPort
                    },
                    RemoteTunnel = BuildRemoteTunnelStatus(),
                    RunningCommit = driftReport?.RunningCommit,
                    LandedCommit = driftReport?.LandedCommit,
                    BehindBy = driftReport?.BehindBy ?? 0,
                    DriftWarning = driftReport?.Warning
                };
            },
            api => api
                .WithTag("Status")
                .WithSummary("Health check")
                .WithDescription("Returns health status. Does not require authentication."));

            app.Get("/api/v1/doctor", async (ApiRequest req) =>
            {
                AuthContext ctx = await authenticate(req.Http).ConfigureAwait(false);
                if (!authz.IsAuthorized(ctx, req.Http.Request.Method.ToString(), req.Http.Request.Url.RawWithoutQuery))
                {
                    return RouteAuthRefusal.Refuse(req, ctx);
                }
                List<object> results = new List<object>();

                // Server paths, database location and runtime binary paths describe the host, so only a global
                // administrator sees them; every other caller gets the same checks without those details.
                bool showHostDetails = ctx.IsAdmin;

                // 1. Settings File
                try
                {
                    string settingsPath = ArmadaSettings.DefaultSettingsPath;
                    if (File.Exists(settingsPath))
                        results.Add(new { Name = "Settings", Status = "Pass", Message = showHostDetails ? "Settings loaded from " + settingsPath : "Settings loaded" });
                    else
                        results.Add(new { Name = "Settings", Status = "Fail", Message = showHostDetails ? "Settings file not found at " + settingsPath : "Settings file not found" });
                }
                catch (Exception ex)
                {
                    results.Add(new { Name = "Settings", Status = "Fail", Message = showHostDetails ? "Error checking settings: " + ex.Message : "Error checking settings" });
                }

                // 2. Git Availability
                try
                {
                    ProcessStartInfo gitPsi = new ProcessStartInfo("git");
                    gitPsi.ArgumentList.Add("--version");
                    BoundedProcessResult gitResult = await BoundedProcessRunner.RunAsync(
                        new BoundedProcessRequest(gitPsi, TimeSpan.FromSeconds(5)) { OutputLimitBytes = 64 * 1024 }).ConfigureAwait(false);
                    results.Add(new { Name = "Git", Status = "Pass", Message = gitResult.StandardOutput.Trim() });
                }
                catch
                {
                    results.Add(new { Name = "Git", Status = "Fail", Message = "Git not found on PATH" });
                }

                // 3. Database
                try
                {
                    if (_settings.Database.Type == DatabaseTypeEnum.Sqlite)
                    {
                        string dbPath = _settings.DatabasePath;
                        if (File.Exists(dbPath))
                        {
                            FileInfo fi = new FileInfo(dbPath);
                            results.Add(new { Name = "Database", Status = "Pass", Message = showHostDetails
                                ? $"SQLite database exists ({fi.Length / 1024} KB) at {dbPath}"
                                : "SQLite database exists" });
                        }
                        else
                        {
                            results.Add(new { Name = "Database", Status = "Warn", Message = showHostDetails ? "SQLite database not found at " + dbPath : "SQLite database not found" });
                        }
                    }
                    else
                    {
                        DatabaseSettings db = _settings.Database;
                        string target = showHostDetails
                            ? $"{db.Type} database at {db.Hostname}:{db.EffectivePort} / {db.DatabaseName}"
                            : $"{db.Type} database";
                        // Query through the Admiral's own driver so the check reflects the database it uses, and report
                        // Pass only after it answered.
                        string? failure = await DoctorDatabaseProbe.ProbeAsync(
                            probeToken => _database.GetSchemaVersionAsync(probeToken),
                            TimeSpan.FromSeconds(_DoctorDatabaseTimeoutSeconds)).ConfigureAwait(false);
                        if (failure == null)
                            results.Add(new { Name = "Database", Status = "Pass", Message = target + " answered a query" });
                        else
                            // A driver error can name the database host, so only a global administrator sees it.
                            results.Add(new { Name = "Database", Status = "Fail", Message = target + " did not answer" + (showHostDetails ? ": " + failure : String.Empty) });
                    }
                }
                catch (Exception ex)
                {
                    // A driver or settings error can name the database host, so only a global administrator sees it.
                    results.Add(new { Name = "Database", Status = "Fail", Message = showHostDetails ? "Error checking database: " + ex.Message : "Error checking database" });
                }

                // 4. Admiral Server (self-check — always passes if we reach here)
                results.Add(new { Name = "Admiral Server", Status = "Pass", Message = "Server is healthy" });

                // 5. Stalled Captains
                try
                {
                    List<Captain> stalledCaptains = ctx.IsAdmin
                        ? await _database.Captains.EnumerateByStateAsync(CaptainStateEnum.Stalled).ConfigureAwait(false)
                        : await _database.Captains.EnumerateByStateAsync(ctx.TenantId!, CaptainStateEnum.Stalled).ConfigureAwait(false);
                    int stalledCount = stalledCaptains.Count;
                    if (stalledCount == 0)
                        results.Add(new { Name = "Stalled Captains", Status = "Pass", Message = "No stalled captains" });
                    else
                        results.Add(new { Name = "Stalled Captains", Status = "Warn", Message = $"{stalledCount} captain(s) are stalled" });
                }
                catch (Exception ex)
                {
                    results.Add(new { Name = "Stalled Captains", Status = "Fail", Message = showHostDetails ? "Error checking captains: " + ex.Message : "Error checking captains" });
                }

                // 6. Failed Missions -- use count-only query to avoid hydrating all failed rows
                try
                {
                    Dictionary<MissionStatusEnum, int> missionCounts = ctx.IsAdmin
                        ? await _database.Missions.CountByStatusAsync().ConfigureAwait(false)
                        : await _database.Missions.CountByStatusAsync(ctx.TenantId!).ConfigureAwait(false);
                    missionCounts.TryGetValue(MissionStatusEnum.Failed, out int failedCount);
                    if (failedCount == 0)
                        results.Add(new { Name = "Failed Missions", Status = "Pass", Message = "No failed missions" });
                    else
                        results.Add(new { Name = "Failed Missions", Status = "Warn", Message = $"{failedCount} mission(s) have failed" });
                }
                catch (Exception ex)
                {
                    results.Add(new { Name = "Failed Missions", Status = "Fail", Message = showHostDetails ? "Error checking missions: " + ex.Message : "Error checking missions" });
                }

                // 7. Agent Runtimes
                string[] runtimeCommands = new string[] { "claude", "codex", "gemini", "cursor-agent", "mux" };
                string[] runtimeNames = new string[] { "Claude Code", "Codex", "Gemini CLI", "Cursor", "Mux" };
                bool isWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
                for (int i = 0; i < runtimeCommands.Length; i++)
                {
                    try
                    {
                        // Use 'where' on Windows, 'command -v' (POSIX standard) on Unix.
                        // 'which' is deprecated on Debian and missing on some distros.
                        ProcessStartInfo rtPsi;
                        if (isWindows)
                        {
                            rtPsi = new ProcessStartInfo("where");
                            rtPsi.ArgumentList.Add(runtimeCommands[i]);
                        }
                        else
                        {
                            rtPsi = new ProcessStartInfo("/bin/sh");
                            rtPsi.ArgumentList.Add("-c");
                            rtPsi.ArgumentList.Add("command -v " + runtimeCommands[i]);
                        }
                        BoundedProcessResult rtResult = await BoundedProcessRunner.RunAsync(
                            new BoundedProcessRequest(rtPsi, TimeSpan.FromSeconds(5)) { OutputLimitBytes = 64 * 1024 }).ConfigureAwait(false);
                        string rtOutput = rtResult.StandardOutput.Trim();
                        if (rtResult.ExitCode == 0 && !string.IsNullOrEmpty(rtOutput))
                        {
                            string path = rtOutput.Split('\n')[0].Trim();
                            results.Add(new { Name = runtimeNames[i], Status = "Pass", Message = showHostDetails ? runtimeNames[i] + " found at " + path : runtimeNames[i] + " found" });
                        }
                        else
                        {
                            results.Add(new { Name = runtimeNames[i], Status = "Warn", Message = runtimeNames[i] + " not found on PATH (optional)" });
                        }
                    }
                    catch
                    {
                        results.Add(new { Name = runtimeNames[i], Status = "Warn", Message = runtimeNames[i] + " not found (optional)" });
                    }
                }

                // 8. Persona Routing: a Smart Routing persona entry that no captain matches is passed over silently at dispatch.
                try
                {
                    UsageRoutingSettings routing = _settings.ModelTier.UsageRouting;
                    if (!routing.Enabled)
                    {
                        results.Add(new { Name = "Persona Routing", Status = "Pass", Message = "Smart Routing is off; persona routes do not apply" });
                    }
                    else
                    {
                        List<Captain> routingCaptains = await _database.Captains.EnumerateAsync().ConfigureAwait(false);
                        List<string> unmatched = PersonaRoutingAudit.FindUnmatched(_settings.ModelTier, routing, routingCaptains);
                        if (unmatched.Count == 0)
                            results.Add(new { Name = "Persona Routing", Status = "Pass", Message = "Every persona route and model-list entry matches at least one captain" });
                        else
                        {
                            // Account and model names come from the Admiral's settings, so only a global administrator sees them.
                            string summary = unmatched.Count + " persona routing entr" + (unmatched.Count == 1 ? "y matches no captain and is" : "ies match no captain and are") + " skipped at dispatch";
                            results.Add(new { Name = "Persona Routing", Status = "Warn", Message = showHostDetails
                                ? summary + ": " + String.Join("; ", unmatched.Take(20)) + (unmatched.Count > 20 ? "; and " + (unmatched.Count - 20) + " more" : String.Empty)
                                : summary });
                        }
                    }
                }
                catch (Exception ex)
                {
                    // An exception from the captain query can name the database host, so only a global administrator sees it.
                    results.Add(new { Name = "Persona Routing", Status = "Fail", Message = showHostDetails ? "Error checking persona routing: " + ex.Message : "Error checking persona routing" });
                }

                return results;
            },
            api => api
                .WithTag("Status")
                .WithSummary("Run system health diagnostics")
                .WithDescription("Runs the system health checks (settings, git, database, admiral, stalled captains, failed missions, agent runtimes and persona routing) and returns results as a JSON array of Name, Status and Message.")
                .WithSecurity("ApiKey"));

            app.Post("/api/v1/server/stop", async (ApiRequest req) =>
            {
                if (_settings.RequireAuthForShutdown)
                {
                    AuthContext ctx = await authenticate(req.Http).ConfigureAwait(false);
                    if (!authz.IsAuthorized(ctx, req.Http.Request.Method.ToString(), req.Http.Request.Url.RawWithoutQuery))
                    {
                        return RouteAuthRefusal.Refuse(req, ctx);
                    }
                }
                _logging.Info(_Header + "shutdown requested via API");
                _ = Task.Run(async () =>
                {
                    await Task.Delay(500).ConfigureAwait(false);
                    _stopCallback();
                });
                return new { Status = "shutting_down" };
            },
            api => api
                .WithTag("Status")
                .WithSummary("Stop the Admiral server")
                .WithDescription("Initiates a graceful shutdown of the Admiral server.")
                .WithSecurity("ApiKey"));

            app.Post("/api/v1/server/restart", async (ApiRequest req) =>
            {
                if (_settings.RequireAuthForShutdown)
                {
                    AuthContext ctx = await authenticate(req.Http).ConfigureAwait(false);
                    if (!authz.IsAuthorized(ctx, req.Http.Request.Method.ToString(), req.Http.Request.Url.RawWithoutQuery))
                    {
                        return RouteAuthRefusal.Refuse(req, ctx);
                    }
                }
                _logging.Info(_Header + "restart requested via API");
                // Production runs under a container restart policy, so a graceful stop is a restart: the supervisor
                // relaunches the Admiral once the process exits. No child process is spawned here.
                _ = Task.Run(async () =>
                {
                    await Task.Delay(500).ConfigureAwait(false);
                    _stopCallback();
                });
                return new { Status = "restarting" };
            },
            api => api
                .WithTag("Status")
                .WithSummary("Restart the Admiral server")
                .WithDescription("Gracefully stops the Admiral server; the container or process supervisor restart policy relaunches it. Expect a brief period of downtime.")
                .WithSecurity("ApiKey"));

            app.Post<UsageRoutingPreviewRequest>("/api/v1/settings/usage-preview", async (ApiRequest req) =>
            {
                AuthContext ctx = await authenticate(req.Http).ConfigureAwait(false);
                if (!authz.IsAuthorized(ctx, "PUT", "/api/v1/settings"))
                {
                    return RouteAuthRefusal.Refuse(req, ctx, "Administrator access required");
                }
                UsageRoutingPreviewRequest body;
                try
                {
                    body = JsonSerializer.Deserialize<UsageRoutingPreviewRequest>(req.Http.Request.DataAsString, _jsonOptions) ?? throw new ArgumentException("Preview body is required.");
                    UsageRoutingService.Validate(body.UsageRouting ?? _settings.ModelTier.UsageRouting, AccountLoginPaths.AccountsRoot(_settings.DataDirectory));
                }
                catch (Exception ex) when (ex is ArgumentException || ex is JsonException)
                {
                    req.Http.Response.StatusCode = 400;
                    return new ApiErrorResponse { Error = ApiResultEnum.BadRequest, Message = "Invalid usage policy or preview request." };
                }
                UsageRoutingSettings policy = body.UsageRouting ?? _settings.ModelTier.UsageRouting;
                // A draft has isolated collector and hysteresis state; preview cannot mutate live routing.
                UsageRoutingService usage = body.UsageRouting == null ? UsageRoutingService.For(_settings) : new UsageRoutingService();
                await usage.RefreshAsync(policy).ConfigureAwait(false);
                List<Captain> captains = await _database.Captains.EnumerateAsync().ConfigureAwait(false);
                await TierRoutingRecords.RefreshAsync(_settings.ModelTier, _database).ConfigureAwait(false);
                try { CaptainAccountLaunch.ValidateCaptainBindings(policy, captains); }
                catch (ArgumentException ex)
                {
                    req.Http.Response.StatusCode = 400;
                    return new ApiErrorResponse { Error = ApiResultEnum.BadRequest, Message = ex.Message };
                }
                Mission mission = new Mission { Persona = body.Persona, Priority = body.Priority, PreferredModel = body.PreferredModel, CapabilityHint = body.CapabilityHint };
                if (!String.IsNullOrWhiteSpace(body.MissionTitle)) mission.Title = body.MissionTitle;
                if (!String.IsNullOrWhiteSpace(body.MissionText)) mission.Description = body.MissionText;
                List<Captain> idle = captains.Where(c => c.State == CaptainStateEnum.Idle && (!c.QuarantineUntilUtc.HasValue || c.QuarantineUntilUtc <= DateTime.UtcNow)).ToList();
                List<string> busy = captains.Where(c => c.State == CaptainStateEnum.Working).Select(c => c.Id).ToList();
                // Without mission text the capacity client is never called: the preview reports the Default list.
                bool askCapacity = !String.IsNullOrWhiteSpace(body.MissionText) || !String.IsNullOrWhiteSpace(body.MissionTitle);
                CapacityEscalationResolver capacity = new CapacityEscalationResolver(_getCapacityAdapter?.Invoke());
                CapacityWorkText workText = new CapacityWorkText { Title = body.MissionTitle ?? String.Empty, Description = body.MissionText ?? String.Empty };
                UsageRoutingDecision decision = await SmartRoutingSelector.SelectAsync(new SmartRoutingRequest
                {
                    Tiers = _settings.ModelTier,
                    Policy = policy,
                    Usage = usage,
                    Mission = mission,
                    Pool = idle,
                    Roster = captains,
                    BusyCaptainIds = busy,
                    NowUtc = DateTime.UtcNow,
                    Capacity = capacity,
                    WorkText = askCapacity ? _ => Task.FromResult(workText) : null,
                    UseCapacityCache = false
                }).ConfigureAwait(false);
                Captain? chosen = decision.Candidates.Count > 0 ? decision.Candidates[0] : null;
                return new
                {
                    decision.Reason,
                    SmartRoutingEnabled = policy.Enabled,
                    decision.HasPersonaRoutes,
                    decision.HasPersonaModels,
                    LegacyOrder = decision.LegacyOrder.Select(c => new { c.Id, c.Name, c.Model, c.Runtime, Ranking = LegacyCaptainSelector.RankingFactors(_settings.ModelTier, mission, c) }).ToList(),
                    UsageFilter = decision.Verdicts,
                    ModelGroups = decision.Groups,
                    Capacity = new { Choice = decision.Capacity, Source = decision.CapacitySource, Asked = askCapacity },
                    Candidates = decision.Candidates.Select(c => new { c.Id, c.Name, c.Model, c.Runtime }).ToList(),
                    Chosen = chosen == null ? null : new { chosen.Id, chosen.Name, chosen.Model, chosen.Runtime },
                    Accounts = policy.Accounts.Select(a => usage.GetStatus(a, null, DateTime.UtcNow)).ToList(),
                    Warnings = policy.Accounts.SelectMany(a => a.CaptainIds.Where(id => !captains.Any(c => c.Id == id)).Select(id => "Unknown captain: " + id))
                        .Concat(PersonaModelListHealth.FindDead(_settings.ModelTier, policy, captains).Select(entry =>
                            "Dead persona model: " + entry.Persona + "." + entry.List + "=" + entry.Model)).ToList(),
                    RequireAccountLogin = policy.RequireAccountLogin,
                    AccountLoginRefusals = CaptainAccountLaunch.ListAccountLoginRefusals(policy, captains)
                        .Select(item => new { item.CaptainId, item.Reason, item.AccountId }).ToList(),
                    MatchedNothing = decision.MatchedNothing,
                    decision.ListsDeadFallback,
                    DeadListEntries = decision.DeadListEntries,
                    PersonaModelHealth = BuildPersonaModelHealth(_settings.ModelTier, policy, captains),
                    Scope = "Idle captains only. Live assignment reservations, retry exclusions, requested captains, and vessel gates apply at dispatch."
                };
            }, api => api.WithTag("Settings").WithSummary("Preview Smart Routing for one persona").WithSecurity("ApiKey"));

            // Settings
            app.Get("/api/v1/settings", async (ApiRequest req) =>
            {
                AuthContext ctx = await authenticate(req.Http).ConfigureAwait(false);
                if (!authz.IsAuthorized(ctx, req.Http.Request.Method.ToString(), req.Http.Request.Url.RawWithoutQuery))
                {
                    return RouteAuthRefusal.Refuse(req, ctx);
                }
                await UsageRoutingService.For(_settings).RefreshAsync(_settings.ModelTier.UsageRouting).ConfigureAwait(false);
                List<Captain> roster = await _database.Captains.EnumerateAsync().ConfigureAwait(false);
                return BuildSettingsResponse(roster);
            },
            api => api
                .WithTag("Settings")
                .WithSummary("Get server settings")
                .WithDescription("Returns current server settings including ports, agent configuration, and system paths.")
                .WithSecurity("ApiKey"));

            app.Put<SettingsUpdateRequest>("/api/v1/settings", async (ApiRequest req) =>
            {
                AuthContext ctx = await authenticate(req.Http).ConfigureAwait(false);
                if (!authz.IsAuthorized(ctx, req.Http.Request.Method.ToString(), req.Http.Request.Url.RawWithoutQuery))
                {
                    return RouteAuthRefusal.Refuse(req, ctx);
                }
                SettingsUpdateRequest body = JsonSerializer.Deserialize<SettingsUpdateRequest>(req.Http.Request.DataAsString, _jsonOptions)
                    ?? throw new InvalidOperationException("Request body could not be deserialized as SettingsUpdateRequest.");

                if (body.ModelTier?.UsageRouting != null)
                {
                    List<Captain> boundCaptains = await _database.Captains.EnumerateAsync().ConfigureAwait(false);
                    try
                    {
                        SettingsCandidateValidator.ValidateUsageRouting(body.ModelTier.UsageRouting, _settings.DataDirectory, boundCaptains);
                    }
                    catch (ArgumentException ex)
                    {
                        req.Http.Response.StatusCode = 400;
                        return new ApiErrorResponse { Error = ApiResultEnum.BadRequest, Message = ex.Message };
                    }
                }

                try
                {
                    if (body.Weathertop?.BaseUrl != null)
                        WeathertopSettings.NormalizeBaseUrl(body.Weathertop.BaseUrl);
                    if (body.PromptVariantCompactMaxContextTokens.HasValue
                        && (body.PromptVariantCompactMaxContextTokens.Value < 0 || body.PromptVariantCompactMaxContextTokens.Value > ModelEndpoint.MaxContextLength))
                        throw new ArgumentOutOfRangeException(nameof(SettingsUpdateRequest.PromptVariantCompactMaxContextTokens), "Must be between 0 and " + ModelEndpoint.MaxContextLength);
                    if (body.PromptVariantLeanMaxContextTokens.HasValue
                        && (body.PromptVariantLeanMaxContextTokens.Value < 0 || body.PromptVariantLeanMaxContextTokens.Value > ModelEndpoint.MaxContextLength))
                        throw new ArgumentOutOfRangeException(nameof(SettingsUpdateRequest.PromptVariantLeanMaxContextTokens), "Must be between 0 and " + ModelEndpoint.MaxContextLength);
                }
                catch (ArgumentException ex)
                {
                    req.Http.Response.StatusCode = 400;
                    return new ApiErrorResponse { Error = ApiResultEnum.BadRequest, Message = ex.Message };
                }

                if (body.AdmiralPort.HasValue)
                    _settings.AdmiralPort = body.AdmiralPort.Value;

                if (body.McpPort.HasValue)
                    _settings.McpPort = body.McpPort.Value;

                if (body.MaxCaptains.HasValue)
                    _settings.MaxCaptains = body.MaxCaptains.Value;

                if (body.MaxConcurrentCaptainWorkloads.HasValue)
                    _settings.MaxConcurrentCaptainWorkloads = body.MaxConcurrentCaptainWorkloads.Value;

                if (body.HeartbeatIntervalSeconds.HasValue)
                    _settings.HeartbeatIntervalSeconds = body.HeartbeatIntervalSeconds.Value;

                if (body.StallThresholdMinutes.HasValue)
                    _settings.StallThresholdMinutes = body.StallThresholdMinutes.Value;

                if (body.IdleCaptainTimeoutSeconds.HasValue)
                    _settings.IdleCaptainTimeoutSeconds = body.IdleCaptainTimeoutSeconds.Value;

                if (body.PlanningSessionInactivityTimeoutMinutes.HasValue)
                    _settings.PlanningSessionInactivityTimeoutMinutes = body.PlanningSessionInactivityTimeoutMinutes.Value;

                if (body.PlanningSessionAbandonmentTimeoutMinutes.HasValue)
                    _settings.PlanningSessionAbandonmentTimeoutMinutes = body.PlanningSessionAbandonmentTimeoutMinutes.Value;

                if (body.PlanningSessionRetentionDays.HasValue)
                    _settings.PlanningSessionRetentionDays = body.PlanningSessionRetentionDays.Value;

                if (body.AutoCreatePr.HasValue)
                    _settings.AutoCreatePullRequests = body.AutoCreatePr.Value;

                bool remoteControlChanged = body.RemoteControl != null;
                if (remoteControlChanged)
                    _settings.RemoteControl = body.RemoteControl!;

                // Applied in place. The resource-pressure gate is constructed with a
                // reference to the nested settings object, so replacing the reference
                // here would leave the running gate on the old limits until a restart.
                if (body.ResourcePressureAdmission != null)
                {
                    body.ResourcePressureAdmission.ApplyTo(_settings.ResourcePressureAdmission);
                    _logging.Info(_Header + "resource-pressure admission updated via API: enabled="
                        + _settings.ResourcePressureAdmission.Enabled
                        + " maxConcurrentBuilds=" + _settings.ResourcePressureAdmission.MaxConcurrentBuilds
                        + " minAvailableMemoryMb=" + _settings.ResourcePressureAdmission.MinAvailableMemoryMb
                        + " oomCooldownSeconds=" + _settings.ResourcePressureAdmission.OomCooldownSeconds);
                }

                if (body.ModelTier != null)
                {
                    body.ModelTier.ApplyTo(_settings.ModelTier);
                    _logging.Info(_Header + "model-tier routing updated via API: reservedHighTierSlots="
                        + _settings.ModelTier.ReservedHighTierSlots
                        + " preferNonNativeFirst=" + _settings.ModelTier.PreferNonNativeFirst);
                }

                if (body.VoyageDispatch != null)
                {
                    body.VoyageDispatch.ApplyTo(_settings.VoyageDispatch);
                    _logging.Info(_Header + "voyage-dispatch settings updated via API: rejectStagePersonaTitlePrefixes="
                        + _settings.VoyageDispatch.RejectStagePersonaTitlePrefixes
                        + " prefixCount=" + _settings.VoyageDispatch.StagePersonaTitlePrefixes.Count);
                }

                if (body.Ask != null)
                {
                    body.Ask.ApplyTo(_settings.Ask);
                    _logging.Info(_Header + "ask settings updated via API: nativeToolAccess=" + _settings.Ask.NativeToolAccess
                        + " approveNativeToolsInArmada=" + _settings.Ask.ApproveNativeToolsInArmada
                        + " toolApprovalTimeoutSeconds=" + _settings.Ask.ToolApprovalTimeoutSeconds);
                }

                if (body.AdditionalPromptTemplates != null)
                    _settings.AdditionalPromptTemplates = body.AdditionalPromptTemplates;

                if (body.AdditionalPersonas != null)
                    _settings.AdditionalPersonas = body.AdditionalPersonas;

                if (body.AdditionalPipelines != null)
                    _settings.AdditionalPipelines = body.AdditionalPipelines;

                if (body.ModelProviders != null)
                    _settings.ModelProviders = body.ModelProviders;

                bool weathertopChanged = body.Weathertop != null;
                if (weathertopChanged)
                {
                    body.Weathertop!.ApplyTo(_settings.Weathertop);
                    _logging.Info(_Header + "weathertop settings updated via API: enabled=" + _settings.Weathertop.Enabled
                        + " historyEnabled=" + _settings.Weathertop.HistoryEnabled
                        + " refreshIntervalMinutes=" + _settings.Weathertop.RefreshIntervalMinutes);
                }

                if (body.PromptVariantCompactMaxContextTokens.HasValue)
                    _settings.PromptVariantCompactMaxContextTokens = body.PromptVariantCompactMaxContextTokens.Value;

                if (body.PromptVariantLeanMaxContextTokens.HasValue)
                    _settings.PromptVariantLeanMaxContextTokens = body.PromptVariantLeanMaxContextTokens.Value;

                if (body.OutputRepairNormalizerCaptainId != null)
                    _settings.OutputRepairNormalizerCaptainId = body.OutputRepairNormalizerCaptainId;

                if (body.StageTime != null)
                    body.StageTime.ApplyTo(_settings.StageTime);

                if (body.StageSpeed != null)
                    body.StageSpeed.ApplyTo(_settings.StageSpeed);

                if (body.ArchitectSliceCapSmall.HasValue)
                    _settings.ArchitectSliceCapSmall = body.ArchitectSliceCapSmall.Value;

                if (body.ArchitectSliceCapMedium.HasValue)
                    _settings.ArchitectSliceCapMedium = body.ArchitectSliceCapMedium.Value;

                if (body.ArchitectSliceCapLarge.HasValue)
                    _settings.ArchitectSliceCapLarge = body.ArchitectSliceCapLarge.Value;

                await _settings.SaveAsync().ConfigureAwait(false);

                if (remoteControlChanged && _onRemoteControlSettingsChanged != null)
                    await _onRemoteControlSettingsChanged().ConfigureAwait(false);

                if (weathertopChanged)
                    _onWeathertopSettingsChanged?.Invoke();

                _logging.Info(_Header + "settings updated via API");
                List<Captain> roster = await _database.Captains.EnumerateAsync().ConfigureAwait(false);
                List<DeadPersonaModelEntry> dead = PersonaModelListHealth.FindDead(
                    _settings.ModelTier, _settings.ModelTier.UsageRouting, roster);
                _logging.Info(_Header + PersonaModelListHealth.FormatSummary(dead));

                return BuildSettingsResponse(roster);
            },
            api => api
                .WithTag("Settings")
                .WithSummary("Update server settings")
                .WithDescription("Accepts partial update of editable settings. Validates values and persists to settings file.")
                .WithSecurity("ApiKey"));

            app.Post("/api/v1/settings/reload", async (ApiRequest req) =>
            {
                AuthContext ctx = await authenticate(req.Http).ConfigureAwait(false);
                if (!authz.IsAuthorized(ctx, req.Http.Request.Method.ToString(), req.Http.Request.Url.RawWithoutQuery))
                {
                    return RouteAuthRefusal.Refuse(req, ctx);
                }

                SettingsReloadResult reload = await _settingsReload.ReloadAsync().ConfigureAwait(false);
                if (!reload.Applied)
                {
                    _logging.Warn(_Header + "settings reload via API refused (" + reload.Outcome + "); keeping current settings: " + reload.Reason);
                    bool missing = reload.Outcome == SettingsReloadOutcomeEnum.FileMissing;
                    req.Http.Response.StatusCode = missing ? 404 : 400;
                    return new ApiErrorResponse { Error = missing ? ApiResultEnum.NotFound : ApiResultEnum.BadRequest, Message = reload.Reason };
                }

                _logging.Info(_Header + "settings reloaded from file via API: maxConcurrentCaptainWorkloads="
                    + _settings.MaxConcurrentCaptainWorkloads
                    + " maxConcurrentBuilds=" + _settings.ResourcePressureAdmission.MaxConcurrentBuilds);

                List<Captain> roster = await _database.Captains.EnumerateAsync().ConfigureAwait(false);
                return BuildSettingsResponse(roster);
            },
            api => api
                .WithTag("Settings")
                .WithSummary("Reload settings from file")
                .WithDescription("Re-reads the settings file the server is bound to, validates it with the same checks as a settings update, and applies the runtime-tunable values in place, without a restart. A missing bound file returns 404 and an unreadable or invalid file returns 400; either way the current settings are kept. Ports, paths, database, API key, agent definitions and remote-control settings are not reloaded and still require a restart.")
                .WithSecurity("ApiKey"));

            app.Post("/api/v1/server/reset", async (ApiRequest req) =>
            {
                AuthContext ctx = await authenticate(req.Http).ConfigureAwait(false);
                if (!authz.IsAuthorized(ctx, req.Http.Request.Method.ToString(), req.Http.Request.Url.RawWithoutQuery))
                {
                    return RouteAuthRefusal.Refuse(req, ctx);
                }
                _logging.Warn(_Header + "factory reset requested via API");

                List<string> deleted = new List<string>();

                if (Directory.Exists(_settings.LogDirectory))
                {
                    Directory.Delete(_settings.LogDirectory, true);
                    deleted.Add("logs");
                }

                if (Directory.Exists(_settings.DocksDirectory))
                {
                    Directory.Delete(_settings.DocksDirectory, true);
                    deleted.Add("docks");
                }

                if (Directory.Exists(_settings.ReposDirectory))
                {
                    Directory.Delete(_settings.ReposDirectory, true);
                    deleted.Add("repos");
                }

                if (File.Exists(_settings.DatabasePath))
                {
                    File.Delete(_settings.DatabasePath);
                    deleted.Add("database");
                }

                _settings.InitializeDirectories();

                return new
                {
                    Status = "reset_complete",
                    Message = "Factory reset complete. Deleted: " + String.Join(", ", deleted) + ". Settings file preserved.",
                    Deleted = deleted
                };
            },
            api => api
                .WithTag("Settings")
                .WithSummary("Factory reset")
                .WithDescription("Deletes database, logs, docks, and repos directories. Preserves settings file.")
                .WithSecurity("ApiKey"));
        }

        private object BuildSettingsResponse(IReadOnlyList<Captain>? captains = null)
        {
            captains ??= new List<Captain>();
            return new
            {
                AdmiralPort = _settings.AdmiralPort,
                McpPort = _settings.McpPort,
                MaxCaptains = _settings.MaxCaptains,
                MaxConcurrentCaptainWorkloads = _settings.MaxConcurrentCaptainWorkloads,
                HeartbeatIntervalSeconds = _settings.HeartbeatIntervalSeconds,
                StallThresholdMinutes = _settings.StallThresholdMinutes,
                IdleCaptainTimeoutSeconds = _settings.IdleCaptainTimeoutSeconds,
                PlanningSessionInactivityTimeoutMinutes = _settings.PlanningSessionInactivityTimeoutMinutes,
                PlanningSessionAbandonmentTimeoutMinutes = _settings.PlanningSessionAbandonmentTimeoutMinutes,
                PlanningSessionRetentionDays = _settings.PlanningSessionRetentionDays,
                AutoCreatePr = _settings.AutoCreatePullRequests,
                DataDirectory = _settings.DataDirectory,
                TypedDecisionsStatus = _typedDecisionKeys != null ? TypedDecisionStatusBuilder.Build(_settings.TypedDecisions, _typedDecisionKeys) : null,
                DatabasePath = _settings.DatabasePath,
                LogDirectory = _settings.LogDirectory,
                DocksDirectory = _settings.DocksDirectory,
                ReposDirectory = _settings.ReposDirectory,
                RemoteControl = _settings.RemoteControl,
                ResourcePressureAdmission = _settings.ResourcePressureAdmission,
                ModelTier = _settings.ModelTier,
                ProviderUsage = _settings.ModelTier.UsageRouting.Accounts.Select(account => UsageRoutingService.For(_settings).GetStatus(account, null, DateTime.UtcNow)).ToList(),
                VoyageDispatch = _settings.VoyageDispatch,
                Ask = _settings.Ask,
                AdditionalPromptTemplates = _settings.AdditionalPromptTemplates,
                AdditionalPersonas = _settings.AdditionalPersonas,
                AdditionalPipelines = _settings.AdditionalPipelines,
                ModelProviders = _settings.ModelProviders,
                ModelProvidersHotReload = false,
                AdditionalAssetsHotReload = false,
                Weathertop = _settings.Weathertop,
                PromptVariantCompactMaxContextTokens = _settings.PromptVariantCompactMaxContextTokens,
                PromptVariantLeanMaxContextTokens = _settings.PromptVariantLeanMaxContextTokens,
                OutputRepairNormalizerCaptainId = _settings.OutputRepairNormalizerCaptainId,
                StageTime = _settings.StageTime,
                StageSpeed = _settings.StageSpeed,
                ArchitectSliceCapSmall = _settings.ArchitectSliceCapSmall,
                ArchitectSliceCapMedium = _settings.ArchitectSliceCapMedium,
                ArchitectSliceCapLarge = _settings.ArchitectSliceCapLarge,
                PersonaModelHealth = BuildPersonaModelHealth(_settings.ModelTier, _settings.ModelTier.UsageRouting, captains)
            };
        }

        private static object BuildPersonaModelHealth(
            ModelTierSettings tiers,
            UsageRoutingSettings policy,
            IReadOnlyList<Captain> captains)
        {
            List<DeadPersonaModelEntry> dead = PersonaModelListHealth.FindDead(tiers, policy, captains);
            return new
            {
                Dead = dead,
                Summary = PersonaModelListHealth.FormatSummary(dead),
                Personas = PersonaModelListHealth.BuildViews(tiers, policy, captains)
            };
        }

        private RemoteTunnelStatus BuildRemoteTunnelStatus()
        {
            return _getRemoteTunnelStatus?.Invoke() ?? new RemoteTunnelStatus
            {
                Enabled = _settings.RemoteControl.Enabled,
                State = _settings.RemoteControl.Enabled ? RemoteTunnelStateEnum.Disconnected : RemoteTunnelStateEnum.Disabled,
                TunnelUrl = _settings.RemoteControl.TunnelUrl
            };
        }
    }
}
