namespace Armada.Core.Services
{
    using System;
    using System.Threading;
    using System.Threading.Tasks;
    using SyslogLogging;
    using Armada.Core.Database.Interfaces;
    using Armada.Core.Enums;
    using Armada.Core.Models;

    /// <summary>
    /// Checked save for a mission whose status a service changed. The save succeeds only while the stored
    /// status still equals the status the mission had when it was read, so a writer holding an older copy
    /// cannot overwrite a status another writer set in the meantime, such as a cancellation. On a refusal the
    /// mission takes the stored status and nothing is written.
    /// </summary>
    public static class MissionStatusWrites
    {
        #region Public-Members

        /// <summary>
        /// Code logged when a save is refused because the stored status changed.
        /// </summary>
        public const string StatusChangedCode = "mission_status_changed";

        #endregion

        #region Public-Methods

        /// <summary>
        /// Save a mission only while its stored status is unchanged since it was read.
        /// </summary>
        /// <param name="missions">Mission store.</param>
        /// <param name="mission">Mission read from the store, then changed.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>True when the row was written with the intended status; false when it was refused.</returns>
        public static async Task<bool> TryWriteAsync(IMissionMethods missions, Mission mission, CancellationToken token = default)
        {
            if (missions == null) throw new ArgumentNullException(nameof(missions));
            if (mission == null) throw new ArgumentNullException(nameof(mission));

            MissionStatusEnum intended = mission.Status;
            MissionStatusEnum? expected = mission.StoredStatus;
            if (expected.HasValue)
            {
                if (await missions.TryUpdateIfStatusAsync(mission, expected.Value, token).ConfigureAwait(false)) return true;
                Mission? stored = await missions.ReadAsync(mission.Id, token).ConfigureAwait(false);
                if (stored == null) return false;
                if (stored.Status != expected.Value)
                {
                    mission.Status = stored.Status;
                    mission.StoredStatus = stored.Status;
                    return false;
                }

                // The status still matches, so another binding refused the save; the plain save names it.
            }

            await missions.UpdateAsync(mission, token).ConfigureAwait(false);
            return mission.Status == intended;
        }

        /// <summary>
        /// Save a mission only while its stored status is unchanged since it was read, and log a refusal.
        /// </summary>
        /// <param name="missions">Mission store.</param>
        /// <param name="mission">Mission read from the store, then changed.</param>
        /// <param name="logging">Logger for a refusal; null writes no log line.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The mission; after a refusal it carries the stored status.</returns>
        public static async Task<Mission> WriteAsync(IMissionMethods missions, Mission mission, LoggingModule? logging, CancellationToken token = default)
        {
            if (mission == null) throw new ArgumentNullException(nameof(mission));
            MissionStatusEnum intended = mission.Status;
            MissionStatusEnum? expected = mission.StoredStatus;
            if (!await TryWriteAsync(missions, mission, token).ConfigureAwait(false))
            {
                logging?.Warn("[MissionStatusWrites] " + StatusChangedCode + ": mission " + mission.Id + " save as " + intended
                    + " was refused because its stored status moved from " + (expected.HasValue ? expected.Value.ToString() : "unknown")
                    + " to " + mission.Status + " after it was read");
            }

            return mission;
        }

        #endregion
    }
}
