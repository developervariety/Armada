namespace Armada.Core.Database.SqlServer.Implementations
{
    using System;
    using System.Collections.Generic;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Data.SqlClient;
    using Armada.Core.Database.Interfaces;
    using Armada.Core.Enums;
    using Armada.Core.Models;

    /// <summary>
    /// SQL Server implementation of normalized objective persistence.
    /// </summary>
    public class ObjectiveMethods : IObjectiveMethods
    {
        private readonly SqlServerDatabaseDriver _Driver;
        private readonly SyslogLogging.LoggingModule _Logging;

        /// <summary>
        /// Initializes a new instance of the <see cref="ObjectiveMethods"/> class.
        /// </summary>
        public ObjectiveMethods(SqlServerDatabaseDriver driver, Settings.DatabaseSettings settings, SyslogLogging.LoggingModule logging)
        {
            _Driver = driver ?? throw new ArgumentNullException(nameof(driver));
            _Logging = logging ?? throw new ArgumentNullException(nameof(logging));
        }

        /// <inheritdoc />
        public async Task<Objective> CreateAsync(Objective objective, CancellationToken token = default)
        {
            if (objective == null) throw new ArgumentNullException(nameof(objective));
            using (SqlConnection conn = new SqlConnection(_Driver.ConnectionString))
            {
                await conn.OpenAsync(token).ConfigureAwait(false);
                using (SqlCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = @"INSERT INTO objectives
                        (id, tenant_id, user_id, title, description, status, kind, category, priority, rank, auto_dispatch_enabled, start_from_ref, backlog_state, effort, owner, target_version, due_utc, parent_objective_id, blocked_by_objective_ids_json, refinement_summary, preparation_json, suggested_pipeline_id, suggested_playbooks_json, tags_json, acceptance_criteria_json, non_goals_json, rollout_constraints_json, evidence_links_json, fleet_ids_json, vessel_ids_json, planning_session_ids_json, refinement_session_ids_json, voyage_ids_json, mission_ids_json, check_run_ids_json, release_ids_json, deployment_ids_json, incident_ids_json, source_provider, source_type, source_id, source_url, source_updated_utc, created_utc, last_update_utc, completed_utc)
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
            using (SqlConnection conn = new SqlConnection(_Driver.ConnectionString))
            {
                await conn.OpenAsync(token).ConfigureAwait(false);
                using (SqlCommand cmd = conn.CreateCommand())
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
                        rank = @rank,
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
            using (SqlConnection conn = new SqlConnection(_Driver.ConnectionString))
            {
                await conn.OpenAsync(token).ConfigureAwait(false);
                using (SqlCommand cmd = conn.CreateCommand())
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
                        rank = @rank,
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
                            AND (CONVERT(varbinary(max), tenant_id) = CONVERT(varbinary(max), @expected_tenant_id) OR (tenant_id IS NULL AND @expected_tenant_id IS NULL))
                            AND (CONVERT(varbinary(max), user_id) = CONVERT(varbinary(max), @expected_user_id) OR (user_id IS NULL AND @expected_user_id IS NULL))
                            AND (CONVERT(varbinary(max), title) = CONVERT(varbinary(max), @expected_title) OR (title IS NULL AND @expected_title IS NULL))
                            AND (CONVERT(varbinary(max), description) = CONVERT(varbinary(max), @expected_description) OR (description IS NULL AND @expected_description IS NULL))
                            AND (CONVERT(varbinary(max), status) = CONVERT(varbinary(max), @expected_status) OR (status IS NULL AND @expected_status IS NULL))
                            AND (CONVERT(varbinary(max), kind) = CONVERT(varbinary(max), @expected_kind) OR (kind IS NULL AND @expected_kind IS NULL))
                            AND (CONVERT(varbinary(max), category) = CONVERT(varbinary(max), @expected_category) OR (category IS NULL AND @expected_category IS NULL))
                            AND (CONVERT(varbinary(max), priority) = CONVERT(varbinary(max), @expected_priority) OR (priority IS NULL AND @expected_priority IS NULL))
                            AND (rank = @expected_rank OR (rank IS NULL AND @expected_rank IS NULL))
                            AND (auto_dispatch_enabled = @expected_auto_dispatch_enabled OR (auto_dispatch_enabled IS NULL AND @expected_auto_dispatch_enabled IS NULL))
                            AND (CONVERT(varbinary(max), start_from_ref) = CONVERT(varbinary(max), @expected_start_from_ref) OR (start_from_ref IS NULL AND @expected_start_from_ref IS NULL))
                            AND (CONVERT(varbinary(max), backlog_state) = CONVERT(varbinary(max), @expected_backlog_state) OR (backlog_state IS NULL AND @expected_backlog_state IS NULL))
                            AND (CONVERT(varbinary(max), effort) = CONVERT(varbinary(max), @expected_effort) OR (effort IS NULL AND @expected_effort IS NULL))
                            AND (CONVERT(varbinary(max), owner) = CONVERT(varbinary(max), @expected_owner) OR (owner IS NULL AND @expected_owner IS NULL))
                            AND (CONVERT(varbinary(max), target_version) = CONVERT(varbinary(max), @expected_target_version) OR (target_version IS NULL AND @expected_target_version IS NULL))
                            AND (due_utc = @expected_due_utc OR (due_utc IS NULL AND @expected_due_utc IS NULL))
                            AND (CONVERT(varbinary(max), parent_objective_id) = CONVERT(varbinary(max), @expected_parent_objective_id) OR (parent_objective_id IS NULL AND @expected_parent_objective_id IS NULL))
                            AND (CONVERT(varbinary(max), blocked_by_objective_ids_json) = CONVERT(varbinary(max), @expected_blocked_by_objective_ids_json) OR (blocked_by_objective_ids_json IS NULL AND @expected_blocked_by_objective_ids_json IS NULL))
                            AND (CONVERT(varbinary(max), refinement_summary) = CONVERT(varbinary(max), @expected_refinement_summary) OR (refinement_summary IS NULL AND @expected_refinement_summary IS NULL))
                            AND (CONVERT(varbinary(max), preparation_json) = CONVERT(varbinary(max), @expected_preparation_json) OR (preparation_json IS NULL AND @expected_preparation_json IS NULL))
                            AND (CONVERT(varbinary(max), suggested_pipeline_id) = CONVERT(varbinary(max), @expected_suggested_pipeline_id) OR (suggested_pipeline_id IS NULL AND @expected_suggested_pipeline_id IS NULL))
                            AND (CONVERT(varbinary(max), suggested_playbooks_json) = CONVERT(varbinary(max), @expected_suggested_playbooks_json) OR (suggested_playbooks_json IS NULL AND @expected_suggested_playbooks_json IS NULL))
                            AND (CONVERT(varbinary(max), tags_json) = CONVERT(varbinary(max), @expected_tags_json) OR (tags_json IS NULL AND @expected_tags_json IS NULL))
                            AND (CONVERT(varbinary(max), acceptance_criteria_json) = CONVERT(varbinary(max), @expected_acceptance_criteria_json) OR (acceptance_criteria_json IS NULL AND @expected_acceptance_criteria_json IS NULL))
                            AND (CONVERT(varbinary(max), non_goals_json) = CONVERT(varbinary(max), @expected_non_goals_json) OR (non_goals_json IS NULL AND @expected_non_goals_json IS NULL))
                            AND (CONVERT(varbinary(max), rollout_constraints_json) = CONVERT(varbinary(max), @expected_rollout_constraints_json) OR (rollout_constraints_json IS NULL AND @expected_rollout_constraints_json IS NULL))
                            AND (CONVERT(varbinary(max), evidence_links_json) = CONVERT(varbinary(max), @expected_evidence_links_json) OR (evidence_links_json IS NULL AND @expected_evidence_links_json IS NULL))
                            AND (CONVERT(varbinary(max), fleet_ids_json) = CONVERT(varbinary(max), @expected_fleet_ids_json) OR (fleet_ids_json IS NULL AND @expected_fleet_ids_json IS NULL))
                            AND (CONVERT(varbinary(max), vessel_ids_json) = CONVERT(varbinary(max), @expected_vessel_ids_json) OR (vessel_ids_json IS NULL AND @expected_vessel_ids_json IS NULL))
                            AND (CONVERT(varbinary(max), planning_session_ids_json) = CONVERT(varbinary(max), @expected_planning_session_ids_json) OR (planning_session_ids_json IS NULL AND @expected_planning_session_ids_json IS NULL))
                            AND (CONVERT(varbinary(max), refinement_session_ids_json) = CONVERT(varbinary(max), @expected_refinement_session_ids_json) OR (refinement_session_ids_json IS NULL AND @expected_refinement_session_ids_json IS NULL))
                            AND (CONVERT(varbinary(max), voyage_ids_json) = CONVERT(varbinary(max), @expected_voyage_ids_json) OR (voyage_ids_json IS NULL AND @expected_voyage_ids_json IS NULL))
                            AND (CONVERT(varbinary(max), mission_ids_json) = CONVERT(varbinary(max), @expected_mission_ids_json) OR (mission_ids_json IS NULL AND @expected_mission_ids_json IS NULL))
                            AND (CONVERT(varbinary(max), check_run_ids_json) = CONVERT(varbinary(max), @expected_check_run_ids_json) OR (check_run_ids_json IS NULL AND @expected_check_run_ids_json IS NULL))
                            AND (CONVERT(varbinary(max), release_ids_json) = CONVERT(varbinary(max), @expected_release_ids_json) OR (release_ids_json IS NULL AND @expected_release_ids_json IS NULL))
                            AND (CONVERT(varbinary(max), deployment_ids_json) = CONVERT(varbinary(max), @expected_deployment_ids_json) OR (deployment_ids_json IS NULL AND @expected_deployment_ids_json IS NULL))
                            AND (CONVERT(varbinary(max), incident_ids_json) = CONVERT(varbinary(max), @expected_incident_ids_json) OR (incident_ids_json IS NULL AND @expected_incident_ids_json IS NULL))
                            AND (CONVERT(varbinary(max), source_provider) = CONVERT(varbinary(max), @expected_source_provider) OR (source_provider IS NULL AND @expected_source_provider IS NULL))
                            AND (CONVERT(varbinary(max), source_type) = CONVERT(varbinary(max), @expected_source_type) OR (source_type IS NULL AND @expected_source_type IS NULL))
                            AND (CONVERT(varbinary(max), source_id) = CONVERT(varbinary(max), @expected_source_id) OR (source_id IS NULL AND @expected_source_id IS NULL))
                            AND (CONVERT(varbinary(max), source_url) = CONVERT(varbinary(max), @expected_source_url) OR (source_url IS NULL AND @expected_source_url IS NULL))
                            AND (source_updated_utc = @expected_source_updated_utc OR (source_updated_utc IS NULL AND @expected_source_updated_utc IS NULL))
                            AND (created_utc = @expected_created_utc OR (created_utc IS NULL AND @expected_created_utc IS NULL))
                            AND (last_update_utc = @expected_last_update_utc OR (last_update_utc IS NULL AND @expected_last_update_utc IS NULL))
                            AND (completed_utc = @expected_completed_utc OR (completed_utc IS NULL AND @expected_completed_utc IS NULL));";
                    BindObjective(cmd, objective);
                    using (SqlCommand expectedCommand = conn.CreateCommand())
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
                "SELECT TOP 1 * FROM objectives WHERE id = @id;",
                cmd => StoredValueBinder.Value(cmd, "@id", id),
                token).ConfigureAwait(false);
        }

        /// <inheritdoc />
        public async Task<Objective?> ReadAsync(string tenantId, string id, CancellationToken token = default)
        {
            if (String.IsNullOrWhiteSpace(tenantId)) throw new ArgumentNullException(nameof(tenantId));
            if (String.IsNullOrWhiteSpace(id)) throw new ArgumentNullException(nameof(id));
            return await ReadInternalAsync(
                "SELECT TOP 1 * FROM objectives WHERE tenant_id = @tenant_id AND id = @id;",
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
                "SELECT TOP 1 * FROM objectives WHERE tenant_id = @tenant_id AND user_id = @user_id AND id = @id;",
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
            await ClearParentObjectiveReferencesAsync(id, null, token).ConfigureAwait(false);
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
            await ClearParentObjectiveReferencesAsync(id, tenantId, token).ConfigureAwait(false);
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
                "SELECT * FROM objectives ORDER BY rank ASC, priority ASC, last_update_utc DESC;",
                null,
                token).ConfigureAwait(false);
        }

        /// <inheritdoc />
        public async Task<List<Objective>> EnumerateAsync(string tenantId, CancellationToken token = default)
        {
            if (String.IsNullOrWhiteSpace(tenantId)) throw new ArgumentNullException(nameof(tenantId));
            return await EnumerateInternalAsync(
                "SELECT * FROM objectives WHERE tenant_id = @tenant_id ORDER BY rank ASC, priority ASC, last_update_utc DESC;",
                cmd => StoredValueBinder.Value(cmd, "@tenant_id", tenantId),
                token).ConfigureAwait(false);
        }

        /// <inheritdoc />
        public async Task<List<Objective>> EnumerateAsync(string tenantId, string userId, CancellationToken token = default)
        {
            if (String.IsNullOrWhiteSpace(tenantId)) throw new ArgumentNullException(nameof(tenantId));
            if (String.IsNullOrWhiteSpace(userId)) throw new ArgumentNullException(nameof(userId));
            return await EnumerateInternalAsync(
                "SELECT * FROM objectives WHERE tenant_id = @tenant_id AND user_id = @user_id ORDER BY rank ASC, priority ASC, last_update_utc DESC;",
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
            using (SqlConnection conn = new SqlConnection(_Driver.ConnectionString))
            {
                await conn.OpenAsync(token).ConfigureAwait(false);
                using (SqlCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "SELECT TOP 1 1 FROM objectives;";
                    object? result = await cmd.ExecuteScalarAsync(token).ConfigureAwait(false);
                    return result != null && result != DBNull.Value;
                }
            }
        }

        /// <inheritdoc />
        public async Task<bool> ExistsAsync(string id, CancellationToken token = default)
        {
            if (String.IsNullOrWhiteSpace(id)) throw new ArgumentNullException(nameof(id));
            using (SqlConnection conn = new SqlConnection(_Driver.ConnectionString))
            {
                await conn.OpenAsync(token).ConfigureAwait(false);
                using (SqlCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "SELECT COUNT(*) FROM objectives WHERE id = @id;";
                    StoredValueBinder.Value(cmd, "@id", id);
                    long count = Convert.ToInt64(await cmd.ExecuteScalarAsync(token).ConfigureAwait(false) ?? 0L);
                    return count > 0;
                }
            }
        }

        private async Task<Objective?> ReadInternalAsync(string sql, Action<SqlCommand> parameterize, CancellationToken token)
        {
            using (SqlConnection conn = new SqlConnection(_Driver.ConnectionString))
            {
                await conn.OpenAsync(token).ConfigureAwait(false);
                using (SqlCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = sql;
                    parameterize(cmd);
                    using (SqlDataReader reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false))
                    {
                        if (await reader.ReadAsync(token).ConfigureAwait(false))
                            return ObjectiveColumns.Read(reader, SqlServerDatabaseDriver.StoredValues);
                    }
                }
            }

            return null;
        }

        private async Task<List<Objective>> EnumerateInternalAsync(string sql, Action<SqlCommand>? parameterize, CancellationToken token)
        {
            List<Objective> results = new List<Objective>();
            using (SqlConnection conn = new SqlConnection(_Driver.ConnectionString))
            {
                await conn.OpenAsync(token).ConfigureAwait(false);
                using (SqlCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = sql;
                    parameterize?.Invoke(cmd);
                    using (SqlDataReader reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false))
                    {
                        results.AddRange(await ObjectivePersistenceHelper.ReadRowsAsync(
                            reader, () => ObjectiveColumns.Read(reader, SqlServerDatabaseDriver.StoredValues), _Logging, token).ConfigureAwait(false));
                    }
                }
            }

            return results;
        }

        private async Task ClearParentObjectiveReferencesAsync(string id, string? tenantId, CancellationToken token)
        {
            using (SqlConnection conn = new SqlConnection(_Driver.ConnectionString))
            {
                await conn.OpenAsync(token).ConfigureAwait(false);
                using (SqlCommand cmd = conn.CreateCommand())
                {
                    if (String.IsNullOrWhiteSpace(tenantId))
                    {
                        cmd.CommandText = "UPDATE objectives SET parent_objective_id = NULL WHERE parent_objective_id = @id;";
                        StoredValueBinder.Value(cmd, "@id", id);
                    }
                    else
                    {
                        cmd.CommandText = "UPDATE objectives SET parent_objective_id = NULL WHERE tenant_id = @tenant_id AND parent_objective_id = @id;";
                        StoredValueBinder.Value(cmd, "@tenant_id", tenantId);
                        StoredValueBinder.Value(cmd, "@id", id);
                    }

                    await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                }
            }
        }

        private async Task ExecuteDeleteAsync(string sql, Action<SqlCommand> parameterize, CancellationToken token)
        {
            using (SqlConnection conn = new SqlConnection(_Driver.ConnectionString))
            {
                await conn.OpenAsync(token).ConfigureAwait(false);
                using (SqlCommand cmd = conn.CreateCommand())
                {
                    cmd.CommandText = sql;
                    parameterize(cmd);
                    await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                }
            }
        }

        private static void BindObjective(SqlCommand cmd, Objective objective)
        {
            objective.NormalizeTenancy();

            ObjectiveColumns.Write(SqlServerDatabaseDriver.StoredBinder.For(cmd, "objectives"), objective);
        }
    }
}
