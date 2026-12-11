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
    using Armada.Core.Settings;

    /// <summary>
    /// Provider-neutral read of <c>mission_attempt_provenance LEFT JOIN missions</c> and of the
    /// <c>mission_attempt_facts</c> of the same missions. It reads existing tables only and changes no schema.
    /// An attempt of a mission marked <c>is_evaluation</c> is never returned, so battery and probe work cannot reach a
    /// production reliability figure; an attempt whose mission no longer exists is left out too, because it cannot be
    /// shown to be production work. Both are counted so a report can say what it excluded.
    /// </summary>
    public sealed class ReliabilityAttemptProjection : IReliabilityAttemptSource
    {
        #region Private-Members

        private const string _AttemptColumns =
            "p.id AS p_id, p.tenant_id AS p_tenant_id, p.mission_id AS p_mission_id, p.voyage_id AS p_voyage_id, p.vessel_id AS p_vessel_id, "
            + "p.captain_id AS p_captain_id, p.persona AS p_persona, p.runtime AS p_runtime, p.model AS p_model, p.started_utc AS p_started_utc, "
            + "p.ended_utc AS p_ended_utc, p.outcome AS p_outcome, p.reason_code AS p_reason_code, m.id AS m_id, m.voyage_id AS m_voyage_id, "
            + "m.persona AS m_persona, m.status AS m_status, m.stage_order AS m_stage_order, m.stage_chain_id AS m_stage_chain_id";

        private readonly Func<DbConnection> _ConnectionFactory;
        private readonly DatabaseTypeEnum _Provider;

        #endregion

        #region Constructors-and-Factories

        /// <summary>
        /// Instantiate.
        /// </summary>
        /// <param name="connectionFactory">Creates an unopened provider connection.</param>
        /// <param name="provider">Database provider.</param>
        /// <exception cref="ArgumentNullException">Thrown when the factory is null.</exception>
        public ReliabilityAttemptProjection(Func<DbConnection> connectionFactory, DatabaseTypeEnum provider)
        {
            _ConnectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
            _Provider = provider;
        }

        /// <summary>
        /// Create a projection over the database the settings name.
        /// </summary>
        /// <param name="settings">Database settings.</param>
        /// <returns>The projection.</returns>
        /// <exception cref="ArgumentNullException">Thrown when settings is null.</exception>
        /// <exception cref="ArgumentException">Thrown for an unknown provider.</exception>
        public static ReliabilityAttemptProjection Create(DatabaseSettings settings)
        {
            if (settings == null) throw new ArgumentNullException(nameof(settings));
            string connectionString = settings.GetConnectionString();
            switch (settings.Type)
            {
                case DatabaseTypeEnum.Sqlite:
                    return new ReliabilityAttemptProjection(() => new Microsoft.Data.Sqlite.SqliteConnection(connectionString), DatabaseTypeEnum.Sqlite);
                case DatabaseTypeEnum.Postgresql:
                    return new ReliabilityAttemptProjection(() => new Npgsql.NpgsqlConnection(connectionString), DatabaseTypeEnum.Postgresql);
                case DatabaseTypeEnum.Mysql:
                    return new ReliabilityAttemptProjection(() => new MySqlConnector.MySqlConnection(connectionString), DatabaseTypeEnum.Mysql);
                case DatabaseTypeEnum.SqlServer:
                    return new ReliabilityAttemptProjection(() => new Microsoft.Data.SqlClient.SqlConnection(connectionString), DatabaseTypeEnum.SqlServer);
                default:
                    throw new ArgumentException("Unknown database type: " + settings.Type, nameof(settings));
            }
        }

        /// <summary>
        /// Create a projection bound to an initialized database driver's connection factory.
        /// </summary>
        /// <param name="driver">Initialized database driver.</param>
        /// <returns>The projection.</returns>
        /// <exception cref="ArgumentNullException">Thrown when driver is null.</exception>
        /// <exception cref="ArgumentException">Thrown for an unsupported database driver type.</exception>
        public static ReliabilityAttemptProjection Create(DatabaseDriver driver)
        {
            Func<DbConnection> connectionFactory = CreateConnectionFactory(driver, out DatabaseTypeEnum provider);
            return new ReliabilityAttemptProjection(connectionFactory, provider);
        }

        internal static Func<DbConnection> CreateConnectionFactory(DatabaseDriver driver, out DatabaseTypeEnum provider)
        {
            if (driver == null) throw new ArgumentNullException(nameof(driver));
            switch (driver)
            {
                case Sqlite.SqliteDatabaseDriver sqlite:
                    provider = DatabaseTypeEnum.Sqlite;
                    return () => new Microsoft.Data.Sqlite.SqliteConnection(sqlite.ConnectionString);
                case Postgresql.PostgresqlDatabaseDriver pg:
                    provider = DatabaseTypeEnum.Postgresql;
                    return () => new Npgsql.NpgsqlConnection(pg.ConnectionString);
                case Mysql.MysqlDatabaseDriver my:
                    provider = DatabaseTypeEnum.Mysql;
                    return () => new MySqlConnector.MySqlConnection(my.ConnectionString);
                case SqlServer.SqlServerDatabaseDriver ms:
                    provider = DatabaseTypeEnum.SqlServer;
                    return () => new Microsoft.Data.SqlClient.SqlConnection(ms.ConnectionString);
                default:
                    throw new ArgumentException("Unsupported database driver type: " + driver.GetType().FullName, nameof(driver));
            }
        }

        #endregion

        #region Public-Methods

        /// <inheritdoc />
        public async Task<ReliabilityProjection> ReadAsync(DateTime fromUtc, DateTime toUtc, string? tenantId, int limit, CancellationToken token = default)
        {
            if (fromUtc >= toUtc) throw new ArgumentException("The window start must be earlier than its end.", nameof(fromUtc));
            int boundedLimit = Math.Clamp(limit, 1, ReliabilityQuery.MaximumRows);
            ReliabilityProjection projection = new ReliabilityProjection { FromUtc = fromUtc, ToUtc = toUtc, TenantId = tenantId };
            HashSet<string> missionIds = new HashSet<string>(StringComparer.Ordinal);

            using (DbConnection connection = _ConnectionFactory())
            {
                await connection.OpenAsync(token).ConfigureAwait(false);

                using (DbCommand command = connection.CreateCommand())
                {
                    string where = " WHERE p.started_utc >= @from_utc AND p.started_utc < @to_utc"
                        + (tenantId == null ? String.Empty : " AND p.tenant_id = @tenant_id")
                        + " AND (m.id IS NULL OR m.is_evaluation = @production)";
                    string order = " ORDER BY p.started_utc ASC, p.id ASC";
                    string from = " FROM mission_attempt_provenance p LEFT JOIN missions m ON m.id = p.mission_id";
                    command.CommandText = _Provider == DatabaseTypeEnum.SqlServer
                        ? "SELECT TOP (@row_limit) " + _AttemptColumns + from + where + order + ";"
                        : "SELECT " + _AttemptColumns + from + where + order + " LIMIT @row_limit;";
                    AddWindow(command, fromUtc, toUtc, tenantId);
                    ProductionFactSql.AddBool(command, "@production", false, _Provider);
                    ProductionFactSql.AddInt32(command, "@row_limit", boundedLimit + 1);
                    using (DbDataReader reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false))
                    {
                        int read = 0;
                        while (await reader.ReadAsync(token).ConfigureAwait(false))
                        {
                            if (read >= boundedLimit) { projection.Truncated = true; break; }
                            read++;
                            if (reader["m_id"] == DBNull.Value)
                            {
                                projection.ExcludedOrphanAttempts++;
                                continue;
                            }

                            ReliabilityAttemptRow row = FromReader(reader);
                            projection.Attempts.Add(row);
                            missionIds.Add(row.MissionId);
                        }
                    }
                }

                using (DbCommand command = connection.CreateCommand())
                {
                    command.CommandText = "SELECT COUNT(*) FROM mission_attempt_provenance p INNER JOIN missions m ON m.id = p.mission_id"
                        + " WHERE p.started_utc >= @from_utc AND p.started_utc < @to_utc"
                        + (tenantId == null ? String.Empty : " AND p.tenant_id = @tenant_id")
                        + " AND m.is_evaluation = @evaluation;";
                    AddWindow(command, fromUtc, toUtc, tenantId);
                    ProductionFactSql.AddBool(command, "@evaluation", true, _Provider);
                    object? count = await command.ExecuteScalarAsync(token).ConfigureAwait(false);
                    projection.ExcludedEvaluationAttempts = count == null || count == DBNull.Value ? 0 : Convert.ToInt32(count, System.Globalization.CultureInfo.InvariantCulture);
                }

                if (missionIds.Count > 0)
                {
                    using (DbCommand command = connection.CreateCommand())
                    {
                        // A mission's facts can be written after its attempt ends, so facts are read from the window
                        // start onward and kept only for the missions the attempts named.
                        string where = " WHERE f.created_utc >= @from_utc"
                            + (tenantId == null ? String.Empty : " AND f.tenant_id = @tenant_id")
                            + " AND m.is_evaluation = @production";
                        string order = " ORDER BY f.created_utc ASC, f.id ASC";
                        string from = " FROM mission_attempt_facts f INNER JOIN missions m ON m.id = f.mission_id";
                        command.CommandText = _Provider == DatabaseTypeEnum.SqlServer
                            ? "SELECT TOP (@row_limit) f.mission_id AS f_mission_id, f.fact_type AS f_fact_type" + from + where + order + ";"
                            : "SELECT f.mission_id AS f_mission_id, f.fact_type AS f_fact_type" + from + where + order + " LIMIT @row_limit;";
                        ProductionFactSql.AddUtc(command, "@from_utc", fromUtc, _Provider);
                        if (tenantId != null) ProductionFactSql.Add(command, "@tenant_id", tenantId);
                        ProductionFactSql.AddBool(command, "@production", false, _Provider);
                        ProductionFactSql.AddInt32(command, "@row_limit", ReliabilityQuery.MaximumRows * 4 + 1);
                        using (DbDataReader reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false))
                        {
                            int read = 0;
                            while (await reader.ReadAsync(token).ConfigureAwait(false))
                            {
                                if (read >= ReliabilityQuery.MaximumRows * 4) { projection.Truncated = true; break; }
                                read++;
                                string missionId = Convert.ToString(reader["f_mission_id"])!;
                                if (!missionIds.Contains(missionId)) continue;
                                if (!Enum.TryParse(Convert.ToString(reader["f_fact_type"]), false, out MissionAttemptFactTypeEnum factType)) continue;
                                if (!projection.FactsByMission.TryGetValue(missionId, out ReliabilityMissionFacts? facts))
                                {
                                    facts = new ReliabilityMissionFacts { MissionId = missionId };
                                    projection.FactsByMission[missionId] = facts;
                                }

                                facts.Add(factType);
                            }
                        }
                    }
                }
            }

            return projection;
        }

        #endregion

        #region Private-Methods

        private void AddWindow(DbCommand command, DateTime fromUtc, DateTime toUtc, string? tenantId)
        {
            ProductionFactSql.AddUtc(command, "@from_utc", fromUtc, _Provider);
            ProductionFactSql.AddUtc(command, "@to_utc", toUtc, _Provider);
            if (tenantId != null) ProductionFactSql.Add(command, "@tenant_id", tenantId);
        }

        private static ReliabilityAttemptRow FromReader(DbDataReader reader)
        {
            MissionAttemptOutcomeEnum outcome = Enum.TryParse(Convert.ToString(reader["p_outcome"]), false, out MissionAttemptOutcomeEnum parsedOutcome)
                ? parsedOutcome
                : MissionAttemptOutcomeEnum.Failed;
            MissionStatusEnum? status = Enum.TryParse(Convert.ToString(reader["m_status"]), true, out MissionStatusEnum parsedStatus)
                ? parsedStatus
                : null;
            string? persona = ProductionFactSql.ReadText(reader["p_persona"]);
            if (String.IsNullOrWhiteSpace(persona)) persona = ProductionFactSql.ReadText(reader["m_persona"]);
            string? voyageId = ProductionFactSql.ReadText(reader["p_voyage_id"]);
            if (String.IsNullOrWhiteSpace(voyageId)) voyageId = ProductionFactSql.ReadText(reader["m_voyage_id"]);
            return new ReliabilityAttemptRow
            {
                AttemptId = Convert.ToString(reader["p_id"])!,
                TenantId = ProductionFactSql.ReadText(reader["p_tenant_id"]),
                MissionId = Convert.ToString(reader["p_mission_id"])!,
                VoyageId = voyageId,
                VesselId = ProductionFactSql.ReadText(reader["p_vessel_id"]),
                CaptainId = ProductionFactSql.ReadText(reader["p_captain_id"]),
                Persona = String.IsNullOrWhiteSpace(persona) ? null : persona.Trim(),
                Runtime = ProductionFactSql.ReadText(reader["p_runtime"]),
                Model = ProductionFactSql.ReadText(reader["p_model"]),
                StartedUtc = ProductionFactSql.ReadUtc(reader["p_started_utc"]),
                EndedUtc = ProductionFactSql.ReadNullableUtc(reader["p_ended_utc"]),
                Outcome = outcome,
                ReasonCode = ProductionFactSql.ReadText(reader["p_reason_code"]),
                MissionStatus = status,
                StageOrder = ProductionFactSql.ReadNullableInt(reader["m_stage_order"]),
                StageChainId = ProductionFactSql.ReadText(reader["m_stage_chain_id"])
            };
        }

        #endregion
    }
}
