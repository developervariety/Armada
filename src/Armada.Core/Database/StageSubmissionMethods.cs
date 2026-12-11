namespace Armada.Core.Database
{
    using System;
    using System.Collections.Generic;
    using System.Threading;
    using System.Threading.Tasks;
    using Armada.Core.Database.Interfaces;
    using Armada.Core.Models;

    /// <summary>
    /// Stage submission persistence, one implementation for every provider. Rows are append-only.
    /// </summary>
    internal sealed class StageSubmissionMethods : IStageSubmissionMethods
    {
        #region Internal-Members

        /// <summary>
        /// The stage_submissions table.
        /// </summary>
        internal static readonly StoredTable<StageSubmission> Table = new StoredTable<StageSubmission>(
            "stage_submissions",
            new[]
            {
                "id", "tenant_id", "user_id", "mission_id", "attempt_id", "captain_id", "persona", "kind",
                "payload_json", "valid", "errors_json", "created_utc"
            },
            Array.Empty<string>(),
            StageSubmissionColumns.Read,
            StageSubmissionColumns.Write);

        /// <summary>
        /// Newest first; the identifier is K-sortable, so it breaks a tie inside one timestamp.
        /// </summary>
        internal const string Order = "created_utc DESC, id DESC";

        #endregion

        #region Private-Members

        private readonly StoredMethods<StageSubmission> _Rows;

        #endregion

        #region Constructors-and-Factories

        /// <summary>
        /// Instantiate.
        /// </summary>
        /// <param name="dialect">Provider the statements run on.</param>
        internal StageSubmissionMethods(StoredDialect dialect)
        {
            _Rows = new StoredMethods<StageSubmission>(dialect, Table);
        }

        #endregion

        #region Public-Methods

        /// <inheritdoc />
        public async Task<StageSubmission> CreateAsync(StageSubmission submission, CancellationToken token = default)
        {
            if (submission == null) throw new ArgumentNullException(nameof(submission));
            if (String.IsNullOrWhiteSpace(submission.MissionId)) throw new ArgumentException("A stage submission needs a mission id.", nameof(submission));
            await _Rows.InsertAsync(submission, token).ConfigureAwait(false);
            return submission;
        }

        /// <inheritdoc />
        public Task<StageSubmission?> ReadAsync(string id, CancellationToken token = default)
        {
            if (String.IsNullOrWhiteSpace(id)) throw new ArgumentNullException(nameof(id));
            return _Rows.FirstAsync(Table.Filter().Key("id", id), token);
        }

        /// <inheritdoc />
        public Task<List<StageSubmission>> EnumerateByMissionAsync(string missionId, CancellationToken token = default)
        {
            if (String.IsNullOrWhiteSpace(missionId)) throw new ArgumentNullException(nameof(missionId));
            return _Rows.ListAsync(Table.Filter().Key("mission_id", missionId), Order, token);
        }

        /// <inheritdoc />
        public async Task<StageSubmission?> ReadLatestValidAsync(string missionId, CancellationToken token = default)
        {
            if (String.IsNullOrWhiteSpace(missionId)) throw new ArgumentNullException(nameof(missionId));
            List<StageSubmission> rows = await _Rows.ListAsync(Table.Filter().Key("mission_id", missionId).Bool("valid", "@valid", true), Order, token).ConfigureAwait(false);
            return rows.Count > 0 ? rows[0] : null;
        }

        /// <inheritdoc />
        public Task<int> DeleteByMissionAsync(string missionId, CancellationToken token = default)
        {
            if (String.IsNullOrWhiteSpace(missionId)) throw new ArgumentNullException(nameof(missionId));
            return _Rows.DeleteAsync(Table.Filter().Key("mission_id", missionId), token);
        }

        #endregion
    }
}
