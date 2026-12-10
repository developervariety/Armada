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
    /// Provider-neutral implementation of the durable mission launch intents.
    /// </summary>
    public sealed class MissionLaunchIntentMethods : IMissionLaunchIntentMethods
    {
        #region Private-Members

        private const string _Table = "mission_launch_intents";
        private const string _Columns = "id, mission_id, captain_id, working_directory, state, process_id, process_started_utc, outcome, created_utc, completed_utc";
        private readonly Func<DbConnection> _ConnectionFactory;
        private readonly DatabaseTypeEnum _Provider;

        #endregion

        #region Constructors-and-Factories

        /// <summary>
        /// Instantiate.
        /// </summary>
        /// <param name="connectionFactory">Creates an unopened provider connection.</param>
        /// <param name="provider">Database provider.</param>
        public MissionLaunchIntentMethods(Func<DbConnection> connectionFactory, DatabaseTypeEnum provider)
        {
            _ConnectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
            _Provider = provider;
        }

        #endregion

        #region Public-Methods

        /// <inheritdoc />
        public async Task<MissionLaunchIntent> CreateAsync(MissionLaunchIntent intent, CancellationToken token = default)
        {
            if (intent == null) throw new ArgumentNullException(nameof(intent));
            if (String.IsNullOrWhiteSpace(intent.MissionId)) throw new ArgumentException("A launch intent names its mission.", nameof(intent));
            using (DbConnection connection = _ConnectionFactory())
            {
                await connection.OpenAsync(token).ConfigureAwait(false);
                using (IDisposable? writeLease = await Sqlite.SqliteWriteGate.EnterAsync(connection, token).ConfigureAwait(false))
                {
                    using (DbCommand command = connection.CreateCommand())
                    {
                        command.CommandText = "INSERT INTO " + _Table + " (" + _Columns + ") VALUES "
                            + "(@id, @mission, @captain, @directory, @state, @pid, @started, @outcome, @created, @completed);";
                        ProductionFactSql.Add(command, "@id", intent.Id);
                        ProductionFactSql.Add(command, "@mission", intent.MissionId);
                        ProductionFactSql.Add(command, "@captain", intent.CaptainId);
                        ProductionFactSql.Add(command, "@directory", intent.WorkingDirectory);
                        ProductionFactSql.Add(command, "@state", intent.State.ToString());
                        ProductionFactSql.AddInt32(command, "@pid", intent.ProcessId);
                        ProductionFactSql.AddUtc(command, "@started", intent.ProcessStartedUtc, _Provider);
                        ProductionFactSql.Add(command, "@outcome", intent.Outcome);
                        ProductionFactSql.AddUtc(command, "@created", intent.CreatedUtc, _Provider);
                        ProductionFactSql.AddUtc(command, "@completed", intent.CompletedUtc, _Provider);
                        await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                    }
                }
            }

            return intent;
        }

        /// <inheritdoc />
        public async Task<MissionLaunchIntent?> ReadAsync(string id, CancellationToken token = default)
        {
            if (String.IsNullOrWhiteSpace(id)) throw new ArgumentNullException(nameof(id));
            using (DbConnection connection = _ConnectionFactory())
            {
                await connection.OpenAsync(token).ConfigureAwait(false);
                using (DbCommand command = connection.CreateCommand())
                {
                    command.CommandText = "SELECT " + _Columns + " FROM " + _Table + " WHERE id = @id;";
                    ProductionFactSql.Add(command, "@id", id);
                    using (DbDataReader reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false))
                    {
                        if (await reader.ReadAsync(token).ConfigureAwait(false)) return Read(reader);
                    }
                }
            }

            return null;
        }

        /// <inheritdoc />
        public async Task<bool> CloseAsync(string id, MissionLaunchIntentStateEnum state, int? processId, DateTime? processStartedUtc, string? outcome, CancellationToken token = default)
        {
            if (String.IsNullOrWhiteSpace(id)) throw new ArgumentNullException(nameof(id));
            if (state == MissionLaunchIntentStateEnum.Recorded) throw new ArgumentException("An intent is closed with a closed state.", nameof(state));
            using (DbConnection connection = _ConnectionFactory())
            {
                await connection.OpenAsync(token).ConfigureAwait(false);
                using (IDisposable? writeLease = await Sqlite.SqliteWriteGate.EnterAsync(connection, token).ConfigureAwait(false))
                {
                    using (DbCommand command = connection.CreateCommand())
                    {
                        command.CommandText = "UPDATE " + _Table + " SET state = @state, process_id = @pid, process_started_utc = @started, "
                            + "outcome = @outcome, completed_utc = @completed WHERE id = @id AND state = @open;";
                        ProductionFactSql.Add(command, "@state", state.ToString());
                        ProductionFactSql.AddInt32(command, "@pid", processId);
                        ProductionFactSql.AddUtc(command, "@started", processStartedUtc, _Provider);
                        ProductionFactSql.Add(command, "@outcome", outcome);
                        ProductionFactSql.AddUtc(command, "@completed", DateTime.UtcNow, _Provider);
                        ProductionFactSql.Add(command, "@id", id);
                        ProductionFactSql.Add(command, "@open", MissionLaunchIntentStateEnum.Recorded.ToString());
                        return await command.ExecuteNonQueryAsync(token).ConfigureAwait(false) > 0;
                    }
                }
            }
        }

        /// <inheritdoc />
        public async Task<List<MissionLaunchIntent>> EnumerateOpenAsync(DateTime createdBeforeUtc, CancellationToken token = default)
        {
            List<MissionLaunchIntent> intents = new List<MissionLaunchIntent>();
            using (DbConnection connection = _ConnectionFactory())
            {
                await connection.OpenAsync(token).ConfigureAwait(false);
                using (DbCommand command = connection.CreateCommand())
                {
                    command.CommandText = "SELECT " + _Columns + " FROM " + _Table
                        + " WHERE state = @open AND created_utc < @before ORDER BY created_utc;";
                    ProductionFactSql.Add(command, "@open", MissionLaunchIntentStateEnum.Recorded.ToString());
                    ProductionFactSql.AddUtc(command, "@before", createdBeforeUtc, _Provider);
                    using (DbDataReader reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false))
                    {
                        while (await reader.ReadAsync(token).ConfigureAwait(false)) intents.Add(Read(reader));
                    }
                }
            }

            return intents;
        }

        /// <inheritdoc />
        public async Task<int> DeleteClosedOlderThanAsync(DateTime cutoffUtc, CancellationToken token = default)
        {
            using (DbConnection connection = _ConnectionFactory())
            {
                await connection.OpenAsync(token).ConfigureAwait(false);
                using (IDisposable? writeLease = await Sqlite.SqliteWriteGate.EnterAsync(connection, token).ConfigureAwait(false))
                {
                    using (DbCommand command = connection.CreateCommand())
                    {
                        command.CommandText = "DELETE FROM " + _Table + " WHERE state <> @open AND completed_utc < @cutoff;";
                        ProductionFactSql.Add(command, "@open", MissionLaunchIntentStateEnum.Recorded.ToString());
                        ProductionFactSql.AddUtc(command, "@cutoff", cutoffUtc, _Provider);
                        return await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                    }
                }
            }
        }

        #endregion

        #region Private-Methods

        private static MissionLaunchIntent Read(DbDataReader reader)
        {
            MissionLaunchIntent intent = new MissionLaunchIntent();
            intent.Id = Convert.ToString(reader["id"])!;
            intent.MissionId = Convert.ToString(reader["mission_id"])!;
            intent.CaptainId = ProductionFactSql.ReadText(reader["captain_id"]);
            intent.WorkingDirectory = ProductionFactSql.ReadText(reader["working_directory"]);
            intent.State = Enum.TryParse(Convert.ToString(reader["state"]), out MissionLaunchIntentStateEnum state) ? state : MissionLaunchIntentStateEnum.Recorded;
            intent.ProcessId = ProductionFactSql.ReadNullableInt(reader["process_id"]);
            intent.ProcessStartedUtc = ProductionFactSql.ReadNullableUtc(reader["process_started_utc"]);
            intent.Outcome = ProductionFactSql.ReadText(reader["outcome"]);
            intent.CreatedUtc = ProductionFactSql.ReadUtc(reader["created_utc"]);
            intent.CompletedUtc = ProductionFactSql.ReadNullableUtc(reader["completed_utc"]);
            return intent;
        }

        #endregion
    }
}
