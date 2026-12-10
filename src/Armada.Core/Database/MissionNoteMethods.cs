namespace Armada.Core.Database
{
    using System;
    using System.Collections.Generic;
    using System.Data.Common;
    using System.Threading;
    using System.Threading.Tasks;
    using Armada.Core.Database.Interfaces;
    using Armada.Core.Enums;
    using Armada.Core.Models;

    /// <summary>
    /// Provider-neutral implementation of the typed mission notes.
    /// </summary>
    public sealed class MissionNoteMethods : IMissionNoteMethods
    {
        #region Private-Members

        private const string _Table = "mission_notes";
        private const string _Columns = "id, mission_id, kind, note_key, content, created_utc, last_update_utc";
        private readonly Func<DbConnection> _ConnectionFactory;
        private readonly DatabaseTypeEnum _Provider;

        #endregion

        #region Constructors-and-Factories

        /// <summary>
        /// Instantiate.
        /// </summary>
        /// <param name="connectionFactory">Creates an unopened provider connection.</param>
        /// <param name="provider">Database provider.</param>
        public MissionNoteMethods(Func<DbConnection> connectionFactory, DatabaseTypeEnum provider)
        {
            _ConnectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
            _Provider = provider;
        }

        #endregion

        #region Public-Methods

        /// <inheritdoc />
        public async Task<MissionNote> UpsertAsync(MissionNote note, CancellationToken token = default)
        {
            Validate(note);
            using (DbConnection connection = _ConnectionFactory())
            {
                await connection.OpenAsync(token).ConfigureAwait(false);
                using (IDisposable? writeLease = await Sqlite.SqliteWriteGate.EnterAsync(connection, token).ConfigureAwait(false))
                {
                    using (DbTransaction transaction = await connection.BeginTransactionAsync(token).ConfigureAwait(false))
                    {
                        MissionNote? existing = await ReadByKeyAsync(connection, transaction, note, token).ConfigureAwait(false);
                        if (existing != null)
                        {
                            note.Id = existing.Id;
                            note.CreatedUtc = existing.CreatedUtc;
                            using (DbCommand delete = connection.CreateCommand())
                            {
                                delete.Transaction = transaction;
                                delete.CommandText = "DELETE FROM " + _Table + " WHERE id = @id;";
                                ProductionFactSql.Add(delete, "@id", existing.Id);
                                await delete.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                            }
                        }

                        note.LastUpdateUtc = DateTime.UtcNow;
                        await InsertAsync(connection, transaction, note, token).ConfigureAwait(false);
                        await transaction.CommitAsync(token).ConfigureAwait(false);
                    }
                }
            }

            return note;
        }

        /// <inheritdoc />
        public async Task<bool> AddIfAbsentAsync(MissionNote note, CancellationToken token = default)
        {
            Validate(note);
            using (DbConnection connection = _ConnectionFactory())
            {
                await connection.OpenAsync(token).ConfigureAwait(false);
                using (IDisposable? writeLease = await Sqlite.SqliteWriteGate.EnterAsync(connection, token).ConfigureAwait(false))
                {
                    using (DbTransaction transaction = await connection.BeginTransactionAsync(token).ConfigureAwait(false))
                    {
                        MissionNote? existing = await ReadByKeyAsync(connection, transaction, note, token).ConfigureAwait(false);
                        if (existing != null) return false;
                        await InsertAsync(connection, transaction, note, token).ConfigureAwait(false);
                        await transaction.CommitAsync(token).ConfigureAwait(false);
                        return true;
                    }
                }
            }
        }

        /// <inheritdoc />
        public async Task<List<MissionNote>> EnumerateByMissionAsync(string missionId, CancellationToken token = default)
        {
            if (String.IsNullOrWhiteSpace(missionId)) throw new ArgumentNullException(nameof(missionId));
            List<MissionNote> notes = new List<MissionNote>();
            using (DbConnection connection = _ConnectionFactory())
            {
                await connection.OpenAsync(token).ConfigureAwait(false);
                using (DbCommand command = connection.CreateCommand())
                {
                    command.CommandText = "SELECT " + _Columns + " FROM " + _Table + " WHERE mission_id = @mission_id ORDER BY created_utc ASC, id ASC;";
                    ProductionFactSql.Add(command, "@mission_id", missionId);
                    using (DbDataReader reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false))
                    {
                        while (await reader.ReadAsync(token).ConfigureAwait(false))
                        {
                            notes.Add(Read(reader));
                        }
                    }
                }
            }

            return notes;
        }

        /// <inheritdoc />
        public async Task<int> DeleteByMissionAsync(string missionId, CancellationToken token = default)
        {
            if (String.IsNullOrWhiteSpace(missionId)) throw new ArgumentNullException(nameof(missionId));
            using (DbConnection connection = _ConnectionFactory())
            {
                await connection.OpenAsync(token).ConfigureAwait(false);
                using (IDisposable? writeLease = await Sqlite.SqliteWriteGate.EnterAsync(connection, token).ConfigureAwait(false))
                {
                    using (DbCommand command = connection.CreateCommand())
                    {
                        command.CommandText = "DELETE FROM " + _Table + " WHERE mission_id = @mission_id;";
                        ProductionFactSql.Add(command, "@mission_id", missionId);
                        return await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                    }
                }
            }
        }

        #endregion

        #region Private-Methods

        private static void Validate(MissionNote note)
        {
            if (note == null) throw new ArgumentNullException(nameof(note));
            if (String.IsNullOrWhiteSpace(note.MissionId)) throw new ArgumentException("A mission note needs a mission id.", nameof(note));
            if (String.IsNullOrWhiteSpace(note.NoteKey)) throw new ArgumentException("A mission note needs a key.", nameof(note));
        }

        private async Task<MissionNote?> ReadByKeyAsync(DbConnection connection, DbTransaction transaction, MissionNote note, CancellationToken token)
        {
            using (DbCommand command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = "SELECT " + _Columns + " FROM " + _Table + " WHERE mission_id = @mission_id AND kind = @kind AND note_key = @note_key;";
                ProductionFactSql.Add(command, "@mission_id", note.MissionId);
                ProductionFactSql.Add(command, "@kind", note.Kind.ToString());
                ProductionFactSql.Add(command, "@note_key", note.NoteKey);
                using (DbDataReader reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false))
                {
                    if (!await reader.ReadAsync(token).ConfigureAwait(false)) return null;
                    return Read(reader);
                }
            }
        }

        private async Task InsertAsync(DbConnection connection, DbTransaction transaction, MissionNote note, CancellationToken token)
        {
            using (DbCommand insert = connection.CreateCommand())
            {
                insert.Transaction = transaction;
                insert.CommandText = "INSERT INTO " + _Table + " (" + _Columns + ") VALUES (@id, @mission_id, @kind, @note_key, @content, @created_utc, @last_update_utc);";
                ProductionFactSql.Add(insert, "@id", note.Id);
                ProductionFactSql.Add(insert, "@mission_id", note.MissionId);
                ProductionFactSql.Add(insert, "@kind", note.Kind.ToString());
                ProductionFactSql.Add(insert, "@note_key", note.NoteKey);
                ProductionFactSql.Add(insert, "@content", note.Content ?? String.Empty);
                ProductionFactSql.AddUtc(insert, "@created_utc", note.CreatedUtc, _Provider);
                ProductionFactSql.AddUtc(insert, "@last_update_utc", note.LastUpdateUtc, _Provider);
                await insert.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }
        }

        private static MissionNote Read(DbDataReader reader)
        {
            MissionNote note = new MissionNote();
            note.Id = Convert.ToString(reader["id"])!;
            note.MissionId = Convert.ToString(reader["mission_id"])!;
            note.Kind = Enum.TryParse(Convert.ToString(reader["kind"]), true, out MissionNoteKindEnum kind) ? kind : MissionNoteKindEnum.OrchestratorNote;
            note.NoteKey = Convert.ToString(reader["note_key"])!;
            note.Content = ProductionFactSql.ReadText(reader["content"]) ?? String.Empty;
            note.CreatedUtc = ProductionFactSql.ReadUtc(reader["created_utc"]);
            note.LastUpdateUtc = ProductionFactSql.ReadUtc(reader["last_update_utc"]);
            return note;
        }

        #endregion
    }
}
