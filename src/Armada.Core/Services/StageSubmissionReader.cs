namespace Armada.Core.Services
{
    using System;
    using System.Collections.Generic;
    using System.Threading;
    using System.Threading.Tasks;
    using Armada.Core.Authorization;
    using Armada.Core.Database;
    using Armada.Core.Models;

    /// <summary>
    /// The one read rule for a mission's typed submissions, shared by the MCP read tool and the REST route: the
    /// mission must be readable in the caller's scope, and a mission credential reads only its own mission.
    /// </summary>
    public static class StageSubmissionReader
    {
        #region Public-Methods

        /// <summary>
        /// Read the submissions of one mission the caller may read.
        /// </summary>
        /// <param name="database">Database driver.</param>
        /// <param name="caller">Authenticated caller.</param>
        /// <param name="missionId">Mission id.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The report, or null when the mission is not readable by the caller.</returns>
        public static async Task<StageSubmissionReport?> ReadAsync(
            DatabaseDriver database,
            AuthContext caller,
            string? missionId,
            CancellationToken token = default)
        {
            if (database == null) throw new ArgumentNullException(nameof(database));
            if (caller == null) throw new ArgumentNullException(nameof(caller));

            if (!String.IsNullOrWhiteSpace(caller.MissionId)
                && !String.Equals(caller.MissionId, missionId, StringComparison.Ordinal))
                return null;

            Mission? mission = await CallerScopedRead.ReadMissionAsync(database, caller, missionId, token).ConfigureAwait(false);
            if (mission == null) return null;
            List<StageSubmission> rows = database.StageSubmissions == null
                ? new List<StageSubmission>()
                : await database.StageSubmissions.EnumerateByMissionAsync(mission.Id, token).ConfigureAwait(false);
            return new StageSubmissionReport
            {
                MissionId = mission.Id,
                Submissions = rows
            };
        }

        #endregion
    }
}
