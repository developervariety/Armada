namespace Armada.Core.Database
{
    using System;
    using System.Collections.Generic;
    using System.Data.Common;
    using System.Threading;
    using System.Threading.Tasks;
    using Armada.Core.Database.Interfaces;
    using Armada.Core.Enums;

    /// <summary>
    /// Provider-neutral implementation of the persisted escalation rule cooldowns.
    /// </summary>
    public sealed class EscalationCooldownMethods : IEscalationCooldownMethods
    {
        #region Private-Members

        private const string _Table = "escalation_rule_cooldowns";
        private readonly Func<DbConnection> _ConnectionFactory;
        private readonly DatabaseTypeEnum _Provider;

        #endregion

        #region Constructors-and-Factories

        /// <summary>
        /// Instantiate.
        /// </summary>
        /// <param name="connectionFactory">Creates an unopened provider connection.</param>
        /// <param name="provider">Database provider.</param>
        public EscalationCooldownMethods(Func<DbConnection> connectionFactory, DatabaseTypeEnum provider)
        {
            _ConnectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
            _Provider = provider;
        }

        #endregion

        #region Public-Methods

        /// <inheritdoc />
        public async Task<Dictionary<string, DateTime>> ReadAllAsync(CancellationToken token = default)
        {
            Dictionary<string, DateTime> cooldowns = new Dictionary<string, DateTime>(StringComparer.Ordinal);
            using (DbConnection connection = _ConnectionFactory())
            {
                await connection.OpenAsync(token).ConfigureAwait(false);
                using (DbCommand command = connection.CreateCommand())
                {
                    command.CommandText = "SELECT cooldown_key, last_fired_utc FROM " + _Table + ";";
                    using (DbDataReader reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false))
                    {
                        while (await reader.ReadAsync(token).ConfigureAwait(false))
                        {
                            string key = Convert.ToString(reader["cooldown_key"])!;
                            cooldowns[key] = ProductionFactSql.ReadUtc(reader["last_fired_utc"]);
                        }
                    }
                }
            }

            return cooldowns;
        }

        /// <inheritdoc />
        public async Task SaveAsync(string cooldownKey, DateTime lastFiredUtc, CancellationToken token = default)
        {
            if (String.IsNullOrWhiteSpace(cooldownKey)) throw new ArgumentNullException(nameof(cooldownKey));
            using (DbConnection connection = _ConnectionFactory())
            {
                await connection.OpenAsync(token).ConfigureAwait(false);
                using (IDisposable? writeLease = await Sqlite.SqliteWriteGate.EnterAsync(connection, token).ConfigureAwait(false))
                {
                    using (DbTransaction transaction = await connection.BeginTransactionAsync(token).ConfigureAwait(false))
                    {
                        using (DbCommand delete = connection.CreateCommand())
                        {
                            delete.Transaction = transaction;
                            delete.CommandText = "DELETE FROM " + _Table + " WHERE cooldown_key = @key;";
                            ProductionFactSql.Add(delete, "@key", cooldownKey);
                            await delete.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                        }

                        using (DbCommand insert = connection.CreateCommand())
                        {
                            insert.Transaction = transaction;
                            insert.CommandText = "INSERT INTO " + _Table + " (cooldown_key, last_fired_utc) VALUES (@key, @fired);";
                            ProductionFactSql.Add(insert, "@key", cooldownKey);
                            ProductionFactSql.AddUtc(insert, "@fired", lastFiredUtc, _Provider);
                            await insert.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                        }

                        await transaction.CommitAsync(token).ConfigureAwait(false);
                    }
                }
            }
        }

        /// <inheritdoc />
        public async Task<int> DeleteOlderThanAsync(DateTime cutoffUtc, CancellationToken token = default)
        {
            using (DbConnection connection = _ConnectionFactory())
            {
                await connection.OpenAsync(token).ConfigureAwait(false);
                using (IDisposable? writeLease = await Sqlite.SqliteWriteGate.EnterAsync(connection, token).ConfigureAwait(false))
                {
                    using (DbCommand command = connection.CreateCommand())
                    {
                        command.CommandText = "DELETE FROM " + _Table + " WHERE last_fired_utc < @cutoff;";
                        ProductionFactSql.AddUtc(command, "@cutoff", cutoffUtc, _Provider);
                        return await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                    }
                }
            }
        }

        #endregion
    }
}
