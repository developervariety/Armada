namespace Armada.Core.Database
{
    using System;
    using System.Collections.Generic;
    using System.Data.Common;
    using System.Linq;
    using System.Threading;
    using System.Threading.Tasks;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Core.Settings;

    /// <summary>
    /// Provider-neutral read of completed stage durations from <c>mission_attempt_provenance LEFT JOIN missions</c>.
    /// It keeps the most recent completed attempts per captain and persona and reports their p50 and p95. An attempt of
    /// an evaluation mission or of a mission that no longer exists is left out and counted. A report is cached for a
    /// short time, so routing does not read the table on every assignment.
    /// </summary>
    public sealed class StageSpeedStatistics
    {
        #region Public-Members

        /// <summary>
        /// Most ended attempt rows one read examines.
        /// </summary>
        public const int MaximumRows = 20000;

        /// <summary>
        /// How long a report is reused.
        /// </summary>
        public static readonly TimeSpan CacheDuration = TimeSpan.FromSeconds(60);

        #endregion

        #region Private-Members

        private readonly Func<DbConnection> _ConnectionFactory;
        private readonly DatabaseTypeEnum _Provider;
        private readonly object _CacheLock = new object();
        private StageSpeedReport? _Cached = null;
        private DateTime _CachedAtUtc = DateTime.MinValue;
        private string _CachedKey = String.Empty;

        #endregion

        #region Constructors-and-Factories

        /// <summary>
        /// Instantiate.
        /// </summary>
        /// <param name="connectionFactory">Creates an unopened provider connection.</param>
        /// <param name="provider">Database provider.</param>
        /// <exception cref="ArgumentNullException">Thrown when the factory is null.</exception>
        public StageSpeedStatistics(Func<DbConnection> connectionFactory, DatabaseTypeEnum provider)
        {
            _ConnectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
            _Provider = provider;
        }

        /// <summary>
        /// Create a reader over the database the settings name.
        /// </summary>
        /// <param name="settings">Database settings.</param>
        /// <returns>The reader.</returns>
        /// <exception cref="ArgumentNullException">Thrown when settings is null.</exception>
        /// <exception cref="ArgumentException">Thrown for an unknown provider.</exception>
        public static StageSpeedStatistics Create(DatabaseSettings settings)
        {
            if (settings == null) throw new ArgumentNullException(nameof(settings));
            string connectionString = settings.GetConnectionString();
            switch (settings.Type)
            {
                case DatabaseTypeEnum.Sqlite:
                    // A side store never creates the database: the driver owns it, so a missing file is an error.
                    if (!System.IO.File.Exists(settings.Filename))
                        throw new InvalidOperationException("SQLite database file not found: " + settings.Filename);
                    return new StageSpeedStatistics(() => new Microsoft.Data.Sqlite.SqliteConnection(connectionString), DatabaseTypeEnum.Sqlite);
                case DatabaseTypeEnum.Postgresql:
                    return new StageSpeedStatistics(() => new Npgsql.NpgsqlConnection(connectionString), DatabaseTypeEnum.Postgresql);
                case DatabaseTypeEnum.Mysql:
                    return new StageSpeedStatistics(() => new MySqlConnector.MySqlConnection(connectionString), DatabaseTypeEnum.Mysql);
                case DatabaseTypeEnum.SqlServer:
                    return new StageSpeedStatistics(() => new Microsoft.Data.SqlClient.SqlConnection(connectionString), DatabaseTypeEnum.SqlServer);
                default:
                    throw new ArgumentException("Unknown database type: " + settings.Type, nameof(settings));
            }
        }

        /// <summary>
        /// Create a reader bound to an initialized database driver's connection factory.
        /// </summary>
        /// <param name="driver">Initialized database driver.</param>
        /// <returns>The reader.</returns>
        /// <exception cref="ArgumentNullException">Thrown when driver is null.</exception>
        /// <exception cref="ArgumentException">Thrown for an unsupported database driver type.</exception>
        public static StageSpeedStatistics Create(DatabaseDriver driver)
        {
            Func<DbConnection> connectionFactory = ReliabilityAttemptProjection.CreateConnectionFactory(driver, out DatabaseTypeEnum provider);
            return new StageSpeedStatistics(connectionFactory, provider);
        }

        #endregion

        #region Public-Methods

        /// <summary>
        /// Read the report, reusing a recent one with the same settings.
        /// </summary>
        /// <param name="settings">Stage speed settings.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The report.</returns>
        public async Task<StageSpeedReport> ReadAsync(StageSpeedSettings settings, CancellationToken token = default)
        {
            if (settings == null) throw new ArgumentNullException(nameof(settings));
            string key = settings.Strategy + "|" + settings.ObservationWindow + "|" + settings.MinimumSamples;
            lock (_CacheLock)
            {
                if (_Cached != null && _CachedKey == key && DateTime.UtcNow - _CachedAtUtc < CacheDuration) return _Cached;
            }

            List<StageSpeedSample> samples = new List<StageSpeedSample>();
            StageSpeedReport report = new StageSpeedReport
            {
                Strategy = settings.Strategy,
                ObservationWindow = settings.ObservationWindow,
                MinimumSamples = settings.MinimumSamples
            };

            using (DbConnection connection = _ConnectionFactory())
            {
                await connection.OpenAsync(token).ConfigureAwait(false);
                using (DbCommand command = connection.CreateCommand())
                {
                    string columns = "p.captain_id AS p_captain_id, p.persona AS p_persona, p.started_utc AS p_started_utc, "
                        + "p.ended_utc AS p_ended_utc, p.outcome AS p_outcome, m.id AS m_id, m.persona AS m_persona, m.is_evaluation AS m_is_evaluation";
                    string from = " FROM mission_attempt_provenance p LEFT JOIN missions m ON m.id = p.mission_id WHERE p.ended_utc IS NOT NULL";
                    string order = " ORDER BY p.ended_utc DESC, p.id DESC";
                    command.CommandText = _Provider == DatabaseTypeEnum.SqlServer
                        ? "SELECT TOP (@row_limit) " + columns + from + order + ";"
                        : "SELECT " + columns + from + order + " LIMIT @row_limit;";
                    ProductionFactSql.AddInt32(command, "@row_limit", MaximumRows + 1);
                    using (DbDataReader reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false))
                    {
                        int read = 0;
                        while (await reader.ReadAsync(token).ConfigureAwait(false))
                        {
                            if (read >= MaximumRows) { report.Truncated = true; break; }
                            read++;
                            if (reader["m_id"] == DBNull.Value) { report.ExcludedOrphanAttempts++; continue; }
                            if (reader["m_is_evaluation"] != DBNull.Value && ProductionFactSql.ReadBool(reader["m_is_evaluation"])) { report.ExcludedEvaluationAttempts++; continue; }
                            if (!Enum.TryParse(Convert.ToString(reader["p_outcome"]), true, out MissionAttemptOutcomeEnum outcome)
                                || outcome != MissionAttemptOutcomeEnum.Completed) continue;
                            string? captainId = ProductionFactSql.ReadText(reader["p_captain_id"]);
                            string? persona = ProductionFactSql.ReadText(reader["p_persona"]);
                            if (String.IsNullOrWhiteSpace(persona)) persona = ProductionFactSql.ReadText(reader["m_persona"]);
                            if (String.IsNullOrWhiteSpace(captainId) || String.IsNullOrWhiteSpace(persona)) continue;
                            DateTime started = ProductionFactSql.ReadUtc(reader["p_started_utc"]);
                            DateTime ended = ProductionFactSql.ReadUtc(reader["p_ended_utc"]);
                            if (ended < started) continue;
                            samples.Add(new StageSpeedSample
                            {
                                CaptainId = captainId!,
                                Persona = persona!.Trim(),
                                DurationMs = (long)(ended - started).TotalMilliseconds,
                                EndedUtc = ended
                            });
                        }
                    }
                }
            }

            report.Entries = Summarize(samples, settings.ObservationWindow, settings.MinimumSamples);
            lock (_CacheLock)
            {
                _Cached = report;
                _CachedAtUtc = DateTime.UtcNow;
                _CachedKey = key;
            }

            return report;
        }

        /// <summary>
        /// Drop the cached report.
        /// </summary>
        public void Invalidate()
        {
            lock (_CacheLock)
            {
                _Cached = null;
            }
        }

        /// <summary>
        /// Build the routing view of one persona from a report.
        /// </summary>
        /// <param name="report">The report.</param>
        /// <param name="persona">Stage persona.</param>
        /// <returns>The snapshot; inactive when the strategy is Off or no captain has enough samples.</returns>
        public static StageSpeedSnapshot SnapshotFor(StageSpeedReport report, string? persona)
        {
            if (report == null) throw new ArgumentNullException(nameof(report));
            StageSpeedSnapshot snapshot = new StageSpeedSnapshot { Strategy = report.Strategy, Persona = persona };
            if (report.Strategy == StageSpeedStrategyEnum.Off || String.IsNullOrWhiteSpace(persona)) return snapshot;
            foreach (StageSpeedEntry entry in report.Entries)
            {
                if (!entry.UsedForRouting) continue;
                if (!String.Equals(entry.Persona, persona.Trim(), StringComparison.OrdinalIgnoreCase)) continue;
                snapshot.P50ByCaptain[entry.CaptainId] = entry.P50Ms;
            }

            return snapshot;
        }

        /// <summary>
        /// Group samples by captain and persona, keep the most recent ones and compute the percentiles.
        /// </summary>
        /// <param name="samples">Completed attempt samples, in any order.</param>
        /// <param name="window">Most samples kept per captain and persona.</param>
        /// <param name="minimumSamples">Fewest samples before an entry takes part in routing.</param>
        /// <returns>Entries ordered by persona then p50.</returns>
        public static List<StageSpeedEntry> Summarize(List<StageSpeedSample> samples, int window, int minimumSamples)
        {
            if (samples == null) throw new ArgumentNullException(nameof(samples));
            int boundedWindow = Math.Clamp(window, 1, 1000);
            List<StageSpeedEntry> entries = new List<StageSpeedEntry>();
            foreach (IGrouping<string, StageSpeedSample> group in samples.GroupBy(sample => sample.CaptainId + "\n" + sample.Persona.ToLowerInvariant()))
            {
                List<StageSpeedSample> recent = group.OrderByDescending(sample => sample.EndedUtc).Take(boundedWindow).ToList();
                List<long> durations = recent.Select(sample => sample.DurationMs).OrderBy(value => value).ToList();
                entries.Add(new StageSpeedEntry
                {
                    CaptainId = recent[0].CaptainId,
                    Persona = recent[0].Persona,
                    Count = durations.Count,
                    P50Ms = StageTimeObservations.Percentile(durations, 50) ?? 0,
                    P95Ms = StageTimeObservations.Percentile(durations, 95) ?? 0,
                    LastEndedUtc = recent[0].EndedUtc,
                    UsedForRouting = durations.Count >= minimumSamples
                });
            }

            return entries.OrderBy(entry => entry.Persona, StringComparer.OrdinalIgnoreCase).ThenBy(entry => entry.P50Ms).ToList();
        }

        #endregion
    }
}
