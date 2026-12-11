namespace Armada.Core.Database.Interfaces
{
    using System.Collections.Generic;
    using System.Threading;
    using System.Threading.Tasks;
    using Armada.Core.Models;

    /// <summary>
    /// Database operations for typed stage submissions. Rows are append-only.
    /// </summary>
    public interface IStageSubmissionMethods
    {
        /// <summary>
        /// Store a submission.
        /// </summary>
        /// <param name="submission">Submission.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The stored submission.</returns>
        Task<StageSubmission> CreateAsync(StageSubmission submission, CancellationToken token = default);

        /// <summary>
        /// Read a submission by its identifier.
        /// </summary>
        /// <param name="id">Submission identifier.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The submission, or null.</returns>
        Task<StageSubmission?> ReadAsync(string id, CancellationToken token = default);

        /// <summary>
        /// The submissions of a mission, newest first.
        /// </summary>
        /// <param name="missionId">Mission identifier.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>Submissions, newest first.</returns>
        Task<List<StageSubmission>> EnumerateByMissionAsync(string missionId, CancellationToken token = default);

        /// <summary>
        /// The newest valid submission of a mission, or null when it has none.
        /// </summary>
        /// <param name="missionId">Mission identifier.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The newest valid submission, or null.</returns>
        Task<StageSubmission?> ReadLatestValidAsync(string missionId, CancellationToken token = default);

        /// <summary>
        /// Delete every submission of a mission (used when the mission is purged).
        /// </summary>
        /// <param name="missionId">Mission identifier.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>Rows deleted.</returns>
        Task<int> DeleteByMissionAsync(string missionId, CancellationToken token = default);
    }
}
