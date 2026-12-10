namespace Armada.Core.Services
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Threading;
    using System.Threading.Tasks;
    using SyslogLogging;
    using Armada.Core.Database;
    using Armada.Core.Models;

    /// <summary>
    /// Records the <c>voyage.dispatched</c> event once a voyage exists: a dispatch with all of its
    /// missions, an autonomous rescue with its revise, retest and rejudge missions, or a voyage created
    /// without missions (the count is then zero and missions are added later). Every path that creates a
    /// voyage calls it after its last write, so a create that fails and is rolled back never announces a
    /// voyage. The message counts every mission the voyage holds, pipeline stages included, names the
    /// stages in order and states how many stages the dispatch skipped, so a dispatch that skipped stages
    /// never reads as fewer missions than it materialised.
    /// </summary>
    public static class VoyageDispatchedEvent
    {
        #region Public-Members

        /// <summary>
        /// Event type recorded for a dispatched voyage.
        /// </summary>
        public const string EventType = "voyage.dispatched";

        #endregion

        #region Public-Methods

        /// <summary>
        /// Record the event. A failure is logged and never fails the dispatch, because the voyage
        /// and its missions already exist.
        /// </summary>
        /// <param name="database">Database driver.</param>
        /// <param name="logging">Logging module; null when the caller logs nothing.</param>
        /// <param name="voyage">The dispatched voyage.</param>
        /// <param name="vesselId">Vessel the voyage targets.</param>
        /// <param name="missionCount">Number of missions the caller asked for; used when the voyage's missions cannot be read.</param>
        /// <returns>Task.</returns>
        public static Task EmitAsync(DatabaseDriver database, LoggingModule? logging, Voyage voyage, string? vesselId, int missionCount)
        {
            return EmitAsync(database, logging, voyage, vesselId, missionCount, 0);
        }

        /// <summary>
        /// Record the event, naming how many pipeline stages the dispatch skipped. A failure is logged and
        /// never fails the dispatch, because the voyage and its missions already exist.
        /// </summary>
        /// <param name="database">Database driver.</param>
        /// <param name="logging">Logging module; null when the caller logs nothing.</param>
        /// <param name="voyage">The dispatched voyage.</param>
        /// <param name="vesselId">Vessel the voyage targets.</param>
        /// <param name="missionCount">Number of missions the caller asked for; used when the voyage's missions cannot be read.</param>
        /// <param name="skippedStageCount">Number of pipeline stages the dispatch skipped.</param>
        /// <returns>Task.</returns>
        public static async Task EmitAsync(DatabaseDriver database, LoggingModule? logging, Voyage voyage, string? vesselId, int missionCount, int skippedStageCount)
        {
            if (database == null) throw new ArgumentNullException(nameof(database));
            if (voyage == null) throw new ArgumentNullException(nameof(voyage));

            try
            {
                List<Mission> missions = new List<Mission>();
                if (missionCount > 0)
                {
                    try
                    {
                        missions = await database.Missions.EnumerateByVoyageAsync(voyage.Id, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        logging?.Warn("[VoyageDispatchedEvent] could not read the missions of voyage " + voyage.Id + "; the message counts the requested missions: " + ex.Message);
                    }
                }

                ArmadaEvent evt = new ArmadaEvent(EventType, BuildMessage(voyage.Title, missions, missionCount, skippedStageCount));
                evt.TenantId = voyage.TenantId;
                evt.UserId = voyage.UserId;
                evt.EntityType = "voyage";
                evt.EntityId = voyage.Id;
                evt.VoyageId = voyage.Id;
                evt.VesselId = vesselId;
                // The dispatch already committed, so the record is written even if the caller's request ends.
                await database.Events.CreateAsync(evt, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logging?.Warn("[VoyageDispatchedEvent] could not record " + EventType + " for voyage " + voyage.Id + ": " + ex.Message);
            }
        }

        /// <summary>
        /// The event message: the voyage title, the number of missions the voyage holds, its pipeline stages in
        /// order (parallel stages joined by <c>+</c>), and the number of skipped stages, for example
        /// <c>Voyage dispatched: Fix (2 missions: Worker &gt; Judge; 4 stages skipped)</c>.
        /// </summary>
        /// <param name="title">Voyage title.</param>
        /// <param name="missions">The voyage's missions; empty when none exist or they could not be read.</param>
        /// <param name="missionCount">Missions the caller asked for; counted when <paramref name="missions"/> is empty.</param>
        /// <param name="skippedStageCount">Number of pipeline stages the dispatch skipped.</param>
        /// <returns>The message.</returns>
        public static string BuildMessage(string? title, IReadOnlyList<Mission>? missions, int missionCount, int skippedStageCount)
        {
            int count = missions != null && missions.Count > 0 ? missions.Count : Math.Max(0, missionCount);
            string detail = count + " mission" + (count == 1 ? "" : "s");

            List<string> stages = new List<string>();
            if (missions != null)
            {
                foreach (IGrouping<int, Mission> order in missions
                    .Where(mission => mission.StageOrder.HasValue)
                    .GroupBy(mission => mission.StageOrder!.Value)
                    .OrderBy(group => group.Key))
                {
                    List<string> personas = order
                        .Select(mission => String.IsNullOrWhiteSpace(mission.Persona) ? "Worker" : mission.Persona!.Trim())
                        .Distinct(StringComparer.Ordinal)
                        .ToList();
                    stages.Add(String.Join("+", personas));
                }
            }

            if (stages.Count > 0) detail += ": " + String.Join(" > ", stages);
            if (skippedStageCount > 0)
                detail += "; " + skippedStageCount + " stage" + (skippedStageCount == 1 ? "" : "s") + " skipped";

            return "Voyage dispatched: " + title + " (" + detail + ")";
        }

        #endregion
    }
}
