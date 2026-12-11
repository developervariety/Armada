namespace Armada.Core.Database.SqlServer.Queries
{
    using System.Collections.Generic;
    using Armada.Core.Database;

    /// <summary>
    /// Static class containing all CREATE TABLE and CREATE INDEX DDL statements for the Armada SQL Server schema.
    /// </summary>
    public static class TableQueries
    {
        #region Public-Methods

        /// <summary>
        /// Migration 95: the durable terminal-voyage reconciliation marker on missions. The backfill marks
        /// Failed and Cancelled missions whose failure reason ends, before any previous-reason suffix, in an
        /// unlanded reason code, exactly as TerminalVoyageMissionRule.IsReconciledFailureReason decides.
        /// </summary>
        public static readonly string[] MigrationV95Statements = new string[]
        {
            @"IF COL_LENGTH('missions', 'reconciled_utc') IS NULL ALTER TABLE missions ADD reconciled_utc NVARCHAR(450) NULL;",
            @"IF COL_LENGTH('missions', 'reconciled_reason') IS NULL ALTER TABLE missions ADD reconciled_reason NVARCHAR(64) NULL;",
            @"UPDATE missions SET reconciled_utc = COALESCE(completed_utc, last_update_utc), reconciled_reason = N'terminal_voyage_work_unlanded' WHERE reconciled_utc IS NULL AND status IN (N'Failed', N'Cancelled') AND failure_reason IS NOT NULL AND LEN((CASE WHEN CHARINDEX(N'; previous reason: ' COLLATE Latin1_General_BIN2, failure_reason) > 0 THEN LEFT(failure_reason, CHARINDEX(N'; previous reason: ' COLLATE Latin1_General_BIN2, failure_reason) - 1) ELSE failure_reason END)) > 31 AND RIGHT((CASE WHEN CHARINDEX(N'; previous reason: ' COLLATE Latin1_General_BIN2, failure_reason) > 0 THEN LEFT(failure_reason, CHARINDEX(N'; previous reason: ' COLLATE Latin1_General_BIN2, failure_reason) - 1) ELSE failure_reason END), 31) COLLATE Latin1_General_BIN2 = N'(terminal_voyage_work_unlanded)';",
            @"UPDATE missions SET reconciled_utc = COALESCE(completed_utc, last_update_utc), reconciled_reason = N'terminal_voyage_commit_absent' WHERE reconciled_utc IS NULL AND status IN (N'Failed', N'Cancelled') AND failure_reason IS NOT NULL AND LEN((CASE WHEN CHARINDEX(N'; previous reason: ' COLLATE Latin1_General_BIN2, failure_reason) > 0 THEN LEFT(failure_reason, CHARINDEX(N'; previous reason: ' COLLATE Latin1_General_BIN2, failure_reason) - 1) ELSE failure_reason END)) > 31 AND RIGHT((CASE WHEN CHARINDEX(N'; previous reason: ' COLLATE Latin1_General_BIN2, failure_reason) > 0 THEN LEFT(failure_reason, CHARINDEX(N'; previous reason: ' COLLATE Latin1_General_BIN2, failure_reason) - 1) ELSE failure_reason END), 31) COLLATE Latin1_General_BIN2 = N'(terminal_voyage_commit_absent)';",
            @"UPDATE missions SET reconciled_utc = COALESCE(completed_utc, last_update_utc), reconciled_reason = N'terminal_voyage_no_commit' WHERE reconciled_utc IS NULL AND status IN (N'Failed', N'Cancelled') AND failure_reason IS NOT NULL AND LEN((CASE WHEN CHARINDEX(N'; previous reason: ' COLLATE Latin1_General_BIN2, failure_reason) > 0 THEN LEFT(failure_reason, CHARINDEX(N'; previous reason: ' COLLATE Latin1_General_BIN2, failure_reason) - 1) ELSE failure_reason END)) > 27 AND RIGHT((CASE WHEN CHARINDEX(N'; previous reason: ' COLLATE Latin1_General_BIN2, failure_reason) > 0 THEN LEFT(failure_reason, CHARINDEX(N'; previous reason: ' COLLATE Latin1_General_BIN2, failure_reason) - 1) ELSE failure_reason END), 27) COLLATE Latin1_General_BIN2 = N'(terminal_voyage_no_commit)';"
        };

        /// <summary>
        /// Get all schema migrations for the Armada SQL Server database.
        /// </summary>
        /// <returns>List of schema migrations.</returns>
        public static List<SchemaMigration> GetMigrations()
        {
            List<string> initialStatements = new List<string>
            {
                Tenants,
                Users,
                Credentials,
                Fleets,
                Vessels,
                Captains,
                Voyages,
                Missions,
                Docks,
                Signals,
                Events,
                MergeEntries
            };

            foreach (string index in Indexes)
            {
                initialStatements.Add(index);
            }

            return new List<SchemaMigration>
            {
                new SchemaMigration(
                    1,
                    "Initial schema: tenants, users, credentials, fleets, vessels, captains, voyages, missions, docks, signals, events, merge_entries with full multi-tenant support",
                    initialStatements.ToArray()
                ),
                new SchemaMigration(
                    2,
                    "Protected resources and user ownership",
                    @"
                    IF COL_LENGTH('tenants', 'is_protected') IS NULL
                        ALTER TABLE tenants ADD is_protected BIT NOT NULL CONSTRAINT DF_tenants_is_protected DEFAULT 0;
                    IF COL_LENGTH('users', 'is_protected') IS NULL
                        ALTER TABLE users ADD is_protected BIT NOT NULL CONSTRAINT DF_users_is_protected DEFAULT 0;
                    IF COL_LENGTH('credentials', 'is_protected') IS NULL
                        ALTER TABLE credentials ADD is_protected BIT NOT NULL CONSTRAINT DF_credentials_is_protected DEFAULT 0;",
                    @"UPDATE tenants SET is_protected = 1 WHERE id IN ('default', 'ten_system');",
                    @"UPDATE users SET is_protected = 1 WHERE id IN ('default', 'usr_system');",
                    @"UPDATE credentials SET is_protected = 1 WHERE user_id IN ('default', 'usr_system');",
                    @"
                    IF COL_LENGTH('fleets', 'user_id') IS NULL ALTER TABLE fleets ADD user_id NVARCHAR(450);
                    IF COL_LENGTH('vessels', 'user_id') IS NULL ALTER TABLE vessels ADD user_id NVARCHAR(450);
                    IF COL_LENGTH('captains', 'user_id') IS NULL ALTER TABLE captains ADD user_id NVARCHAR(450);
                    IF COL_LENGTH('voyages', 'user_id') IS NULL ALTER TABLE voyages ADD user_id NVARCHAR(450);
                    IF COL_LENGTH('missions', 'user_id') IS NULL ALTER TABLE missions ADD user_id NVARCHAR(450);
                    IF COL_LENGTH('docks', 'user_id') IS NULL ALTER TABLE docks ADD user_id NVARCHAR(450);
                    IF COL_LENGTH('signals', 'user_id') IS NULL ALTER TABLE signals ADD user_id NVARCHAR(450);
                    IF COL_LENGTH('events', 'user_id') IS NULL ALTER TABLE events ADD user_id NVARCHAR(450);
                    IF COL_LENGTH('merge_entries', 'user_id') IS NULL ALTER TABLE merge_entries ADD user_id NVARCHAR(450);",
                    @"UPDATE fleets SET user_id = COALESCE((SELECT TOP 1 u.id FROM users u WHERE u.tenant_id = fleets.tenant_id ORDER BY u.created_utc), 'default') WHERE user_id IS NULL;",
                    @"UPDATE vessels SET user_id = COALESCE((SELECT TOP 1 u.id FROM users u WHERE u.tenant_id = vessels.tenant_id ORDER BY u.created_utc), 'default') WHERE user_id IS NULL;",
                    @"UPDATE captains SET user_id = COALESCE((SELECT TOP 1 u.id FROM users u WHERE u.tenant_id = captains.tenant_id ORDER BY u.created_utc), 'default') WHERE user_id IS NULL;",
                    @"UPDATE voyages SET user_id = COALESCE((SELECT TOP 1 u.id FROM users u WHERE u.tenant_id = voyages.tenant_id ORDER BY u.created_utc), 'default') WHERE user_id IS NULL;",
                    @"UPDATE missions SET user_id = COALESCE((SELECT TOP 1 u.id FROM users u WHERE u.tenant_id = missions.tenant_id ORDER BY u.created_utc), 'default') WHERE user_id IS NULL;",
                    @"UPDATE docks SET user_id = COALESCE((SELECT TOP 1 u.id FROM users u WHERE u.tenant_id = docks.tenant_id ORDER BY u.created_utc), 'default') WHERE user_id IS NULL;",
                    @"UPDATE signals SET user_id = COALESCE((SELECT TOP 1 u.id FROM users u WHERE u.tenant_id = signals.tenant_id ORDER BY u.created_utc), 'default') WHERE user_id IS NULL;",
                    @"UPDATE events SET user_id = COALESCE((SELECT TOP 1 u.id FROM users u WHERE u.tenant_id = events.tenant_id ORDER BY u.created_utc), 'default') WHERE user_id IS NULL;",
                    @"UPDATE merge_entries SET user_id = COALESCE((SELECT TOP 1 u.id FROM users u WHERE u.tenant_id = merge_entries.tenant_id ORDER BY u.created_utc), 'default') WHERE user_id IS NULL;",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = 'FK_fleets_user') ALTER TABLE fleets ADD CONSTRAINT FK_fleets_user FOREIGN KEY (user_id) REFERENCES users(id);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = 'FK_vessels_user') ALTER TABLE vessels ADD CONSTRAINT FK_vessels_user FOREIGN KEY (user_id) REFERENCES users(id);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = 'FK_captains_user') ALTER TABLE captains ADD CONSTRAINT FK_captains_user FOREIGN KEY (user_id) REFERENCES users(id);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = 'FK_voyages_user') ALTER TABLE voyages ADD CONSTRAINT FK_voyages_user FOREIGN KEY (user_id) REFERENCES users(id);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = 'FK_missions_user') ALTER TABLE missions ADD CONSTRAINT FK_missions_user FOREIGN KEY (user_id) REFERENCES users(id);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = 'FK_docks_user') ALTER TABLE docks ADD CONSTRAINT FK_docks_user FOREIGN KEY (user_id) REFERENCES users(id);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = 'FK_signals_user') ALTER TABLE signals ADD CONSTRAINT FK_signals_user FOREIGN KEY (user_id) REFERENCES users(id);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = 'FK_events_user') ALTER TABLE events ADD CONSTRAINT FK_events_user FOREIGN KEY (user_id) REFERENCES users(id);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = 'FK_merge_entries_user') ALTER TABLE merge_entries ADD CONSTRAINT FK_merge_entries_user FOREIGN KEY (user_id) REFERENCES users(id);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'idx_fleets_user') CREATE INDEX idx_fleets_user ON fleets(user_id);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'idx_fleets_tenant_user') CREATE INDEX idx_fleets_tenant_user ON fleets(tenant_id, user_id);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'idx_vessels_user') CREATE INDEX idx_vessels_user ON vessels(user_id);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'idx_vessels_tenant_user') CREATE INDEX idx_vessels_tenant_user ON vessels(tenant_id, user_id);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'idx_captains_user') CREATE INDEX idx_captains_user ON captains(user_id);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'idx_captains_tenant_user') CREATE INDEX idx_captains_tenant_user ON captains(tenant_id, user_id);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'idx_voyages_user') CREATE INDEX idx_voyages_user ON voyages(user_id);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'idx_voyages_tenant_user') CREATE INDEX idx_voyages_tenant_user ON voyages(tenant_id, user_id);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'idx_missions_user') CREATE INDEX idx_missions_user ON missions(user_id);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'idx_missions_tenant_user') CREATE INDEX idx_missions_tenant_user ON missions(tenant_id, user_id);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'idx_docks_user') CREATE INDEX idx_docks_user ON docks(user_id);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'idx_docks_tenant_user') CREATE INDEX idx_docks_tenant_user ON docks(tenant_id, user_id);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'idx_signals_user') CREATE INDEX idx_signals_user ON signals(user_id);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'idx_signals_tenant_user') CREATE INDEX idx_signals_tenant_user ON signals(tenant_id, user_id);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'idx_events_user') CREATE INDEX idx_events_user ON events(user_id);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'idx_events_tenant_user') CREATE INDEX idx_events_tenant_user ON events(tenant_id, user_id);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'idx_merge_entries_user') CREATE INDEX idx_merge_entries_user ON merge_entries(user_id);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'idx_merge_entries_tenant_user') CREATE INDEX idx_merge_entries_tenant_user ON merge_entries(tenant_id, user_id);"
                ),
                new SchemaMigration(
                    3,
                    "Operational tenant foreign keys",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = 'FK_fleets_tenant') ALTER TABLE fleets ADD CONSTRAINT FK_fleets_tenant FOREIGN KEY (tenant_id) REFERENCES tenants(id);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = 'FK_vessels_tenant') ALTER TABLE vessels ADD CONSTRAINT FK_vessels_tenant FOREIGN KEY (tenant_id) REFERENCES tenants(id);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = 'FK_captains_tenant') ALTER TABLE captains ADD CONSTRAINT FK_captains_tenant FOREIGN KEY (tenant_id) REFERENCES tenants(id);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = 'FK_voyages_tenant') ALTER TABLE voyages ADD CONSTRAINT FK_voyages_tenant FOREIGN KEY (tenant_id) REFERENCES tenants(id);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = 'FK_missions_tenant') ALTER TABLE missions ADD CONSTRAINT FK_missions_tenant FOREIGN KEY (tenant_id) REFERENCES tenants(id);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = 'FK_docks_tenant') ALTER TABLE docks ADD CONSTRAINT FK_docks_tenant FOREIGN KEY (tenant_id) REFERENCES tenants(id);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = 'FK_signals_tenant') ALTER TABLE signals ADD CONSTRAINT FK_signals_tenant FOREIGN KEY (tenant_id) REFERENCES tenants(id);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = 'FK_events_tenant') ALTER TABLE events ADD CONSTRAINT FK_events_tenant FOREIGN KEY (tenant_id) REFERENCES tenants(id);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = 'FK_merge_entries_tenant') ALTER TABLE merge_entries ADD CONSTRAINT FK_merge_entries_tenant FOREIGN KEY (tenant_id) REFERENCES tenants(id);"
                ),
                new SchemaMigration(
                    4,
                    "Add tenant admin role to users",
                    @"
                    IF COL_LENGTH('users', 'is_tenant_admin') IS NULL
                        ALTER TABLE users ADD is_tenant_admin BIT NOT NULL CONSTRAINT DF_users_is_tenant_admin DEFAULT 0;",
                    @"UPDATE users SET is_tenant_admin = 1 WHERE is_admin = 1;"
                ),
                new SchemaMigration(
                    5,
                    "Add enable_model_context and model_context to vessels",
                    @"
                    IF COL_LENGTH('vessels', 'enable_model_context') IS NULL
                        ALTER TABLE vessels ADD enable_model_context BIT NOT NULL CONSTRAINT DF_vessels_enable_model_context DEFAULT 1;",
                    @"
                    IF COL_LENGTH('vessels', 'model_context') IS NULL
                        ALTER TABLE vessels ADD model_context NVARCHAR(MAX);"
                ),
                new SchemaMigration(
                    6,
                    "Add system_instructions to captains",
                    @"
                    IF COL_LENGTH('captains', 'system_instructions') IS NULL
                        ALTER TABLE captains ADD system_instructions NVARCHAR(MAX);"
                ),
                new SchemaMigration(
                    7,
                    "Add prompt_templates table",
                    @"
                    IF NOT EXISTS (SELECT 1 FROM sys.tables WHERE name = 'prompt_templates')
                    CREATE TABLE prompt_templates (
                        id NVARCHAR(450) NOT NULL PRIMARY KEY,
                        tenant_id NVARCHAR(450),
                        name NVARCHAR(450) NOT NULL,
                        description NVARCHAR(MAX),
                        category NVARCHAR(450) NOT NULL DEFAULT 'mission',
                        content NVARCHAR(MAX) NOT NULL,
                        is_built_in BIT NOT NULL DEFAULT 0,
                        active BIT NOT NULL DEFAULT 1,
                        created_utc NVARCHAR(450) NOT NULL,
                        last_update_utc NVARCHAR(450) NOT NULL,
                        CONSTRAINT FK_prompt_templates_tenant FOREIGN KEY (tenant_id) REFERENCES tenants(id)
                    );",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'idx_prompt_templates_tenant_name') CREATE UNIQUE INDEX idx_prompt_templates_tenant_name ON prompt_templates(tenant_id, name);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'idx_prompt_templates_category') CREATE INDEX idx_prompt_templates_category ON prompt_templates(category);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'idx_prompt_templates_active') CREATE INDEX idx_prompt_templates_active ON prompt_templates(active);"
                ),
                new SchemaMigration(
                    8,
                    "Add personas table",
                    @"
                    IF NOT EXISTS (SELECT 1 FROM sys.tables WHERE name = 'personas')
                    CREATE TABLE personas (
                        id NVARCHAR(450) NOT NULL PRIMARY KEY,
                        tenant_id NVARCHAR(450),
                        name NVARCHAR(450) NOT NULL,
                        description NVARCHAR(MAX),
                        prompt_template_name NVARCHAR(450) NOT NULL,
                        is_built_in BIT NOT NULL DEFAULT 0,
                        active BIT NOT NULL DEFAULT 1,
                        created_utc NVARCHAR(450) NOT NULL,
                        last_update_utc NVARCHAR(450) NOT NULL,
                        CONSTRAINT FK_personas_tenant FOREIGN KEY (tenant_id) REFERENCES tenants(id)
                    );",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'idx_personas_tenant_name') CREATE UNIQUE INDEX idx_personas_tenant_name ON personas(tenant_id, name);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'idx_personas_active') CREATE INDEX idx_personas_active ON personas(active);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'idx_personas_prompt_template') CREATE INDEX idx_personas_prompt_template ON personas(prompt_template_name);"
                ),
                new SchemaMigration(
                    9,
                    "Add captain persona fields",
                    @"
                    IF COL_LENGTH('captains', 'allowed_personas') IS NULL
                        ALTER TABLE captains ADD allowed_personas NVARCHAR(MAX);",
                    @"
                    IF COL_LENGTH('captains', 'preferred_persona') IS NULL
                        ALTER TABLE captains ADD preferred_persona NVARCHAR(450);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'idx_captains_preferred_persona') CREATE INDEX idx_captains_preferred_persona ON captains(preferred_persona);"
                ),
                new SchemaMigration(
                    10,
                    "Add mission persona and dependency fields",
                    @"
                    IF COL_LENGTH('missions', 'persona') IS NULL
                        ALTER TABLE missions ADD persona NVARCHAR(450);",
                    @"
                    IF COL_LENGTH('missions', 'depends_on_mission_id') IS NULL
                        ALTER TABLE missions ADD depends_on_mission_id NVARCHAR(450);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'idx_missions_persona') CREATE INDEX idx_missions_persona ON missions(persona);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'idx_missions_depends_on') CREATE INDEX idx_missions_depends_on ON missions(depends_on_mission_id);"
                ),
                new SchemaMigration(
                    11,
                    "Add pipelines and pipeline_stages tables",
                    @"
                    IF NOT EXISTS (SELECT 1 FROM sys.tables WHERE name = 'pipelines')
                    CREATE TABLE pipelines (
                        id NVARCHAR(450) NOT NULL PRIMARY KEY,
                        tenant_id NVARCHAR(450),
                        name NVARCHAR(450) NOT NULL,
                        description NVARCHAR(MAX),
                        is_built_in BIT NOT NULL DEFAULT 0,
                        active BIT NOT NULL DEFAULT 1,
                        created_utc NVARCHAR(450) NOT NULL,
                        last_update_utc NVARCHAR(450) NOT NULL,
                        CONSTRAINT FK_pipelines_tenant FOREIGN KEY (tenant_id) REFERENCES tenants(id)
                    );",
                    @"
                    IF NOT EXISTS (SELECT 1 FROM sys.tables WHERE name = 'pipeline_stages')
                    CREATE TABLE pipeline_stages (
                        id NVARCHAR(450) NOT NULL PRIMARY KEY,
                        pipeline_id NVARCHAR(450) NOT NULL,
                        stage_order INT NOT NULL,
                        persona_name NVARCHAR(450) NOT NULL,
                        is_optional BIT NOT NULL DEFAULT 0,
                        description NVARCHAR(MAX),
                        CONSTRAINT FK_pipeline_stages_pipeline FOREIGN KEY (pipeline_id) REFERENCES pipelines(id) ON DELETE CASCADE
                    );",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'idx_pipelines_tenant_name') CREATE UNIQUE INDEX idx_pipelines_tenant_name ON pipelines(tenant_id, name);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'idx_pipelines_active') CREATE INDEX idx_pipelines_active ON pipelines(active);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'idx_pipeline_stages_pipeline') CREATE INDEX idx_pipeline_stages_pipeline ON pipeline_stages(pipeline_id);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'idx_pipeline_stages_order') CREATE UNIQUE INDEX idx_pipeline_stages_order ON pipeline_stages(pipeline_id, stage_order);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'idx_pipeline_stages_persona') CREATE INDEX idx_pipeline_stages_persona ON pipeline_stages(persona_name);",
                    @"
                    IF COL_LENGTH('fleets', 'default_pipeline_id') IS NULL
                        ALTER TABLE fleets ADD default_pipeline_id NVARCHAR(450);",
                    @"
                    IF COL_LENGTH('vessels', 'default_pipeline_id') IS NULL
                        ALTER TABLE vessels ADD default_pipeline_id NVARCHAR(450);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'idx_fleets_default_pipeline') CREATE INDEX idx_fleets_default_pipeline ON fleets(default_pipeline_id);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'idx_vessels_default_pipeline') CREATE INDEX idx_vessels_default_pipeline ON vessels(default_pipeline_id);"
                ),
                new SchemaMigration(
                    12,
                    "Add failure_reason to missions",
                    @"
                    IF COL_LENGTH('missions', 'failure_reason') IS NULL
                        ALTER TABLE missions ADD failure_reason NVARCHAR(MAX);"
                ),
                new SchemaMigration(
                    13,
                    "Add agent_output to missions",
                    @"
                    IF COL_LENGTH('missions', 'agent_output') IS NULL
                        ALTER TABLE missions ADD agent_output NVARCHAR(MAX);"
                ),
                new SchemaMigration(
                    26,
                    "Add model to captains",
                    @"
                    IF COL_LENGTH('captains', 'model') IS NULL
                        ALTER TABLE captains ADD model NVARCHAR(MAX) NULL;"
                ),
                new SchemaMigration(
                    27,
                    "Add total_runtime_ms to missions",
                    @"
                    IF COL_LENGTH('missions', 'total_runtime_ms') IS NULL
                        ALTER TABLE missions ADD total_runtime_ms BIGINT NULL;"
                ),
                new SchemaMigration(
                    28,
                    "Add playbooks and mission/voyage playbook associations",
                    @"
                    IF NOT EXISTS (SELECT 1 FROM sys.tables WHERE name = 'playbooks')
                    CREATE TABLE playbooks (
                        id NVARCHAR(450) NOT NULL PRIMARY KEY,
                        tenant_id NVARCHAR(450),
                        user_id NVARCHAR(450),
                        file_name NVARCHAR(450) NOT NULL,
                        description NVARCHAR(MAX),
                        content NVARCHAR(MAX) NOT NULL,
                        active BIT NOT NULL DEFAULT 1,
                        created_utc NVARCHAR(450) NOT NULL,
                        last_update_utc NVARCHAR(450) NOT NULL,
                        CONSTRAINT FK_playbooks_tenant FOREIGN KEY (tenant_id) REFERENCES tenants(id) ON DELETE CASCADE,
                        CONSTRAINT FK_playbooks_user FOREIGN KEY (user_id) REFERENCES users(id)
                    );",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'idx_playbooks_tenant_file_name') CREATE UNIQUE INDEX idx_playbooks_tenant_file_name ON playbooks(tenant_id, file_name);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'idx_playbooks_tenant') CREATE INDEX idx_playbooks_tenant ON playbooks(tenant_id);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'idx_playbooks_user') CREATE INDEX idx_playbooks_user ON playbooks(user_id);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'idx_playbooks_active') CREATE INDEX idx_playbooks_active ON playbooks(active);",
                    @"
                    IF NOT EXISTS (SELECT 1 FROM sys.tables WHERE name = 'voyage_playbooks')
                    CREATE TABLE voyage_playbooks (
                        voyage_id NVARCHAR(450) NOT NULL,
                        playbook_id NVARCHAR(450) NOT NULL,
                        selection_order INT NOT NULL,
                        delivery_mode NVARCHAR(450) NOT NULL,
                        CONSTRAINT PK_voyage_playbooks PRIMARY KEY (voyage_id, selection_order),
                        CONSTRAINT FK_voyage_playbooks_voyage FOREIGN KEY (voyage_id) REFERENCES voyages(id) ON DELETE CASCADE,
                        CONSTRAINT FK_voyage_playbooks_playbook FOREIGN KEY (playbook_id) REFERENCES playbooks(id) ON DELETE CASCADE
                    );",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'idx_voyage_playbooks_playbook') CREATE INDEX idx_voyage_playbooks_playbook ON voyage_playbooks(playbook_id);",
                    @"
                    IF NOT EXISTS (SELECT 1 FROM sys.tables WHERE name = 'mission_playbook_snapshots')
                    CREATE TABLE mission_playbook_snapshots (
                        mission_id NVARCHAR(450) NOT NULL,
                        selection_order INT NOT NULL,
                        playbook_id NVARCHAR(450),
                        file_name NVARCHAR(450) NOT NULL,
                        description NVARCHAR(MAX),
                        content NVARCHAR(MAX) NOT NULL,
                        delivery_mode NVARCHAR(450) NOT NULL,
                        resolved_path NVARCHAR(MAX),
                        worktree_relative_path NVARCHAR(MAX),
                        source_last_update_utc NVARCHAR(450),
                        CONSTRAINT PK_mission_playbook_snapshots PRIMARY KEY (mission_id, selection_order),
                        CONSTRAINT FK_mission_playbook_snapshots_mission FOREIGN KEY (mission_id) REFERENCES missions(id) ON DELETE CASCADE,
                        CONSTRAINT FK_mission_playbook_snapshots_playbook FOREIGN KEY (playbook_id) REFERENCES playbooks(id) ON DELETE SET NULL
                    );",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'idx_mission_playbook_snapshots_playbook') CREATE INDEX idx_mission_playbook_snapshots_playbook ON mission_playbook_snapshots(playbook_id);"
                ),
                new SchemaMigration(
                    29,
                    "Add prestaged_files JSON column to missions",
                    @"
                    IF COL_LENGTH('missions', 'prestaged_files') IS NULL
                        ALTER TABLE missions ADD prestaged_files NVARCHAR(MAX);"
                ),
                new SchemaMigration(
                    30,
                    "Add protected_paths JSON column to vessels",
                    @"
                    IF COL_LENGTH('vessels', 'protected_paths') IS NULL
                        ALTER TABLE vessels ADD protected_paths NVARCHAR(MAX);"
                ),
                new SchemaMigration(
                    31,
                    "Add preferred_model column to missions",
                    @"
                    IF COL_LENGTH('missions', 'preferred_model') IS NULL
                        ALTER TABLE missions ADD preferred_model NVARCHAR(450);"
                ),
                new SchemaMigration(
                    32,
                    "Add auto_land_predicate JSON column to vessels",
                    @"
                    IF COL_LENGTH('vessels', 'auto_land_predicate') IS NULL
                        ALTER TABLE vessels ADD auto_land_predicate NVARCHAR(MAX);"
                ),
                new SchemaMigration(
                    33,
                    "Add audit columns to merge_entries and calibration counter to vessels",
                    @"
                    IF COL_LENGTH('merge_entries', 'audit_lane') IS NULL
                        ALTER TABLE merge_entries ADD audit_lane NVARCHAR(50);",
                    @"
                    IF COL_LENGTH('merge_entries', 'audit_convention_passed') IS NULL
                        ALTER TABLE merge_entries ADD audit_convention_passed BIT;",
                    @"
                    IF COL_LENGTH('merge_entries', 'audit_convention_notes') IS NULL
                        ALTER TABLE merge_entries ADD audit_convention_notes NVARCHAR(MAX);",
                    @"
                    IF COL_LENGTH('merge_entries', 'audit_critical_trigger') IS NULL
                        ALTER TABLE merge_entries ADD audit_critical_trigger NVARCHAR(MAX);",
                    @"
                    IF COL_LENGTH('merge_entries', 'audit_deep_picked') IS NULL
                        ALTER TABLE merge_entries ADD audit_deep_picked BIT;",
                    @"
                    IF COL_LENGTH('merge_entries', 'audit_deep_completed_utc') IS NULL
                        ALTER TABLE merge_entries ADD audit_deep_completed_utc NVARCHAR(50);",
                    @"
                    IF COL_LENGTH('merge_entries', 'audit_deep_verdict') IS NULL
                        ALTER TABLE merge_entries ADD audit_deep_verdict NVARCHAR(50);",
                    @"
                    IF COL_LENGTH('merge_entries', 'audit_deep_notes') IS NULL
                        ALTER TABLE merge_entries ADD audit_deep_notes NVARCHAR(MAX);",
                    @"
                    IF COL_LENGTH('merge_entries', 'audit_deep_recommended_action') IS NULL
                        ALTER TABLE merge_entries ADD audit_deep_recommended_action NVARCHAR(MAX);",
                    @"
                    IF COL_LENGTH('vessels', 'auto_land_calibration_landed_count') IS NULL
                        ALTER TABLE vessels ADD auto_land_calibration_landed_count INT NOT NULL DEFAULT 0;"
                ),
                new SchemaMigration(
                    34,
                    "Add default_playbooks JSON column to vessels",
                    @"
                    IF COL_LENGTH('vessels', 'default_playbooks') IS NULL
                        ALTER TABLE vessels ADD default_playbooks NVARCHAR(MAX);"
                ),
                new SchemaMigration(
                    35,
                    "Add preferred_model column to pipeline_stages for per-stage model override",
                    @"
                    IF COL_LENGTH('pipeline_stages', 'preferred_model') IS NULL
                        ALTER TABLE pipeline_stages ADD preferred_model NVARCHAR(450);"
                ),
                new SchemaMigration(
                    36,
                    "Add pr_url and pr_base_branch columns to merge_entries for PR-fallback path",
                    @"
                    IF COL_LENGTH('merge_entries', 'pr_url') IS NULL
                        ALTER TABLE merge_entries ADD pr_url NVARCHAR(MAX);",
                    @"
                    IF COL_LENGTH('merge_entries', 'pr_base_branch') IS NULL
                        ALTER TABLE merge_entries ADD pr_base_branch NVARCHAR(450);"
                ),
                new SchemaMigration(
                    38,
                    "Add merge failure classification columns and mission recovery attempts",
                    @"
                    IF COL_LENGTH('merge_entries', 'merge_failure_class') IS NULL
                        ALTER TABLE merge_entries ADD merge_failure_class NVARCHAR(64);",
                    @"
                    IF COL_LENGTH('merge_entries', 'conflicted_files') IS NULL
                        ALTER TABLE merge_entries ADD conflicted_files NVARCHAR(MAX);",
                    @"
                    IF COL_LENGTH('merge_entries', 'merge_failure_summary') IS NULL
                        ALTER TABLE merge_entries ADD merge_failure_summary NVARCHAR(512);",
                    @"
                    IF COL_LENGTH('merge_entries', 'diff_line_count') IS NULL
                        ALTER TABLE merge_entries ADD diff_line_count INT NOT NULL DEFAULT 0;",
                    @"
                    IF COL_LENGTH('missions', 'recovery_attempts') IS NULL
                        ALTER TABLE missions ADD recovery_attempts INT NOT NULL DEFAULT 0;",
                    @"
                    IF COL_LENGTH('missions', 'last_recovery_action_utc') IS NULL
                        ALTER TABLE missions ADD last_recovery_action_utc DATETIME2;"
                ),
                new SchemaMigration(
                    39,
                    "Add runtime_options_json to captains",
                    @"
                    IF COL_LENGTH('captains', 'runtime_options_json') IS NULL
                        ALTER TABLE captains ADD runtime_options_json NVARCHAR(MAX) NULL;"
                ),
                new SchemaMigration(
                    40,
                    "Add a mission id column and a threshold column to vessels",
                    @"
                    IF COL_LENGTH('vessels', 'last_reflection_mission_id') IS NULL
                        ALTER TABLE vessels ADD last_reflection_mission_id NVARCHAR(MAX);",
                    @"
                    IF COL_LENGTH('vessels', 'reflection_threshold') IS NULL
                        ALTER TABLE vessels ADD reflection_threshold INT;"
                ),
                new SchemaMigration(
                    41,
                    "Add a threshold column to vessels",
                    @"
                    IF COL_LENGTH('vessels', 'reorganize_threshold') IS NULL
                        ALTER TABLE vessels ADD reorganize_threshold INT;"
                ),
                new SchemaMigration(
                    42,
                    "Allow same-order parallel stages in pipeline_stages",
                    @"
                    IF EXISTS (SELECT * FROM sys.indexes WHERE object_id = OBJECT_ID('pipeline_stages') AND name = 'idx_pipeline_stages_order' AND is_unique = 1)
                        DROP INDEX idx_pipeline_stages_order ON pipeline_stages;",
                    @"
                    IF NOT EXISTS (SELECT * FROM sys.indexes WHERE object_id = OBJECT_ID('pipeline_stages') AND name = 'idx_pipeline_stages_order')
                        CREATE INDEX idx_pipeline_stages_order ON pipeline_stages (pipeline_id, stage_order);"
                ),
                new SchemaMigration(
                    43,
                    "Add a vessel hint table and a threshold column to vessels",
                    @"
                    IF COL_LENGTH('vessels', 'pack_curate_threshold') IS NULL
                        ALTER TABLE vessels ADD pack_curate_threshold INT;",
                    @"
                    IF NOT EXISTS (SELECT * FROM sys.tables WHERE name = 'vessel_pack_hints')
                        CREATE TABLE vessel_pack_hints (
                            id NVARCHAR(450) NOT NULL PRIMARY KEY,
                            vessel_id NVARCHAR(450) NOT NULL,
                            goal_pattern NVARCHAR(MAX) NOT NULL,
                            must_include NVARCHAR(MAX) NOT NULL,
                            must_exclude NVARCHAR(MAX) NOT NULL,
                            priority INT NOT NULL DEFAULT 0,
                            confidence NVARCHAR(32) NOT NULL,
                            source_mission_ids NVARCHAR(MAX) NOT NULL,
                            justification NVARCHAR(MAX),
                            active BIT NOT NULL DEFAULT 1,
                            created_utc NVARCHAR(450) NOT NULL,
                            last_update_utc NVARCHAR(450) NOT NULL,
                            CONSTRAINT FK_vessel_pack_hints_vessel FOREIGN KEY (vessel_id) REFERENCES vessels(id) ON DELETE CASCADE
                        );",
                    @"
                    IF NOT EXISTS (SELECT * FROM sys.indexes WHERE object_id = OBJECT_ID('vessel_pack_hints') AND name = 'idx_vessel_pack_hints_vessel')
                        CREATE INDEX idx_vessel_pack_hints_vessel ON vessel_pack_hints(vessel_id, active);"
                ),
                new SchemaMigration(
                    44,
                    "Add playbook and threshold columns to personas and captains",
                    @"
                    IF COL_LENGTH('personas', 'default_playbooks') IS NULL
                        ALTER TABLE personas ADD default_playbooks NVARCHAR(MAX) NULL;",
                    @"
                    IF COL_LENGTH('personas', 'curate_threshold') IS NULL
                        ALTER TABLE personas ADD curate_threshold INT NULL;",
                    @"
                    IF COL_LENGTH('personas', 'learned_playbook_id') IS NULL
                        ALTER TABLE personas ADD learned_playbook_id NVARCHAR(450) NULL;",
                    @"
                    IF COL_LENGTH('captains', 'default_playbooks') IS NULL
                        ALTER TABLE captains ADD default_playbooks NVARCHAR(MAX) NULL;",
                    @"
                    IF COL_LENGTH('captains', 'curate_threshold') IS NULL
                        ALTER TABLE captains ADD curate_threshold INT NULL;",
                    @"
                    IF COL_LENGTH('captains', 'learned_playbook_id') IS NULL
                        ALTER TABLE captains ADD learned_playbook_id NVARCHAR(450) NULL;"
                ),
                new SchemaMigration(
                    45,
                    "Add playbook and threshold columns to fleets",
                    @"
                    IF COL_LENGTH('fleets', 'default_playbooks') IS NULL
                        ALTER TABLE fleets ADD default_playbooks NVARCHAR(MAX) NULL;",
                    @"
                    IF COL_LENGTH('fleets', 'curate_threshold') IS NULL
                        ALTER TABLE fleets ADD curate_threshold INT NULL;",
                    @"
                    IF COL_LENGTH('fleets', 'learned_playbook_id') IS NULL
                        ALTER TABLE fleets ADD learned_playbook_id NVARCHAR(450) NULL;"
                ),
                new SchemaMigration(
                    46,
                    "Add pipeline and mission review gates",
                    @"
                    IF COL_LENGTH('pipeline_stages', 'requires_review') IS NULL
                        ALTER TABLE pipeline_stages ADD requires_review BIT NOT NULL DEFAULT 0;",
                    @"
                    IF COL_LENGTH('pipeline_stages', 'review_deny_action') IS NULL
                        ALTER TABLE pipeline_stages ADD review_deny_action NVARCHAR(64) NOT NULL DEFAULT 'RetryStage';",
                    @"
                    IF COL_LENGTH('missions', 'requires_review') IS NULL
                        ALTER TABLE missions ADD requires_review BIT NOT NULL DEFAULT 0;",
                    @"
                    IF COL_LENGTH('missions', 'review_deny_action') IS NULL
                        ALTER TABLE missions ADD review_deny_action NVARCHAR(64) NOT NULL DEFAULT 'RetryStage';",
                    @"
                    IF COL_LENGTH('missions', 'review_comment') IS NULL
                        ALTER TABLE missions ADD review_comment NVARCHAR(MAX) NULL;",
                    @"
                    IF COL_LENGTH('missions', 'reviewed_by_user_id') IS NULL
                        ALTER TABLE missions ADD reviewed_by_user_id NVARCHAR(450) NULL;",
                    @"
                    IF COL_LENGTH('missions', 'review_requested_utc') IS NULL
                        ALTER TABLE missions ADD review_requested_utc NVARCHAR(450) NULL;",
                    @"
                    IF COL_LENGTH('missions', 'reviewed_utc') IS NULL
                        ALTER TABLE missions ADD reviewed_utc NVARCHAR(450) NULL;",
                    @"
                    IF NOT EXISTS (SELECT * FROM sys.indexes WHERE object_id = OBJECT_ID('missions') AND name = 'idx_missions_requires_review')
                        CREATE INDEX idx_missions_requires_review ON missions(requires_review);"
                ),
                new SchemaMigration(
                    48,
                    "Add mission assignment state column to missions",
                    @"
                    IF COL_LENGTH('missions','mission_assignment_state') IS NULL
                        ALTER TABLE missions ADD mission_assignment_state NVARCHAR(64) NOT NULL CONSTRAINT DF_missions_mission_assignment_state DEFAULT 'Pending';"
                ),
                new SchemaMigration(
                    49,
                    "Add sibling_repos JSON column to vessels",
                    @"
                    IF COL_LENGTH('vessels', 'sibling_repos') IS NULL
                        ALTER TABLE vessels ADD sibling_repos NVARCHAR(MAX);"
                ),
                new SchemaMigration(
                    50,
                    "Add landing retry counter to missions",
                    @"
                    IF COL_LENGTH('missions', 'landing_retry_count') IS NULL
                        ALTER TABLE missions ADD landing_retry_count INT NOT NULL CONSTRAINT DF_missions_landing_retry_count DEFAULT 0;"
                ),
                new SchemaMigration(
                    51,
                    "Add durable landing jobs",
                    @"
                    IF OBJECT_ID('landing_jobs', 'U') IS NULL
                    CREATE TABLE landing_jobs (
                        id NVARCHAR(450) NOT NULL PRIMARY KEY,
                        tenant_id NVARCHAR(450),
                        user_id NVARCHAR(450),
                        merge_entry_id NVARCHAR(450) NOT NULL UNIQUE,
                        mission_id NVARCHAR(450),
                        vessel_id NVARCHAR(450),
                        branch_name NVARCHAR(450) NOT NULL,
                        target_branch NVARCHAR(450) NOT NULL CONSTRAINT DF_landing_jobs_target_branch DEFAULT 'main',
                        state NVARCHAR(64) NOT NULL CONSTRAINT DF_landing_jobs_state DEFAULT 'Queued',
                        retry_count INT NOT NULL CONSTRAINT DF_landing_jobs_retry_count DEFAULT 0,
                        created_utc NVARCHAR(450) NOT NULL,
                        last_update_utc NVARCHAR(450) NOT NULL,
                        started_utc NVARCHAR(450),
                        completed_utc NVARCHAR(450),
                        last_error NVARCHAR(MAX),
                        CONSTRAINT FK_landing_jobs_merge_entry FOREIGN KEY (merge_entry_id) REFERENCES merge_entries(id) ON DELETE CASCADE
                    );",
                    @"
                    IF NOT EXISTS (SELECT * FROM sys.indexes WHERE object_id = OBJECT_ID('landing_jobs') AND name = 'idx_landing_jobs_state_created')
                        CREATE INDEX idx_landing_jobs_state_created ON landing_jobs(state, created_utc);",
                    @"
                    IF NOT EXISTS (SELECT * FROM sys.indexes WHERE object_id = OBJECT_ID('landing_jobs') AND name = 'idx_landing_jobs_merge_entry')
                        CREATE INDEX idx_landing_jobs_merge_entry ON landing_jobs(merge_entry_id);",
                    @"
                    IF NOT EXISTS (SELECT * FROM sys.indexes WHERE object_id = OBJECT_ID('landing_jobs') AND name = 'idx_landing_jobs_vessel_target')
                        CREATE INDEX idx_landing_jobs_vessel_target ON landing_jobs(vessel_id, target_branch);"
                ),
                new SchemaMigration(
                    52,
                    "Normalize NULL objective tenant_id/user_id to default",
                    @"UPDATE objectives SET tenant_id = 'default' WHERE tenant_id IS NULL;",
                    @"UPDATE objectives SET user_id = 'default' WHERE user_id IS NULL;"
                ),
                new SchemaMigration(
                    53,
                    "Add auto_dispatch_enabled opt-in flag to objectives",
                    @"IF COL_LENGTH('objectives', 'auto_dispatch_enabled') IS NULL ALTER TABLE objectives ADD auto_dispatch_enabled BIT NOT NULL DEFAULT 0;"
                ),
                new SchemaMigration(
                    54,
                    "Add architect_max_missions_per_voyage column to vessels",
                    @"IF COL_LENGTH('vessels', 'architect_max_missions_per_voyage') IS NULL ALTER TABLE vessels ADD architect_max_missions_per_voyage INT;"
                ),
                new SchemaMigration(
                    55,
                    "Add captain quarantine columns",
                    @"IF COL_LENGTH('captains', 'quarantine_until_utc') IS NULL ALTER TABLE captains ADD quarantine_until_utc NVARCHAR(450);",
                    @"IF COL_LENGTH('captains', 'quarantine_reason') IS NULL ALTER TABLE captains ADD quarantine_reason NVARCHAR(MAX);"
                ),
                new SchemaMigration(
                    56,
                    "Add capabilityhint column to missions",
                    @"IF COL_LENGTH('missions', 'capabilityhint') IS NULL ALTER TABLE missions ADD capabilityhint NVARCHAR(MAX);"),
                new SchemaMigration(
                    57,
                    "Add stage_order to missions so parallel sibling stages form an identifiable group",
                    @"IF COL_LENGTH('missions', 'stage_order') IS NULL ALTER TABLE missions ADD stage_order INT;"
                ),
                new SchemaMigration(59, "Add mission_mode column to missions",
                    @"ALTER TABLE missions ADD COLUMN mission_mode TEXT;"
                ),
                new SchemaMigration(
                    60,
                    "Add per-captain provider credential columns to captains",
                    @"IF COL_LENGTH('captains', 'api_key') IS NULL ALTER TABLE captains ADD api_key NVARCHAR(MAX);",
                    @"IF COL_LENGTH('captains', 'api_base_url') IS NULL ALTER TABLE captains ADD api_base_url NVARCHAR(MAX);"
                ),
                new SchemaMigration(
                    61,
                    "Add retry_skip_captain_ids column to missions so in-place judge re-runs route to a different captain without consuming the rescue budget",
                    @"IF COL_LENGTH('missions', 'retry_skip_captain_ids') IS NULL ALTER TABLE missions ADD retry_skip_captain_ids NVARCHAR(MAX);"
                ),
                new SchemaMigration(
                    62,
                    "Add skills directory",
                    @"IF NOT EXISTS (SELECT * FROM sys.tables WHERE name = 'skills')
                    CREATE TABLE skills (
                        id NVARCHAR(450) NOT NULL PRIMARY KEY,
                        tenant_id NVARCHAR(450),
                        user_id NVARCHAR(450),
                        name NVARCHAR(450) NOT NULL,
                        description NVARCHAR(MAX),
                        category NVARCHAR(450),
                        content NVARCHAR(MAX),
                        is_built_in BIT NOT NULL DEFAULT 0,
                        active BIT NOT NULL DEFAULT 1,
                        created_utc NVARCHAR(450) NOT NULL,
                        last_update_utc NVARCHAR(450) NOT NULL
                    );",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'idx_skills_tenant') CREATE INDEX idx_skills_tenant ON skills(tenant_id);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'idx_skills_category') CREATE INDEX idx_skills_category ON skills(category);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'idx_skills_active') CREATE INDEX idx_skills_active ON skills(active);"
                ),
                new SchemaMigration(
                    63,
                    "Add reasoning_effort to captains",
                    @"IF COL_LENGTH('captains', 'reasoning_effort') IS NULL ALTER TABLE captains ADD reasoning_effort NVARCHAR(450);"
                ),
                new SchemaMigration(
                    64,
                    "Add redispatch_attempts to missions for no-op completion recovery",
                    @"IF COL_LENGTH('missions', 'redispatch_attempts') IS NULL ALTER TABLE missions ADD redispatch_attempts INT NOT NULL CONSTRAINT DF_missions_redispatch_attempts DEFAULT 0;"
                ),
                new SchemaMigration(
                    65,
                    "Add dock-boundary scanner config to vessels",
                    @"IF COL_LENGTH('vessels', 'secret_scan_enabled') IS NULL ALTER TABLE vessels ADD secret_scan_enabled BIT NOT NULL CONSTRAINT DF_vessels_secret_scan_enabled DEFAULT 0;",
                    @"IF COL_LENGTH('vessels', 'protected_path_patterns_json') IS NULL ALTER TABLE vessels ADD protected_path_patterns_json NVARCHAR(MAX);",
                    @"IF COL_LENGTH('vessels', 'private_identifier_denylist_json') IS NULL ALTER TABLE vessels ADD private_identifier_denylist_json NVARCHAR(MAX);"
                ),
                new SchemaMigration(
                    66,
                    "Add jobs table for background job tracking",
                    @"IF NOT EXISTS (SELECT * FROM sys.tables WHERE name = 'jobs')
                    CREATE TABLE jobs (
                        id NVARCHAR(450) NOT NULL PRIMARY KEY,
                        tenant_id NVARCHAR(450),
                        user_id NVARCHAR(450),
                        name NVARCHAR(MAX) NOT NULL DEFAULT '',
                        kind NVARCHAR(450) NOT NULL,
                        status NVARCHAR(450) NOT NULL,
                        progress INT NOT NULL DEFAULT 0,
                        result_json NVARCHAR(MAX),
                        error_reason NVARCHAR(MAX),
                        created_utc NVARCHAR(450) NOT NULL,
                        started_utc NVARCHAR(450),
                        completed_utc NVARCHAR(450),
                        last_update_utc NVARCHAR(450) NOT NULL
                    );",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'idx_jobs_created') CREATE INDEX idx_jobs_created ON jobs(created_utc DESC);"
                ),
                new SchemaMigration(
                    67,
                    "Add per-step captain selection (persona default captain, mission requested captain, voyage captain overrides)",
                    @"IF COL_LENGTH('personas', 'default_captain_id') IS NULL ALTER TABLE personas ADD default_captain_id NVARCHAR(450);",
                    @"IF COL_LENGTH('missions', 'requested_captain_id') IS NULL ALTER TABLE missions ADD requested_captain_id NVARCHAR(450);",
                    @"IF COL_LENGTH('voyages', 'captain_overrides_json') IS NULL ALTER TABLE voyages ADD captain_overrides_json NVARCHAR(MAX);"
                ),
                new SchemaMigration(
                    68,
                    "Add token_usage table for per-model token accounting",
                    @"IF NOT EXISTS (SELECT * FROM sys.tables WHERE name = 'token_usage')
                    CREATE TABLE token_usage (
                        id NVARCHAR(450) NOT NULL PRIMARY KEY,
                        tenant_id NVARCHAR(450),
                        user_id NVARCHAR(450),
                        model NVARCHAR(MAX) NOT NULL DEFAULT '',
                        runtime NVARCHAR(450),
                        source NVARCHAR(450) NOT NULL,
                        source_id NVARCHAR(450),
                        vessel_id NVARCHAR(450),
                        captain_id NVARCHAR(450),
                        input_tokens INT NOT NULL DEFAULT 0,
                        output_tokens INT NOT NULL DEFAULT 0,
                        cached_tokens INT NOT NULL DEFAULT 0,
                        total_tokens INT NOT NULL DEFAULT 0,
                        estimated BIT NOT NULL DEFAULT 0,
                        created_utc NVARCHAR(450) NOT NULL
                    );",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'idx_token_usage_created') CREATE INDEX idx_token_usage_created ON token_usage(created_utc DESC);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'idx_token_usage_tenant_created') CREATE INDEX idx_token_usage_tenant_created ON token_usage(tenant_id, created_utc);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'idx_token_usage_model') CREATE INDEX idx_token_usage_model ON token_usage(model);"
                ),
                new SchemaMigration(
                    69,
                    "Add project profiles for layered persona resolution",
                    @"IF NOT EXISTS (SELECT * FROM sys.tables WHERE name = 'project_profiles')
                    CREATE TABLE project_profiles (
                        id NVARCHAR(450) NOT NULL PRIMARY KEY,
                        tenant_id NVARCHAR(450),
                        user_id NVARCHAR(450),
                        name NVARCHAR(450) NOT NULL,
                        description NVARCHAR(MAX),
                        scope NVARCHAR(450) NOT NULL DEFAULT 'Global',
                        fleet_id NVARCHAR(450),
                        vessel_id NVARCHAR(450),
                        is_default BIT NOT NULL DEFAULT 0,
                        active BIT NOT NULL DEFAULT 1,
                        default_pipeline_id NVARCHAR(450),
                        workflow_profile_id NVARCHAR(450),
                        persona_overrides_json NVARCHAR(MAX),
                        skills_json NVARCHAR(MAX),
                        created_utc NVARCHAR(450) NOT NULL,
                        last_update_utc NVARCHAR(450) NOT NULL
                    );",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'idx_project_profiles_tenant') CREATE INDEX idx_project_profiles_tenant ON project_profiles(tenant_id);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'idx_project_profiles_scope') CREATE INDEX idx_project_profiles_scope ON project_profiles(scope);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'idx_project_profiles_fleet') CREATE INDEX idx_project_profiles_fleet ON project_profiles(fleet_id);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'idx_project_profiles_vessel') CREATE INDEX idx_project_profiles_vessel ON project_profiles(vessel_id);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'idx_project_profiles_default_scope') CREATE INDEX idx_project_profiles_default_scope ON project_profiles(scope, is_default, active);"
                ),
                new SchemaMigration(
                    70,
                    "Add coordination leases for distributed locking",
                    @"IF NOT EXISTS (SELECT * FROM sys.tables WHERE name = 'coordination_leases')
                    CREATE TABLE coordination_leases (
                        name NVARCHAR(255) NOT NULL PRIMARY KEY,
                        holder NVARCHAR(MAX) NOT NULL,
                        tenant_id NVARCHAR(255) NULL,
                        acquired_utc DATETIME2 NOT NULL,
                        expires_utc DATETIME2 NOT NULL
                    );",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'idx_coordination_leases_expires') CREATE INDEX idx_coordination_leases_expires ON coordination_leases(expires_utc);"
                ),
                new SchemaMigration(
                    71,
                    "Add reasoning_effort to captains",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('captains') AND name = 'reasoning_effort')
                    ALTER TABLE captains ADD reasoning_effort NVARCHAR(64) NULL;"
                ),
                new SchemaMigration(
                    72,
                    "Add redispatch_attempts to missions",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('missions') AND name = 'redispatch_attempts')
                    ALTER TABLE missions ADD redispatch_attempts INT NOT NULL DEFAULT 0;"
                ),
                new SchemaMigration(
                    73,
                    "Add dock-boundary scanner config to vessels",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('vessels') AND name = 'secret_scan_enabled')
                    ALTER TABLE vessels ADD secret_scan_enabled BIT NOT NULL DEFAULT 0;",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('vessels') AND name = 'protected_path_patterns_json')
                    ALTER TABLE vessels ADD protected_path_patterns_json NVARCHAR(MAX) NULL;"
                ),
                new SchemaMigration(
                    74,
                    "Add last_process_alive_utc to captains",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('captains') AND name = 'last_process_alive_utc')
                    ALTER TABLE captains ADD last_process_alive_utc NVARCHAR(450) NULL;"
                ),
                new SchemaMigration(
                    75,
                    "Add start_from_ref to objectives and missions",
                    @"IF COL_LENGTH('objectives', 'start_from_ref') IS NULL ALTER TABLE objectives ADD start_from_ref NVARCHAR(512) NULL;",
                    @"IF COL_LENGTH('missions', 'start_from_ref') IS NULL ALTER TABLE missions ADD start_from_ref NVARCHAR(512) NULL;"
                ),
                new SchemaMigration(
                    76,
                    "Add durable Judge follow-ups",
                    @"IF NOT EXISTS (SELECT * FROM sys.tables WHERE name = 'judge_follow_ups')
                    CREATE TABLE judge_follow_ups (
                        id NVARCHAR(255) NOT NULL PRIMARY KEY,
                        tenant_id NVARCHAR(255) NULL,
                        user_id NVARCHAR(255) NULL,
                        judge_mission_id NVARCHAR(255) NOT NULL,
                        reviewed_mission_id NVARCHAR(255) NOT NULL,
                        voyage_id NVARCHAR(255) NULL,
                        vessel_id NVARCHAR(255) NULL,
                        merge_entry_id NVARCHAR(255) NULL,
                        judge_verdict NVARCHAR(64) NOT NULL,
                        suggested_follow_ups NVARCHAR(MAX) NULL,
                        audit_verdict NVARCHAR(64) NOT NULL DEFAULT 'Pending',
                        audit_notes NVARCHAR(MAX) NULL,
                        audit_recommended_action NVARCHAR(MAX) NULL,
                        audit_completed_utc NVARCHAR(64) NULL,
                        created_utc NVARCHAR(64) NOT NULL,
                        last_update_utc NVARCHAR(64) NOT NULL
                    );",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'ux_judge_follow_ups_judge_mission') CREATE UNIQUE INDEX ux_judge_follow_ups_judge_mission ON judge_follow_ups(judge_mission_id);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'idx_judge_follow_ups_reviewed_mission') CREATE INDEX idx_judge_follow_ups_reviewed_mission ON judge_follow_ups(reviewed_mission_id);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'idx_judge_follow_ups_merge_entry') CREATE INDEX idx_judge_follow_ups_merge_entry ON judge_follow_ups(merge_entry_id);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'idx_judge_follow_ups_vessel_pending') CREATE INDEX idx_judge_follow_ups_vessel_pending ON judge_follow_ups(vessel_id, audit_verdict, audit_completed_utc, created_utc);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'idx_judge_follow_ups_tenant_created') CREATE INDEX idx_judge_follow_ups_tenant_created ON judge_follow_ups(tenant_id, created_utc);"
                ),
                new SchemaMigration(
                    77,
                    "Add objective preparation",
                    @"IF COL_LENGTH('objectives', 'preparation_json') IS NULL ALTER TABLE objectives ADD preparation_json NVARCHAR(MAX) NOT NULL CONSTRAINT DF_objectives_preparation_json DEFAULT '{}';"
                ),
                new SchemaMigration(78, "Persist vessel preview configuration",
                    @"ALTER TABLE vessels ADD require_passing_checks_to_land BIT NOT NULL DEFAULT 0;",
                    @"ALTER TABLE vessels ADD protected_branch_patterns NVARCHAR(MAX) NOT NULL DEFAULT '[]';",
                    @"ALTER TABLE vessels ADD release_branch_prefix NVARCHAR(MAX) NOT NULL DEFAULT 'release/';",
                    @"ALTER TABLE vessels ADD hotfix_branch_prefix NVARCHAR(MAX) NOT NULL DEFAULT 'hotfix/';",
                    @"ALTER TABLE vessels ADD require_pull_request_for_protected_branches BIT NOT NULL DEFAULT 0;",
                    @"ALTER TABLE vessels ADD require_merge_queue_for_release_branches BIT NOT NULL DEFAULT 0;"
                ),
                new SchemaMigration(79, "Persist routing metadata and planning provenance",
                    @"ALTER TABLE captains ADD tier NVARCHAR(32) NULL;",
                    @"ALTER TABLE missions ADD tier NVARCHAR(32) NULL;",
                    @"ALTER TABLE voyages ADD source_planning_session_id NVARCHAR(450) NULL;",
                    @"ALTER TABLE voyages ADD source_planning_message_id NVARCHAR(450) NULL;"
                ),
                new SchemaMigration(80, "Persist bounded dock Git anchors",
                    @"ALTER TABLE docks ADD git_anchors_json NVARCHAR(MAX) NULL;"
                ),
                new SchemaMigration(81, "Add native captain memory",
                    @"IF NOT EXISTS (SELECT * FROM sys.tables WHERE name = 'memories')
                    CREATE TABLE memories (
                        id NVARCHAR(255) NOT NULL PRIMARY KEY,
                        tenant_id NVARCHAR(255) NULL,
                        user_id NVARCHAR(255) NULL,
                        scope NVARCHAR(32) NOT NULL DEFAULT 'TenantWide',
                        type NVARCHAR(32) NOT NULL DEFAULT 'Semantic',
                        topic NVARCHAR(255) NULL,
                        memory_key NVARCHAR(255) NULL,
                        summary NVARCHAR(MAX) NULL,
                        content NVARCHAR(MAX) NOT NULL,
                        salience FLOAT NOT NULL DEFAULT 0.5,
                        version INT NOT NULL DEFAULT 1,
                        source_kind NVARCHAR(32) NOT NULL DEFAULT 'Manual',
                        source_voyage_id NVARCHAR(255) NULL,
                        source_mission_id NVARCHAR(255) NULL,
                        source_vessel_id NVARCHAR(255) NULL,
                        source_detail NVARCHAR(MAX) NULL,
                        vessel_id NVARCHAR(255) NULL,
                        created_utc NVARCHAR(64) NOT NULL,
                        last_update_utc NVARCHAR(64) NOT NULL
                    );",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'ux_memories_tenant_key') CREATE UNIQUE INDEX ux_memories_tenant_key ON memories(tenant_id, memory_key) WHERE memory_key IS NOT NULL;",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'idx_memories_tenant_user') CREATE INDEX idx_memories_tenant_user ON memories(tenant_id, user_id);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'idx_memories_tenant_created') CREATE INDEX idx_memories_tenant_created ON memories(tenant_id, created_utc);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'idx_memories_vessel') CREATE INDEX idx_memories_vessel ON memories(vessel_id);",
                    @"IF NOT EXISTS (SELECT * FROM sys.tables WHERE name = 'memory_tags')
                    CREATE TABLE memory_tags (
                        memory_id NVARCHAR(255) NOT NULL,
                        tag NVARCHAR(128) NOT NULL,
                        CONSTRAINT PK_memory_tags PRIMARY KEY (memory_id, tag),
                        CONSTRAINT FK_memory_tags_memory FOREIGN KEY (memory_id) REFERENCES memories(id) ON DELETE CASCADE
                    );",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'idx_memory_tags_tag') CREATE INDEX idx_memory_tags_tag ON memory_tags(tag);"
                ),
                new SchemaMigration(82, "Persist last admission observations",
                    @"ALTER TABLE missions ADD last_admission_json NVARCHAR(MAX) NULL;",
                    @"ALTER TABLE missions ADD admission_revision BIGINT NOT NULL DEFAULT 0;"
                ),
                new SchemaMigration(83, "Persist managed model endpoints",
                    @"IF OBJECT_ID('model_endpoints','U') IS NULL CREATE TABLE model_endpoints (id NVARCHAR(450) NOT NULL PRIMARY KEY, tenant_id NVARCHAR(450) NULL, user_id NVARCHAR(450) NULL, name NVARCHAR(450) NOT NULL DEFAULT '', kind NVARCHAR(64) NOT NULL, provider NVARCHAR(64) NOT NULL, base_url NVARCHAR(2000) NOT NULL DEFAULT '', api_key NVARCHAR(4000) NULL, model NVARCHAR(450) NULL, dimensionality INT NOT NULL DEFAULT 0, timeout_ms INT NOT NULL DEFAULT 120000, enabled BIT NOT NULL DEFAULT 0, health_status NVARCHAR(64) NOT NULL DEFAULT 'Unknown', last_health_check_utc DATETIME2 NULL, last_health_error NVARCHAR(4000) NULL, last_latency_ms INT NULL, health_history_json NVARCHAR(MAX) NULL, scope NVARCHAR(32) NOT NULL DEFAULT 'TenantWide', created_utc DATETIME2 NOT NULL, last_update_utc DATETIME2 NOT NULL);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='idx_model_endpoints_tenant' AND object_id=OBJECT_ID('model_endpoints')) CREATE INDEX idx_model_endpoints_tenant ON model_endpoints(tenant_id);"
                ),
                new SchemaMigration(84, "Persist captain model endpoint links",
                    @"ALTER TABLE captains ADD model_endpoint_id NVARCHAR(450) NULL;",
                    @"ALTER TABLE captains ADD CONSTRAINT fk_captains_model_endpoint FOREIGN KEY (model_endpoint_id) REFERENCES model_endpoints(id) ON DELETE NO ACTION;"
                ),
                new SchemaMigration(85, "Persist Harbor runner enrollments",
                    @"IF OBJECT_ID('harbor_runner_enrollments','U') IS NULL CREATE TABLE harbor_runner_enrollments (runner_id NVARCHAR(450) NOT NULL PRIMARY KEY, tenant_id NVARCHAR(450) NOT NULL, user_id NVARCHAR(450) NOT NULL, auth_method NVARCHAR(64) NOT NULL, credential_id NVARCHAR(450) NULL, generation BIGINT NOT NULL, active BIT NOT NULL DEFAULT 1, created_utc DATETIME2 NOT NULL, last_update_utc DATETIME2 NOT NULL, revoked_utc DATETIME2 NULL, revoked_by_user_id NVARCHAR(450) NULL);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='idx_harbor_runner_enrollments_tenant' AND object_id=OBJECT_ID('harbor_runner_enrollments')) CREATE INDEX idx_harbor_runner_enrollments_tenant ON harbor_runner_enrollments(tenant_id);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='idx_harbor_runner_enrollments_active' AND object_id=OBJECT_ID('harbor_runner_enrollments')) CREATE INDEX idx_harbor_runner_enrollments_active ON harbor_runner_enrollments(active);"
                ),
                new SchemaMigration(86, "Persist project authorization policy",
                    @"ALTER TABLE project_profiles ADD authorization_policy NVARCHAR(MAX) NULL;"
                ),
                new SchemaMigration(87, "Move terminal objectives out of dispatchable backlog states",
                    @"UPDATE objectives SET backlog_state = 'Inbox' WHERE status IN ('Completed', 'Cancelled') AND (backlog_state IS NULL OR backlog_state <> 'Inbox');"
                ),
                new SchemaMigration(88, "Drop the vessel_pack_hints table, threshold and playbook reference columns and the catalog rows they describe", CatalogAndColumnPruneSchema.SqlServerStatements),
                new SchemaMigration(89, "Persist mission attempt facts",
                    @"IF OBJECT_ID('mission_attempt_facts','U') IS NULL CREATE TABLE mission_attempt_facts (id NVARCHAR(128) NOT NULL PRIMARY KEY, tenant_id NVARCHAR(128) NULL, user_id NVARCHAR(128) NULL, mission_id NVARCHAR(128) NOT NULL, voyage_id NVARCHAR(128) NULL, vessel_id NVARCHAR(128) NULL, root_mission_id NVARCHAR(128) NOT NULL, parent_mission_id NVARCHAR(128) NULL, fact_type NVARCHAR(32) NOT NULL, is_rescue BIT NOT NULL DEFAULT 0, reason_code NVARCHAR(96) NULL, created_utc DATETIME2 NOT NULL);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='idx_mission_attempt_facts_mission' AND object_id=OBJECT_ID('mission_attempt_facts')) CREATE INDEX idx_mission_attempt_facts_mission ON mission_attempt_facts(mission_id);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='idx_mission_attempt_facts_root' AND object_id=OBJECT_ID('mission_attempt_facts')) CREATE INDEX idx_mission_attempt_facts_root ON mission_attempt_facts(root_mission_id);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='idx_mission_attempt_facts_created' AND object_id=OBJECT_ID('mission_attempt_facts')) CREATE INDEX idx_mission_attempt_facts_created ON mission_attempt_facts(created_utc);"
                ),
                new SchemaMigration(90, "Persist Check regression links",
                    @"IF COL_LENGTH('check_runs','regression_purpose') IS NULL ALTER TABLE check_runs ADD regression_purpose NVARCHAR(16) NULL;",
                    @"IF COL_LENGTH('check_runs','regression_objective_id') IS NULL ALTER TABLE check_runs ADD regression_objective_id NVARCHAR(128) NULL;",
                    @"IF COL_LENGTH('check_runs','regression_landed_commit') IS NULL ALTER TABLE check_runs ADD regression_landed_commit NVARCHAR(64) NULL;",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='idx_check_runs_regression_objective' AND object_id=OBJECT_ID('check_runs')) CREATE INDEX idx_check_runs_regression_objective ON check_runs(regression_objective_id);"
                ),
                new SchemaMigration(91, "Persist preparation claim observations",
                    @"IF OBJECT_ID('preparation_claim_observations','U') IS NULL CREATE TABLE preparation_claim_observations (id NVARCHAR(128) NOT NULL PRIMARY KEY, tenant_id NVARCHAR(128) NULL, user_id NVARCHAR(128) NULL, objective_id NVARCHAR(128) NOT NULL, claim_id NVARCHAR(128) NOT NULL, claim_kind NVARCHAR(64) NOT NULL, source_family NVARCHAR(64) NOT NULL, voyage_id NVARCHAR(128) NULL, source_commit NVARCHAR(64) NULL, target_commit NVARCHAR(64) NULL, evidence_fingerprint NVARCHAR(64) NOT NULL, observation NVARCHAR(32) NOT NULL, created_utc DATETIME2 NOT NULL);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='idx_preparation_claim_observations_objective' AND object_id=OBJECT_ID('preparation_claim_observations')) CREATE INDEX idx_preparation_claim_observations_objective ON preparation_claim_observations(objective_id);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='idx_preparation_claim_observations_created' AND object_id=OBJECT_ID('preparation_claim_observations')) CREATE INDEX idx_preparation_claim_observations_created ON preparation_claim_observations(created_utc);"
                ),
                new SchemaMigration(92, "Persist lane state transitions and Check slot requests",
                    @"IF COL_LENGTH('check_runs','slot_requested_utc') IS NULL ALTER TABLE check_runs ADD slot_requested_utc NVARCHAR(450) NULL;",
                    @"IF OBJECT_ID('lane_state_transitions','U') IS NULL CREATE TABLE lane_state_transitions (id NVARCHAR(128) NOT NULL PRIMARY KEY, lane_key NVARCHAR(1024) NOT NULL, eligible_count INT NOT NULL, occupied INT NOT NULL, capacity INT NOT NULL, block_reason NVARCHAR(32) NOT NULL, eligible_source_families NVARCHAR(512) NOT NULL DEFAULT '', is_checkpoint BIT NOT NULL DEFAULT 0, valid_for_seconds INT NOT NULL, created_utc DATETIME2 NOT NULL);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='idx_lane_state_transitions_created' AND object_id=OBJECT_ID('lane_state_transitions')) CREATE INDEX idx_lane_state_transitions_created ON lane_state_transitions(created_utc);"
                ),
                new SchemaMigration(93, "Persist configuration record ownership",
                    @"ALTER TABLE personas ADD user_id NVARCHAR(450) NULL;",
                    @"ALTER TABLE personas ADD ownership_scope NVARCHAR(32) NOT NULL CONSTRAINT df_personas_ownership_scope DEFAULT 'TenantWide';",
                    @"ALTER TABLE pipelines ADD user_id NVARCHAR(450) NULL;",
                    @"ALTER TABLE pipelines ADD ownership_scope NVARCHAR(32) NOT NULL CONSTRAINT df_pipelines_ownership_scope DEFAULT 'TenantWide';",
                    @"ALTER TABLE prompt_templates ADD user_id NVARCHAR(450) NULL;",
                    @"ALTER TABLE prompt_templates ADD ownership_scope NVARCHAR(32) NOT NULL CONSTRAINT df_prompt_templates_ownership_scope DEFAULT 'TenantWide';"
                ),
                new SchemaMigration(94, "Persist Harbor job records",
                    @"IF OBJECT_ID('harbor_jobs','U') IS NULL CREATE TABLE harbor_jobs (job_id NVARCHAR(450) NOT NULL PRIMARY KEY, runner_id NVARCHAR(450) NOT NULL, launch_key NVARCHAR(450) NOT NULL, tenant_id NVARCHAR(450) NOT NULL, user_id NVARCHAR(450) NOT NULL, enrollment_generation BIGINT NOT NULL, session_generation BIGINT NOT NULL, state NVARCHAR(32) NOT NULL, process_id INT NULL, exit_code INT NULL, failure_reason NVARCHAR(MAX) NULL, next_output_sequence BIGINT NOT NULL CONSTRAINT df_harbor_jobs_next_output_sequence DEFAULT 0, mission_id NVARCHAR(450) NULL, captain_id NVARCHAR(450) NULL, revision BIGINT NOT NULL, created_utc DATETIME2 NOT NULL, last_update_utc DATETIME2 NOT NULL, completed_utc DATETIME2 NULL);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='idx_harbor_jobs_runner' AND object_id=OBJECT_ID('harbor_jobs')) CREATE INDEX idx_harbor_jobs_runner ON harbor_jobs(runner_id);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='idx_harbor_jobs_state' AND object_id=OBJECT_ID('harbor_jobs')) CREATE INDEX idx_harbor_jobs_state ON harbor_jobs(state);",
                    @"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='idx_harbor_jobs_tenant_user' AND object_id=OBJECT_ID('harbor_jobs')) CREATE INDEX idx_harbor_jobs_tenant_user ON harbor_jobs(tenant_id, user_id);"
                ),
                new SchemaMigration(95, "Record terminal-voyage reconciliation on the mission row", MigrationV95Statements),
                new SchemaMigration(96, "Delete unreferenced built-in reviewer personas and their templates", ReviewerPersonaPruneSchema.SqlServerStatements),
                new SchemaMigration(97, "Cancel missions stored with the WaitingForInput status", MissionInputWaitCancelSchema.SqlServerStatements),
                new SchemaMigration(98, "Persist the Judge PASS operator-review hold on missions", MissionOperatorHoldPersistence.SqlServerStatements),
                new SchemaMigration(99, "Persist memory proposals", MemoryProposalSchema.SqlServerStatements),
                new SchemaMigration(100, "Persist captain preference ranks and persona specialist flags", TierRoutingPersistence.SqlServerStatements),
                new SchemaMigration(101, "Drop the unused jobs table", JobsTableDropSchema.SqlServerStatements),
                new SchemaMigration(102, "Persist persona minimum capability tiers", PersonaMinimumTierPersistence.SqlServerStatements),
                new SchemaMigration(103, "Persist agent process start times next to process identifiers", ProcessLaunchIdentityPersistence.SqlServerStatements),
                new SchemaMigration(104, "Persist token usage input buckets and the counting rule, and widen token counts to 64-bit", TokenUsageInputBucketsPersistence.SqlServerStatements),
                new SchemaMigration(105, "Keep same-order pipeline stages in their submitted order", PipelineStagePositionPersistence.SqlServerStatements),
                new SchemaMigration(106, "Persist planning sessions and their transcript messages", PlanningSessionSchema.SqlServerStatements),
                new SchemaMigration(107, "Persist the assignment hold reason on missions", MissionAssignmentHoldPersistence.SqlServerStatements),
                new SchemaMigration(108, "Drop the unread pipeline stage optional flag", PipelineStageOptionalDropSchema.SqlServerStatements),
                new SchemaMigration(109, "Persist the workflow profile failed-test line pattern and isolated re-run command", WorkflowProfileIsolatedRerunPersistence.SqlServerStatements),
                new SchemaMigration(110, "Persist who promoted a memory proposal and the AI-Memory commit that holds it", MemoryProposalPromotionPersistence.SqlServerStatements),
                new SchemaMigration(111, "Persist Judge follow-up handled-item markers", JudgeFollowUpHandledItemSchema.SqlServerStatements),
                new SchemaMigration(112, "Index signals by type, read flag and creation time", SignalTypeReadIndexSchema.SqlServerStatements),
                new SchemaMigration(113, "Pin deployments to a resolved source commit and artifact, and store required Check types per environment", DeploymentCandidatePinPersistence.SqlServerStatements),
                new SchemaMigration(114, "Persist the workflow profile gate-input paths", WorkflowProfileGateInputPersistence.SqlServerStatements),
                new SchemaMigration(115, "Persist trace records, trace links and trace cursors", TraceRecordSchema.SqlServerStatements),
                new SchemaMigration(116, "Persist the workflow profile definition-of-done command time limit", WorkflowProfileGateTimeoutPersistence.SqlServerStatements),
                new SchemaMigration(117, "Persist the earlier run a check took its result from", CheckRunSatisfiedByPersistence.SqlServerStatements),
                new SchemaMigration(118, "Add preserved_run_output column to missions so an in-place Judge re-run keeps the prior run's review output and verdict",
                    @"IF COL_LENGTH('missions', 'preserved_run_output') IS NULL ALTER TABLE missions ADD preserved_run_output NVARCHAR(MAX);"
                ),
                new SchemaMigration(119, "Persist fenced Harbor job recovery identity", HarborJobRecoveryPersistence.SqlServerStatements),
                new SchemaMigration(120, "Persist Harbor-owned checkout identity on docks", HarborCheckoutBindingPersistence.SqlServerStatements),
                new SchemaMigration(121, "Persist saved Ask threads and durable turns", AskThreadSchema.SqlServerStatements),
                new SchemaMigration(122, "Persist owner-scoped Ask action proposals", AskActionProposalSchema.SqlServerStatements),
                new SchemaMigration(123, "Persist fleet mission actions and durable run snapshots", FleetActionSchema.SqlServerStatements),
                new SchemaMigration(124, "Persist bounded Architect integration barrier membership",
                    @"IF COL_LENGTH('missions', 'integration_barrier_json') IS NULL ALTER TABLE missions ADD integration_barrier_json NVARCHAR(MAX) NULL;",
                    @"IF COL_LENGTH('missions', 'integration_barrier_revision') IS NULL ALTER TABLE missions ADD integration_barrier_revision BIGINT NOT NULL DEFAULT 0;"),
                new SchemaMigration(126, "Persist the shared mission context recall budget",
                    @"IF COL_LENGTH('missions', 'context_recall_calls') IS NULL ALTER TABLE missions ADD context_recall_calls INT NOT NULL DEFAULT 0;"),
                new SchemaMigration(127, "Persist local context search vectors", ContextEmbeddingSchema.SqlServerStatements),
                new SchemaMigration(128, "Archive and atomically replay a full Research review chain", ResearchReplaySchema.SqlServerStatements),
                new SchemaMigration(129, "Persist per-attempt provenance records", MissionAttemptProvenanceSchema.SqlServerStatements),
                new SchemaMigration(130, "Record whether a mission or voyage is evaluation work", EvaluationFlagSchema.SqlServerStatements),
                new SchemaMigration(131, "Persist the unread reply count of saved Ask threads",
                    @"IF COL_LENGTH('ask_threads', 'unread_count') IS NULL ALTER TABLE ask_threads ADD unread_count INT NOT NULL DEFAULT 0;"),
                new SchemaMigration(132, "Persist the optional abbreviated unit-test command on workflow profiles", WorkflowProfileAbbreviatedUnitTestPersistence.SqlServerStatements),
                new SchemaMigration(133, "Persist the latest state of each incident in an indexed projection table", IncidentSchema.SqlServerStatements),
                new SchemaMigration(134, "Persist Ask native tool permission requests and remembered rules", AskToolPermissionSchema.SqlServerStatements),
                new SchemaMigration(135, "Persist launch options on model endpoints", EndpointLaunchOptionsPersistence.SqlServerStatements),
                new SchemaMigration(136, "Persist fixture battery runs", BatteryRunSchema.SqlServerStatements),
                new SchemaMigration(137, "Persist the dispatch hold and the mission a signal is addressed to", DispatchHoldSchema.SqlServerStatements.Concat(SignalMissionSchema.SqlServerStatements).ToArray()),
                new SchemaMigration(138, "Persist the delivery proof of a failed merge entry", MergeDeliveryPersistence.SqlServerStatements),
                new SchemaMigration(139, "Persist the stage chain identity that scopes the parallel-stage barrier", MissionStageChainSchema.SqlServerStatements),
                new SchemaMigration(140, "Drop the coordination board tables", CoordinationBoardDropSchema.SqlServerStatements),
                new SchemaMigration(141, "Persist generated-artifact policy and candidate review",
                    @"ALTER TABLE vessels ADD generated_artifacts_json NVARCHAR(MAX) NULL;",
                    @"ALTER TABLE missions ADD generated_artifact_review_json NVARCHAR(MAX) NULL;"),
                new SchemaMigration(142, "Persist the add-only Markdown landing policy",
                    @"ALTER TABLE vessels ADD auto_resolve_add_only_markdown BIT NOT NULL DEFAULT 1;"),
                new SchemaMigration(143, "Persist per-vessel Judge finding thresholds",
                    @"ALTER TABLE vessels ADD judge_finding_threshold INT NOT NULL DEFAULT 5;"),
                new SchemaMigration(144, "Persist per-mission automatic-work permission", MissionAutomaticWorkPermissionSchema.SqlServerStatements),
                new SchemaMigration(154, "Persist verified landing fact metadata", MissionLandedFactSchema.SqlServerStatements),
                new SchemaMigration(155, "Persist trusted profile resource admission", WorkflowProfileAdmissionPersistence.SqlServerStatements),
                new SchemaMigration(156, "Persist typed mission notes", MissionNoteSchema.SqlServerStatements),
                new SchemaMigration(157, "Persist escalation rule cooldowns", EscalationRuleCooldownSchema.SqlServerStatements),
                new SchemaMigration(158, "Persist durable mission launch intents", MissionLaunchIntentSchema.SqlServerStatements),
                new SchemaMigration(159, "Persist per-incident auto-close holds", IncidentAutoCloseHoldSchema.SqlServerStatements),
                new SchemaMigration(160, "Persist configured and discovered context windows on model endpoints", ModelEndpointContextSchema.SqlServerStatements),
                new SchemaMigration(161, "Persist typed stage submissions", StageSubmissionSchema.SqlServerStatements),
                new SchemaMigration(162, "Persist stage time budgets and first-response timeouts", StageTimeSchema.SqlServerStatements),
                new SchemaMigration(163, "Persist plan slice caps, parallel slice limits and slice path ownership", PlanSizingParallelSchema.SqlServerStatements)
            };
        }

        #endregion

        #region Table-Definitions

        /// <summary>
        /// SQL Server schema_migrations table DDL.
        /// </summary>
        public static readonly string SchemaMigrations = @"
            IF NOT EXISTS (SELECT * FROM sys.tables WHERE name = 'schema_migrations')
            CREATE TABLE schema_migrations (
                version INT PRIMARY KEY,
                description NVARCHAR(450) NOT NULL,
                applied_utc DATETIME2 NOT NULL
            );";

        /// <summary>
        /// Tenants table.
        /// </summary>
        public static readonly string Tenants = @"
            CREATE TABLE tenants (
                id NVARCHAR(450) NOT NULL PRIMARY KEY,
                name NVARCHAR(450) NOT NULL,
                active BIT NOT NULL DEFAULT 1,
                created_utc NVARCHAR(450) NOT NULL,
                last_update_utc NVARCHAR(450) NOT NULL
            );";

        /// <summary>
        /// Users table.
        /// </summary>
        public static readonly string Users = @"
            CREATE TABLE users (
                id NVARCHAR(450) NOT NULL PRIMARY KEY,
                tenant_id NVARCHAR(450) NOT NULL,
                email NVARCHAR(450) NOT NULL,
                password_sha256 NVARCHAR(450) NOT NULL,
                first_name NVARCHAR(450),
                last_name NVARCHAR(450),
                is_admin BIT NOT NULL DEFAULT 0,
                is_tenant_admin BIT NOT NULL DEFAULT 0,
                active BIT NOT NULL DEFAULT 1,
                created_utc NVARCHAR(450) NOT NULL,
                last_update_utc NVARCHAR(450) NOT NULL,
                CONSTRAINT FK_users_tenant FOREIGN KEY (tenant_id) REFERENCES tenants(id) ON DELETE CASCADE
            );";

        /// <summary>
        /// Credentials table.
        /// </summary>
        public static readonly string Credentials = @"
            CREATE TABLE credentials (
                id NVARCHAR(450) NOT NULL PRIMARY KEY,
                tenant_id NVARCHAR(450) NOT NULL,
                user_id NVARCHAR(450) NOT NULL,
                name NVARCHAR(450),
                bearer_token NVARCHAR(450) NOT NULL,
                active BIT NOT NULL DEFAULT 1,
                created_utc NVARCHAR(450) NOT NULL,
                last_update_utc NVARCHAR(450) NOT NULL,
                CONSTRAINT FK_credentials_tenant FOREIGN KEY (tenant_id) REFERENCES tenants(id) ON DELETE CASCADE,
                CONSTRAINT FK_credentials_user FOREIGN KEY (user_id) REFERENCES users(id)
            );";

        /// <summary>
        /// Fleets table.
        /// </summary>
        public static readonly string Fleets = @"
            CREATE TABLE fleets (
                id NVARCHAR(450) NOT NULL PRIMARY KEY,
                tenant_id NVARCHAR(450),
                name NVARCHAR(450) NOT NULL,
                description NVARCHAR(MAX),
                active BIT NOT NULL DEFAULT 1,
                created_utc NVARCHAR(450) NOT NULL,
                last_update_utc NVARCHAR(450) NOT NULL
            );";

        /// <summary>
        /// Vessels table.
        /// </summary>
        public static readonly string Vessels = @"
            CREATE TABLE vessels (
                id NVARCHAR(450) NOT NULL PRIMARY KEY,
                tenant_id NVARCHAR(450),
                fleet_id NVARCHAR(450),
                name NVARCHAR(450) NOT NULL,
                repo_url NVARCHAR(450),
                local_path NVARCHAR(450),
                working_directory NVARCHAR(450),
                project_context NVARCHAR(MAX),
                style_guide NVARCHAR(MAX),
                enable_model_context BIT NOT NULL DEFAULT 1,
                model_context NVARCHAR(MAX),
                landing_mode NVARCHAR(450),
                branch_cleanup_policy NVARCHAR(450),
                allow_concurrent_missions BIT NOT NULL DEFAULT 0,
                last_reflection_mission_id NVARCHAR(MAX),
                reflection_threshold INT,
                reorganize_threshold INT,
                pack_curate_threshold INT,
                default_branch NVARCHAR(450) NOT NULL DEFAULT 'main',
                active BIT NOT NULL DEFAULT 1,
                created_utc NVARCHAR(450) NOT NULL,
                last_update_utc NVARCHAR(450) NOT NULL,
                CONSTRAINT FK_vessels_fleet FOREIGN KEY (fleet_id) REFERENCES fleets(id) ON DELETE SET NULL
            );";

        /// <summary>
        /// Captains table.
        /// </summary>
        public static readonly string Captains = @"
            CREATE TABLE captains (
                id NVARCHAR(450) NOT NULL PRIMARY KEY,
                tenant_id NVARCHAR(450),
                name NVARCHAR(450) NOT NULL,
                runtime NVARCHAR(450) NOT NULL DEFAULT 'ClaudeCode',
                system_instructions NVARCHAR(MAX),
                runtime_options_json NVARCHAR(MAX),
                state NVARCHAR(450) NOT NULL DEFAULT 'Idle',
                current_mission_id NVARCHAR(450),
                current_dock_id NVARCHAR(450),
                process_id INT,
                recovery_attempts INT NOT NULL DEFAULT 0,
                last_heartbeat_utc NVARCHAR(450),
                last_process_alive_utc NVARCHAR(450),
                created_utc NVARCHAR(450) NOT NULL,
                last_update_utc NVARCHAR(450) NOT NULL
            );";

        /// <summary>
        /// Voyages table.
        /// </summary>
        public static readonly string Voyages = @"
            CREATE TABLE voyages (
                id NVARCHAR(450) NOT NULL PRIMARY KEY,
                tenant_id NVARCHAR(450),
                title NVARCHAR(450) NOT NULL,
                description NVARCHAR(MAX),
                status NVARCHAR(450) NOT NULL DEFAULT 'Open',
                created_utc NVARCHAR(450) NOT NULL,
                completed_utc NVARCHAR(450),
                last_update_utc NVARCHAR(450) NOT NULL,
                auto_push BIT,
                auto_create_pull_requests BIT,
                auto_merge_pull_requests BIT,
                landing_mode NVARCHAR(450)
            );";

        /// <summary>
        /// Missions table.
        /// </summary>
        public static readonly string Missions = @"
            CREATE TABLE missions (
                id NVARCHAR(450) NOT NULL PRIMARY KEY,
                tenant_id NVARCHAR(450),
                voyage_id NVARCHAR(450),
                vessel_id NVARCHAR(450),
                captain_id NVARCHAR(450),
                title NVARCHAR(450) NOT NULL,
                description NVARCHAR(MAX),
                status NVARCHAR(450) NOT NULL DEFAULT 'Pending',
                priority INT NOT NULL DEFAULT 100,
                parent_mission_id NVARCHAR(450),
                branch_name NVARCHAR(450),
                dock_id NVARCHAR(450),
                process_id INT,
                pr_url NVARCHAR(450),
                commit_hash NVARCHAR(450),
                diff_snapshot NVARCHAR(MAX),
                agent_output NVARCHAR(MAX),
                prestaged_files NVARCHAR(MAX),
                preferred_model NVARCHAR(450),
                created_utc NVARCHAR(450) NOT NULL,
                started_utc NVARCHAR(450),
                completed_utc NVARCHAR(450),
                last_update_utc NVARCHAR(450) NOT NULL,
                CONSTRAINT FK_missions_voyage FOREIGN KEY (voyage_id) REFERENCES voyages(id) ON DELETE SET NULL,
                CONSTRAINT FK_missions_vessel FOREIGN KEY (vessel_id) REFERENCES vessels(id) ON DELETE SET NULL,
                CONSTRAINT FK_missions_captain FOREIGN KEY (captain_id) REFERENCES captains(id) ON DELETE SET NULL,
                CONSTRAINT FK_missions_parent FOREIGN KEY (parent_mission_id) REFERENCES missions(id)
            );";

        /// <summary>
        /// Docks table.
        /// </summary>
        public static readonly string Docks = @"
            CREATE TABLE docks (
                id NVARCHAR(450) NOT NULL PRIMARY KEY,
                tenant_id NVARCHAR(450),
                vessel_id NVARCHAR(450) NOT NULL,
                captain_id NVARCHAR(450),
                worktree_path NVARCHAR(450),
                branch_name NVARCHAR(450),
                active BIT NOT NULL DEFAULT 1,
                created_utc NVARCHAR(450) NOT NULL,
                last_update_utc NVARCHAR(450) NOT NULL,
                CONSTRAINT FK_docks_vessel FOREIGN KEY (vessel_id) REFERENCES vessels(id) ON DELETE CASCADE,
                CONSTRAINT FK_docks_captain FOREIGN KEY (captain_id) REFERENCES captains(id) ON DELETE SET NULL
            );";

        /// <summary>
        /// Signals table.
        /// </summary>
        public static readonly string Signals = @"
            CREATE TABLE signals (
                id NVARCHAR(450) NOT NULL PRIMARY KEY,
                tenant_id NVARCHAR(450),
                from_captain_id NVARCHAR(450),
                to_captain_id NVARCHAR(450),
                type NVARCHAR(450) NOT NULL DEFAULT 'Nudge',
                payload NVARCHAR(MAX),
                [read] BIT NOT NULL DEFAULT 0,
                created_utc NVARCHAR(450) NOT NULL,
                CONSTRAINT FK_signals_from_captain FOREIGN KEY (from_captain_id) REFERENCES captains(id) ON DELETE NO ACTION,
                CONSTRAINT FK_signals_to_captain FOREIGN KEY (to_captain_id) REFERENCES captains(id) ON DELETE NO ACTION
            );";

        /// <summary>
        /// Events table.
        /// </summary>
        public static readonly string Events = @"
            CREATE TABLE events (
                id NVARCHAR(450) NOT NULL PRIMARY KEY,
                tenant_id NVARCHAR(450),
                event_type NVARCHAR(450) NOT NULL,
                entity_type NVARCHAR(450),
                entity_id NVARCHAR(450),
                captain_id NVARCHAR(450),
                mission_id NVARCHAR(450),
                vessel_id NVARCHAR(450),
                voyage_id NVARCHAR(450),
                message NVARCHAR(MAX) NOT NULL,
                payload NVARCHAR(MAX),
                created_utc NVARCHAR(450) NOT NULL
            );";

        /// <summary>
        /// Merge entries table.
        /// </summary>
        public static readonly string MergeEntries = @"
            CREATE TABLE merge_entries (
                id NVARCHAR(450) NOT NULL PRIMARY KEY,
                tenant_id NVARCHAR(450),
                mission_id NVARCHAR(450),
                vessel_id NVARCHAR(450),
                branch_name NVARCHAR(450) NOT NULL,
                target_branch NVARCHAR(450) NOT NULL DEFAULT 'main',
                status NVARCHAR(450) NOT NULL DEFAULT 'Queued',
                priority INT NOT NULL DEFAULT 0,
                batch_id NVARCHAR(450),
                test_command NVARCHAR(MAX),
                test_output NVARCHAR(MAX),
                test_exit_code INT,
                created_utc NVARCHAR(450) NOT NULL,
                last_update_utc NVARCHAR(450) NOT NULL,
                test_started_utc NVARCHAR(450),
                completed_utc NVARCHAR(450)
            );";

        #endregion

        #region Indexes

        /// <summary>
        /// All index creation statements.
        /// </summary>
        public static readonly string[] Indexes = new string[]
        {
            // Tenants
            "CREATE INDEX idx_tenants_active ON tenants(active);",

            // Users
            "CREATE UNIQUE INDEX idx_users_tenant_email ON users(tenant_id, email);",
            "CREATE INDEX idx_users_tenant ON users(tenant_id);",
            "CREATE INDEX idx_users_email ON users(email);",

            // Credentials
            "CREATE UNIQUE INDEX idx_credentials_bearer ON credentials(bearer_token);",
            "CREATE INDEX idx_credentials_tenant ON credentials(tenant_id);",
            "CREATE INDEX idx_credentials_user ON credentials(user_id);",
            "CREATE INDEX idx_credentials_tenant_user ON credentials(tenant_id, user_id);",
            "CREATE INDEX idx_credentials_active ON credentials(active);",

            // Fleets
            "CREATE INDEX idx_fleets_tenant ON fleets(tenant_id);",
            "CREATE INDEX idx_fleets_tenant_name ON fleets(tenant_id, name);",
            "CREATE INDEX idx_fleets_created_utc ON fleets(created_utc);",

            // Vessels
            "CREATE INDEX idx_vessels_fleet ON vessels(fleet_id);",
            "CREATE INDEX idx_vessels_tenant ON vessels(tenant_id);",
            "CREATE INDEX idx_vessels_tenant_fleet ON vessels(tenant_id, fleet_id);",
            "CREATE INDEX idx_vessels_tenant_name ON vessels(tenant_id, name);",
            "CREATE INDEX idx_vessels_created_utc ON vessels(created_utc);",

            // Captains
            "CREATE INDEX idx_captains_state ON captains(state);",
            "CREATE INDEX idx_captains_tenant ON captains(tenant_id);",
            "CREATE INDEX idx_captains_tenant_state ON captains(tenant_id, state);",
            "CREATE INDEX idx_captains_created_utc ON captains(created_utc);",

            // Voyages
            "CREATE INDEX idx_voyages_status ON voyages(status);",
            "CREATE INDEX idx_voyages_tenant ON voyages(tenant_id);",
            "CREATE INDEX idx_voyages_tenant_status ON voyages(tenant_id, status);",
            "CREATE INDEX idx_voyages_created_utc ON voyages(created_utc);",

            // Missions
            "CREATE INDEX idx_missions_voyage ON missions(voyage_id);",
            "CREATE INDEX idx_missions_vessel ON missions(vessel_id);",
            "CREATE INDEX idx_missions_captain ON missions(captain_id);",
            "CREATE INDEX idx_missions_status ON missions(status);",
            "CREATE INDEX idx_missions_status_priority ON missions(status, priority ASC, created_utc ASC);",
            "CREATE INDEX idx_missions_vessel_status ON missions(vessel_id, status);",
            "CREATE INDEX idx_missions_tenant ON missions(tenant_id);",
            "CREATE INDEX idx_missions_tenant_status ON missions(tenant_id, status);",
            "CREATE INDEX idx_missions_tenant_vessel ON missions(tenant_id, vessel_id);",
            "CREATE INDEX idx_missions_tenant_voyage ON missions(tenant_id, voyage_id);",
            "CREATE INDEX idx_missions_tenant_captain ON missions(tenant_id, captain_id);",
            "CREATE INDEX idx_missions_tenant_status_priority ON missions(tenant_id, status, priority ASC, created_utc ASC);",

            // Docks
            "CREATE INDEX idx_docks_vessel ON docks(vessel_id);",
            "CREATE INDEX idx_docks_vessel_available ON docks(vessel_id, active, captain_id);",
            "CREATE INDEX idx_docks_tenant ON docks(tenant_id);",
            "CREATE INDEX idx_docks_tenant_vessel ON docks(tenant_id, vessel_id);",
            "CREATE INDEX idx_docks_tenant_vessel_available ON docks(tenant_id, vessel_id, active, captain_id);",
            "CREATE INDEX idx_docks_tenant_captain ON docks(tenant_id, captain_id);",
            "CREATE INDEX idx_docks_created_utc ON docks(created_utc);",

            // Signals
            "CREATE INDEX idx_signals_to_captain ON signals(to_captain_id);",
            "CREATE INDEX idx_signals_to_captain_read ON signals(to_captain_id, [read]);",
            "CREATE INDEX idx_signals_created ON signals(created_utc DESC);",
            "CREATE INDEX idx_signals_tenant ON signals(tenant_id);",
            "CREATE INDEX idx_signals_tenant_to_captain ON signals(tenant_id, to_captain_id);",
            "CREATE INDEX idx_signals_tenant_to_captain_read ON signals(tenant_id, to_captain_id, [read]);",
            "CREATE INDEX idx_signals_tenant_created ON signals(tenant_id, created_utc DESC);",

            // Events
            "CREATE INDEX idx_events_type ON events(event_type);",
            "CREATE INDEX idx_events_captain ON events(captain_id);",
            "CREATE INDEX idx_events_mission ON events(mission_id);",
            "CREATE INDEX idx_events_vessel ON events(vessel_id);",
            "CREATE INDEX idx_events_voyage ON events(voyage_id);",
            "CREATE INDEX idx_events_entity ON events(entity_type, entity_id);",
            "CREATE INDEX idx_events_created ON events(created_utc DESC);",
            "CREATE INDEX idx_events_tenant ON events(tenant_id);",
            "CREATE INDEX idx_events_tenant_type ON events(tenant_id, event_type);",
            "CREATE INDEX idx_events_tenant_entity ON events(tenant_id, entity_type, entity_id);",
            "CREATE INDEX idx_events_tenant_vessel ON events(tenant_id, vessel_id);",
            "CREATE INDEX idx_events_tenant_voyage ON events(tenant_id, voyage_id);",
            "CREATE INDEX idx_events_tenant_captain ON events(tenant_id, captain_id);",
            "CREATE INDEX idx_events_tenant_mission ON events(tenant_id, mission_id);",
            "CREATE INDEX idx_events_tenant_created ON events(tenant_id, created_utc DESC);",

            // Merge entries
            "CREATE INDEX idx_merge_entries_status ON merge_entries(status);",
            "CREATE INDEX idx_merge_entries_status_priority ON merge_entries(status, priority ASC, created_utc ASC);",
            "CREATE INDEX idx_merge_entries_vessel ON merge_entries(vessel_id);",
            "CREATE INDEX idx_merge_entries_mission ON merge_entries(mission_id);",
            "CREATE INDEX idx_merge_entries_completed ON merge_entries(completed_utc);",
            "CREATE INDEX idx_merge_entries_tenant ON merge_entries(tenant_id);",
            "CREATE INDEX idx_merge_entries_tenant_status ON merge_entries(tenant_id, status);",
            "CREATE INDEX idx_merge_entries_tenant_status_priority ON merge_entries(tenant_id, status, priority ASC, created_utc ASC);",
            "CREATE INDEX idx_merge_entries_tenant_vessel ON merge_entries(tenant_id, vessel_id);",
            "CREATE INDEX idx_merge_entries_tenant_mission ON merge_entries(tenant_id, mission_id);"
        };

        #endregion
    }
}
