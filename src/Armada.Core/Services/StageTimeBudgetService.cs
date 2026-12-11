namespace Armada.Core.Services
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Text.Json;
    using System.Threading;
    using System.Threading.Tasks;
    using SyslogLogging;
    using Armada.Core.Database;
    using Armada.Core.Models;
    using Armada.Core.Settings;

    /// <summary>
    /// Reads the records a running mission's stage time limits come from and resolves them: the dispatch-time
    /// pipeline stage, the persona, the running captain, the captain's model endpoint and the server defaults, plus
    /// a budget given by a restart. It also counts the reroutes for time the mission has already taken, so the count
    /// survives an admiral restart.
    /// </summary>
    public sealed class StageTimeBudgetService
    {
        #region Private-Members

        private const int _EventSearchLimit = 200;
        private readonly string _Header = "[StageTimeBudgetService] ";
        private readonly DatabaseDriver _Database;
        private readonly ArmadaSettings _Settings;
        private readonly LoggingModule? _Logging;

        #endregion

        #region Constructors-and-Factories

        /// <summary>
        /// Instantiate.
        /// </summary>
        /// <param name="database">Database driver.</param>
        /// <param name="settings">Server settings.</param>
        /// <param name="logging">Logging module, or null.</param>
        /// <exception cref="ArgumentNullException">Thrown when database or settings is null.</exception>
        public StageTimeBudgetService(DatabaseDriver database, ArmadaSettings settings, LoggingModule? logging)
        {
            _Database = database ?? throw new ArgumentNullException(nameof(database));
            _Settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _Logging = logging;
        }

        #endregion

        #region Public-Methods

        /// <summary>
        /// Resolve a running mission's stage time limits.
        /// </summary>
        /// <param name="mission">The mission.</param>
        /// <param name="captain">The captain running it, or null.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The context.</returns>
        public async Task<StageTimeContext> ResolveAsync(Mission mission, Captain? captain, CancellationToken token = default)
        {
            if (mission == null) throw new ArgumentNullException(nameof(mission));
            PipelineStage? stage = await ReadStageAsync(mission, token).ConfigureAwait(false);
            Persona? persona = await ReadPersonaAsync(mission, token).ConfigureAwait(false);
            ModelEndpoint? endpoint = null;
            if (captain != null && !String.IsNullOrWhiteSpace(captain.ModelEndpointId))
                endpoint = await _Database.ModelEndpoints.ReadAsync(captain.ModelEndpointId!, token).ConfigureAwait(false);

            List<ArmadaEvent> events = await _Database.Events.EnumerateByMissionAsync(mission.Id, _EventSearchLimit, token).ConfigureAwait(false);
            int? restartBudget = LatestRestartBudget(events);
            int reroutes = CountReroutesSinceLatestRestart(events);

            return new StageTimeContext
            {
                Resolution = StageTimeResolver.Resolve(stage, persona, captain, endpoint, _Settings.StageTime, restartBudget),
                ReroutesSoFar = reroutes,
                EndpointId = endpoint?.Id
            };
        }

        /// <summary>
        /// Count the stage-time reroutes recorded for a mission after its latest manual restart, so a manual restart
        /// resets the reroute allowance for the new attempt.
        /// </summary>
        /// <param name="events">The mission's events.</param>
        /// <returns>Reroute count since the latest restart.</returns>
        public static int CountReroutesSinceLatestRestart(List<ArmadaEvent> events)
        {
            if (events == null || events.Count == 0) return 0;
            ArmadaEvent? latestRestart = events
                .Where(item => String.Equals(item.EventType, "mission.restarted", StringComparison.Ordinal))
                .OrderByDescending(item => item.CreatedUtc)
                .FirstOrDefault();
            if (latestRestart == null)
                return events.Count(item => String.Equals(item.EventType, StageTimeBudget.ReroutedEventType, StringComparison.Ordinal));

            return events.Count(item =>
                String.Equals(item.EventType, StageTimeBudget.ReroutedEventType, StringComparison.Ordinal)
                && item.CreatedUtc > latestRestart.CreatedUtc);
        }

        /// <summary>
        /// Read the budget the latest restart gave a mission from its <c>mission.stage_budget_override</c> events.
        /// </summary>
        /// <param name="events">The mission's events.</param>
        /// <returns>Minutes, or null when no restart gave one.</returns>
        public static int? LatestRestartBudget(List<ArmadaEvent> events)
        {
            if (events == null) return null;
            ArmadaEvent? latest = events
                .Where(item => String.Equals(item.EventType, StageTimeBudget.BudgetOverrideEventType, StringComparison.Ordinal))
                .OrderByDescending(item => item.CreatedUtc)
                .FirstOrDefault();
            if (latest == null || String.IsNullOrWhiteSpace(latest.Payload)) return null;
            try
            {
                StageBudgetOverridePayload? payload = JsonSerializer.Deserialize<StageBudgetOverridePayload>(latest.Payload);
                return StageTimeLimits.ClampStageBudgetMinutes(payload?.StageBudgetMinutes);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        /// <summary>
        /// Build the payload of a <c>mission.stage_budget_override</c> event.
        /// </summary>
        /// <param name="minutes">Budget in minutes; null clears an earlier override.</param>
        /// <returns>JSON text.</returns>
        public static string BuildRestartBudgetPayload(int? minutes)
        {
            return JsonSerializer.Serialize(new StageBudgetOverridePayload { StageBudgetMinutes = StageTimeLimits.ClampStageBudgetMinutes(minutes) });
        }

        #endregion

        #region Private-Methods

        private async Task<PipelineStage?> ReadStageAsync(Mission mission, CancellationToken token)
        {
            if (String.IsNullOrWhiteSpace(mission.VoyageId)) return null;
            try
            {
                Pipeline? recorded = await VoyagePipelineRecord.ReadAsync(_Database, mission.VoyageId, _Logging, token).ConfigureAwait(false);
                if (recorded?.Stages == null || recorded.Stages.Count == 0) return null;
                if (mission.StageOrder.HasValue)
                {
                    PipelineStage? byOrder = recorded.Stages.FirstOrDefault(item => item.Order == mission.StageOrder.Value);
                    if (byOrder != null && String.Equals(byOrder.PersonaName, mission.Persona, StringComparison.OrdinalIgnoreCase)) return byOrder;
                }

                return recorded.Stages.FirstOrDefault(item => String.Equals(item.PersonaName, mission.Persona, StringComparison.OrdinalIgnoreCase));
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                _Logging?.Warn(_Header + "could not read the recorded pipeline of voyage " + mission.VoyageId + ": " + ex.Message);
                return null;
            }
        }

        private async Task<Persona?> ReadPersonaAsync(Mission mission, CancellationToken token)
        {
            if (String.IsNullOrWhiteSpace(mission.Persona)) return null;
            Persona? persona = null;
            if (!String.IsNullOrWhiteSpace(mission.TenantId))
                persona = await _Database.Personas.ReadByNameAsync(mission.TenantId!, mission.Persona!, token).ConfigureAwait(false);
            if (persona == null)
                persona = await _Database.Personas.ReadByNameAsync(mission.Persona!, token).ConfigureAwait(false);
            return persona;
        }

        #endregion

        #region Private-Classes

        private sealed class StageBudgetOverridePayload
        {
            public int? StageBudgetMinutes { get; set; } = null;
        }

        #endregion
    }
}
