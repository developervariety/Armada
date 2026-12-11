namespace Armada.Core.Services
{
    using System;
    using System.Text.Json;
    using System.Threading;
    using System.Threading.Tasks;
    using Armada.Core.Database;
    using Armada.Core.Enums;
    using Armada.Core.Models;

    /// <summary>
    /// Stage speed routing: the persona's completed stage durations are read once per assignment and passed to the
    /// captain selectors as their last ordering key. Speed is advisory. A read that fails, a strategy of Off, or a fleet
    /// with no figures routes exactly as it would without speed.
    /// </summary>
    public partial class MissionService
    {
        #region Private-Members

        private StageSpeedStatistics? _StageSpeedStatistics;
        private bool _StageSpeedUnavailable = false;
        private DateTime _StageSpeedRetryAfterUtc = DateTime.MinValue;

        #endregion

        #region Internal-Members

        /// <summary>
        /// Stage speed reader. Tests set it; by default it is created from the database settings.
        /// </summary>
        internal StageSpeedStatistics? StageSpeedStatisticsOverride { get; set; } = null;

        #endregion

        #region Private-Methods

        private async Task<StageSpeedSnapshot?> ReadStageSpeedSnapshotAsync(Mission mission, CancellationToken token)
        {
            if (_Settings.StageSpeed.Strategy == StageSpeedStrategyEnum.Off) return null;
            if (String.IsNullOrWhiteSpace(mission.Persona)) return null;
            StageSpeedStatistics? statistics = StageSpeedStatisticsOverride;
            if (statistics == null)
            {
                if (_StageSpeedUnavailable) return null;
                try
                {
                    if (_StageSpeedStatistics == null) _StageSpeedStatistics = StageSpeedStatistics.Create(_Settings.Database);
                    statistics = _StageSpeedStatistics;
                }
                catch (Exception ex)
                {
                    _StageSpeedUnavailable = true;
                    _Logging.Warn(_Header + "stage speed statistics unavailable; routing continues without stage speed: " + ex.Message);
                    return null;
                }
            }

            if (DateTime.UtcNow < _StageSpeedRetryAfterUtc) return null;
            try
            {
                StageSpeedReport report = await statistics.ReadAsync(_Settings.StageSpeed, token).ConfigureAwait(false);
                StageSpeedSnapshot snapshot = StageSpeedStatistics.SnapshotFor(report, mission.Persona);
                return snapshot.IsActive ? snapshot : null;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // A failed read is not retried for a short time, so a broken store does not slow every assignment.
                _StageSpeedRetryAfterUtc = DateTime.UtcNow.Add(StageSpeedStatistics.CacheDuration);
                _Logging.Warn(_Header + "could not read stage speed for mission " + mission.Id + "; routing continues without stage speed: " + ex.Message);
                return null;
            }
        }

        private async Task EmitRoutingSpeedAsync(Mission mission, Captain? selected, StageSpeedExplanation? explanation, CancellationToken token)
        {
            if (selected == null || explanation == null) return;
            if (!String.Equals(selected.Id, explanation.ChosenCaptainId, StringComparison.Ordinal)) return;
            try
            {
                ArmadaEvent evt = new ArmadaEvent(LegacyCaptainSelector.RoutingSpeedEventType, explanation.Note);
                EventOwnerScope.ApplyFromMission(evt, mission);
                evt.EntityType = "mission";
                evt.EntityId = mission.Id;
                evt.CaptainId = selected.Id;
                evt.MissionId = mission.Id;
                evt.VesselId = mission.VesselId;
                evt.VoyageId = mission.VoyageId;
                evt.Payload = JsonSerializer.Serialize(new
                {
                    ChosenCaptainId = explanation.ChosenCaptainId,
                    SlowerCaptainIds = explanation.SlowerCaptainIds,
                    Reason = LegacyCaptainSelector.ReasonSlowerStageDuration,
                    Strategy = _Settings.StageSpeed.Strategy.ToString(),
                    Persona = mission.Persona
                });
                await _Database.Events.CreateAsync(evt, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not record " + LegacyCaptainSelector.RoutingSpeedEventType + " for mission " + mission.Id + ": " + ex.Message);
            }
        }

        #endregion
    }
}
