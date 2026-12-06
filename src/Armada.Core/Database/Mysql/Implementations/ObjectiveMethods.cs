namespace Armada.Core.Database.Mysql.Implementations
{
    using System;
    using System.Collections.Generic;
    using System.Threading;
    using System.Threading.Tasks;
    using MySqlConnector;
    using Armada.Core.Database.Interfaces;
    using Armada.Core.Enums;
    using Armada.Core.Models;

    /// <summary>
    /// MySQL implementation of normalized objective persistence.
    /// </summary>
    public class ObjectiveMethods : IObjectiveMethods
    {
        private readonly string _ConnectionString;
        private readonly SyslogLogging.LoggingModule _Logging;

        /// <summary>
        /// Initializes a new instance of the <see cref="ObjectiveMethods"/> class.
        /// </summary>
        public ObjectiveMethods(string connectionString, SyslogLogging.LoggingModule logging)
        {
            _ConnectionString = connectionString ?? throw new ArgumentNullException(nameof(connectionString));
            _Logging = logging ?? throw new ArgumentNullException(nameof(logging));
        }

        /// <inheritdoc />
        public async Task<Objective> CreateAsync(Objective objective, CancellationToken token = default)
        {
            if (objective == null) throw new ArgumentNullException(nameof(objective));
            using (MySqlConnection conn = new MySqlConnection(_ConnectionString))
            {
                await conn.OpenAsync(token).ConfigureAwait(false);
                using (MySqlCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = @"INSERT INTO objectives
                        (id, tenant_id, user_id, title, description, status, kind, category, priority, `rank`, auto_dispatch_enabled, start_from_ref, backlog_state, effort, owner, target_version, due_utc, parent_objective_id, blocked_by_objective_ids_json, refinement_summary, preparation_json, suggested_pipeline_id, suggested_playbooks_json, tags_json, acceptance_criteria_json, non_goals_json, rollout_constraints_json, evidence_links_json, fleet_ids_json, vessel_ids_json, planning_session_ids_json, refinement_session_ids_json, voyage_ids_json, mission_ids_json, check_run_ids_json, release_ids_json, deployment_ids_json, incident_ids_json, source_provider, source_type, source_id, source_url, source_updated_utc, created_utc, last_update_utc, completed_utc)
                        VALUES
                        (@id, @tenant_id, @user_id, @title, @description, @status, @kind, @category, @priority, @rank, @auto_dispatch_enabled, @start_from_ref, @backlog_state, @effort, @owner, @target_version, @due_utc, @parent_objective_id, @blocked_by_objective_ids_json, @refinement_summary, @preparation_json, @suggested_pipeline_id, @suggested_playbooks_json, @tags_json, @acceptance_criteria_json, @non_goals_json, @rollout_constraints_json, @evidence_links_json, @fleet_ids_json, @vessel_ids_json, @planning_session_ids_json, @refinement_session_ids_json, @voyage_ids_json, @mission_ids_json, @check_run_ids_json, @release_ids_json, @deployment_ids_json, @incident_ids_json, @source_provider, @source_type, @source_id, @source_url, @source_updated_utc, @created_utc, @last_update_utc, @completed_utc);";
                    BindObjective(cmd, objective);
                    await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                }
            }

            return objective;
        }

        /// <inheritdoc />
        public async Task<Objective> UpdateAsync(Objective objective, CancellationToken token = default)
        {
            if (objective == null) throw new ArgumentNullException(nameof(objective));
            using (MySqlConnection conn = new MySqlConnection(_ConnectionString))
            {
                await conn.OpenAsync(token).ConfigureAwait(false);
                using (MySqlCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = @"UPDATE objectives SET
                        tenant_id = @tenant_id,
                        user_id = @user_id,
                        title = @title,
                        description = @description,
                        status = @status,
                        kind = @kind,
                        category = @category,
                        priority = @priority,
                        `rank` = @rank,
                        auto_dispatch_enabled = @auto_dispatch_enabled,
                        start_from_ref = @start_from_ref,
                        backlog_state = @backlog_state,
                        effort = @effort,
                        owner = @owner,
                        target_version = @target_version,
                        due_utc = @due_utc,
                        parent_objective_id = @parent_objective_id,
                        blocked_by_objective_ids_json = @blocked_by_objective_ids_json,
                        refinement_summary = @refinement_summary,
                        preparation_json = @preparation_json,
                        suggested_pipeline_id = @suggested_pipeline_id,
                        suggested_playbooks_json = @suggested_playbooks_json,
                        tags_json = @tags_json,
                        acceptance_criteria_json = @acceptance_criteria_json,
                        non_goals_json = @non_goals_json,
                        rollout_constraints_json = @rollout_constraints_json,
                        evidence_links_json = @evidence_links_json,
                        fleet_ids_json = @fleet_ids_json,
                        vessel_ids_json = @vessel_ids_json,
                        planning_session_ids_json = @planning_session_ids_json,
                        refinement_session_ids_json = @refinement_session_ids_json,
                        voyage_ids_json = @voyage_ids_json,
                        mission_ids_json = @mission_ids_json,
                        check_run_ids_json = @check_run_ids_json,
                        release_ids_json = @release_ids_json,
                        deployment_ids_json = @deployment_ids_json,
                        incident_ids_json = @incident_ids_json,
                        source_provider = @source_provider,
                        source_type = @source_type,
                        source_id = @source_id,
                        source_url = @source_url,
                        source_updated_utc = @source_updated_utc,
                        created_utc = @created_utc,
                        last_update_utc = @last_update_utc,
                        completed_utc = @completed_utc
                        WHERE id = @id;";
                    BindObjective(cmd, objective);
                    await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                }
            }

            return objective;
        }

        /// <inheritdoc />
        public async Task<bool> TryUpdateAsync(Objective objective, Objective expected, CancellationToken token = default)
        {
            if (objective == null) throw new ArgumentNullException(nameof(objective));
            if (expected == null) throw new ArgumentNullException(nameof(expected));
            if (expected.StoredConcurrencyValues == null) throw new InvalidOperationException("objective_expected_stored_snapshot_required");
            using (MySqlConnection conn = new MySqlConnection(_ConnectionString))
            {
                await conn.OpenAsync(token).ConfigureAwait(false);
                using (MySqlCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = @"UPDATE objectives SET
                        tenant_id = @tenant_id,
                        user_id = @user_id,
                        title = @title,
                        description = @description,
                        status = @status,
                        kind = @kind,
                        category = @category,
                        priority = @priority,
                        `rank` = @rank,
                        auto_dispatch_enabled = @auto_dispatch_enabled,
                        start_from_ref = @start_from_ref,
                        backlog_state = @backlog_state,
                        effort = @effort,
                        owner = @owner,
                        target_version = @target_version,
                        due_utc = @due_utc,
                        parent_objective_id = @parent_objective_id,
                        blocked_by_objective_ids_json = @blocked_by_objective_ids_json,
                        refinement_summary = @refinement_summary,
                        preparation_json = @preparation_json,
                        suggested_pipeline_id = @suggested_pipeline_id,
                        suggested_playbooks_json = @suggested_playbooks_json,
                        tags_json = @tags_json,
                        acceptance_criteria_json = @acceptance_criteria_json,
                        non_goals_json = @non_goals_json,
                        rollout_constraints_json = @rollout_constraints_json,
                        evidence_links_json = @evidence_links_json,
                        fleet_ids_json = @fleet_ids_json,
                        vessel_ids_json = @vessel_ids_json,
                        planning_session_ids_json = @planning_session_ids_json,
                        refinement_session_ids_json = @refinement_session_ids_json,
                        voyage_ids_json = @voyage_ids_json,
                        mission_ids_json = @mission_ids_json,
                        check_run_ids_json = @check_run_ids_json,
                        release_ids_json = @release_ids_json,
                        deployment_ids_json = @deployment_ids_json,
                        incident_ids_json = @incident_ids_json,
                        source_provider = @source_provider,
                        source_type = @source_type,
                        source_id = @source_id,
                        source_url = @source_url,
                        source_updated_utc = @source_updated_utc,
                        created_utc = @created_utc,
                        last_update_utc = @last_update_utc,
                        completed_utc = @completed_utc
                        WHERE id = @id
                            AND (BINARY tenant_id = BINARY @expected_tenant_id OR (tenant_id IS NULL AND @expected_tenant_id IS NULL))
                            AND (BINARY user_id = BINARY @expected_user_id OR (user_id IS NULL AND @expected_user_id IS NULL))
                            AND (BINARY title = BINARY @expected_title OR (title IS NULL AND @expected_title IS NULL))
                            AND (BINARY description = BINARY @expected_description OR (description IS NULL AND @expected_description IS NULL))
                            AND (BINARY status = BINARY @expected_status OR (status IS NULL AND @expected_status IS NULL))
                            AND (BINARY kind = BINARY @expected_kind OR (kind IS NULL AND @expected_kind IS NULL))
                            AND (BINARY category = BINARY @expected_category OR (category IS NULL AND @expected_category IS NULL))
                            AND (BINARY priority = BINARY @expected_priority OR (priority IS NULL AND @expected_priority IS NULL))
                            AND (`rank` = @expected_rank OR (`rank` IS NULL AND @expected_rank IS NULL))
                            AND (auto_dispatch_enabled = @expected_auto_dispatch_enabled OR (auto_dispatch_enabled IS NULL AND @expected_auto_dispatch_enabled IS NULL))
                            AND (BINARY start_from_ref = BINARY @expected_start_from_ref OR (start_from_ref IS NULL AND @expected_start_from_ref IS NULL))
                            AND (BINARY backlog_state = BINARY @expected_backlog_state OR (backlog_state IS NULL AND @expected_backlog_state IS NULL))
                            AND (BINARY effort = BINARY @expected_effort OR (effort IS NULL AND @expected_effort IS NULL))
                            AND (BINARY owner = BINARY @expected_owner OR (owner IS NULL AND @expected_owner IS NULL))
                            AND (BINARY target_version = BINARY @expected_target_version OR (target_version IS NULL AND @expected_target_version IS NULL))
                            AND (due_utc = @expected_due_utc OR (due_utc IS NULL AND @expected_due_utc IS NULL))
                            AND (BINARY parent_objective_id = BINARY @expected_parent_objective_id OR (parent_objective_id IS NULL AND @expected_parent_objective_id IS NULL))
                            AND (BINARY blocked_by_objective_ids_json = BINARY @expected_blocked_by_objective_ids_json OR (blocked_by_objective_ids_json IS NULL AND @expected_blocked_by_objective_ids_json IS NULL))
                            AND (BINARY refinement_summary = BINARY @expected_refinement_summary OR (refinement_summary IS NULL AND @expected_refinement_summary IS NULL))
                            AND (BINARY preparation_json = BINARY @expected_preparation_json OR (preparation_json IS NULL AND @expected_preparation_json IS NULL))
                            AND (BINARY suggested_pipeline_id = BINARY @expected_suggested_pipeline_id OR (suggested_pipeline_id IS NULL AND @expected_suggested_pipeline_id IS NULL))
                            AND (BINARY suggested_playbooks_json = BINARY @expected_suggested_playbooks_json OR (suggested_playbooks_json IS NULL AND @expected_suggested_playbooks_json IS NULL))
                            AND (BINARY tags_json = BINARY @expected_tags_json OR (tags_json IS NULL AND @expected_tags_json IS NULL))
                            AND (BINARY acceptance_criteria_json = BINARY @expected_acceptance_criteria_json OR (acceptance_criteria_json IS NULL AND @expected_acceptance_criteria_json IS NULL))
                            AND (BINARY non_goals_json = BINARY @expected_non_goals_json OR (non_goals_json IS NULL AND @expected_non_goals_json IS NULL))
                            AND (BINARY rollout_constraints_json = BINARY @expected_rollout_constraints_json OR (rollout_constraints_json IS NULL AND @expected_rollout_constraints_json IS NULL))
                            AND (BINARY evidence_links_json = BINARY @expected_evidence_links_json OR (evidence_links_json IS NULL AND @expected_evidence_links_json IS NULL))
                            AND (BINARY fleet_ids_json = BINARY @expected_fleet_ids_json OR (fleet_ids_json IS NULL AND @expected_fleet_ids_json IS NULL))
                            AND (BINARY vessel_ids_json = BINARY @expected_vessel_ids_json OR (vessel_ids_json IS NULL AND @expected_vessel_ids_json IS NULL))
                            AND (BINARY planning_session_ids_json = BINARY @expected_planning_session_ids_json OR (planning_session_ids_json IS NULL AND @expected_planning_session_ids_json IS NULL))
                            AND (BINARY refinement_session_ids_json = BINARY @expected_refinement_session_ids_json OR (refinement_session_ids_json IS NULL AND @expected_refinement_session_ids_json IS NULL))
                            AND (BINARY voyage_ids_json = BINARY @expected_voyage_ids_json OR (voyage_ids_json IS NULL AND @expected_voyage_ids_json IS NULL))
                            AND (BINARY mission_ids_json = BINARY @expected_mission_ids_json OR (mission_ids_json IS NULL AND @expected_mission_ids_json IS NULL))
                            AND (BINARY check_run_ids_json = BINARY @expected_check_run_ids_json OR (check_run_ids_json IS NULL AND @expected_check_run_ids_json IS NULL))
                            AND (BINARY release_ids_json = BINARY @expected_release_ids_json OR (release_ids_json IS NULL AND @expected_release_ids_json IS NULL))
                            AND (BINARY deployment_ids_json = BINARY @expected_deployment_ids_json OR (deployment_ids_json IS NULL AND @expected_deployment_ids_json IS NULL))
                            AND (BINARY incident_ids_json = BINARY @expected_incident_ids_json OR (incident_ids_json IS NULL AND @expected_incident_ids_json IS NULL))
                            AND (BINARY source_provider = BINARY @expected_source_provider OR (source_provider IS NULL AND @expected_source_provider IS NULL))
                            AND (BINARY source_type = BINARY @expected_source_type OR (source_type IS NULL AND @expected_source_type IS NULL))
                            AND (BINARY source_id = BINARY @expected_source_id OR (source_id IS NULL AND @expected_source_id IS NULL))
                            AND (BINARY source_url = BINARY @expected_source_url OR (source_url IS NULL AND @expected_source_url IS NULL))
                            AND (source_updated_utc = @expected_source_updated_utc OR (source_updated_utc IS NULL AND @expected_source_updated_utc IS NULL))
                            AND (created_utc = @expected_created_utc OR (created_utc IS NULL AND @expected_created_utc IS NULL))
                            AND (last_update_utc = @expected_last_update_utc OR (last_update_utc IS NULL AND @expected_last_update_utc IS NULL))
                            AND (completed_utc = @expected_completed_utc OR (completed_utc IS NULL AND @expected_completed_utc IS NULL));";
                    BindObjective(cmd, objective);
                    using (MySqlCommand expectedCommand = conn.CreateCommand())
                    {
                        BindObjective(expectedCommand, expected);
                        foreach (System.Data.Common.DbParameter parameter in expectedCommand.Parameters)
                        {
                            System.Data.Common.DbParameter copy = cmd.CreateParameter();
                            copy.ParameterName = "@expected_" + parameter.ParameterName.TrimStart('@');
                            string column = parameter.ParameterName.TrimStart('@');
                            if (!expected.StoredConcurrencyValues.TryGetValue(column, out object? stored))
                                throw new InvalidOperationException("objective_expected_stored_column_missing: " + column);
                            copy.Value = stored;
                            copy.DbType = parameter.DbType;
                            cmd.Parameters.Add(copy);
                        }
                    }

                    return await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false) == 1;
                }
            }

        }

        /// <inheritdoc />
        public async Task<Objective?> ReadAsync(string id, CancellationToken token = default)
        {
            if (String.IsNullOrWhiteSpace(id)) throw new ArgumentNullException(nameof(id));
            return await ReadInternalAsync(
                "SELECT * FROM objectives WHERE id = @id;",
                cmd => StoredValueBinder.Value(cmd, "@id", id),
                token).ConfigureAwait(false);
        }

        /// <inheritdoc />
        public async Task<Objective?> ReadAsync(string tenantId, string id, CancellationToken token = default)
        {
            if (String.IsNullOrWhiteSpace(tenantId)) throw new ArgumentNullException(nameof(tenantId));
            if (String.IsNullOrWhiteSpace(id)) throw new ArgumentNullException(nameof(id));
            return await ReadInternalAsync(
                "SELECT * FROM objectives WHERE tenant_id = @tenant_id AND id = @id;",
                cmd =>
                {
                    StoredValueBinder.Value(cmd, "@tenant_id", tenantId);
                    StoredValueBinder.Value(cmd, "@id", id);
                },
                token).ConfigureAwait(false);
        }

        /// <inheritdoc />
        public async Task<Objective?> ReadAsync(string tenantId, string userId, string id, CancellationToken token = default)
        {
            if (String.IsNullOrWhiteSpace(tenantId)) throw new ArgumentNullException(nameof(tenantId));
            if (String.IsNullOrWhiteSpace(userId)) throw new ArgumentNullException(nameof(userId));
            if (String.IsNullOrWhiteSpace(id)) throw new ArgumentNullException(nameof(id));
            return await ReadInternalAsync(
                "SELECT * FROM objectives WHERE tenant_id = @tenant_id AND user_id = @user_id AND id = @id;",
                cmd =>
                {
                    StoredValueBinder.Value(cmd, "@tenant_id", tenantId);
                    StoredValueBinder.Value(cmd, "@user_id", userId);
                    StoredValueBinder.Value(cmd, "@id", id);
                },
                token).ConfigureAwait(false);
        }

        /// <inheritdoc />
        public async Task DeleteAsync(string id, CancellationToken token = default)
        {
            if (String.IsNullOrWhiteSpace(id)) throw new ArgumentNullException(nameof(id));
            await ExecuteDeleteAsync(
                "DELETE FROM objectives WHERE id = @id;",
                cmd => StoredValueBinder.Value(cmd, "@id", id),
                token).ConfigureAwait(false);
        }

        /// <inheritdoc />
        public async Task DeleteAsync(string tenantId, string id, CancellationToken token = default)
        {
            if (String.IsNullOrWhiteSpace(tenantId)) throw new ArgumentNullException(nameof(tenantId));
            if (String.IsNullOrWhiteSpace(id)) throw new ArgumentNullException(nameof(id));
            await ExecuteDeleteAsync(
                "DELETE FROM objectives WHERE tenant_id = @tenant_id AND id = @id;",
                cmd =>
                {
                    StoredValueBinder.Value(cmd, "@tenant_id", tenantId);
                    StoredValueBinder.Value(cmd, "@id", id);
                },
                token).ConfigureAwait(false);
        }

        /// <inheritdoc />
        public async Task<List<Objective>> EnumerateAsync(CancellationToken token = default)
        {
            return await EnumerateInternalAsync(
                "SELECT * FROM objectives ORDER BY `rank` ASC, priority ASC, last_update_utc DESC;",
                null,
                token).ConfigureAwait(false);
        }

        /// <inheritdoc />
        public async Task<List<Objective>> EnumerateAsync(string tenantId, CancellationToken token = default)
        {
            if (String.IsNullOrWhiteSpace(tenantId)) throw new ArgumentNullException(nameof(tenantId));
            return await EnumerateInternalAsync(
                "SELECT * FROM objectives WHERE tenant_id = @tenant_id ORDER BY `rank` ASC, priority ASC, last_update_utc DESC;",
                cmd => StoredValueBinder.Value(cmd, "@tenant_id", tenantId),
                token).ConfigureAwait(false);
        }

        /// <inheritdoc />
        public async Task<List<Objective>> EnumerateAsync(string tenantId, string userId, CancellationToken token = default)
        {
            if (String.IsNullOrWhiteSpace(tenantId)) throw new ArgumentNullException(nameof(tenantId));
            if (String.IsNullOrWhiteSpace(userId)) throw new ArgumentNullException(nameof(userId));
            return await EnumerateInternalAsync(
                "SELECT * FROM objectives WHERE tenant_id = @tenant_id AND user_id = @user_id ORDER BY `rank` ASC, priority ASC, last_update_utc DESC;",
                cmd =>
                {
                    StoredValueBinder.Value(cmd, "@tenant_id", tenantId);
                    StoredValueBinder.Value(cmd, "@user_id", userId);
                },
                token).ConfigureAwait(false);
        }

        /// <inheritdoc />
        public async Task<bool> ExistsAnyAsync(CancellationToken token = default)
        {
            using (MySqlConnection conn = new MySqlConnection(_ConnectionString))
            {
                await conn.OpenAsync(token).ConfigureAwait(false);
                using (MySqlCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "SELECT 1 FROM objectives LIMIT 1;";
                    object? result = await cmd.ExecuteScalarAsync(token).ConfigureAwait(false);
                    return result != null && result != DBNull.Value;
                }
            }
        }

        /// <inheritdoc />
        public async Task<bool> ExistsAsync(string id, CancellationToken token = default)
        {
            if (String.IsNullOrWhiteSpace(id)) throw new ArgumentNullException(nameof(id));
            using (MySqlConnection conn = new MySqlConnection(_ConnectionString))
            {
                await conn.OpenAsync(token).ConfigureAwait(false);
                using (MySqlCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "SELECT COUNT(*) FROM objectives WHERE id = @id;";
                    StoredValueBinder.Value(cmd, "@id", id);
                    long count = Convert.ToInt64(await cmd.ExecuteScalarAsync(token).ConfigureAwait(false) ?? 0L);
                    return count > 0;
                }
            }
        }

        private async Task<Objective?> ReadInternalAsync(string sql, Action<MySqlCommand> parameterize, CancellationToken token)
        {
            using (MySqlConnection conn = new MySqlConnection(_ConnectionString))
            {
                await conn.OpenAsync(token).ConfigureAwait(false);
                using (MySqlCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = sql;
                    parameterize(cmd);
                    using (MySqlDataReader reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false))
                    {
                        if (await reader.ReadAsync(token).ConfigureAwait(false))
                            return ObjectiveColumns.Read(reader, MysqlDatabaseDriver.StoredValues);
                    }
                }
            }

            return null;
        }

        private async Task<List<Objective>> EnumerateInternalAsync(string sql, Action<MySqlCommand>? parameterize, CancellationToken token)
        {
            List<Objective> results = new List<Objective>();
            using (MySqlConnection conn = new MySqlConnection(_ConnectionString))
            {
                await conn.OpenAsync(token).ConfigureAwait(false);
                using (MySqlCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = sql;
                    parameterize?.Invoke(cmd);
                    using (MySqlDataReader reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false))
                    {
                        results.AddRange(await ObjectivePersistenceHelper.ReadRowsAsync(
                            reader, () => ObjectiveColumns.Read(reader, MysqlDatabaseDriver.StoredValues), _Logging, token).ConfigureAwait(false));
                    }
                }
            }

            return results;
        }

        private async Task ExecuteDeleteAsync(string sql, Action<MySqlCommand> parameterize, CancellationToken token)
        {
            using (MySqlConnection conn = new MySqlConnection(_ConnectionString))
            {
                await conn.OpenAsync(token).ConfigureAwait(false);
                using (MySqlCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = sql;
                    parameterize(cmd);
                    await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                }
            }
        }

        private static void BindObjective(MySqlCommand cmd, Objective objective)
        {
            objective.NormalizeTenancy();

            ObjectiveColumns.Write(MysqlDatabaseDriver.StoredBinder.For(cmd, "objectives"), objective);
        }
    }
}
