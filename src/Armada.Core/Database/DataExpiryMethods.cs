namespace Armada.Core.Database
{
    using System;
    using System.Collections.Generic;
    using System.Data;
    using System.Data.Common;
    using System.Globalization;
    using System.Linq;
    using System.Security.Cryptography;
    using System.Text;
    using System.Text.Json;
    using System.Threading;
    using System.Threading.Tasks;
    using Armada.Core.Database.Interfaces;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services;

    /// <summary>
    /// Provider-neutral retention purge. The retention rules are written once here; the only
    /// per-provider facts are timestamps, quoting and the short locks that protect related history.
    /// </summary>
    public sealed class DataExpiryMethods : IDataExpiryMethods
    {
        #region Public-Members

        /// <summary>Voyage statuses whose completed voyages, and all their missions, expire.</summary>
        public static readonly IReadOnlyList<VoyageStatusEnum> ExpiringVoyageStatuses = new[] { VoyageStatusEnum.Complete, VoyageStatusEnum.Cancelled };

        /// <summary>Statuses of missions without a voyage that expire once completed.</summary>
        public static readonly IReadOnlyList<MissionStatusEnum> ExpiringStandaloneMissionStatuses = new[] { MissionStatusEnum.Complete, MissionStatusEnum.Failed, MissionStatusEnum.Cancelled };

        /// <summary>Merge entry statuses that expire once completed.</summary>
        public static readonly IReadOnlyList<MergeStatusEnum> ExpiringMergeStatuses = new[] { MergeStatusEnum.Landed, MergeStatusEnum.Cancelled, MergeStatusEnum.Failed };

        #endregion

        #region Private-Members

        private const string _Iso8601Format = "yyyy-MM-ddTHH:mm:ss.fffffffZ";

        // Events older than the record cutoff that retention keeps, by the kept-class name the purge
        // summary reports.
        private static readonly IReadOnlyList<KeyValuePair<string, string>> _KeptEventClasses = new[]
        {
            new KeyValuePair<string, string>("durable_execution_fences", "COALESCE(event_type, '') IN ('workflow_profile.admission_root', 'mission.original_stage_base', 'captain.managed_launch_committed', 'captain.suite_command_grant', 'captain.suite_command_recovery_proof')"),
            new KeyValuePair<string, string>("check_command_authority", "COALESCE(event_type, '') IN ('check_run.command_authority', 'check_run.profile_armed')"),
            new KeyValuePair<string, string>("produced_review_receipts", "COALESCE(event_type, '') IN ('mission.produced_review.intent', 'mission.produced_review.committed')"),
            new KeyValuePair<string, string>("dispatch_attempts", "COALESCE(entity_type, '') = @attempt_entity_type AND created_utc >= @attempt_cutoff"),
            new KeyValuePair<string, string>("incident_latest", LatestSnapshot("@snapshot_event_type", "@incident_entity_type")),
            new KeyValuePair<string, string>("runbook_latest", LatestSnapshot("@runbook_snapshot_event_type", "@runbook_entity_type")),
            new KeyValuePair<string, string>("tombstones", "COALESCE(event_type, '') = @tombstone_event_type"),
            new KeyValuePair<string, string>("reversals", "COALESCE(event_type, '') = @reversal_event_type"),
            new KeyValuePair<string, string>("labels", "COALESCE(event_type, '') = @label_event_type")
        };

        // The columns that identify an exported row, per table that passes through the exporter. A table
        // with a version column also compares it, so a row updated after the export is not deleted.
        private static readonly IReadOnlyDictionary<string, ExpiryIdentity> _ExportedIdentities = new Dictionary<string, ExpiryIdentity>(StringComparer.Ordinal)
        {
            ["voyages"] = new ExpiryIdentity("id", "last_update_utc"),
            ["missions"] = new ExpiryIdentity("id", "last_update_utc"),
            ["docks"] = new ExpiryIdentity("id", "last_update_utc"),
            ["merge_entries"] = new ExpiryIdentity("id", "last_update_utc"),
            ["signals"] = new ExpiryIdentity("id", null),
            ["events"] = new ExpiryIdentity("id", null),
            ["request_history"] = new ExpiryIdentity("id", null),
            ["request_history_detail"] = new ExpiryIdentity("request_history_id", null),
            ["mission_attempt_facts"] = new ExpiryIdentity("id", null),
            ["mission_attempt_provenance"] = new ExpiryIdentity("id", null),
            ["preparation_claim_observations"] = new ExpiryIdentity("id", null),
            ["lane_state_transitions"] = new ExpiryIdentity("id", null)
        };

        private const int _DeleteChunkSize = 100;
        private const string _WherePrefix = " WHERE ";

        private readonly Func<DbConnection> _ConnectionFactory;
        private readonly DatabaseTypeEnum _Provider;
        private const string _DeletePrefix = "DELETE FROM ";

        #endregion

        #region Constructors-and-Factories

        /// <summary>Instantiate.</summary>
        /// <param name="connectionFactory">Creates an unopened provider connection.</param>
        /// <param name="provider">Database provider.</param>
        public DataExpiryMethods(Func<DbConnection> connectionFactory, DatabaseTypeEnum provider)
        {
            _ConnectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
            _Provider = provider;
        }

        #endregion

        #region Public-Methods

        /// <inheritdoc />
        public Task<DataExpiryResult> PurgeExpiredAsync(DataExpiryCutoffs cutoffs, CancellationToken token = default)
        {
            return PurgeExpiredAsync(cutoffs, null, token);
        }

        /// <inheritdoc />
        public async Task<DataExpiryResult> PurgeExpiredAsync(DataExpiryCutoffs cutoffs, IDataExpiryRowExporter? exporter, CancellationToken token)
        {
            if (cutoffs == null) throw new ArgumentNullException(nameof(cutoffs));
            DataExpiryResult result = new DataExpiryResult();
            if (!cutoffs.AnyEnabled) return result;

            using (DbConnection connection = _ConnectionFactory())
            {
                await connection.OpenAsync(token).ConfigureAwait(false);
                if (cutoffs.RecordCutoffUtc.HasValue)
                    await PurgeOperationalRecordsAsync(connection, cutoffs.RecordCutoffUtc.Value, cutoffs, result, exporter, token).ConfigureAwait(false);

                // Production metric facts are append-only and age out by creation time only, so a
                // summary window before the fact cutoff sees no facts and reports them as unobserved.
                if (cutoffs.ProductionFactCutoffUtc.HasValue)
                {
                    foreach (string table in DataExpiryCutoffs.ProductionFactTables)
                    {
                        await ExecuteAsync(connection, table, result, "DELETE FROM " + table + " WHERE created_utc < @cutoff;",
                            table, cutoffs.ProductionFactCutoffUtc.Value, cutoffs, token, exporter).ConfigureAwait(false);
                    }
                }

                // Request history ages out by capture time. Detail rows go first, so a provider whose
                // connection does not enforce the cascading foreign key leaves no orphaned detail.
                if (cutoffs.RequestHistoryCutoffUtc.HasValue)
                {
                    await ExecuteAsync(connection, "request_history_detail", result,
                        "DELETE FROM request_history_detail WHERE request_history_id IN (SELECT id FROM request_history WHERE created_utc < @cutoff);",
                        "request_history", cutoffs.RequestHistoryCutoffUtc.Value, cutoffs, token, exporter).ConfigureAwait(false);
                    await ExecuteAsync(connection, "request_history", result, "DELETE FROM request_history WHERE created_utc < @cutoff;",
                        "request_history", cutoffs.RequestHistoryCutoffUtc.Value, cutoffs, token, exporter).ConfigureAwait(false);
                }
            }
            return result;
        }

        #endregion

        #region Private-Methods

        private async Task PurgeOperationalRecordsAsync(DbConnection connection, DateTime cutoff, DataExpiryCutoffs cutoffs, DataExpiryResult result, IDataExpiryRowExporter? exporter, CancellationToken token)
        {
            {

                string expiredVoyageIds = "SELECT id FROM voyages WHERE status IN (" + Literals(ExpiringVoyageStatuses) + ")"
                    + " AND completed_utc IS NOT NULL AND completed_utc < @cutoff";
                string missionsOfExpiredVoyages = "voyage_id IN (" + expiredVoyageIds + ")";
                string expiredStandaloneMissions = "voyage_id IS NULL AND status IN (" + Literals(ExpiringStandaloneMissionStatuses) + ")"
                    + " AND completed_utc IS NOT NULL AND completed_utc < @cutoff";

                // Related history is removed only with a mission that still matches its exported state.
                await ExecuteAsync(connection, "missions", result, "DELETE FROM missions WHERE " + missionsOfExpiredVoyages + ";", "voyages", cutoff, cutoffs, token, exporter).ConfigureAwait(false);
                // A voyage that still has missions (one kept because it changed after its export) waits for the next pass.
                await ExecuteAsync(connection, "voyages", result, "DELETE FROM voyages WHERE status IN (" + Literals(ExpiringVoyageStatuses) + ")"
                    + " AND completed_utc IS NOT NULL AND completed_utc < @cutoff"
                    + " AND NOT EXISTS (SELECT 1 FROM missions WHERE missions.voyage_id = voyages.id);", "voyages", cutoff, cutoffs, token, exporter).ConfigureAwait(false);
                await ExecuteAsync(connection, "missions", result, "DELETE FROM missions WHERE " + expiredStandaloneMissions + ";", "missions", cutoff, cutoffs, token, exporter).ConfigureAwait(false);

                await ExecuteAsync(connection, "signals", result, "DELETE FROM signals WHERE " + ReadColumn() + " = @true AND created_utc < @cutoff;",
                    "signals", cutoff, cutoffs, token, exporter).ConfigureAwait(false);

                // Some events are the only record of something, so each kept class survives the cutoff:
                // dispatch attempt records inside the reconciliation look-back (an attempt whose process
                // stopped before closing it stays visible), the newest snapshot of each incident and of
                // each runbook execution (its current record; older snapshots of it still expire),
                // objective deletion tombstones (they stop a deleted objective being resurrected),
                // typed-decision reversals (the operator correction linked to its decision), and
                // typed-decision outcome labels (the outcome a decision's action reached, linked to it).
                string anyKept = String.Join(" OR ", _KeptEventClasses.Select(item => "(" + item.Value + ")"));
                await ExecuteAsync(connection, "events", result, "DELETE FROM events WHERE created_utc < @cutoff AND NOT (" + anyKept + ");",
                    "events", cutoff, cutoffs, token, exporter).ConfigureAwait(false);
                foreach (KeyValuePair<string, string> keptClass in _KeptEventClasses)
                {
                    int kept = await CountAsync(connection, "events", "SELECT COUNT(*) FROM events WHERE created_utc < @cutoff AND (" + keptClass.Value + ");",
                        "events", cutoff, cutoffs, token).ConfigureAwait(false);
                    result.AddKept(keptClass.Key, kept);
                }

                await ExecuteAsync(connection, "docks", result, "DELETE FROM docks WHERE active = @false AND captain_id IS NULL AND created_utc < @cutoff;",
                    "docks", cutoff, cutoffs, token, exporter).ConfigureAwait(false);

                await ExecuteAsync(connection, "merge_entries", result, "DELETE FROM merge_entries WHERE status IN (" + Literals(ExpiringMergeStatuses) + ")"
                    + " AND completed_utc IS NOT NULL AND completed_utc < @cutoff;", "merge_entries", cutoff, cutoffs, token, exporter).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Predicate matching a snapshot event that is its entity's current record: no snapshot of the
        /// same entity is newer. The newest times are grouped in a derived table so providers that
        /// refuse to read the table they delete from in a subquery materialize it first. Snapshots
        /// written at the same instant are all kept.
        /// </summary>
        private static string LatestSnapshot(string eventTypeParameter, string entityTypeParameter)
        {
            return "COALESCE(event_type, '') = " + eventTypeParameter + " AND COALESCE(entity_type, '') = " + entityTypeParameter
                + " AND entity_id IS NOT NULL AND NOT EXISTS (SELECT 1 FROM (SELECT entity_id, MAX(created_utc) AS latest_utc FROM events"
                + " WHERE event_type = " + eventTypeParameter + " AND entity_type = " + entityTypeParameter + " AND entity_id IS NOT NULL GROUP BY entity_id) latest_snapshots"
                + " WHERE latest_snapshots.entity_id = events.entity_id AND latest_snapshots.latest_utc > events.created_utc)";
        }

        private async Task ExecuteAsync(DbConnection connection, string table, DataExpiryResult? result, string sql, string timestampTable,
            DateTime cutoff, DataExpiryCutoffs cutoffs, CancellationToken token, IDataExpiryRowExporter? exporter = null)
        {
            if (table == "missions")
            {
                await DeleteMissionsAsync(connection, result, sql, timestampTable, cutoff, cutoffs, exporter, token).ConfigureAwait(false);
                return;
            }
            if (exporter != null)
            {
                await DeleteExportedAsync(connection, table, result, sql, timestampTable, cutoff, cutoffs, exporter, token).ConfigureAwait(false);
                return;
            }

            using (IDisposable? writeLease = await Sqlite.SqliteWriteGate.EnterAsync(connection, token).ConfigureAwait(false))
            {
                using (DbCommand command = CreateCommand(connection, sql, timestampTable, cutoff, cutoffs))
                {
                    int deleted = await DeleteAsync(command, table, token).ConfigureAwait(false);
                    result?.Add(table, deleted);
                }
            }
        }

        private async Task DeleteMissionsAsync(DbConnection connection, DataExpiryResult? result, string sql, string timestampTable,
            DateTime cutoff, DataExpiryCutoffs cutoffs, IDataExpiryRowExporter? exporter, CancellationToken token)
        {
            ExpiryIdentity identity = _ExportedIdentities["missions"];
            List<ExpiredRowKey> keys = new List<ExpiredRowKey>();
            Dictionary<string, Dictionary<string, string>> exportedAttempts = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
            if (exporter == null)
                keys = await SnapshotKeysAsync(connection, "missions", identity, sql, timestampTable, cutoff, cutoffs, token).ConfigureAwait(false);
            else
                await ExportAsync(connection, "missions", sql, timestampTable, cutoff, cutoffs, exporter, token,
                    row => keys.Add(new ExpiredRowKey(row["id"], row["last_update_utc"] is DBNull ? null : row["last_update_utc"]))).ConfigureAwait(false);
            if (keys.Count == 0) { result?.Add("missions", 0); return; }

            int whereAt = sql.IndexOf(_WherePrefix, StringComparison.Ordinal);
            if (whereAt < 0) throw new InvalidOperationException("Mission expiry needs a WHERE clause.");
            string predicate = sql.Substring(whereAt + _WherePrefix.Length).TrimEnd().TrimEnd(';');
            if (exporter != null)
            {
                string attemptSql = "DELETE FROM mission_attempt_provenance WHERE mission_id IN (SELECT id FROM missions WHERE " + predicate + ");";
                await ExportAsync(connection, "mission_attempt_provenance", attemptSql, timestampTable, cutoff, cutoffs, exporter, token, row =>
                {
                    string missionId = Convert.ToString(row["mission_id"], CultureInfo.InvariantCulture)!;
                    if (!exportedAttempts.TryGetValue(missionId, out Dictionary<string, string>? attempts))
                        exportedAttempts[missionId] = attempts = new Dictionary<string, string>(StringComparer.Ordinal);
                    attempts.Add(Convert.ToString(row["id"], CultureInfo.InvariantCulture)!, Fingerprint(row));
                }).ConfigureAwait(false);
            }

            int deleted = 0;
            using (IDisposable? writeLease = await Sqlite.SqliteWriteGate.EnterAsync(connection, token).ConfigureAwait(false))
            {
                for (int offset = 0; offset < keys.Count; offset += _DeleteChunkSize)
                {
                    using (DbTransaction transaction = await connection.BeginTransactionAsync(IsolationLevel.Serializable, token).ConfigureAwait(false))
                    {
                        // PostgreSQL row locks do not protect absent attempt rows: there is no mission
                        // foreign key. Hold a write-conflicting table lock only for this delete chunk.
                        if (_Provider == DatabaseTypeEnum.Postgresql)
                        {
                            using (DbCommand tableLock = connection.CreateCommand())
                            {
                                tableLock.Transaction = transaction;
                                tableLock.CommandText = "LOCK TABLE mission_attempt_provenance IN SHARE ROW EXCLUSIVE MODE;";
                                await tableLock.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                            }
                        }
                        int chunkDeleted = 0;
                        for (int i = offset; i < Math.Min(keys.Count, offset + _DeleteChunkSize); i++)
                        {
                            ExpiredRowKey key = keys[i];
                            string missionId = Convert.ToString(key.Id, CultureInfo.InvariantCulture)!;
                            string hints = _Provider == DatabaseTypeEnum.SqlServer ? " WITH (UPDLOCK, HOLDLOCK)" : String.Empty;
                            string attemptLock = _Provider == DatabaseTypeEnum.Mysql ? " FOR UPDATE" : String.Empty;
                            Dictionary<string, string> currentAttempts = new Dictionary<string, string>(StringComparer.Ordinal);
                            using (DbCommand readAttempts = connection.CreateCommand())
                            {
                                readAttempts.Transaction = transaction;
                                readAttempts.CommandText = "SELECT * FROM mission_attempt_provenance" + hints + " WHERE mission_id = @key ORDER BY id" + attemptLock + ";";
                                ProductionFactSql.Add(readAttempts, "@key", key.Id);
                                using (DbDataReader rows = await readAttempts.ExecuteReaderAsync(token).ConfigureAwait(false))
                                {
                                    while (await rows.ReadAsync(token).ConfigureAwait(false))
                                        currentAttempts.Add(Convert.ToString(rows["id"], CultureInfo.InvariantCulture)!, Fingerprint(rows));
                                }
                            }
                            if (exporter != null)
                            {
                                exportedAttempts.TryGetValue(missionId, out Dictionary<string, string>? expected);
                                if (currentAttempts.Count != (expected?.Count ?? 0)
                                    || currentAttempts.Any(row => expected == null || !expected.TryGetValue(row.Key, out string? hash) || hash != row.Value))
                                    continue;
                            }
                            string guarded = "(" + predicate + ") AND id = @key AND last_update_utc " + (key.Version == null ? "IS NULL" : "= @version");
                            string parentLock = _Provider == DatabaseTypeEnum.Mysql || _Provider == DatabaseTypeEnum.Postgresql ? " FOR UPDATE" : String.Empty;
                            using (DbCommand parent = CreateCommand(connection, "SELECT id FROM missions" + hints + " WHERE " + guarded + parentLock + ";", timestampTable, cutoff, cutoffs))
                            {
                                parent.Transaction = transaction;
                                ProductionFactSql.Add(parent, "@key", key.Id);
                                if (key.Version != null) ProductionFactSql.Add(parent, "@version", key.Version);
                                if (await parent.ExecuteScalarAsync(token).ConfigureAwait(false) == null) continue;
                            }
                            using (DbCommand related = connection.CreateCommand())
                            {
                                related.Transaction = transaction;
                                related.CommandText = "UPDATE missions SET parent_mission_id = NULL WHERE parent_mission_id = @key;"
                                    + " DELETE FROM mission_attempt_provenance WHERE mission_id = @key;"
                                    + " DELETE FROM stage_submissions WHERE mission_id = @key;";
                                ProductionFactSql.Add(related, "@key", key.Id);
                                await related.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                            }
                            using (DbCommand remove = CreateCommand(connection, "DELETE FROM missions WHERE " + guarded + ";", timestampTable, cutoff, cutoffs))
                            {
                                remove.Transaction = transaction;
                                ProductionFactSql.Add(remove, "@key", key.Id);
                                if (key.Version != null) ProductionFactSql.Add(remove, "@version", key.Version);
                                if (await DeleteAsync(remove, "missions", token).ConfigureAwait(false) != 1)
                                    throw new InvalidOperationException("Mission changed during related-history expiry; the delete chunk is rolled back.");
                            }
                            chunkDeleted++;
                        }
                        await transaction.CommitAsync(token).ConfigureAwait(false);
                        deleted += chunkDeleted;
                    }
                }
            }
            result?.Add("missions", deleted);
        }

        private static string Fingerprint(DbDataReader row)
        {
            object?[] values = new object?[row.FieldCount];
            for (int i = 0; i < values.Length; i++)
            {
                object value = row.GetValue(i);
                values[i] = value is DBNull ? null : value;
            }
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(values))));
        }

        // The exported rows are the only rows deleted. The identity (and version, where the table has
        // one) of every matching row is read first, the rows are exported, and then each is deleted by
        // identity and version in one transaction. A row changed, or newly matching, after the snapshot
        // stays and expires on a later pass, so the archive never holds an older state than the delete
        // removed. Export observers can persist trace records; those writes complete before the delete queues.
        private async Task DeleteExportedAsync(DbConnection connection, string table, DataExpiryResult? result, string sql, string timestampTable,
            DateTime cutoff, DataExpiryCutoffs cutoffs, IDataExpiryRowExporter exporter, CancellationToken token)
        {
            if (!_ExportedIdentities.TryGetValue(table, out ExpiryIdentity? identity))
                throw new InvalidOperationException("data expiry export of " + table + " has no row identity");

            List<ExpiredRowKey> keys = await SnapshotKeysAsync(connection, table, identity, sql, timestampTable, cutoff, cutoffs, token).ConfigureAwait(false);
            await ExportAsync(connection, table, sql, timestampTable, cutoff, cutoffs, exporter, token).ConfigureAwait(false);
            if (keys.Count == 0)
            {
                result?.Add(table, 0);
                return;
            }

            int whereAt = sql.IndexOf(_WherePrefix, StringComparison.Ordinal);
            if (whereAt < 0) throw new InvalidOperationException("data expiry delete of " + table + " needs a WHERE clause");
            string head = sql.Substring(0, whereAt + _WherePrefix.Length);
            string predicate = sql.Substring(whereAt + _WherePrefix.Length).TrimEnd().TrimEnd(';');

            int deleted = 0;
            using (IDisposable? writeLease = await Sqlite.SqliteWriteGate.EnterAsync(connection, token).ConfigureAwait(false))
            {
                using (DbTransaction transaction = await connection.BeginTransactionAsync(token).ConfigureAwait(false))
                {
                    for (int offset = 0; offset < keys.Count; offset += _DeleteChunkSize)
                    {
                        int count = Math.Min(_DeleteChunkSize, keys.Count - offset);
                        StringBuilder clause = new StringBuilder();
                        for (int i = 0; i < count; i++)
                        {
                            if (i > 0) clause.Append(" OR ");
                            clause.Append('(').Append(identity.KeyColumn).Append(" = @key").Append(i);
                            if (identity.VersionColumn != null)
                            {
                                clause.Append(" AND ").Append(identity.VersionColumn);
                                clause.Append(keys[offset + i].Version == null ? " IS NULL" : " = @version" + i);
                            }
                            clause.Append(')');
                        }

                        string guarded = head + "(" + predicate + ") AND (" + clause + ");";
                        using (DbCommand command = CreateCommand(connection, guarded, timestampTable, cutoff, cutoffs))
                        {
                            command.Transaction = transaction;
                            for (int i = 0; i < count; i++)
                            {
                                ExpiredRowKey key = keys[offset + i];
                                ProductionFactSql.Add(command, "@key" + i, key.Id);
                                if (identity.VersionColumn != null && key.Version != null) ProductionFactSql.Add(command, "@version" + i, key.Version);
                            }
                            deleted += await DeleteAsync(command, table, token).ConfigureAwait(false);
                        }
                    }
                    await transaction.CommitAsync(token).ConfigureAwait(false);
                }
            }
            result?.Add(table, deleted);
        }

        private async Task<int> DeleteAsync(DbCommand command, string table, CancellationToken token)
        {
            try
            {
                return await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }
            catch (DbException ex)
            {
                throw new InvalidOperationException("data expiry of " + table + " failed on " + _Provider + ": " + ex.Message, ex);
            }
        }

        // Reads the identity of every row a delete statement selects, with the same predicate and parameters.
        private async Task<List<ExpiredRowKey>> SnapshotKeysAsync(DbConnection connection, string table, ExpiryIdentity identity, string deleteSql,
            string timestampTable, DateTime cutoff, DataExpiryCutoffs cutoffs, CancellationToken token)
        {
            if (!deleteSql.StartsWith(_DeletePrefix, StringComparison.Ordinal))
                throw new InvalidOperationException("data expiry export of " + table + " needs a DELETE FROM statement");
            string columns = identity.VersionColumn == null ? identity.KeyColumn : identity.KeyColumn + ", " + identity.VersionColumn;
            string selectSql = "SELECT " + columns + " FROM " + deleteSql.Substring(_DeletePrefix.Length);
            List<ExpiredRowKey> keys = new List<ExpiredRowKey>();
            using (DbCommand command = CreateCommand(connection, selectSql, timestampTable, cutoff, cutoffs))
            {
                try
                {
                    using (DbDataReader reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false))
                    {
                        while (await reader.ReadAsync(token).ConfigureAwait(false))
                        {
                            object? version = null;
                            if (identity.VersionColumn != null && !await reader.IsDBNullAsync(1, token).ConfigureAwait(false)) version = reader.GetValue(1);
                            keys.Add(new ExpiredRowKey(reader.GetValue(0), version));
                        }
                    }
                }
                catch (DbException ex)
                {
                    throw new InvalidOperationException("data expiry snapshot of " + table + " failed on " + _Provider + ": " + ex.Message, ex);
                }
            }
            return keys;
        }

        // Reads the rows a delete statement selects, with the same predicate and parameters, and hands
        // them to the exporter before the delete runs.
        private async Task ExportAsync(DbConnection connection, string table, string deleteSql, string timestampTable,
            DateTime cutoff, DataExpiryCutoffs cutoffs, IDataExpiryRowExporter exporter, CancellationToken token, Action<DbDataReader>? capture = null)
        {
            if (!deleteSql.StartsWith(_DeletePrefix, StringComparison.Ordinal))
                throw new InvalidOperationException("data expiry export of " + table + " needs a DELETE FROM statement");
            string selectSql = "SELECT * FROM " + deleteSql.Substring(_DeletePrefix.Length);
            using (DbCommand command = CreateCommand(connection, selectSql, timestampTable, cutoff, cutoffs))
            {
                DbDataReader reader;
                try
                {
                    reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
                }
                catch (DbException ex)
                {
                    throw new InvalidOperationException("data expiry export of " + table + " failed on " + _Provider + ": " + ex.Message, ex);
                }

                await using (reader.ConfigureAwait(false))
                {
                    if (capture == null) await exporter.ExportAsync(table, reader, token).ConfigureAwait(false);
                    else
                    {
                        using (CapturingExpiryReader captured = new CapturingExpiryReader(reader, capture))
                        {
                            int count = await exporter.ExportAsync(table, captured, token).ConfigureAwait(false);
                            if (!captured.Completed || count != captured.Count)
                                throw new InvalidOperationException("Data expiry exporter did not consume the complete " + table + " snapshot.");
                        }
                    }
                }
            }
        }

        private async Task<int> CountAsync(DbConnection connection, string table, string sql, string timestampTable,
            DateTime cutoff, DataExpiryCutoffs cutoffs, CancellationToken token)
        {
            using (DbCommand command = CreateCommand(connection, sql, timestampTable, cutoff, cutoffs))
            {
                try
                {
                    object? value = await command.ExecuteScalarAsync(token).ConfigureAwait(false);
                    return Convert.ToInt32(value, CultureInfo.InvariantCulture);
                }
                catch (DbException ex)
                {
                    throw new InvalidOperationException("data expiry count of kept " + table + " failed on " + _Provider + ": " + ex.Message, ex);
                }
            }
        }

        private DbCommand CreateCommand(DbConnection connection, string sql, string timestampTable, DateTime cutoff, DataExpiryCutoffs cutoffs)
        {
            DbCommand command = connection.CreateCommand();
            command.CommandText = sql;
            if (sql.Contains("@cutoff", StringComparison.Ordinal)) AddTimestamp(command, "@cutoff", timestampTable, cutoff);
            if (sql.Contains("@attempt_cutoff", StringComparison.Ordinal)) AddTimestamp(command, "@attempt_cutoff", timestampTable, cutoffs.DispatchAttemptCutoffUtc);
            if (sql.Contains("@attempt_entity_type", StringComparison.Ordinal)) ProductionFactSql.Add(command, "@attempt_entity_type", ObjectiveDispatchAdmission.AttemptEntityType);
            if (sql.Contains("@snapshot_event_type", StringComparison.Ordinal)) ProductionFactSql.Add(command, "@snapshot_event_type", IncidentService.SnapshotEventType);
            if (sql.Contains("@incident_entity_type", StringComparison.Ordinal)) ProductionFactSql.Add(command, "@incident_entity_type", IncidentService.IncidentEntityType);
            if (sql.Contains("@runbook_snapshot_event_type", StringComparison.Ordinal)) ProductionFactSql.Add(command, "@runbook_snapshot_event_type", RunbookService.ExecutionSnapshotEventType);
            if (sql.Contains("@runbook_entity_type", StringComparison.Ordinal)) ProductionFactSql.Add(command, "@runbook_entity_type", RunbookService.ExecutionEntityType);
            if (sql.Contains("@tombstone_event_type", StringComparison.Ordinal)) ProductionFactSql.Add(command, "@tombstone_event_type", ObjectiveService.DeletedEventType);
            if (sql.Contains("@reversal_event_type", StringComparison.Ordinal)) ProductionFactSql.Add(command, "@reversal_event_type", TypedDecisionRecorder.EventTypeReversed);
            if (sql.Contains("@label_event_type", StringComparison.Ordinal)) ProductionFactSql.Add(command, "@label_event_type", TypedDecisionRecorder.EventTypeLabelled);
            if (sql.Contains("@true", StringComparison.Ordinal)) ProductionFactSql.AddBool(command, "@true", true, _Provider);
            if (sql.Contains("@false", StringComparison.Ordinal)) ProductionFactSql.AddBool(command, "@false", false, _Provider);
            return command;
        }

        /// <summary>
        /// Bind a cutoff in the representation the table's timestamp columns use. SQLite stores every
        /// timestamp as ISO-8601 text; SQL Server and PostgreSQL store some operational tables as text
        /// and the rest as native timestamps; MySQL stores native timestamps.
        /// </summary>
        private void AddTimestamp(DbCommand command, string name, string table, DateTime value)
        {
            DateTime utc = UtcClock.ToUtc(value);
            if (StoresTextTimestamps(_Provider, table)) ProductionFactSql.Add(command, name, utc.ToString(_Iso8601Format, CultureInfo.InvariantCulture));
            else ProductionFactSql.AddUtc(command, name, utc, _Provider);
        }

        internal static bool StoresTextTimestamps(DatabaseTypeEnum provider, string table)
        {
            switch (provider)
            {
                case DatabaseTypeEnum.Sqlite:
                    return true;
                case DatabaseTypeEnum.SqlServer:
                    return table == "voyages" || table == "missions" || table == "signals" || table == "events" || table == "docks" || table == "merge_entries" || table == "request_history";
                case DatabaseTypeEnum.Postgresql:
                    return table == "signals" || table == "events" || table == "merge_entries" || table == "request_history";
                case DatabaseTypeEnum.Mysql:
                    return false;
                default:
                    throw new NotSupportedException("Data expiry does not support provider " + provider);
            }
        }

        private string ReadColumn()
        {
            return _Provider switch
            {
                DatabaseTypeEnum.Mysql => "`read`",
                DatabaseTypeEnum.SqlServer => "[read]",
                _ => "read"
            };
        }

        private static string Literals<T>(IEnumerable<T> values) where T : struct, Enum
        {
            return String.Join(", ", values.Select(value => "'" + value.ToString() + "'"));
        }

        #endregion

        #region Nested-Types

        // Capture the identity/state from the same rows the exporter consumes, before an observer
        // can change the database. Only keys and fingerprints survive the streamed export.
        private sealed class CapturingExpiryReader : DbDataReader
        {
            private readonly DbDataReader _Inner;
            private readonly Action<DbDataReader> _Capture;
            internal int Count { get; private set; }
            internal bool Completed { get; private set; }
            internal CapturingExpiryReader(DbDataReader inner, Action<DbDataReader> capture) { _Inner = inner; _Capture = capture; }
            private bool Observed(bool hasRow)
            {
                if (hasRow) { _Capture(_Inner); Count++; }
                else Completed = true;
                return hasRow;
            }
            public override bool Read() => Observed(_Inner.Read());
            public override async Task<bool> ReadAsync(CancellationToken token) => Observed(await _Inner.ReadAsync(token).ConfigureAwait(false));
            public override object this[int ordinal] => _Inner[ordinal];
            public override object this[string name] => _Inner[name];
            public override int Depth => _Inner.Depth;
            public override int FieldCount => _Inner.FieldCount;
            public override bool HasRows => _Inner.HasRows;
            public override bool IsClosed => _Inner.IsClosed;
            public override int RecordsAffected => _Inner.RecordsAffected;
            public override bool GetBoolean(int ordinal) => _Inner.GetBoolean(ordinal);
            public override byte GetByte(int ordinal) => _Inner.GetByte(ordinal);
            public override long GetBytes(int ordinal, long offset, byte[]? buffer, int start, int length) => _Inner.GetBytes(ordinal, offset, buffer, start, length);
            public override char GetChar(int ordinal) => _Inner.GetChar(ordinal);
            public override long GetChars(int ordinal, long offset, char[]? buffer, int start, int length) => _Inner.GetChars(ordinal, offset, buffer, start, length);
            public override string GetDataTypeName(int ordinal) => _Inner.GetDataTypeName(ordinal);
            public override DateTime GetDateTime(int ordinal) => _Inner.GetDateTime(ordinal);
            public override decimal GetDecimal(int ordinal) => _Inner.GetDecimal(ordinal);
            public override double GetDouble(int ordinal) => _Inner.GetDouble(ordinal);
            public override Type GetFieldType(int ordinal) => _Inner.GetFieldType(ordinal);
            public override float GetFloat(int ordinal) => _Inner.GetFloat(ordinal);
            public override Guid GetGuid(int ordinal) => _Inner.GetGuid(ordinal);
            public override short GetInt16(int ordinal) => _Inner.GetInt16(ordinal);
            public override int GetInt32(int ordinal) => _Inner.GetInt32(ordinal);
            public override long GetInt64(int ordinal) => _Inner.GetInt64(ordinal);
            public override string GetName(int ordinal) => _Inner.GetName(ordinal);
            public override int GetOrdinal(string name) => _Inner.GetOrdinal(name);
            public override string GetString(int ordinal) => _Inner.GetString(ordinal);
            public override object GetValue(int ordinal) => _Inner.GetValue(ordinal);
            public override int GetValues(object[] values) => _Inner.GetValues(values);
            public override bool IsDBNull(int ordinal) => _Inner.IsDBNull(ordinal);
            public override bool NextResult() => _Inner.NextResult();
            public override Task<bool> NextResultAsync(CancellationToken token) => _Inner.NextResultAsync(token);
            public override System.Collections.IEnumerator GetEnumerator() => new DbEnumerator(this, false);
            public override void Close() => _Inner.Close();
            public override ValueTask DisposeAsync() => _Inner.DisposeAsync();
        }

        private sealed class ExpiryIdentity
        {
            internal ExpiryIdentity(string keyColumn, string? versionColumn)
            {
                KeyColumn = keyColumn;
                VersionColumn = versionColumn;
            }

            internal string KeyColumn { get; }
            internal string? VersionColumn { get; }
        }

        private sealed class ExpiredRowKey
        {
            internal ExpiredRowKey(object id, object? version)
            {
                Id = id;
                Version = version;
            }

            internal object Id { get; }
            internal object? Version { get; }
        }

        #endregion
    }
}
