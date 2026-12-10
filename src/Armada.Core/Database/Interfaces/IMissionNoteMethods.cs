namespace Armada.Core.Database.Interfaces
{
    using System.Collections.Generic;
    using System.Threading;
    using System.Threading.Tasks;
    using Armada.Core.Models;

    /// <summary>
    /// Typed mission notes: one row per mission, kind and key.
    /// </summary>
    public interface IMissionNoteMethods
    {
        /// <summary>
        /// Store a note, replacing the text of a stored note with the same mission, kind and key. A replaced note
        /// keeps its id and creation time.
        /// </summary>
        /// <param name="note">Note to store.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The stored note.</returns>
        Task<MissionNote> UpsertAsync(MissionNote note, CancellationToken token = default);

        /// <summary>
        /// Store a note only when no note with the same mission, kind and key is stored.
        /// </summary>
        /// <param name="note">Note to store.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>True when the note was stored; false when one with the same key already existed.</returns>
        Task<bool> AddIfAbsentAsync(MissionNote note, CancellationToken token = default);

        /// <summary>
        /// Read every note of a mission, oldest first.
        /// </summary>
        /// <param name="missionId">Mission id.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The mission's notes.</returns>
        Task<List<MissionNote>> EnumerateByMissionAsync(string missionId, CancellationToken token = default);

        /// <summary>
        /// Remove every note of a mission.
        /// </summary>
        /// <param name="missionId">Mission id.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The number of notes removed.</returns>
        Task<int> DeleteByMissionAsync(string missionId, CancellationToken token = default);
    }
}
