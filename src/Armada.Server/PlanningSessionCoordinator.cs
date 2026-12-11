namespace Armada.Server
{
    using System.Diagnostics;
    using System.Text;
    using System.Text.Json;
    using Armada.Core;
    using Armada.Core.Database;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Core.Services.Interfaces;
    using Armada.Core.Settings;
    using Armada.Runtimes;
    using Armada.Server.WebSocket;
    using SyslogLogging;

    /// <summary>
    /// Coordinates planning session lifecycle, captain reservation, dock ownership, turn execution, and dispatch conversion.
    /// </summary>
    public class PlanningSessionCoordinator
    {
        #region Private-Members

        private sealed class TurnState
        {
            public bool StopRequested { get; set; } = false;
        }

        private readonly string _Header = "[PlanningSessionCoordinator] ";
        private readonly LoggingModule _Logging;
        private readonly DatabaseDriver _Database;
        private readonly ArmadaSettings _Settings;
        private readonly IDockService _Docks;
        private readonly IAdmiralService _Admiral;
        private readonly AgentRuntimeFactory _RuntimeFactory;
        private readonly Func<string, string, string?, string?, string?, string?, string?, string?, Task> _EmitEventAsync;
        private readonly ArmadaWebSocketHub? _WebSocketHub;
        private readonly PlaybookService _Playbooks;
        private readonly ObjectiveService? _ObjectiveService;
        private readonly IObjectiveDispatchPreviewService? _ObjectiveDispatchPreview;
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, TurnState> _ActiveTurns =
            new System.Collections.Concurrent.ConcurrentDictionary<string, TurnState>(StringComparer.Ordinal);
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Task<PlanningSession>> _StopOperations =
            new System.Collections.Concurrent.ConcurrentDictionary<string, Task<PlanningSession>>(StringComparer.Ordinal);
        private const int _PlanningOutputCapChars = 256 * 1024;
        private const string _PlanningOutputTruncationMarker = "[ARMADA: planning output truncated to retain tail]";

        #endregion

        #region Constructors-and-Factories

        /// <summary>
        /// Instantiate.
        /// </summary>
        public PlanningSessionCoordinator(
            LoggingModule logging,
            DatabaseDriver database,
            ArmadaSettings settings,
            IDockService docks,
            IAdmiralService admiral,
            AgentRuntimeFactory runtimeFactory,
            Func<string, string, string?, string?, string?, string?, string?, string?, Task> emitEventAsync,
            ArmadaWebSocketHub? webSocketHub = null,
            ObjectiveService? objectiveService = null,
            IObjectiveDispatchPreviewService? objectiveDispatchPreview = null)
        {
            _Logging = logging ?? throw new ArgumentNullException(nameof(logging));
            _Database = database ?? throw new ArgumentNullException(nameof(database));
            _Settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _Docks = docks ?? throw new ArgumentNullException(nameof(docks));
            _Admiral = admiral ?? throw new ArgumentNullException(nameof(admiral));
            _RuntimeFactory = runtimeFactory ?? throw new ArgumentNullException(nameof(runtimeFactory));
            _EmitEventAsync = emitEventAsync ?? throw new ArgumentNullException(nameof(emitEventAsync));
            _WebSocketHub = webSocketHub;
            _ObjectiveService = objectiveService;
            _ObjectiveDispatchPreview = objectiveDispatchPreview;
            _Playbooks = new PlaybookService(_Database, _Logging);
        }

        #endregion

        #region Public-Methods

        /// <summary>
        /// Create and provision a planning session.
        /// </summary>
        public async Task<PlanningSession> CreateAsync(
            string? tenantId,
            string? userId,
            Captain captain,
            Vessel vessel,
            PlanningSessionCreateRequest request,
            CancellationToken token = default)
        {
            if (captain == null) throw new ArgumentNullException(nameof(captain));
            if (vessel == null) throw new ArgumentNullException(nameof(vessel));
            if (request == null) throw new ArgumentNullException(nameof(request));

            if (!captain.SupportsPlanningSessions)
                throw new InvalidOperationException(captain.PlanningSessionSupportReason ?? "This captain runtime is not supported for planning sessions.");

            if (captain.State != CaptainStateEnum.Idle)
                throw new InvalidOperationException("Captain " + captain.Name + " is not idle.");

            List<PlanningSession> captainSessions = await _Database.PlanningSessions
                .EnumerateByCaptainAsync(captain.Id, token)
                .ConfigureAwait(false);
            if (captainSessions.Any(s => s.Status == PlanningSessionStatusEnum.Active || s.Status == PlanningSessionStatusEnum.Responding || s.Status == PlanningSessionStatusEnum.Stopping))
                throw new InvalidOperationException("Captain " + captain.Name + " already has an active planning session.");

            if (!String.IsNullOrEmpty(tenantId) && request.SelectedPlaybooks.Count > 0)
            {
                await _Playbooks.ResolveSelectionsAsync(tenantId, request.SelectedPlaybooks, token).ConfigureAwait(false);
            }

            // A named fleet must belong to the planned vessel's tenant: the session's fleet is copied onto the
            // objectives it produces, so a fleet of another tenant would link them across the tenant boundary.
            if (!String.IsNullOrWhiteSpace(request.FleetId))
            {
                Fleet? fleet = await _Database.Fleets.ReadAsync(request.FleetId, token).ConfigureAwait(false);
                if (fleet == null || !Armada.Core.Authorization.OwnershipPolicy.SameTenant(fleet.TenantId, vessel.TenantId))
                    throw new InvalidOperationException("Fleet not found: " + request.FleetId);
            }

            PlanningSession session = new PlanningSession
            {
                TenantId = tenantId,
                UserId = userId,
                CaptainId = captain.Id,
                VesselId = vessel.Id,
                FleetId = request.FleetId ?? vessel.FleetId,
                Title = !String.IsNullOrWhiteSpace(request.Title) ? request.Title.Trim() : "Planning: " + vessel.Name,
                Status = PlanningSessionStatusEnum.Created,
                PipelineId = request.PipelineId,
                ObjectiveId = String.IsNullOrWhiteSpace(request.ObjectiveId) ? null : request.ObjectiveId.Trim(),
                SelectedPlaybooks = request.SelectedPlaybooks ?? new List<SelectedPlaybook>(),
                CreatedUtc = DateTime.UtcNow,
                LastUpdateUtc = DateTime.UtcNow
            };

            session = await _Database.PlanningSessions.CreateAsync(session, token).ConfigureAwait(false);

            try
            {
                string branchName = Constants.BranchPrefix + "planning/" + session.Id;
                Dock? dock = await _Docks.ProvisionAsync(vessel, captain, branchName, session.Id, token: token).ConfigureAwait(false);
                if (dock == null)
                    throw new InvalidOperationException("Dock provisioning failed for planning session " + session.Id + ".");

                session.DockId = dock.Id;
                session.BranchName = branchName;
                session.Status = PlanningSessionStatusEnum.Active;
                session.StartedUtc = DateTime.UtcNow;
                session.LastUpdateUtc = DateTime.UtcNow;
                await _Database.PlanningSessions.UpdateAsync(session, token).ConfigureAwait(false);

                captain.State = CaptainStateEnum.Planning;
                captain.CurrentMissionId = null;
                captain.CurrentDockId = dock.Id;
                captain.ProcessId = null;
                captain.LastHeartbeatUtc = DateTime.UtcNow;
                captain.LastUpdateUtc = DateTime.UtcNow;
                await _Database.Captains.UpdateAsync(captain, token).ConfigureAwait(false);
                _WebSocketHub?.BroadcastCaptainChange(captain);

                BroadcastSessionChanged(session);
                await _EmitEventAsync(
                    "planning-session.created",
                    "Planning session " + session.Id + " created for captain " + captain.Name,
                    "planning-session",
                    session.Id,
                    captain.Id,
                    null,
                    vessel.Id,
                    null).ConfigureAwait(false);

                return session;
            }
            catch (Exception ex)
            {
                if (!String.IsNullOrWhiteSpace(session.DockId))
                {
                    try
                    {
                        await _Docks.ReclaimAsync(session.DockId, session.TenantId, token).ConfigureAwait(false);
                    }
                    catch
                    {
                    }
                }

                try
                {
                    Captain? failedCaptain = await _Database.Captains.ReadAsync(captain.Id, token).ConfigureAwait(false);
                    if (failedCaptain != null)
                    {
                        failedCaptain.State = CaptainStateEnum.Idle;
                        failedCaptain.CurrentMissionId = null;
                        failedCaptain.CurrentDockId = null;
                        failedCaptain.ProcessId = null;
                        failedCaptain.LastHeartbeatUtc = DateTime.UtcNow;
                        failedCaptain.LastUpdateUtc = DateTime.UtcNow;
                        await _Database.Captains.UpdateAsync(failedCaptain, token).ConfigureAwait(false);
                        _WebSocketHub?.BroadcastCaptainChange(failedCaptain);
                    }
                }
                catch
                {
                }

                session.Status = PlanningSessionStatusEnum.Failed;
                session.FailureReason = ex.Message;
                session.CompletedUtc = DateTime.UtcNow;
                session.LastUpdateUtc = DateTime.UtcNow;
                await _Database.PlanningSessions.UpdateAsync(session, token).ConfigureAwait(false);
                BroadcastSessionChanged(session);
                throw;
            }
        }

        /// <summary>
        /// Append a user message and start a background planning turn.
        /// </summary>
        public async Task<PlanningSessionMessage> SendMessageAsync(PlanningSession session, string content, CancellationToken token = default)
        {
            if (session == null) throw new ArgumentNullException(nameof(session));
            if (String.IsNullOrWhiteSpace(content)) throw new ArgumentNullException(nameof(content));

            session = await RequireSessionAsync(session.Id, token).ConfigureAwait(false);
            if (session.Status != PlanningSessionStatusEnum.Active)
                throw new InvalidOperationException("Planning session " + session.Id + " is not ready for a new message.");

            if (!_ActiveTurns.TryAdd(session.Id, new TurnState()))
                throw new InvalidOperationException("Planning session " + session.Id + " is already generating a response.");

            List<PlanningSessionMessage> existingMessages = await _Database.PlanningSessionMessages
                .EnumerateBySessionAsync(session.Id, token)
                .ConfigureAwait(false);
            int nextSequence = existingMessages.Count == 0 ? 1 : existingMessages.Max(m => m.Sequence) + 1;

            PlanningSessionMessage userMessage = new PlanningSessionMessage
            {
                PlanningSessionId = session.Id,
                TenantId = session.TenantId,
                UserId = session.UserId,
                Role = "User",
                Sequence = nextSequence,
                Content = content.Trim(),
                CreatedUtc = DateTime.UtcNow,
                LastUpdateUtc = DateTime.UtcNow
            };
            userMessage = await _Database.PlanningSessionMessages.CreateAsync(userMessage, token).ConfigureAwait(false);
            BroadcastMessageCreated(session, userMessage);

            PlanningSessionMessage assistantMessage = new PlanningSessionMessage
            {
                PlanningSessionId = session.Id,
                TenantId = session.TenantId,
                UserId = session.UserId,
                Role = "Assistant",
                Sequence = nextSequence + 1,
                Content = String.Empty,
                CreatedUtc = DateTime.UtcNow,
                LastUpdateUtc = DateTime.UtcNow
            };
            assistantMessage = await _Database.PlanningSessionMessages.CreateAsync(assistantMessage, token).ConfigureAwait(false);
            BroadcastMessageCreated(session, assistantMessage);

            session.Status = PlanningSessionStatusEnum.Responding;
            session.ProcessId = null;
            session.FailureReason = null;
            session.LastUpdateUtc = DateTime.UtcNow;
            session = await _Database.PlanningSessions.UpdateAsync(session, token).ConfigureAwait(false);
            BroadcastSessionChanged(session);

            _ = Task.Run(() => ExecuteTurnAsync(session.Id, assistantMessage.Id), CancellationToken.None);
            return userMessage;
        }

        /// <summary>
        /// Stop a planning session and release its resources.
        /// </summary>
        public async Task<PlanningSession> StopAsync(PlanningSession session, CancellationToken token = default)
        {
            if (session == null) throw new ArgumentNullException(nameof(session));

            session = await PrepareStopAsync(session, token).ConfigureAwait(false);
            if (session.Status == PlanningSessionStatusEnum.Stopped || session.Status == PlanningSessionStatusEnum.Failed)
                return session;

            Task<PlanningSession> stopTask = EnsureStopOperation(session.Id);
            return await stopTask.ConfigureAwait(false);
        }

        /// <summary>
        /// Mark a planning session as stopping and let cleanup continue in the background.
        /// </summary>
        public async Task<PlanningSession> RequestStopAsync(PlanningSession session, CancellationToken token = default)
        {
            if (session == null) throw new ArgumentNullException(nameof(session));

            session = await PrepareStopAsync(session, token).ConfigureAwait(false);
            if (session.Status == PlanningSessionStatusEnum.Stopped || session.Status == PlanningSessionStatusEnum.Failed)
                return session;

            _ = EnsureStopOperation(session.Id);
            return session;
        }

        /// <summary>
        /// Abort the in-flight planning turn while keeping the session active.
        /// </summary>
        /// <param name="session">Planning session.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The session after the turn is aborted.</returns>
        public async Task<PlanningSession> AbortTurnAsync(PlanningSession session, CancellationToken token = default)
        {
            if (session == null) throw new ArgumentNullException(nameof(session));

            session = await RequireSessionAsync(session.Id, token).ConfigureAwait(false);
            if (session.Status != PlanningSessionStatusEnum.Responding)
                return session;

            if (session.ProcessId.HasValue)
            {
                Captain? captain = await _Database.Captains.ReadAsync(session.CaptainId, token).ConfigureAwait(false);
                if (captain != null)
                {
                    try
                    {
                        Armada.Runtimes.Interfaces.IAgentRuntime runtime = CreatePlanningRuntime(captain);
                        AgentStopResult stop = await runtime.StopAsync(session.ProcessId.Value, token).ConfigureAwait(false);
                        if (stop.IsRefused) _Logging.Warn(_Header + "planning session " + session.Id + " process " + session.ProcessId.Value + " was not stopped: " + stop);
                    }
                    catch (Exception ex)
                    {
                        _Logging.Warn(_Header + "error aborting planning turn process " + session.ProcessId.Value + " for session " + session.Id + ": " + ex.Message);
                    }
                }
            }

            return session;
        }

        /// <summary>
        /// Create a voyage from a planning session.
        /// </summary>
        public async Task<Voyage> DispatchAsync(PlanningSession session, PlanningSessionDispatchRequest request, CancellationToken token = default)
        {
            if (session == null) throw new ArgumentNullException(nameof(session));
            if (request == null) throw new ArgumentNullException(nameof(request));

            // The hold refuses at submission with its named reason, before the session is read or any
            // objective is admitted.
            _Admiral.DispatchHold?.ThrowIfActive();

            session = await RequireSessionAsync(session.Id, token).ConfigureAwait(false);
            _Admiral.DispatchHold?.ThrowIfActive(session.VesselId);
            PlanningSessionMessage sourceMessage = await ResolveSourceMessageAsync(session, request.MessageId, token).ConfigureAwait(false);

            string title = !String.IsNullOrWhiteSpace(request.Title)
                ? request.Title.Trim()
                : BuildDefaultDispatchTitle(session, sourceMessage);
            string description = !String.IsNullOrWhiteSpace(request.Description)
                ? request.Description.Trim()
                : sourceMessage.Content.Trim();

            List<MissionDescription> missions = new List<MissionDescription>
            {
                new MissionDescription(title, description)
            };

            // Every objective linked to the session is admitted with the session objective before the
            // voyage exists and linked inside that admission; no caller links after creation.
            List<string> linkedObjectiveIds = new List<string>();
            AuthContext? objectiveAuth = BuildObjectiveAuthContext(session);
            if (_ObjectiveService != null && objectiveAuth == null)
            {
                // Objectives are read as the session owner. A session without an owner has no
                // identity to read them with, so no default administrator reads them instead.
                _Logging.Warn(_Header + "planning session " + session.Id
                    + " has no owning tenant and user; its linked objectives are not read for dispatch");
            }
            if (_ObjectiveService != null && objectiveAuth != null)
            {
                List<Objective> sessionObjectives = await _ObjectiveService
                    .EnumerateByPlanningSessionAsync(objectiveAuth, session.Id, token).ConfigureAwait(false);
                foreach (Objective sessionObjective in sessionObjectives)
                {
                    if (!String.Equals(sessionObjective.Id, session.ObjectiveId, StringComparison.OrdinalIgnoreCase))
                        linkedObjectiveIds.Add(sessionObjective.Id);
                }
            }

            VoyageDispatchService dispatchService = new VoyageDispatchService(
                _Database,
                _Admiral,
                _Logging,
                objectiveService: _ObjectiveService,
                settings: _Settings,
                objectiveDispatchPreview: _ObjectiveDispatchPreview);
            VoyageDispatchResult dispatchResult = await dispatchService.DispatchAsync(new SharedVoyageDispatchRequest
            {
                Title = title,
                Description = "Created from planning session " + session.Id,
                VesselId = session.VesselId,
                Missions = missions,
                CodeContextMode = "off",
                PipelineId = session.PipelineId,
                ObjectiveId = session.ObjectiveId,
                LinkedObjectiveIds = linkedObjectiveIds,
                ObjectiveAuthContext = BuildObjectiveAuthContext(session),
                SelectedPlaybooks = session.SelectedPlaybooks,
                Settings = _Settings
            }, token).ConfigureAwait(false);
            if (!dispatchResult.Succeeded || dispatchResult.Voyage == null)
                throw new InvalidOperationException("Planning dispatch failed: " + JsonSerializer.Serialize(dispatchResult.Value));
            Voyage voyage = dispatchResult.Voyage;

            voyage.SourcePlanningSessionId = session.Id;
            voyage.SourcePlanningMessageId = sourceMessage.Id;
            voyage = await _Database.Voyages.UpdateAsync(voyage, token).ConfigureAwait(false);

            _WebSocketHub?.BroadcastEvent(
                "planning-session.dispatch.created",
                "Dispatch created from planning session " + session.Id,
                new
                {
                    sessionId = session.Id,
                    voyageId = voyage.Id,
                    messageId = sourceMessage.Id
                },
                SessionScope(session));

            await _EmitEventAsync(
                "planning-session.dispatch.created",
                "Planning session " + session.Id + " created voyage " + voyage.Id,
                "planning-session",
                session.Id,
                session.CaptainId,
                null,
                session.VesselId,
                voyage.Id).ConfigureAwait(false);

            // The planning session has served its purpose once the work is dispatched, so release the reserved
            // captain and dock automatically instead of leaving them pinned until the operator ends the session
            // by hand. Best-effort: a release failure must not fail the dispatch that already succeeded.
            try
            {
                await RequestStopAsync(session, token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "error releasing planning session " + session.Id + " after dispatch: " + ex.Message);
            }

            return voyage;
        }

        private static AuthContext? BuildObjectiveAuthContext(PlanningSession session)
        {
            if (String.IsNullOrWhiteSpace(session.TenantId) || String.IsNullOrWhiteSpace(session.UserId)) return null;
            return AuthContext.Authenticated(
                session.TenantId,
                session.UserId,
                false,
                true,
                "PlanningSession");
        }

        /// <summary>
        /// Generate a dispatch-ready draft from a planning session without launching the voyage yet.
        /// </summary>
        public async Task<PlanningSessionSummaryResponse> SummarizeAsync(
            PlanningSession session,
            PlanningSessionSummaryRequest request,
            CancellationToken token = default)
        {
            if (session == null) throw new ArgumentNullException(nameof(session));
            if (request == null) throw new ArgumentNullException(nameof(request));

            session = await RequireSessionAsync(session.Id, token).ConfigureAwait(false);
            if (!_ActiveTurns.TryAdd(session.Id, new TurnState()))
            {
                bool available = await WaitForTurnAvailabilityAsync(session.Id, TimeSpan.FromSeconds(10), token).ConfigureAwait(false);
                session = await RequireSessionAsync(session.Id, token).ConfigureAwait(false);
                if (!available || !_ActiveTurns.TryAdd(session.Id, new TurnState()))
                    throw new InvalidOperationException("Planning session " + session.Id + " is already generating a response.");
            }
            try
            {
                PlanningSessionMessage sourceMessage = await ResolveSourceMessageAsync(session, request.MessageId, token).ConfigureAwait(false);
                Captain captain = await RequireCaptainAsync(session.CaptainId, token).ConfigureAwait(false);
                Vessel vessel = await RequireVesselAsync(session.VesselId, token).ConfigureAwait(false);
                Dock dock = await RequireDockAsync(session.DockId, token).ConfigureAwait(false);
                List<PlanningSessionMessage> messages = await _Database.PlanningSessionMessages.EnumerateBySessionAsync(session.Id, token).ConfigureAwait(false);

                string promptFilePath = await WritePromptFileAsync(session, captain, vessel, dock, messages, token).ConfigureAwait(false);
                string preferredTitle = !String.IsNullOrWhiteSpace(request.Title) ? request.Title.Trim() : BuildDefaultDispatchTitle(session, sourceMessage);
                string prompt =
                    "Read `" + promptFilePath + "` and the selected planning message below.\n" +
                    "Produce a dispatch draft for Armada.\n" +
                    "Return JSON only with keys `title` and `description`.\n" +
                    "- `title` must be concise, actionable, and 80 characters or less.\n" +
                    "- `description` must be mission-ready markdown that tells a captain exactly what to do.\n" +
                    "- Preserve the user's concrete intent and constraints.\n" +
                    "- Do not mention that this was generated from a planning session.\n" +
                    "- If the existing session title is already strong, keep it close to `" + preferredTitle.Replace("`", "'") + "`.\n\n" +
                    "Selected planning message:\n" +
                    sourceMessage.Content.Trim();

                string turnDir = Path.Combine(_Settings.LogDirectory, "planning-sessions", session.Id);
                Directory.CreateDirectory(turnDir);
                string finalMessageFilePath = Path.Combine(turnDir, "summary-" + Guid.NewGuid().ToString("N") + ".txt");
                string logFilePath = Path.Combine(turnDir, "summary.log");

                PlanningSessionSummaryResponse draft = BuildFallbackSummary(session, sourceMessage, request.Title);
                try
                {
                    string runtimeOutput = await RunRuntimePromptAsync(session, captain, vessel, prompt, logFilePath, finalMessageFilePath, token).ConfigureAwait(false);

                    if (TryParseSummaryResponse(runtimeOutput, out PlanningSessionSummaryResponse? parsed) && parsed != null)
                    {
                        parsed.SessionId = session.Id;
                        parsed.MessageId = sourceMessage.Id;
                        if (String.IsNullOrWhiteSpace(parsed.Title))
                            parsed.Title = draft.Title;
                        if (String.IsNullOrWhiteSpace(parsed.Description))
                            parsed.Description = draft.Description;
                        draft = parsed;
                        draft.Method = "runtime-json";
                    }
                }
                catch (Exception ex)
                {
                    _Logging.Warn(_Header + "planning summary fallback for session " + session.Id + ": " + ex.Message);
                }

                _WebSocketHub?.BroadcastEvent(
                    "planning-session.summary.created",
                    "Dispatch draft summarized from planning session " + session.Id,
                    new
                    {
                        sessionId = session.Id,
                        messageId = sourceMessage.Id,
                        draft
                    },
                SessionScope(session));

                await _EmitEventAsync(
                    "planning-session.summary.created",
                    "Planning session " + session.Id + " generated a dispatch draft",
                    "planning-session",
                    session.Id,
                    session.CaptainId,
                    null,
                    session.VesselId,
                    null).ConfigureAwait(false);

                return draft;
            }
            finally
            {
                _ActiveTurns.TryRemove(session.Id, out _);
            }
        }

        /// <summary>
        /// Delete a planning session and its transcript.
        /// Active sessions are stopped first.
        /// </summary>
        public async Task DeleteAsync(PlanningSession session, CancellationToken token = default)
        {
            if (session == null) throw new ArgumentNullException(nameof(session));

            session = await RequireSessionAsync(session.Id, token).ConfigureAwait(false);
            if (session.Status == PlanningSessionStatusEnum.Active ||
                session.Status == PlanningSessionStatusEnum.Responding ||
                session.Status == PlanningSessionStatusEnum.Stopping)
            {
                session = await StopAsync(session, token).ConfigureAwait(false);
            }

            await _Database.PlanningSessions.DeleteAsync(session.Id, token).ConfigureAwait(false);
            _ActiveTurns.TryRemove(session.Id, out _);

            _WebSocketHub?.BroadcastEvent(
                "planning-session.deleted",
                "Planning session deleted",
                new { sessionId = session.Id }, SessionScope(session));

            await _EmitEventAsync(
                "planning-session.deleted",
                "Planning session " + session.Id + " deleted",
                "planning-session",
                session.Id,
                session.CaptainId,
                null,
                session.VesselId,
                null).ConfigureAwait(false);
        }

        /// <summary>
        /// Apply planning-session inactivity and retention maintenance.
        /// </summary>
        public async Task MaintainSessionsAsync(CancellationToken token = default)
        {
            if (_Settings.PlanningSessionInactivityTimeoutMinutes <= 0 &&
                _Settings.PlanningSessionAbandonmentTimeoutMinutes <= 0 &&
                _Settings.PlanningSessionRetentionDays <= 0)
                return;

            List<PlanningSession> sessions = await _Database.PlanningSessions.EnumerateAsync(token).ConfigureAwait(false);
            DateTime nowUtc = DateTime.UtcNow;
            HashSet<string> sessionsToStop = new HashSet<string>(StringComparer.Ordinal);

            if (_Settings.PlanningSessionInactivityTimeoutMinutes > 0)
            {
                DateTime inactivityCutoff = nowUtc.AddMinutes(-_Settings.PlanningSessionInactivityTimeoutMinutes);
                foreach (PlanningSession session in sessions.Where(s => ShouldStopForInactivity(s, inactivityCutoff)))
                {
                    sessionsToStop.Add(session.Id);
                }
            }

            if (_Settings.PlanningSessionAbandonmentTimeoutMinutes > 0)
            {
                DateTime abandonmentCutoff = nowUtc.AddMinutes(-_Settings.PlanningSessionAbandonmentTimeoutMinutes);
                foreach (PlanningSession session in sessions.Where(s => ShouldStopForAbandonment(s, abandonmentCutoff)))
                {
                    sessionsToStop.Add(session.Id);
                }
            }

            foreach (PlanningSession session in sessions.Where(s => sessionsToStop.Contains(s.Id)))
            {
                try
                {
                    await StopAsync(session, token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _Logging.Warn(_Header + "planning inactivity stop failed for " + session.Id + ": " + ex.Message);
                }
            }

            if (_Settings.PlanningSessionRetentionDays > 0)
            {
                DateTime retentionCutoff = nowUtc.AddDays(-_Settings.PlanningSessionRetentionDays);
                foreach (PlanningSession session in sessions.Where(s =>
                    (s.Status == PlanningSessionStatusEnum.Stopped || s.Status == PlanningSessionStatusEnum.Failed) &&
                    (s.CompletedUtc ?? s.LastUpdateUtc) < retentionCutoff))
                {
                    try
                    {
                        await DeleteAsync(session, token).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _Logging.Warn(_Header + "planning retention delete failed for " + session.Id + ": " + ex.Message);
                    }
                }
            }
        }

        /// <summary>
        /// Recover persisted planning sessions on server start.
        /// </summary>
        public async Task RecoverSessionsAsync(CancellationToken token = default)
        {
            List<PlanningSession> active = await _Database.PlanningSessions
                .EnumerateAsync(token)
                .ConfigureAwait(false);
            DateTime nowUtc = DateTime.UtcNow;

            foreach (PlanningSession session in active.Where(s =>
                s.Status == PlanningSessionStatusEnum.Active ||
                s.Status == PlanningSessionStatusEnum.Responding ||
                s.Status == PlanningSessionStatusEnum.Stopping))
            {
                try
                {
                    Captain? captain = await _Database.Captains.ReadAsync(session.CaptainId, token).ConfigureAwait(false);
                    if (captain == null)
                    {
                        session.Status = PlanningSessionStatusEnum.Failed;
                        session.FailureReason = "Captain not found during recovery.";
                        session.ProcessId = null;
                        session.CompletedUtc = DateTime.UtcNow;
                        await _Database.PlanningSessions.UpdateAsync(session, token).ConfigureAwait(false);
                        continue;
                    }

                    if (session.Status == PlanningSessionStatusEnum.Stopping)
                    {
                        await StopAsync(session, token).ConfigureAwait(false);
                        continue;
                    }

                    if (ShouldStopOnRecovery(session, nowUtc))
                    {
                        await StopAsync(session, token).ConfigureAwait(false);
                        continue;
                    }

                    if (session.Status == PlanningSessionStatusEnum.Responding && session.ProcessId.HasValue)
                    {
                        // The shared identity-checked lookup: a reused identifier is not the planning agent.
                        bool running = ProcessSupervisor.IsTrackedProcessAlive(session.ProcessId.Value);

                        if (running)
                        {
                            try
                            {
                                Armada.Runtimes.Interfaces.IAgentRuntime runtime = CreatePlanningRuntime(captain);
                                AgentStopResult stop = await runtime.StopAsync(session.ProcessId.Value, token).ConfigureAwait(false);
                                if (stop.IsRefused) _Logging.Warn(_Header + "planning session " + session.Id + " process " + session.ProcessId.Value + " was not stopped: " + stop);
                            }
                            catch
                            {
                            }
                        }

                        List<PlanningSessionMessage> messages = await _Database.PlanningSessionMessages
                            .EnumerateBySessionAsync(session.Id, token)
                            .ConfigureAwait(false);
                        int nextSequence = messages.Count == 0 ? 1 : messages.Max(m => m.Sequence) + 1;
                        PlanningSessionMessage interruption = new PlanningSessionMessage
                        {
                            PlanningSessionId = session.Id,
                            TenantId = session.TenantId,
                            UserId = session.UserId,
                            Role = "System",
                            Sequence = nextSequence,
                            Content = "The previous planning response was interrupted during server recovery. You can continue the session from here.",
                            CreatedUtc = DateTime.UtcNow,
                            LastUpdateUtc = DateTime.UtcNow
                        };
                        await _Database.PlanningSessionMessages.CreateAsync(interruption, token).ConfigureAwait(false);
                    }

                    PlanningSession recoveredSession = await RequireSessionAsync(session.Id, token).ConfigureAwait(false);
                    if (ShouldStopOnRecovery(recoveredSession, nowUtc))
                    {
                        await StopAsync(recoveredSession, token).ConfigureAwait(false);
                        continue;
                    }

                    captain.State = CaptainStateEnum.Planning;
                    captain.CurrentMissionId = null;
                    captain.CurrentDockId = recoveredSession.DockId;
                    captain.ProcessId = null;
                    captain.LastHeartbeatUtc = DateTime.UtcNow;
                    captain.LastUpdateUtc = DateTime.UtcNow;
                    await _Database.Captains.UpdateAsync(captain, token).ConfigureAwait(false);
                    _WebSocketHub?.BroadcastCaptainChange(captain);

                    if (recoveredSession.Status == PlanningSessionStatusEnum.Responding)
                    {
                        recoveredSession.Status = PlanningSessionStatusEnum.Active;
                        recoveredSession.ProcessId = null;
                        recoveredSession.LastUpdateUtc = DateTime.UtcNow;
                        await _Database.PlanningSessions.UpdateAsync(recoveredSession, token).ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    _Logging.Warn(_Header + "planning session recovery error for " + session.Id + ": " + ex.Message);
                }
            }
        }

        #endregion

        #region Private-Methods

        private async Task ExecuteTurnAsync(string sessionId, string assistantMessageId)
        {
            IDisposable? claudeHomeLease = null;
            try
            {
                PlanningSession session = await RequireSessionAsync(sessionId, CancellationToken.None).ConfigureAwait(false);
                PlanningSessionMessage assistantMessage = await RequireMessageAsync(assistantMessageId, CancellationToken.None).ConfigureAwait(false);
                Captain captain = await RequireCaptainAsync(session.CaptainId, CancellationToken.None).ConfigureAwait(false);
                Vessel vessel = await RequireVesselAsync(session.VesselId, CancellationToken.None).ConfigureAwait(false);
                Dock dock = await RequireDockAsync(session.DockId, CancellationToken.None).ConfigureAwait(false);
                List<PlanningSessionMessage> messages = await _Database.PlanningSessionMessages.EnumerateBySessionAsync(session.Id).ConfigureAwait(false);

                if (IsStopRequested(session.Id))
                    return;

                string promptFilePath = await WritePromptFileAsync(session, captain, vessel, dock, messages, CancellationToken.None).ConfigureAwait(false);
                string prompt = "Read `" + promptFilePath + "` and continue this Armada planning conversation. Stay in planning mode and answer the latest user message directly.";

                string turnDir = Path.Combine(_Settings.LogDirectory, "planning-sessions", session.Id);
                Directory.CreateDirectory(turnDir);
                string logFilePath = Path.Combine(turnDir, "session.log");
                string finalMessageFilePath = Path.Combine(turnDir, "final-" + assistantMessage.Id + ".txt");

                Armada.Runtimes.Interfaces.IAgentRuntime runtime = CreatePlanningRuntime(captain);
                TaskCompletionSource<int?> exitSource = new TaskCompletionSource<int?>(TaskCreationOptions.RunContinuationsAsynchronously);
                object outputLock = new object();
                StringBuilder output = new StringBuilder();
                string? runtimeFailure = null;

                ChatToolActivityTracker activityTracker = new ChatToolActivityTracker();
                List<RuntimeTokenUsage> usageSamples = new List<RuntimeTokenUsage>();
                runtime.OnTokenUsageReceived += (processId, sample) =>
                {
                    if (sample == null) return;
                    lock (outputLock) usageSamples.Add(sample);
                };
                runtime.OnOutputReceived += (processId, line) =>
                {
                    // Activity records are runtime telemetry, not the planner's answer: tool records become tool
                    // cards, and no activity record reaches the planning message.
                    if (ActivityRecords.IsActivityRecord(line))
                    {
                        if (ActivityRecords.IsProviderFailure(line))
                        {
                            lock (outputLock) runtimeFailure = ActivityRecords.ProviderFailureText(line);
                            return;
                        }
                        if (ActivityRecords.TryParseToolActivity(line, out ToolActivityRecord activity))
                        {
                            ChatToolActivityEvent toolEvent;
                            lock (outputLock) toolEvent = activityTracker.Next(activity);
                            BroadcastToolActivity(session, assistantMessage, toolEvent);
                        }
                        return;
                    }

                    string updatedContent;
                    lock (outputLock)
                    {
                        AppendPlanningOutputBounded(output, line);
                        updatedContent = output.ToString().TrimEnd();
                    }

                    assistantMessage.Content = updatedContent;
                    assistantMessage.LastUpdateUtc = DateTime.UtcNow;
                    BroadcastMessageUpdated(session, assistantMessage);
                };
                runtime.OnProcessExited += (processId, exitCode) => exitSource.TrySetResult(exitCode);

                if (IsStopRequested(session.Id))
                    return;

                CaptainLaunchIsolationPlan accountPlan = PlanningAccountPlan(captain);
                claudeHomeLease = ClaudeHomeLeases.AcquireSharedForLaunch(captain.Runtime, accountPlan);
                int processId = await runtime.StartAsync(
                    dock.WorktreePath ?? vessel.WorkingDirectory ?? vessel.LocalPath ?? Directory.GetCurrentDirectory(),
                    prompt,
                    logFilePath: logFilePath,
                    finalMessageFilePath: finalMessageFilePath,
                    model: captain.Model,
                    captain: captain,
                    isolationPlan: accountPlan).ConfigureAwait(false);

                session.ProcessId = processId;
                session.LastUpdateUtc = DateTime.UtcNow;
                await _Database.PlanningSessions.UpdateAsync(session).ConfigureAwait(false);
                BroadcastSessionChanged(session);

                captain.ProcessId = processId;

                captain.ProcessStartedUtc = ProcessSupervisor.GetRecordedLaunchStartUtc(processId);
                captain.LastHeartbeatUtc = DateTime.UtcNow;
                captain.LastUpdateUtc = DateTime.UtcNow;
                await _Database.Captains.UpdateAsync(captain).ConfigureAwait(false);

                int? exitCode = await exitSource.Task.ConfigureAwait(false);

                string finalContent = assistantMessage.Content ?? String.Empty;
                try
                {
                    if (File.Exists(finalMessageFilePath))
                    {
                        string artifact = await File.ReadAllTextAsync(finalMessageFilePath).ConfigureAwait(false);
                        if (!String.IsNullOrWhiteSpace(artifact))
                            finalContent = artifact.Trim();
                    }
                }
                catch
                {
                }

                if (!String.IsNullOrWhiteSpace(runtimeFailure))
                {
                    finalContent = runtimeFailure!;
                }
                else if (String.IsNullOrWhiteSpace(finalContent) && exitCode.HasValue && exitCode.Value != 0)
                {
                    finalContent = "Planning turn exited with code " + exitCode.Value + " before producing a final response.";
                }

                assistantMessage.Content = finalContent.Trim();
                assistantMessage.LastUpdateUtc = DateTime.UtcNow;
                await _Database.PlanningSessionMessages.UpdateAsync(assistantMessage).ConfigureAwait(false);
                BroadcastMessageUpdated(session, assistantMessage);

                await PersistPlanningTokenUsageAsync(session, captain, usageSamples, outputLock).ConfigureAwait(false);

                captain = await RequireCaptainAsync(session.CaptainId, CancellationToken.None).ConfigureAwait(false);
                captain.ProcessId = null;
                captain.LastHeartbeatUtc = DateTime.UtcNow;
                captain.LastUpdateUtc = DateTime.UtcNow;
                await _Database.Captains.UpdateAsync(captain).ConfigureAwait(false);

                session = await RequireSessionAsync(session.Id, CancellationToken.None).ConfigureAwait(false);
                bool stopRequested = _ActiveTurns.TryGetValue(session.Id, out TurnState? turnState) && turnState.StopRequested;
                session.ProcessId = null;
                if (!stopRequested)
                {
                    session.Status = PlanningSessionStatusEnum.Active;
                    session.FailureReason = runtimeFailure;
                }
                session.LastUpdateUtc = DateTime.UtcNow;
                await _Database.PlanningSessions.UpdateAsync(session).ConfigureAwait(false);
                BroadcastSessionChanged(session);
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "planning turn error for session " + sessionId + ": " + ex.Message);
                try
                {
                    PlanningSession? session = await _Database.PlanningSessions.ReadAsync(sessionId).ConfigureAwait(false);
                    PlanningSessionMessage? assistantMessage = await _Database.PlanningSessionMessages.ReadAsync(assistantMessageId).ConfigureAwait(false);
                    if (assistantMessage != null)
                    {
                        assistantMessage.Content = "Planning response failed: " + ex.Message;
                        assistantMessage.LastUpdateUtc = DateTime.UtcNow;
                        await _Database.PlanningSessionMessages.UpdateAsync(assistantMessage).ConfigureAwait(false);
                        BroadcastMessageUpdated(session, assistantMessage);
                    }

                    if (session != null)
                    {
                        session.ProcessId = null;
                        if (!_ActiveTurns.TryGetValue(session.Id, out TurnState? turnState) || !turnState.StopRequested)
                        {
                            session.Status = PlanningSessionStatusEnum.Active;
                            session.FailureReason = ex.Message;
                        }
                        session.LastUpdateUtc = DateTime.UtcNow;
                        await _Database.PlanningSessions.UpdateAsync(session).ConfigureAwait(false);
                        BroadcastSessionChanged(session);
                    }

                    if (session != null)
                    {
                        Captain? captain = await _Database.Captains.ReadAsync(session.CaptainId).ConfigureAwait(false);
                        if (captain != null)
                        {
                            captain.ProcessId = null;
                            if (captain.State != CaptainStateEnum.Planning)
                                captain.State = CaptainStateEnum.Planning;
                            captain.LastHeartbeatUtc = DateTime.UtcNow;
                            captain.LastUpdateUtc = DateTime.UtcNow;
                            await _Database.Captains.UpdateAsync(captain).ConfigureAwait(false);
                            _WebSocketHub?.BroadcastCaptainChange(captain);
                        }
                    }
                }
                catch (Exception nestedEx)
                {
                    _Logging.Warn(_Header + "planning turn recovery error for session " + sessionId + ": " + nestedEx.Message);
                }
            }
            finally
            {
                claudeHomeLease?.Dispose();
                _ActiveTurns.TryRemove(sessionId, out _);
            }
        }

        private async Task<bool> WaitForTurnAvailabilityAsync(string sessionId, TimeSpan timeout, CancellationToken token)
        {
            Stopwatch stopwatch = Stopwatch.StartNew();
            while (stopwatch.Elapsed < timeout)
            {
                if (!_ActiveTurns.ContainsKey(sessionId))
                    return true;

                await Task.Delay(100, token).ConfigureAwait(false);
            }

            return !_ActiveTurns.ContainsKey(sessionId);
        }

        private bool ShouldStopOnRecovery(PlanningSession session, DateTime nowUtc)
        {
            if (_Settings.PlanningSessionInactivityTimeoutMinutes > 0)
            {
                DateTime inactivityCutoff = nowUtc.AddMinutes(-_Settings.PlanningSessionInactivityTimeoutMinutes);
                if (ShouldStopForInactivity(session, inactivityCutoff))
                    return true;
            }

            if (_Settings.PlanningSessionAbandonmentTimeoutMinutes > 0)
            {
                DateTime abandonmentCutoff = nowUtc.AddMinutes(-_Settings.PlanningSessionAbandonmentTimeoutMinutes);
                if (ShouldStopForAbandonment(session, abandonmentCutoff))
                    return true;
            }

            return false;
        }

        private static bool ShouldStopForInactivity(PlanningSession session, DateTime inactivityCutoffUtc)
        {
            return IsIdleSessionWithoutRunningProcess(session)
                && session.LastUpdateUtc < inactivityCutoffUtc;
        }

        private static bool ShouldStopForAbandonment(PlanningSession session, DateTime abandonmentCutoffUtc)
        {
            return IsIdleSessionWithoutRunningProcess(session)
                && session.LastUpdateUtc < abandonmentCutoffUtc;
        }

        private static bool IsIdleSessionWithoutRunningProcess(PlanningSession session)
        {
            return (session.Status == PlanningSessionStatusEnum.Active || session.Status == PlanningSessionStatusEnum.Responding)
                && !session.ProcessId.HasValue;
        }

        private async Task<string> WritePromptFileAsync(
            PlanningSession session,
            Captain captain,
            Vessel vessel,
            Dock dock,
            List<PlanningSessionMessage> messages,
            CancellationToken token)
        {
            string turnDir = Path.Combine(_Settings.LogDirectory, "planning-sessions", session.Id);
            Directory.CreateDirectory(turnDir);

            string filePath = Path.Combine(turnDir, "context.md");
            string playbookMarkdown = await RenderPlaybooksMarkdownAsync(session, token).ConfigureAwait(false);
            string transcript = RenderTranscript(messages, 24000);

            StringBuilder builder = new StringBuilder();
            builder.AppendLine("# Armada Planning Session");
            builder.AppendLine();
            builder.AppendLine("You are helping a human plan work before dispatching it through Armada.");
            builder.AppendLine("Stay in planning mode. You may inspect the repository and reason concretely, but do not claim that work has been dispatched, landed, or merged unless the transcript explicitly says that already happened.");
            builder.AppendLine();
            builder.AppendLine("## Session Context");
            builder.AppendLine("- Session ID: `" + session.Id + "`");
            builder.AppendLine("- Captain: `" + captain.Name + "` (`" + captain.Runtime + "`)");
            builder.AppendLine("- Vessel: `" + vessel.Name + "`");
            builder.AppendLine("- Branch: `" + (dock.BranchName ?? session.BranchName ?? vessel.DefaultBranch) + "`");
            if (!String.IsNullOrWhiteSpace(session.PipelineId))
                builder.AppendLine("- Pipeline ID: `" + session.PipelineId + "`");
            if (!String.IsNullOrWhiteSpace(captain.SystemInstructions))
            {
                builder.AppendLine();
                builder.AppendLine("## Captain Instructions");
                builder.AppendLine(captain.SystemInstructions.Trim());
            }
            if (!String.IsNullOrWhiteSpace(vessel.ProjectContext))
            {
                builder.AppendLine();
                builder.AppendLine("## Project Context");
                builder.AppendLine(vessel.ProjectContext.Trim());
            }
            if (!String.IsNullOrWhiteSpace(vessel.StyleGuide))
            {
                builder.AppendLine();
                builder.AppendLine("## Style Guide");
                builder.AppendLine(vessel.StyleGuide.Trim());
            }
            if (vessel.EnableModelContext && !String.IsNullOrWhiteSpace(vessel.ModelContext))
            {
                builder.AppendLine();
                builder.AppendLine("## Model Context");
                builder.AppendLine(vessel.ModelContext.Trim());
            }
            if (!String.IsNullOrWhiteSpace(playbookMarkdown))
            {
                builder.AppendLine();
                builder.AppendLine("## Selected Playbooks");
                builder.AppendLine(playbookMarkdown);
            }
            builder.AppendLine();
            builder.AppendLine("## Conversation Transcript");
            builder.AppendLine(transcript);
            builder.AppendLine();
            builder.AppendLine("## Response Guidance");
            builder.AppendLine("- Continue the conversation naturally.");
            builder.AppendLine("- Be concrete about architecture, implementation order, and risk when relevant.");
            builder.AppendLine("- If useful, include a short `Dispatch Draft` section that could be sent to Armada as a mission.");

            await File.WriteAllTextAsync(filePath, builder.ToString(), token).ConfigureAwait(false);
            return filePath;
        }

        private async Task<string> RenderPlaybooksMarkdownAsync(PlanningSession session, CancellationToken token)
        {
            if (String.IsNullOrWhiteSpace(session.TenantId) || session.SelectedPlaybooks.Count == 0)
                return String.Empty;

            try
            {
                List<Playbook> playbooks = await _Playbooks.ResolveSelectionsAsync(session.TenantId!, session.SelectedPlaybooks, token).ConfigureAwait(false);
                List<string> sections = new List<string>();
                for (int i = 0; i < playbooks.Count; i++)
                {
                    Playbook playbook = playbooks[i];
                    SelectedPlaybook selection = session.SelectedPlaybooks[i];
                    sections.Add(
                        "### " + playbook.FileName + "\n" +
                        "- Delivery Mode: `" + selection.DeliveryMode + "`\n" +
                        (!String.IsNullOrWhiteSpace(playbook.Description) ? playbook.Description!.Trim() + "\n\n" : "\n") +
                        playbook.Content.Trim());
                }

                return String.Join("\n\n", sections);
            }
            catch (Exception ex)
            {
                return "_Playbook context could not be loaded: " + ex.Message + "_";
            }
        }

        private static string RenderTranscript(List<PlanningSessionMessage> messages, int maxChars)
        {
            List<string> parts = messages
                .OrderBy(m => m.Sequence)
                .Select(m => "### " + m.Role + "\n" + (m.Content ?? String.Empty).Trim())
                .ToList();
            string transcript = String.Join("\n\n", parts).Trim();
            if (transcript.Length <= maxChars)
                return transcript;

            return "... transcript truncated ...\n\n" + transcript.Substring(transcript.Length - maxChars, maxChars);
        }

        private static void AppendPlanningOutputBounded(StringBuilder output, string? line)
        {
            if (output == null) return;

            if (output.Length > 0) output.AppendLine();
            output.Append(line ?? String.Empty);

            if (output.Length <= _PlanningOutputCapChars) return;

            int markerLength = _PlanningOutputTruncationMarker.Length + Environment.NewLine.Length;
            int retainChars = Math.Max(0, _PlanningOutputCapChars - markerLength);
            string tail = retainChars > 0 && output.Length > retainChars
                ? output.ToString(output.Length - retainChars, retainChars)
                : String.Empty;

            output.Clear();
            output.Append(_PlanningOutputTruncationMarker);
            output.AppendLine();
            if (!String.IsNullOrEmpty(tail))
            {
                output.Append(tail);
            }
        }

        private async Task<string> RunRuntimePromptAsync(
            PlanningSession session,
            Captain captain,
            Vessel vessel,
            string prompt,
            string logFilePath,
            string finalMessageFilePath,
            CancellationToken token)
        {
            Armada.Runtimes.Interfaces.IAgentRuntime runtime = CreatePlanningRuntime(captain);
            TaskCompletionSource<int?> exitSource = new TaskCompletionSource<int?>(TaskCreationOptions.RunContinuationsAsynchronously);
            StringBuilder output = new StringBuilder();
            object outputLock = new object();
            int? processId = null;
            IDisposable? claudeHomeLease = null;

            List<RuntimeTokenUsage> usageSamples = new List<RuntimeTokenUsage>();
            runtime.OnTokenUsageReceived += (processId, sample) =>
            {
                if (sample == null) return;
                lock (outputLock) usageSamples.Add(sample);
            };
            runtime.OnOutputReceived += (processId, line) =>
            {
                if (ActivityRecords.IsActivityRecord(line)) return;
                lock (outputLock)
                {
                    AppendPlanningOutputBounded(output, line);
                }
            };
            runtime.OnProcessExited += (processId, exitCode) => exitSource.TrySetResult(exitCode);

            try
            {
                CaptainLaunchIsolationPlan accountPlan = PlanningAccountPlan(captain);
                claudeHomeLease = ClaudeHomeLeases.AcquireSharedForLaunch(captain.Runtime, accountPlan);
                processId = await runtime.StartAsync(
                    session.DockId != null
                        ? (await RequireDockAsync(session.DockId, token).ConfigureAwait(false)).WorktreePath ?? vessel.WorkingDirectory ?? vessel.LocalPath ?? Directory.GetCurrentDirectory()
                        : vessel.WorkingDirectory ?? vessel.LocalPath ?? Directory.GetCurrentDirectory(),
                    prompt,
                    logFilePath: logFilePath,
                    finalMessageFilePath: finalMessageFilePath,
                    model: captain.Model,
                    captain: captain,
                    token: token,
                    isolationPlan: accountPlan).ConfigureAwait(false);

                session.ProcessId = processId;
                session.LastUpdateUtc = DateTime.UtcNow;
                await _Database.PlanningSessions.UpdateAsync(session, token).ConfigureAwait(false);
                BroadcastSessionChanged(session);

                captain.ProcessId = processId;

                captain.ProcessStartedUtc = ProcessSupervisor.GetRecordedLaunchStartUtc(processId.Value);
                captain.LastHeartbeatUtc = DateTime.UtcNow;
                captain.LastUpdateUtc = DateTime.UtcNow;
                await _Database.Captains.UpdateAsync(captain, token).ConfigureAwait(false);
                _WebSocketHub?.BroadcastCaptainChange(captain);

                int? exitCode = await exitSource.Task.ConfigureAwait(false);

                string finalOutput;
                lock (outputLock)
                {
                    finalOutput = output.ToString().Trim();
                }

                try
                {
                    if (File.Exists(finalMessageFilePath))
                    {
                        string artifact = await File.ReadAllTextAsync(finalMessageFilePath, token).ConfigureAwait(false);
                        if (!String.IsNullOrWhiteSpace(artifact))
                            finalOutput = artifact.Trim();
                    }
                }
                catch
                {
                }

                if (String.IsNullOrWhiteSpace(finalOutput) && exitCode.HasValue && exitCode.Value != 0)
                    finalOutput = "Planning helper prompt exited with code " + exitCode.Value + ".";

                await PersistPlanningTokenUsageAsync(session, captain, usageSamples, outputLock).ConfigureAwait(false);
                return finalOutput;
            }
            finally
            {
                if (processId.HasValue)
                {
                    try
                    {
                        PlanningSession? refreshedSession = await _Database.PlanningSessions.ReadAsync(session.Id, CancellationToken.None).ConfigureAwait(false);
                        if (refreshedSession != null && refreshedSession.ProcessId.HasValue)
                        {
                            refreshedSession.ProcessId = null;
                            refreshedSession.LastUpdateUtc = DateTime.UtcNow;
                            await _Database.PlanningSessions.UpdateAsync(refreshedSession, CancellationToken.None).ConfigureAwait(false);
                            BroadcastSessionChanged(refreshedSession);
                        }
                    }
                    catch (Exception ex)
                    {
                        _Logging.Warn(_Header + "planning summary session cleanup failed for " + session.Id + ": " + ex.Message);
                    }

                    try
                    {
                        Captain? refreshedCaptain = await _Database.Captains.ReadAsync(captain.Id, CancellationToken.None).ConfigureAwait(false);
                        if (refreshedCaptain != null && refreshedCaptain.ProcessId.HasValue)
                        {
                            refreshedCaptain.ProcessId = null;
                            refreshedCaptain.LastHeartbeatUtc = DateTime.UtcNow;
                            refreshedCaptain.LastUpdateUtc = DateTime.UtcNow;
                            await _Database.Captains.UpdateAsync(refreshedCaptain, CancellationToken.None).ConfigureAwait(false);
                            _WebSocketHub?.BroadcastCaptainChange(refreshedCaptain);
                        }
                    }
                    catch (Exception ex)
                    {
                        _Logging.Warn(_Header + "planning summary captain cleanup failed for " + captain.Id + ": " + ex.Message);
                    }
                }

                claudeHomeLease?.Dispose();
            }
        }

        private async Task<PlanningSessionMessage> ResolveSourceMessageAsync(PlanningSession session, string? messageId, CancellationToken token)
        {
            PlanningSessionMessage? sourceMessage = null;
            if (!String.IsNullOrWhiteSpace(messageId))
            {
                sourceMessage = await _Database.PlanningSessionMessages.ReadAsync(messageId, token).ConfigureAwait(false);
                if (sourceMessage == null || sourceMessage.PlanningSessionId != session.Id)
                    throw new InvalidOperationException("Planning message not found: " + messageId);
            }
            else
            {
                List<PlanningSessionMessage> messages = await _Database.PlanningSessionMessages
                    .EnumerateBySessionAsync(session.Id, token)
                    .ConfigureAwait(false);
                sourceMessage = messages
                    .Where(m => String.Equals(m.Role, "Assistant", StringComparison.OrdinalIgnoreCase))
                    .Where(m => !String.IsNullOrWhiteSpace(m.Content))
                    .OrderByDescending(m => m.Sequence)
                    .FirstOrDefault();
            }

            if (sourceMessage == null)
                throw new InvalidOperationException("No assistant planning output is available.");

            return sourceMessage;
        }

        private string BuildDefaultDispatchTitle(PlanningSession session, PlanningSessionMessage sourceMessage)
        {
            if (!String.IsNullOrWhiteSpace(session.Title))
                return session.Title.Trim();

            string content = sourceMessage.Content.Trim();
            if (String.IsNullOrWhiteSpace(content))
                return "Planning Dispatch";

            string firstLine = content
                .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault()?
                .Trim() ?? "Planning Dispatch";
            if (firstLine.Length <= 80)
                return firstLine;

            return firstLine.Substring(0, 80).TrimEnd();
        }

        private PlanningSessionSummaryResponse BuildFallbackSummary(PlanningSession session, PlanningSessionMessage sourceMessage, string? preferredTitle)
        {
            string title = !String.IsNullOrWhiteSpace(preferredTitle)
                ? preferredTitle.Trim()
                : BuildDefaultDispatchTitle(session, sourceMessage);

            return new PlanningSessionSummaryResponse
            {
                SessionId = session.Id,
                MessageId = sourceMessage.Id,
                Title = title,
                Description = sourceMessage.Content.Trim(),
                Method = "assistant-fallback"
            };
        }

        private bool TryParseSummaryResponse(string content, out PlanningSessionSummaryResponse? response)
        {
            response = null;
            if (String.IsNullOrWhiteSpace(content))
                return false;

            string candidate = content.Trim();
            int firstBrace = candidate.IndexOf('{');
            int lastBrace = candidate.LastIndexOf('}');
            if (firstBrace >= 0 && lastBrace > firstBrace)
                candidate = candidate.Substring(firstBrace, lastBrace - firstBrace + 1);

            try
            {
                using JsonDocument doc = JsonDocument.Parse(candidate);
                JsonElement root = doc.RootElement;
                response = new PlanningSessionSummaryResponse
                {
                    Title = root.TryGetProperty("title", out JsonElement title) ? title.GetString() ?? String.Empty : String.Empty,
                    Description = root.TryGetProperty("description", out JsonElement description) ? description.GetString() ?? String.Empty : String.Empty,
                };
                return true;
            }
            catch
            {
                return false;
            }
        }

        private bool IsStopRequested(string sessionId)
        {
            return _ActiveTurns.TryGetValue(sessionId, out TurnState? turnState) && turnState.StopRequested;
        }

        private async Task<PlanningSession> PrepareStopAsync(PlanningSession session, CancellationToken token)
        {
            session = await RequireSessionAsync(session.Id, token).ConfigureAwait(false);
            if (session.Status == PlanningSessionStatusEnum.Stopped || session.Status == PlanningSessionStatusEnum.Failed)
                return session;

            if (_ActiveTurns.TryGetValue(session.Id, out TurnState? turnState))
                turnState.StopRequested = true;

            if (session.Status != PlanningSessionStatusEnum.Stopping)
            {
                session.Status = PlanningSessionStatusEnum.Stopping;
                session.LastUpdateUtc = DateTime.UtcNow;
                session = await _Database.PlanningSessions.UpdateAsync(session, token).ConfigureAwait(false);
                BroadcastSessionChanged(session);
            }

            return session;
        }

        private Task<PlanningSession> EnsureStopOperation(string sessionId)
        {
            return _StopOperations.GetOrAdd(
                sessionId,
                id => Task.Run(() => CompleteStopAsync(id), CancellationToken.None));
        }

        private async Task<PlanningSession> CompleteStopAsync(string sessionId)
        {
            try
            {
                PlanningSession session = await RequireSessionAsync(sessionId, CancellationToken.None).ConfigureAwait(false);
                if (session.Status == PlanningSessionStatusEnum.Stopped || session.Status == PlanningSessionStatusEnum.Failed)
                    return session;

                Captain? captain = await _Database.Captains.ReadAsync(session.CaptainId).ConfigureAwait(false);

                if (session.ProcessId.HasValue && captain != null)
                {
                    try
                    {
                        Armada.Runtimes.Interfaces.IAgentRuntime runtime = CreatePlanningRuntime(captain);
                        AgentStopResult stop = await runtime.StopAsync(session.ProcessId.Value, CancellationToken.None).ConfigureAwait(false);
                        if (stop.IsRefused) _Logging.Warn(_Header + "planning session " + session.Id + " process " + session.ProcessId.Value + " was not stopped: " + stop);
                    }
                    catch (Exception ex)
                    {
                        _Logging.Warn(_Header + "error stopping planning process " + session.ProcessId.Value + " for session " + session.Id + ": " + ex.Message);
                    }
                }

                if (!String.IsNullOrEmpty(session.DockId))
                {
                    try
                    {
                        await _Docks.ReclaimAsync(session.DockId, session.TenantId, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _Logging.Warn(_Header + "error reclaiming planning dock " + session.DockId + " for session " + session.Id + ": " + ex.Message);
                    }
                }

                if (captain != null)
                {
                    captain.State = CaptainStateEnum.Idle;
                    captain.CurrentMissionId = null;
                    captain.CurrentDockId = null;
                    captain.ProcessId = null;
                    captain.LastHeartbeatUtc = DateTime.UtcNow;
                    captain.LastUpdateUtc = DateTime.UtcNow;
                    await _Database.Captains.UpdateAsync(captain).ConfigureAwait(false);
                    _WebSocketHub?.BroadcastCaptainChange(captain);
                }

                session = await RequireSessionAsync(session.Id, CancellationToken.None).ConfigureAwait(false);
                session.Status = PlanningSessionStatusEnum.Stopped;
                session.ProcessId = null;
                session.CompletedUtc = DateTime.UtcNow;
                session.LastUpdateUtc = DateTime.UtcNow;
                session = await _Database.PlanningSessions.UpdateAsync(session).ConfigureAwait(false);
                BroadcastSessionChanged(session);

                await _EmitEventAsync(
                    "planning-session.stopped",
                    "Planning session " + session.Id + " stopped",
                    "planning-session",
                    session.Id,
                    session.CaptainId,
                    null,
                    session.VesselId,
                    null).ConfigureAwait(false);

                return session;
            }
            finally
            {
                _StopOperations.TryRemove(sessionId, out _);
            }
        }

        private CaptainLaunchIsolationPlan PlanningAccountPlan(Captain captain)
        {
            return CaptainLaunchIsolationPlanner.ApplyAccountFromSettings(new CaptainLaunchIsolationPlan(), captain, _Settings.ModelTier.UsageRouting);
        }

        private Armada.Runtimes.Interfaces.IAgentRuntime CreatePlanningRuntime(Captain captain)
        {
            if (!captain.SupportsPlanningSessions)
                throw new InvalidOperationException(captain.PlanningSessionSupportReason ?? "This captain runtime is not supported for planning sessions.");

            Armada.Runtimes.Interfaces.IAgentRuntime runtime = _RuntimeFactory.Create(captain.Runtime);
            if (!runtime.SupportsPlanningSessions)
                throw new InvalidOperationException("Runtime " + runtime.Name + " does not currently support planning sessions.");

            return runtime;
        }

        private async Task PersistPlanningTokenUsageAsync(
            PlanningSession session,
            Captain captain,
            List<RuntimeTokenUsage> samples,
            object gate)
        {
            List<RuntimeTokenUsage> captured;
            lock (gate)
            {
                captured = new List<RuntimeTokenUsage>(samples);
            }

            foreach (RuntimeTokenUsage usage in captured)
            {
                if (usage.UsageRule != TokenUsageRuleEnum.SeparateInputBuckets) continue;
                await TokenUsageCapture.CaptureAsync(
                    _Database,
                    _Logging,
                    "planning",
                    model: !String.IsNullOrWhiteSpace(usage.Model) ? usage.Model : captain.Model,
                    runtime: captain.Runtime.ToString(),
                    tenantId: session.TenantId,
                    userId: session.UserId,
                    vesselId: session.VesselId,
                    captainId: captain.Id,
                    sourceId: session.Id,
                    uncachedInputTokens: usage.UncachedInputTokens,
                    outputTokens: usage.OutputTokens,
                    cacheReadInputTokens: usage.CacheReadTokens,
                    cacheWriteInputTokens: usage.CacheWriteTokens,
                    inputText: null,
                    outputText: null).ConfigureAwait(false);
            }
        }

        private static WebSocketDeliveryScope SessionScope(PlanningSession session)
        {
            // A session event reaches only the sessions that may read the session.
            return WebSocketDeliveryScope.ForOwner(session.TenantId, session.UserId);
        }

        private void BroadcastSessionChanged(PlanningSession session)
        {
            _WebSocketHub?.BroadcastEvent(
                "planning-session.changed",
                "Planning session updated",
                new { session },
                SessionScope(session));
        }

        private void BroadcastMessageCreated(PlanningSession session, PlanningSessionMessage message)
        {
            _WebSocketHub?.BroadcastEvent(
                "planning-session.message.created",
                "Planning session message created",
                new
                {
                    sessionId = message.PlanningSessionId,
                    message
                },
                SessionScope(session));
        }

        private void BroadcastMessageUpdated(PlanningSession session, PlanningSessionMessage message)
        {
            _WebSocketHub?.BroadcastEvent(
                "planning-session.message.updated",
                "Planning session message updated",
                new
                {
                    sessionId = message.PlanningSessionId,
                    message
                },
                SessionScope(session));
        }

        private void BroadcastToolActivity(PlanningSession session, PlanningSessionMessage message, ChatToolActivityEvent toolEvent)
        {
            _WebSocketHub?.BroadcastEvent(
                "planning-session.tool",
                "Planning session tool activity",
                new
                {
                    sessionId = message.PlanningSessionId,
                    messageId = message.Id,
                    phase = toolEvent.Phase,
                    id = toolEvent.Id,
                    name = toolEvent.Name,
                    arguments = toolEvent.Arguments,
                    ok = toolEvent.Ok
                },
                SessionScope(session));
        }

        private async Task<PlanningSession> RequireSessionAsync(string sessionId, CancellationToken token)
        {
            PlanningSession? session = await _Database.PlanningSessions.ReadAsync(sessionId, token).ConfigureAwait(false);
            if (session == null) throw new InvalidOperationException("Planning session not found: " + sessionId);
            return session;
        }

        private async Task<PlanningSessionMessage> RequireMessageAsync(string messageId, CancellationToken token)
        {
            PlanningSessionMessage? message = await _Database.PlanningSessionMessages.ReadAsync(messageId, token).ConfigureAwait(false);
            if (message == null) throw new InvalidOperationException("Planning session message not found: " + messageId);
            return message;
        }

        private async Task<Captain> RequireCaptainAsync(string captainId, CancellationToken token)
        {
            Captain? captain = await _Database.Captains.ReadAsync(captainId, token).ConfigureAwait(false);
            if (captain == null) throw new InvalidOperationException("Captain not found: " + captainId);
            return captain;
        }

        private async Task<Vessel> RequireVesselAsync(string vesselId, CancellationToken token)
        {
            Vessel? vessel = await _Database.Vessels.ReadAsync(vesselId, token).ConfigureAwait(false);
            if (vessel == null) throw new InvalidOperationException("Vessel not found: " + vesselId);
            return vessel;
        }

        private async Task<Dock> RequireDockAsync(string? dockId, CancellationToken token)
        {
            if (String.IsNullOrWhiteSpace(dockId))
                throw new InvalidOperationException("Planning session does not have a dock.");
            Dock? dock = await _Database.Docks.ReadAsync(dockId, token).ConfigureAwait(false);
            if (dock == null) throw new InvalidOperationException("Dock not found: " + dockId);
            return dock;
        }

        #endregion
    }
}
