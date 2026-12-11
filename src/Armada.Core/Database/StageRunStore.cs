namespace Armada.Core.Database
{
    using System;
    using System.Data.Common;
    using System.Threading;
    using System.Threading.Tasks;
    using Armada.Core.Enums;
    using Armada.Core.Settings;

    /// <summary>
    /// Provider-neutral writes of <c>missions.stage_run_ms</c>, the stage run time a mission has used on its
    /// current captain before the current process started. The generic mission update never writes this column,
    /// so an ordinary mission save cannot overwrite an accumulated value with a stale copy.
    /// </summary>
    public sealed class StageRunStore
    {
        #region Private-Members

        private readonly Func<DbConnection> _ConnectionFactory;
        private readonly DatabaseTypeEnum _Provider;

        #endregion

        #region Public-Members

        /// <summary>
        /// Database provider this store writes to.
        /// </summary>
        public DatabaseTypeEnum Provider => _Provider;

        #endregion

        #region Constructors-and-Factories

        /// <summary>
        /// Instantiate.
        /// </summary>
        /// <param name="connectionFactory">Creates an unopened provider connection.</param>
        /// <param name="provider">Database provider.</param>
        /// <exception cref="ArgumentNullException">Thrown when the factory is null.</exception>
        public StageRunStore(Func<DbConnection> connectionFactory, DatabaseTypeEnum provider)
        {
            _ConnectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
            _Provider = provider;
        }

        /// <summary>
        /// Create a store over the database the settings name.
        /// </summary>
        /// <param name="settings">Database settings.</param>
        /// <returns>The store.</returns>
        /// <exception cref="ArgumentNullException">Thrown when settings is null.</exception>
        /// <exception cref="ArgumentException">Thrown for an unknown provider.</exception>
        public static StageRunStore Create(DatabaseSettings settings)
        {
            if (settings == null) throw new ArgumentNullException(nameof(settings));
            string connectionString = settings.GetConnectionString();
            switch (settings.Type)
            {
                case DatabaseTypeEnum.Sqlite:
                    // A side store never creates the database: the driver owns it, so a missing file is an error.
                    if (!System.IO.File.Exists(settings.Filename))
                        throw new InvalidOperationException("SQLite database file not found: " + settings.Filename);
                    return new StageRunStore(() => new Microsoft.Data.Sqlite.SqliteConnection(connectionString), DatabaseTypeEnum.Sqlite);
                case DatabaseTypeEnum.Postgresql:
                    return new StageRunStore(() => new Npgsql.NpgsqlConnection(connectionString), DatabaseTypeEnum.Postgresql);
                case DatabaseTypeEnum.Mysql:
                    return new StageRunStore(() => new MySqlConnector.MySqlConnection(connectionString), DatabaseTypeEnum.Mysql);
                case DatabaseTypeEnum.SqlServer:
                    return new StageRunStore(() => new Microsoft.Data.SqlClient.SqlConnection(connectionString), DatabaseTypeEnum.SqlServer);
                default:
                    throw new ArgumentException("Unknown database type: " + settings.Type, nameof(settings));
            }
        }

        #endregion

        #region Public-Methods

        /// <summary>
        /// Add run time to a mission's stored stage run time in one atomic statement.
        /// </summary>
        /// <param name="missionId">Mission identifier.</param>
        /// <param name="deltaMs">Milliseconds to add; zero or less does nothing.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>True when a row changed.</returns>
        public async Task<bool> AddAsync(string missionId, long deltaMs, CancellationToken token = default)
        {
            if (String.IsNullOrWhiteSpace(missionId)) throw new ArgumentNullException(nameof(missionId));
            if (deltaMs <= 0) return false;
            return await ExecuteAsync(
                "UPDATE missions SET " + StageTimeSchema.StageRunColumn + " = " + StageTimeSchema.StageRunColumn + " + @delta_ms WHERE id = @id;",
                missionId, deltaMs, token).ConfigureAwait(false);
        }

        /// <summary>
        /// Set a mission's stored stage run time to zero, so the next captain starts with a full budget.
        /// </summary>
        /// <param name="missionId">Mission identifier.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>True when a row changed.</returns>
        public async Task<bool> ResetAsync(string missionId, CancellationToken token = default)
        {
            if (String.IsNullOrWhiteSpace(missionId)) throw new ArgumentNullException(nameof(missionId));
            return await ExecuteAsync(
                "UPDATE missions SET " + StageTimeSchema.StageRunColumn + " = 0 WHERE id = @id;",
                missionId, null, token).ConfigureAwait(false);
        }

        #endregion

        #region Private-Methods

        private async Task<bool> ExecuteAsync(string sql, string missionId, long? deltaMs, CancellationToken token)
        {
            using (DbConnection connection = _ConnectionFactory())
            {
                await connection.OpenAsync(token).ConfigureAwait(false);
                using (IDisposable? writeLease = await Sqlite.SqliteWriteGate.EnterAsync(connection, token).ConfigureAwait(false))
                using (DbCommand command = connection.CreateCommand())
                {
                    command.CommandText = sql;
                    ProductionFactSql.Add(command, "@id", missionId);
                    if (deltaMs.HasValue) ProductionFactSql.Add(command, "@delta_ms", deltaMs.Value);
                    int changed = await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                    return changed > 0;
                }
            }
        }

        #endregion
    }
}
