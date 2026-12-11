namespace Armada.Core.Database.Postgresql.Queries
{
    using System.Collections.Generic;
    using Armada.Core.Database;

    /// <summary>
    /// Static class containing all CREATE TABLE and CREATE INDEX DDL statements for the Armada PostgreSQL schema.
    /// </summary>
    public static class TableQueries
    {
        #region Public-Methods

        /// <summary>
        /// Migration 101: the durable terminal-voyage reconciliation marker on missions. The backfill marks
        /// Failed and Cancelled missions whose failure reason ends, before any previous-reason suffix, in an
        /// unlanded reason code, exactly as TerminalVoyageMissionRule.IsReconciledFailureReason decides.
        /// </summary>
        public static readonly string[] MigrationV101Statements = new string[]
        {
            @"ALTER TABLE missions ADD COLUMN IF NOT EXISTS reconciled_utc TIMESTAMP NULL;",
            @"ALTER TABLE missions ADD COLUMN IF NOT EXISTS reconciled_reason TEXT NULL;",
            @"UPDATE missions SET reconciled_utc = COALESCE(completed_utc, last_update_utc), reconciled_reason = 'terminal_voyage_work_unlanded' WHERE reconciled_utc IS NULL AND status IN ('Failed', 'Cancelled') AND failure_reason IS NOT NULL AND length((CASE WHEN strpos(failure_reason, '; previous reason: ') > 0 THEN substr(failure_reason, 1, strpos(failure_reason, '; previous reason: ') - 1) ELSE failure_reason END)) > 31 AND right((CASE WHEN strpos(failure_reason, '; previous reason: ') > 0 THEN substr(failure_reason, 1, strpos(failure_reason, '; previous reason: ') - 1) ELSE failure_reason END), 31) = '(terminal_voyage_work_unlanded)';",
            @"UPDATE missions SET reconciled_utc = COALESCE(completed_utc, last_update_utc), reconciled_reason = 'terminal_voyage_commit_absent' WHERE reconciled_utc IS NULL AND status IN ('Failed', 'Cancelled') AND failure_reason IS NOT NULL AND length((CASE WHEN strpos(failure_reason, '; previous reason: ') > 0 THEN substr(failure_reason, 1, strpos(failure_reason, '; previous reason: ') - 1) ELSE failure_reason END)) > 31 AND right((CASE WHEN strpos(failure_reason, '; previous reason: ') > 0 THEN substr(failure_reason, 1, strpos(failure_reason, '; previous reason: ') - 1) ELSE failure_reason END), 31) = '(terminal_voyage_commit_absent)';",
            @"UPDATE missions SET reconciled_utc = COALESCE(completed_utc, last_update_utc), reconciled_reason = 'terminal_voyage_no_commit' WHERE reconciled_utc IS NULL AND status IN ('Failed', 'Cancelled') AND failure_reason IS NOT NULL AND length((CASE WHEN strpos(failure_reason, '; previous reason: ') > 0 THEN substr(failure_reason, 1, strpos(failure_reason, '; previous reason: ') - 1) ELSE failure_reason END)) > 27 AND right((CASE WHEN strpos(failure_reason, '; previous reason: ') > 0 THEN substr(failure_reason, 1, strpos(failure_reason, '; previous reason: ') - 1) ELSE failure_reason END), 27) = '(terminal_voyage_no_commit)';"
        };

        /// <summary>
        /// Get all schema migrations for the Armada PostgreSQL database.
        /// </summary>
        /// <returns>List of schema migrations.</returns>
        public static List<SchemaMigration> GetMigrations()
        {
            return new List<SchemaMigration>
            {
                new SchemaMigration(1, "Full schema with multi-tenant support: all tables, indexes, and tenant columns",
                    // Tenants
                    @"CREATE TABLE IF NOT EXISTS tenants (
                        id TEXT PRIMARY KEY,
                        name TEXT NOT NULL,
                        active BOOLEAN NOT NULL DEFAULT TRUE,
                        created_utc TIMESTAMP NOT NULL,
                        last_update_utc TIMESTAMP NOT NULL
                    );",
                    @"CREATE INDEX IF NOT EXISTS idx_tenants_active ON tenants(active);",

                    // Users
                    @"CREATE TABLE IF NOT EXISTS users (
                        id TEXT PRIMARY KEY,
                        tenant_id TEXT NOT NULL,
                        email TEXT NOT NULL,
                        password_sha256 TEXT NOT NULL,
                        first_name TEXT,
                        last_name TEXT,
                        is_admin BOOLEAN NOT NULL DEFAULT FALSE,
                        is_tenant_admin BOOLEAN NOT NULL DEFAULT FALSE,
                        active BOOLEAN NOT NULL DEFAULT TRUE,
                        created_utc TIMESTAMP NOT NULL,
                        last_update_utc TIMESTAMP NOT NULL,
                        FOREIGN KEY (tenant_id) REFERENCES tenants(id) ON DELETE CASCADE
                    );",
                    @"CREATE UNIQUE INDEX IF NOT EXISTS idx_users_tenant_email ON users(tenant_id, email);",
                    @"CREATE INDEX IF NOT EXISTS idx_users_tenant ON users(tenant_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_users_email ON users(email);",

                    // Credentials
                    @"CREATE TABLE IF NOT EXISTS credentials (
                        id TEXT PRIMARY KEY,
                        tenant_id TEXT NOT NULL,
                        user_id TEXT NOT NULL,
                        name TEXT,
                        bearer_token TEXT NOT NULL UNIQUE,
                        active BOOLEAN NOT NULL DEFAULT TRUE,
                        created_utc TIMESTAMP NOT NULL,
                        last_update_utc TIMESTAMP NOT NULL,
                        FOREIGN KEY (tenant_id) REFERENCES tenants(id) ON DELETE CASCADE,
                        FOREIGN KEY (user_id) REFERENCES users(id) ON DELETE CASCADE
                    );",
                    @"CREATE INDEX IF NOT EXISTS idx_credentials_tenant ON credentials(tenant_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_credentials_user ON credentials(user_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_credentials_bearer ON credentials(bearer_token);",
                    @"CREATE INDEX IF NOT EXISTS idx_credentials_tenant_user ON credentials(tenant_id, user_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_credentials_active ON credentials(active);",

                    // Fleets
                    @"CREATE TABLE IF NOT EXISTS fleets (
                        id TEXT PRIMARY KEY,
                        tenant_id TEXT,
                        name TEXT NOT NULL,
                        description TEXT,
                        active BOOLEAN NOT NULL DEFAULT TRUE,
                        created_utc TIMESTAMP NOT NULL,
                        last_update_utc TIMESTAMP NOT NULL
                    );",
                    @"CREATE INDEX IF NOT EXISTS idx_fleets_tenant ON fleets(tenant_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_fleets_tenant_name ON fleets(tenant_id, name);",
                    @"CREATE INDEX IF NOT EXISTS idx_fleets_created_utc ON fleets(created_utc);",

                    // Vessels
                    @"CREATE TABLE IF NOT EXISTS vessels (
                        id TEXT PRIMARY KEY,
                        tenant_id TEXT,
                        fleet_id TEXT,
                        name TEXT NOT NULL,
                        repo_url TEXT,
                        local_path TEXT,
                        working_directory TEXT,
                        project_context TEXT,
                        style_guide TEXT,
                        enable_model_context BOOLEAN NOT NULL DEFAULT TRUE,
                        model_context TEXT,
                        landing_mode TEXT,
                        branch_cleanup_policy TEXT,
                        allow_concurrent_missions BOOLEAN NOT NULL DEFAULT FALSE,
                        last_reflection_mission_id TEXT,
                        reflection_threshold INTEGER,
                        reorganize_threshold INTEGER,
                        pack_curate_threshold INTEGER,
                        default_branch TEXT NOT NULL DEFAULT 'main',
                        active BOOLEAN NOT NULL DEFAULT TRUE,
                        created_utc TIMESTAMP NOT NULL,
                        last_update_utc TIMESTAMP NOT NULL,
                        FOREIGN KEY (fleet_id) REFERENCES fleets(id) ON DELETE SET NULL
                    );",
                    @"CREATE INDEX IF NOT EXISTS idx_vessels_fleet ON vessels(fleet_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_vessels_tenant ON vessels(tenant_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_vessels_tenant_fleet ON vessels(tenant_id, fleet_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_vessels_tenant_name ON vessels(tenant_id, name);",
                    @"CREATE INDEX IF NOT EXISTS idx_vessels_created_utc ON vessels(created_utc);",

                    // Captains
                    @"CREATE TABLE IF NOT EXISTS captains (
                        id TEXT PRIMARY KEY,
                        tenant_id TEXT,
                        name TEXT NOT NULL,
                        runtime TEXT NOT NULL DEFAULT 'ClaudeCode',
                        system_instructions TEXT,
                        runtime_options_json TEXT,
                        state TEXT NOT NULL DEFAULT 'Idle',
                        current_mission_id TEXT,
                        current_dock_id TEXT,
                        process_id INTEGER,
                        recovery_attempts INTEGER NOT NULL DEFAULT 0,
                        last_heartbeat_utc TIMESTAMP,
                        last_process_alive_utc TIMESTAMP,
                        created_utc TIMESTAMP NOT NULL,
                        last_update_utc TIMESTAMP NOT NULL
                    );",
                    @"CREATE INDEX IF NOT EXISTS idx_captains_state ON captains(state);",
                    @"CREATE INDEX IF NOT EXISTS idx_captains_tenant ON captains(tenant_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_captains_tenant_state ON captains(tenant_id, state);",
                    @"CREATE INDEX IF NOT EXISTS idx_captains_created_utc ON captains(created_utc);",

                    // Voyages
                    @"CREATE TABLE IF NOT EXISTS voyages (
                        id TEXT PRIMARY KEY,
                        tenant_id TEXT,
                        title TEXT NOT NULL,
                        description TEXT,
                        status TEXT NOT NULL DEFAULT 'Open',
                        created_utc TIMESTAMP NOT NULL,
                        completed_utc TIMESTAMP,
                        last_update_utc TIMESTAMP NOT NULL,
                        auto_push BOOLEAN,
                        auto_create_pull_requests BOOLEAN,
                        auto_merge_pull_requests BOOLEAN,
                        landing_mode TEXT
                    );",
                    @"CREATE INDEX IF NOT EXISTS idx_voyages_status ON voyages(status);",
                    @"CREATE INDEX IF NOT EXISTS idx_voyages_tenant ON voyages(tenant_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_voyages_tenant_status ON voyages(tenant_id, status);",
                    @"CREATE INDEX IF NOT EXISTS idx_voyages_created_utc ON voyages(created_utc);",

                    // Missions
                    @"CREATE TABLE IF NOT EXISTS missions (
                        id TEXT PRIMARY KEY,
                        tenant_id TEXT,
                        voyage_id TEXT,
                        vessel_id TEXT,
                        captain_id TEXT,
                        title TEXT NOT NULL,
                        description TEXT,
                        status TEXT NOT NULL DEFAULT 'Pending',
                        priority INTEGER NOT NULL DEFAULT 100,
                        parent_mission_id TEXT,
                        branch_name TEXT,
                        dock_id TEXT,
                        process_id INTEGER,
                        pr_url TEXT,
                        commit_hash TEXT,
                        diff_snapshot TEXT,
                        agent_output TEXT,
                        prestaged_files TEXT,
                        preferred_model TEXT,
                        created_utc TIMESTAMP NOT NULL,
                        started_utc TIMESTAMP,
                        completed_utc TIMESTAMP,
                        last_update_utc TIMESTAMP NOT NULL,
                        FOREIGN KEY (voyage_id) REFERENCES voyages(id) ON DELETE SET NULL,
                        FOREIGN KEY (vessel_id) REFERENCES vessels(id) ON DELETE SET NULL,
                        FOREIGN KEY (captain_id) REFERENCES captains(id) ON DELETE SET NULL,
                        FOREIGN KEY (parent_mission_id) REFERENCES missions(id) ON DELETE SET NULL
                    );",
                    @"CREATE INDEX IF NOT EXISTS idx_missions_voyage ON missions(voyage_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_missions_vessel ON missions(vessel_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_missions_captain ON missions(captain_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_missions_status ON missions(status);",
                    @"CREATE INDEX IF NOT EXISTS idx_missions_status_priority ON missions(status, priority ASC, created_utc ASC);",
                    @"CREATE INDEX IF NOT EXISTS idx_missions_vessel_status ON missions(vessel_id, status);",
                    @"CREATE INDEX IF NOT EXISTS idx_missions_tenant ON missions(tenant_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_missions_tenant_status ON missions(tenant_id, status);",
                    @"CREATE INDEX IF NOT EXISTS idx_missions_tenant_vessel ON missions(tenant_id, vessel_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_missions_tenant_voyage ON missions(tenant_id, voyage_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_missions_tenant_captain ON missions(tenant_id, captain_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_missions_tenant_status_priority ON missions(tenant_id, status, priority ASC, created_utc ASC);",

                    // Docks
                    @"CREATE TABLE IF NOT EXISTS docks (
                        id TEXT PRIMARY KEY,
                        tenant_id TEXT,
                        vessel_id TEXT NOT NULL,
                        captain_id TEXT,
                        worktree_path TEXT,
                        branch_name TEXT,
                        active BOOLEAN NOT NULL DEFAULT TRUE,
                        created_utc TIMESTAMP NOT NULL,
                        last_update_utc TIMESTAMP NOT NULL,
                        FOREIGN KEY (vessel_id) REFERENCES vessels(id) ON DELETE CASCADE,
                        FOREIGN KEY (captain_id) REFERENCES captains(id) ON DELETE SET NULL
                    );",
                    @"CREATE INDEX IF NOT EXISTS idx_docks_vessel ON docks(vessel_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_docks_vessel_available ON docks(vessel_id, active, captain_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_docks_tenant ON docks(tenant_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_docks_tenant_vessel ON docks(tenant_id, vessel_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_docks_tenant_vessel_available ON docks(tenant_id, vessel_id, active, captain_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_docks_tenant_captain ON docks(tenant_id, captain_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_docks_created_utc ON docks(created_utc);",

                    // Signals
                    @"CREATE TABLE IF NOT EXISTS signals (
                        id TEXT PRIMARY KEY,
                        tenant_id TEXT,
                        from_captain_id TEXT,
                        to_captain_id TEXT,
                        type TEXT NOT NULL DEFAULT 'Nudge',
                        payload TEXT,
                        read BOOLEAN NOT NULL DEFAULT FALSE,
                        created_utc TEXT NOT NULL,
                        FOREIGN KEY (from_captain_id) REFERENCES captains(id) ON DELETE SET NULL,
                        FOREIGN KEY (to_captain_id) REFERENCES captains(id) ON DELETE SET NULL
                    );",
                    @"CREATE INDEX IF NOT EXISTS idx_signals_to_captain ON signals(to_captain_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_signals_to_captain_read ON signals(to_captain_id, read);",
                    @"CREATE INDEX IF NOT EXISTS idx_signals_created ON signals(created_utc DESC);",
                    @"CREATE INDEX IF NOT EXISTS idx_signals_tenant ON signals(tenant_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_signals_tenant_to_captain ON signals(tenant_id, to_captain_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_signals_tenant_to_captain_read ON signals(tenant_id, to_captain_id, read);",
                    @"CREATE INDEX IF NOT EXISTS idx_signals_tenant_created ON signals(tenant_id, created_utc DESC);",

                    // Events
                    @"CREATE TABLE IF NOT EXISTS events (
                        id TEXT PRIMARY KEY,
                        tenant_id TEXT,
                        event_type TEXT NOT NULL,
                        entity_type TEXT,
                        entity_id TEXT,
                        captain_id TEXT,
                        mission_id TEXT,
                        vessel_id TEXT,
                        voyage_id TEXT,
                        message TEXT NOT NULL,
                        payload TEXT,
                        created_utc TEXT NOT NULL
                    );",
                    @"CREATE INDEX IF NOT EXISTS idx_events_type ON events(event_type);",
                    @"CREATE INDEX IF NOT EXISTS idx_events_captain ON events(captain_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_events_mission ON events(mission_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_events_vessel ON events(vessel_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_events_voyage ON events(voyage_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_events_entity ON events(entity_type, entity_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_events_created ON events(created_utc DESC);",
                    @"CREATE INDEX IF NOT EXISTS idx_events_tenant ON events(tenant_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_events_tenant_type ON events(tenant_id, event_type);",
                    @"CREATE INDEX IF NOT EXISTS idx_events_tenant_entity ON events(tenant_id, entity_type, entity_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_events_tenant_vessel ON events(tenant_id, vessel_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_events_tenant_voyage ON events(tenant_id, voyage_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_events_tenant_captain ON events(tenant_id, captain_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_events_tenant_mission ON events(tenant_id, mission_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_events_tenant_created ON events(tenant_id, created_utc DESC);",

                    // Merge entries
                    @"CREATE TABLE IF NOT EXISTS merge_entries (
                        id TEXT PRIMARY KEY,
                        tenant_id TEXT,
                        mission_id TEXT,
                        vessel_id TEXT,
                        branch_name TEXT NOT NULL,
                        target_branch TEXT NOT NULL DEFAULT 'main',
                        status TEXT NOT NULL DEFAULT 'Queued',
                        priority INTEGER NOT NULL DEFAULT 0,
                        batch_id TEXT,
                        test_command TEXT,
                        test_output TEXT,
                        test_exit_code INTEGER,
                        created_utc TEXT NOT NULL,
                        last_update_utc TEXT NOT NULL,
                        test_started_utc TEXT,
                        completed_utc TEXT
                    );",
                    @"CREATE INDEX IF NOT EXISTS idx_merge_entries_status ON merge_entries(status);",
                    @"CREATE INDEX IF NOT EXISTS idx_merge_entries_status_priority ON merge_entries(status, priority ASC, created_utc ASC);",
                    @"CREATE INDEX IF NOT EXISTS idx_merge_entries_vessel ON merge_entries(vessel_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_merge_entries_mission ON merge_entries(mission_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_merge_entries_completed ON merge_entries(completed_utc);",
                    @"CREATE INDEX IF NOT EXISTS idx_merge_entries_tenant ON merge_entries(tenant_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_merge_entries_tenant_status ON merge_entries(tenant_id, status);",
                    @"CREATE INDEX IF NOT EXISTS idx_merge_entries_tenant_status_priority ON merge_entries(tenant_id, status, priority ASC, created_utc ASC);",
                    @"CREATE INDEX IF NOT EXISTS idx_merge_entries_tenant_vessel ON merge_entries(tenant_id, vessel_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_merge_entries_tenant_mission ON merge_entries(tenant_id, mission_id);"
                ),
                new SchemaMigration(2, "Protected resources and user ownership",
                    @"ALTER TABLE tenants ADD COLUMN IF NOT EXISTS is_protected BOOLEAN NOT NULL DEFAULT FALSE;",
                    @"ALTER TABLE users ADD COLUMN IF NOT EXISTS is_protected BOOLEAN NOT NULL DEFAULT FALSE;",
                    @"ALTER TABLE credentials ADD COLUMN IF NOT EXISTS is_protected BOOLEAN NOT NULL DEFAULT FALSE;",
                    @"UPDATE tenants SET is_protected = TRUE WHERE id IN ('default', 'ten_system');",
                    @"UPDATE users SET is_protected = TRUE WHERE id IN ('default', 'usr_system');",
                    @"UPDATE credentials SET is_protected = TRUE WHERE user_id IN ('default', 'usr_system');",
                    @"ALTER TABLE fleets ADD COLUMN IF NOT EXISTS user_id TEXT;",
                    @"ALTER TABLE vessels ADD COLUMN IF NOT EXISTS user_id TEXT;",
                    @"ALTER TABLE captains ADD COLUMN IF NOT EXISTS user_id TEXT;",
                    @"ALTER TABLE voyages ADD COLUMN IF NOT EXISTS user_id TEXT;",
                    @"ALTER TABLE missions ADD COLUMN IF NOT EXISTS user_id TEXT;",
                    @"ALTER TABLE docks ADD COLUMN IF NOT EXISTS user_id TEXT;",
                    @"ALTER TABLE signals ADD COLUMN IF NOT EXISTS user_id TEXT;",
                    @"ALTER TABLE events ADD COLUMN IF NOT EXISTS user_id TEXT;",
                    @"ALTER TABLE merge_entries ADD COLUMN IF NOT EXISTS user_id TEXT;",
                    @"UPDATE fleets f SET user_id = COALESCE((SELECT u.id FROM users u WHERE u.tenant_id = f.tenant_id ORDER BY u.created_utc LIMIT 1), 'default') WHERE user_id IS NULL;",
                    @"UPDATE vessels v SET user_id = COALESCE((SELECT u.id FROM users u WHERE u.tenant_id = v.tenant_id ORDER BY u.created_utc LIMIT 1), 'default') WHERE user_id IS NULL;",
                    @"UPDATE captains c SET user_id = COALESCE((SELECT u.id FROM users u WHERE u.tenant_id = c.tenant_id ORDER BY u.created_utc LIMIT 1), 'default') WHERE user_id IS NULL;",
                    @"UPDATE voyages v SET user_id = COALESCE((SELECT u.id FROM users u WHERE u.tenant_id = v.tenant_id ORDER BY u.created_utc LIMIT 1), 'default') WHERE user_id IS NULL;",
                    @"UPDATE missions m SET user_id = COALESCE((SELECT u.id FROM users u WHERE u.tenant_id = m.tenant_id ORDER BY u.created_utc LIMIT 1), 'default') WHERE user_id IS NULL;",
                    @"UPDATE docks d SET user_id = COALESCE((SELECT u.id FROM users u WHERE u.tenant_id = d.tenant_id ORDER BY u.created_utc LIMIT 1), 'default') WHERE user_id IS NULL;",
                    @"UPDATE signals s SET user_id = COALESCE((SELECT u.id FROM users u WHERE u.tenant_id = s.tenant_id ORDER BY u.created_utc LIMIT 1), 'default') WHERE user_id IS NULL;",
                    @"UPDATE events e SET user_id = COALESCE((SELECT u.id FROM users u WHERE u.tenant_id = e.tenant_id ORDER BY u.created_utc LIMIT 1), 'default') WHERE user_id IS NULL;",
                    @"UPDATE merge_entries m SET user_id = COALESCE((SELECT u.id FROM users u WHERE u.tenant_id = m.tenant_id ORDER BY u.created_utc LIMIT 1), 'default') WHERE user_id IS NULL;",
                    @"ALTER TABLE fleets ADD CONSTRAINT fk_fleets_user FOREIGN KEY (user_id) REFERENCES users(id);",
                    @"ALTER TABLE vessels ADD CONSTRAINT fk_vessels_user FOREIGN KEY (user_id) REFERENCES users(id);",
                    @"ALTER TABLE captains ADD CONSTRAINT fk_captains_user FOREIGN KEY (user_id) REFERENCES users(id);",
                    @"ALTER TABLE voyages ADD CONSTRAINT fk_voyages_user FOREIGN KEY (user_id) REFERENCES users(id);",
                    @"ALTER TABLE missions ADD CONSTRAINT fk_missions_user FOREIGN KEY (user_id) REFERENCES users(id);",
                    @"ALTER TABLE docks ADD CONSTRAINT fk_docks_user FOREIGN KEY (user_id) REFERENCES users(id);",
                    @"ALTER TABLE signals ADD CONSTRAINT fk_signals_user FOREIGN KEY (user_id) REFERENCES users(id);",
                    @"ALTER TABLE events ADD CONSTRAINT fk_events_user FOREIGN KEY (user_id) REFERENCES users(id);",
                    @"ALTER TABLE merge_entries ADD CONSTRAINT fk_merge_entries_user FOREIGN KEY (user_id) REFERENCES users(id);",
                    @"CREATE INDEX IF NOT EXISTS idx_fleets_user ON fleets(user_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_fleets_tenant_user ON fleets(tenant_id, user_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_vessels_user ON vessels(user_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_vessels_tenant_user ON vessels(tenant_id, user_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_captains_user ON captains(user_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_captains_tenant_user ON captains(tenant_id, user_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_voyages_user ON voyages(user_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_voyages_tenant_user ON voyages(tenant_id, user_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_missions_user ON missions(user_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_missions_tenant_user ON missions(tenant_id, user_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_docks_user ON docks(user_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_docks_tenant_user ON docks(tenant_id, user_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_signals_user ON signals(user_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_signals_tenant_user ON signals(tenant_id, user_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_events_user ON events(user_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_events_tenant_user ON events(tenant_id, user_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_merge_entries_user ON merge_entries(user_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_merge_entries_tenant_user ON merge_entries(tenant_id, user_id);"
                ),
                new SchemaMigration(3, "Add operational tenant foreign keys",
                    @"DO $$ BEGIN
                        IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'fk_fleets_tenant') THEN
                            ALTER TABLE fleets ADD CONSTRAINT fk_fleets_tenant FOREIGN KEY (tenant_id) REFERENCES tenants(id);
                        END IF;
                    END $$;",
                    @"DO $$ BEGIN
                        IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'fk_vessels_tenant') THEN
                            ALTER TABLE vessels ADD CONSTRAINT fk_vessels_tenant FOREIGN KEY (tenant_id) REFERENCES tenants(id);
                        END IF;
                    END $$;",
                    @"DO $$ BEGIN
                        IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'fk_captains_tenant') THEN
                            ALTER TABLE captains ADD CONSTRAINT fk_captains_tenant FOREIGN KEY (tenant_id) REFERENCES tenants(id);
                        END IF;
                    END $$;",
                    @"DO $$ BEGIN
                        IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'fk_voyages_tenant') THEN
                            ALTER TABLE voyages ADD CONSTRAINT fk_voyages_tenant FOREIGN KEY (tenant_id) REFERENCES tenants(id);
                        END IF;
                    END $$;",
                    @"DO $$ BEGIN
                        IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'fk_missions_tenant') THEN
                            ALTER TABLE missions ADD CONSTRAINT fk_missions_tenant FOREIGN KEY (tenant_id) REFERENCES tenants(id);
                        END IF;
                    END $$;",
                    @"DO $$ BEGIN
                        IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'fk_docks_tenant') THEN
                            ALTER TABLE docks ADD CONSTRAINT fk_docks_tenant FOREIGN KEY (tenant_id) REFERENCES tenants(id);
                        END IF;
                    END $$;",
                    @"DO $$ BEGIN
                        IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'fk_signals_tenant') THEN
                            ALTER TABLE signals ADD CONSTRAINT fk_signals_tenant FOREIGN KEY (tenant_id) REFERENCES tenants(id);
                        END IF;
                    END $$;",
                    @"DO $$ BEGIN
                        IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'fk_events_tenant') THEN
                            ALTER TABLE events ADD CONSTRAINT fk_events_tenant FOREIGN KEY (tenant_id) REFERENCES tenants(id);
                        END IF;
                    END $$;",
                    @"DO $$ BEGIN
                        IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'fk_merge_entries_tenant') THEN
                            ALTER TABLE merge_entries ADD CONSTRAINT fk_merge_entries_tenant FOREIGN KEY (tenant_id) REFERENCES tenants(id);
                        END IF;
                    END $$;"
                ),
                new SchemaMigration(4, "Add tenant admin role to users",
                    @"ALTER TABLE users ADD COLUMN IF NOT EXISTS is_tenant_admin BOOLEAN NOT NULL DEFAULT FALSE;",
                    @"UPDATE users SET is_tenant_admin = TRUE WHERE is_admin = TRUE;"
                ),
                new SchemaMigration(5, "Add enable_model_context and model_context to vessels",
                    @"ALTER TABLE vessels ADD COLUMN IF NOT EXISTS enable_model_context BOOLEAN NOT NULL DEFAULT TRUE;",
                    @"ALTER TABLE vessels ADD COLUMN IF NOT EXISTS model_context TEXT;"
                ),
                new SchemaMigration(6, "Add system_instructions to captains",
                    @"ALTER TABLE captains ADD COLUMN IF NOT EXISTS system_instructions TEXT;"
                ),
                new SchemaMigration(7, "Add prompt_templates table",
                    @"CREATE TABLE IF NOT EXISTS prompt_templates (
                        id TEXT PRIMARY KEY,
                        tenant_id TEXT,
                        name TEXT NOT NULL,
                        description TEXT,
                        category TEXT NOT NULL DEFAULT 'mission',
                        content TEXT NOT NULL,
                        is_built_in BOOLEAN NOT NULL DEFAULT FALSE,
                        active BOOLEAN NOT NULL DEFAULT TRUE,
                        created_utc TIMESTAMP NOT NULL,
                        last_update_utc TIMESTAMP NOT NULL,
                        FOREIGN KEY (tenant_id) REFERENCES tenants(id)
                    );",
                    @"CREATE UNIQUE INDEX IF NOT EXISTS idx_prompt_templates_tenant_name ON prompt_templates(tenant_id, name);",
                    @"CREATE INDEX IF NOT EXISTS idx_prompt_templates_category ON prompt_templates(category);",
                    @"CREATE INDEX IF NOT EXISTS idx_prompt_templates_active ON prompt_templates(active);"
                ),
                new SchemaMigration(8, "Add personas table",
                    @"CREATE TABLE IF NOT EXISTS personas (
                        id TEXT PRIMARY KEY,
                        tenant_id TEXT,
                        name TEXT NOT NULL,
                        description TEXT,
                        prompt_template_name TEXT NOT NULL,
                        is_built_in BOOLEAN NOT NULL DEFAULT FALSE,
                        active BOOLEAN NOT NULL DEFAULT TRUE,
                        created_utc TIMESTAMP NOT NULL,
                        last_update_utc TIMESTAMP NOT NULL,
                        FOREIGN KEY (tenant_id) REFERENCES tenants(id)
                    );",
                    @"CREATE UNIQUE INDEX IF NOT EXISTS idx_personas_tenant_name ON personas(tenant_id, name);",
                    @"CREATE INDEX IF NOT EXISTS idx_personas_active ON personas(active);",
                    @"CREATE INDEX IF NOT EXISTS idx_personas_prompt_template ON personas(prompt_template_name);"
                ),
                new SchemaMigration(9, "Add captain persona fields",
                    @"ALTER TABLE captains ADD COLUMN IF NOT EXISTS allowed_personas TEXT;",
                    @"ALTER TABLE captains ADD COLUMN IF NOT EXISTS preferred_persona TEXT;",
                    @"CREATE INDEX IF NOT EXISTS idx_captains_preferred_persona ON captains(preferred_persona);"
                ),
                new SchemaMigration(10, "Add mission persona and dependency fields",
                    @"ALTER TABLE missions ADD COLUMN IF NOT EXISTS persona TEXT;",
                    @"ALTER TABLE missions ADD COLUMN IF NOT EXISTS depends_on_mission_id TEXT;",
                    @"CREATE INDEX IF NOT EXISTS idx_missions_persona ON missions(persona);",
                    @"CREATE INDEX IF NOT EXISTS idx_missions_depends_on ON missions(depends_on_mission_id);"
                ),
                new SchemaMigration(11, "Add pipelines and pipeline_stages tables",
                    @"CREATE TABLE IF NOT EXISTS pipelines (
                        id TEXT PRIMARY KEY,
                        tenant_id TEXT,
                        name TEXT NOT NULL,
                        description TEXT,
                        is_built_in BOOLEAN NOT NULL DEFAULT FALSE,
                        active BOOLEAN NOT NULL DEFAULT TRUE,
                        created_utc TIMESTAMP NOT NULL,
                        last_update_utc TIMESTAMP NOT NULL,
                        FOREIGN KEY (tenant_id) REFERENCES tenants(id)
                    );",
                    @"CREATE TABLE IF NOT EXISTS pipeline_stages (
                        id TEXT PRIMARY KEY,
                        pipeline_id TEXT NOT NULL,
                        stage_order INTEGER NOT NULL,
                        persona_name TEXT NOT NULL,
                        is_optional BOOLEAN NOT NULL DEFAULT FALSE,
                        description TEXT,
                        FOREIGN KEY (pipeline_id) REFERENCES pipelines(id) ON DELETE CASCADE
                    );",
                    @"CREATE UNIQUE INDEX IF NOT EXISTS idx_pipelines_tenant_name ON pipelines(tenant_id, name);",
                    @"CREATE INDEX IF NOT EXISTS idx_pipelines_active ON pipelines(active);",
                    @"CREATE INDEX IF NOT EXISTS idx_pipeline_stages_pipeline ON pipeline_stages(pipeline_id);",
                    @"CREATE UNIQUE INDEX IF NOT EXISTS idx_pipeline_stages_order ON pipeline_stages(pipeline_id, stage_order);",
                    @"CREATE INDEX IF NOT EXISTS idx_pipeline_stages_persona ON pipeline_stages(persona_name);",
                    @"ALTER TABLE fleets ADD COLUMN IF NOT EXISTS default_pipeline_id TEXT;",
                    @"ALTER TABLE vessels ADD COLUMN IF NOT EXISTS default_pipeline_id TEXT;",
                    @"CREATE INDEX IF NOT EXISTS idx_fleets_default_pipeline ON fleets(default_pipeline_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_vessels_default_pipeline ON vessels(default_pipeline_id);"
                ),
                new SchemaMigration(12, "Add failure_reason to missions",
                    @"ALTER TABLE missions ADD COLUMN IF NOT EXISTS failure_reason TEXT;"
                ),
                new SchemaMigration(13, "Add agent_output to missions",
                    @"ALTER TABLE missions ADD COLUMN IF NOT EXISTS agent_output TEXT;"
                ),
                new SchemaMigration(26, "Add model to captains",
                    @"ALTER TABLE captains ADD COLUMN model TEXT NULL;"
                ),
                new SchemaMigration(27, "Add total_runtime_ms to missions",
                    @"ALTER TABLE missions ADD COLUMN total_runtime_ms BIGINT NULL;"
                ),
                new SchemaMigration(28, "Add playbooks and mission/voyage playbook associations",
                    @"CREATE TABLE IF NOT EXISTS playbooks (
                        id TEXT PRIMARY KEY,
                        tenant_id TEXT,
                        user_id TEXT,
                        file_name TEXT NOT NULL,
                        description TEXT,
                        content TEXT NOT NULL,
                        active BOOLEAN NOT NULL DEFAULT TRUE,
                        created_utc TIMESTAMP NOT NULL,
                        last_update_utc TIMESTAMP NOT NULL,
                        FOREIGN KEY (tenant_id) REFERENCES tenants(id) ON DELETE CASCADE,
                        FOREIGN KEY (user_id) REFERENCES users(id) ON DELETE SET NULL
                    );",
                    @"CREATE UNIQUE INDEX IF NOT EXISTS idx_playbooks_tenant_file_name ON playbooks(tenant_id, file_name);",
                    @"CREATE INDEX IF NOT EXISTS idx_playbooks_tenant ON playbooks(tenant_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_playbooks_user ON playbooks(user_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_playbooks_active ON playbooks(active);",
                    @"CREATE TABLE IF NOT EXISTS voyage_playbooks (
                        voyage_id TEXT NOT NULL,
                        playbook_id TEXT NOT NULL,
                        selection_order INTEGER NOT NULL,
                        delivery_mode TEXT NOT NULL,
                        PRIMARY KEY (voyage_id, selection_order),
                        FOREIGN KEY (voyage_id) REFERENCES voyages(id) ON DELETE CASCADE,
                        FOREIGN KEY (playbook_id) REFERENCES playbooks(id) ON DELETE CASCADE
                    );",
                    @"CREATE INDEX IF NOT EXISTS idx_voyage_playbooks_playbook ON voyage_playbooks(playbook_id);",
                    @"CREATE TABLE IF NOT EXISTS mission_playbook_snapshots (
                        mission_id TEXT NOT NULL,
                        selection_order INTEGER NOT NULL,
                        playbook_id TEXT,
                        file_name TEXT NOT NULL,
                        description TEXT,
                        content TEXT NOT NULL,
                        delivery_mode TEXT NOT NULL,
                        resolved_path TEXT,
                        worktree_relative_path TEXT,
                        source_last_update_utc TIMESTAMP,
                        PRIMARY KEY (mission_id, selection_order),
                        FOREIGN KEY (mission_id) REFERENCES missions(id) ON DELETE CASCADE,
                        FOREIGN KEY (playbook_id) REFERENCES playbooks(id) ON DELETE SET NULL
                    );",
                    @"CREATE INDEX IF NOT EXISTS idx_mission_playbook_snapshots_playbook ON mission_playbook_snapshots(playbook_id);"
                ),
                new SchemaMigration(29, "Add prestaged_files JSON column to missions",
                    @"ALTER TABLE missions ADD COLUMN IF NOT EXISTS prestaged_files TEXT;"
                ),
                new SchemaMigration(30, "Add protected_paths JSON column to vessels",
                    @"ALTER TABLE vessels ADD COLUMN IF NOT EXISTS protected_paths TEXT;"
                ),
                new SchemaMigration(31, "Add preferred_model column to missions",
                    @"ALTER TABLE missions ADD COLUMN IF NOT EXISTS preferred_model TEXT;"
                ),
                new SchemaMigration(32, "Add auto_land_predicate JSON column to vessels",
                    @"ALTER TABLE vessels ADD COLUMN IF NOT EXISTS auto_land_predicate TEXT;"
                ),
                new SchemaMigration(33, "Add audit columns to merge_entries and calibration counter to vessels",
                    @"ALTER TABLE merge_entries ADD COLUMN IF NOT EXISTS audit_lane TEXT;",
                    @"ALTER TABLE merge_entries ADD COLUMN IF NOT EXISTS audit_convention_passed BOOLEAN;",
                    @"ALTER TABLE merge_entries ADD COLUMN IF NOT EXISTS audit_convention_notes TEXT;",
                    @"ALTER TABLE merge_entries ADD COLUMN IF NOT EXISTS audit_critical_trigger TEXT;",
                    @"ALTER TABLE merge_entries ADD COLUMN IF NOT EXISTS audit_deep_picked BOOLEAN;",
                    @"ALTER TABLE merge_entries ADD COLUMN IF NOT EXISTS audit_deep_completed_utc TEXT;",
                    @"ALTER TABLE merge_entries ADD COLUMN IF NOT EXISTS audit_deep_verdict TEXT;",
                    @"ALTER TABLE merge_entries ADD COLUMN IF NOT EXISTS audit_deep_notes TEXT;",
                    @"ALTER TABLE merge_entries ADD COLUMN IF NOT EXISTS audit_deep_recommended_action TEXT;",
                    @"ALTER TABLE vessels ADD COLUMN IF NOT EXISTS auto_land_calibration_landed_count INTEGER NOT NULL DEFAULT 0;"
                ),
                new SchemaMigration(34, "Add default_playbooks JSON column to vessels",
                    @"ALTER TABLE vessels ADD COLUMN IF NOT EXISTS default_playbooks TEXT;"
                ),
                new SchemaMigration(35, "Add preferred_model column to pipeline_stages for per-stage model override",
                    @"ALTER TABLE pipeline_stages ADD COLUMN IF NOT EXISTS preferred_model TEXT;"
                ),
                new SchemaMigration(36, "Add pr_url and pr_base_branch columns to merge_entries for PR-fallback path",
                    @"ALTER TABLE merge_entries ADD COLUMN IF NOT EXISTS pr_url TEXT;",
                    @"ALTER TABLE merge_entries ADD COLUMN IF NOT EXISTS pr_base_branch TEXT;"
                ),
                new SchemaMigration(38, "Add merge failure classification columns and mission recovery attempts",
                    @"ALTER TABLE merge_entries ADD COLUMN IF NOT EXISTS merge_failure_class TEXT;",
                    @"ALTER TABLE merge_entries ADD COLUMN IF NOT EXISTS conflicted_files TEXT;",
                    @"ALTER TABLE merge_entries ADD COLUMN IF NOT EXISTS merge_failure_summary TEXT;",
                    @"ALTER TABLE merge_entries ADD COLUMN IF NOT EXISTS diff_line_count INTEGER NOT NULL DEFAULT 0;",
                    @"ALTER TABLE missions ADD COLUMN IF NOT EXISTS recovery_attempts INTEGER NOT NULL DEFAULT 0;",
                    @"ALTER TABLE missions ADD COLUMN IF NOT EXISTS last_recovery_action_utc TIMESTAMP;"
                ),
                new SchemaMigration(39, "Add runtime_options_json to captains",
                    @"ALTER TABLE captains ADD COLUMN IF NOT EXISTS runtime_options_json TEXT;"
                ),
                new SchemaMigration(40, "Add a mission id column and a threshold column to vessels",
                    @"ALTER TABLE vessels ADD COLUMN IF NOT EXISTS last_reflection_mission_id TEXT;",
                    @"ALTER TABLE vessels ADD COLUMN IF NOT EXISTS reflection_threshold INTEGER;"
                ),
                new SchemaMigration(41, "Add a threshold column to vessels",
                    @"ALTER TABLE vessels ADD COLUMN IF NOT EXISTS reorganize_threshold INTEGER;"
                ),
                new SchemaMigration(42, "Allow same-order parallel stages in pipeline_stages",
                    @"DROP INDEX IF EXISTS idx_pipeline_stages_order;",
                    @"CREATE INDEX IF NOT EXISTS idx_pipeline_stages_order ON pipeline_stages(pipeline_id, stage_order);"
                ),
                new SchemaMigration(43, "Add a vessel hint table and a threshold column to vessels",
                    @"ALTER TABLE vessels ADD COLUMN IF NOT EXISTS pack_curate_threshold INTEGER;",
                    @"CREATE TABLE IF NOT EXISTS vessel_pack_hints (
                        id TEXT PRIMARY KEY,
                        vessel_id TEXT NOT NULL,
                        goal_pattern TEXT NOT NULL,
                        must_include TEXT NOT NULL,
                        must_exclude TEXT NOT NULL,
                        priority INTEGER NOT NULL DEFAULT 0,
                        confidence TEXT NOT NULL,
                        source_mission_ids TEXT NOT NULL,
                        justification TEXT,
                        active BOOLEAN NOT NULL DEFAULT TRUE,
                        created_utc TIMESTAMP NOT NULL,
                        last_update_utc TIMESTAMP NOT NULL,
                        FOREIGN KEY (vessel_id) REFERENCES vessels(id) ON DELETE CASCADE
                    );",
                    @"CREATE INDEX IF NOT EXISTS idx_vessel_pack_hints_vessel ON vessel_pack_hints(vessel_id, active);"
                ),
                new SchemaMigration(44, "Add playbook and threshold columns to personas and captains",
                    @"ALTER TABLE personas ADD COLUMN IF NOT EXISTS default_playbooks TEXT;",
                    @"ALTER TABLE personas ADD COLUMN IF NOT EXISTS curate_threshold INTEGER;",
                    @"ALTER TABLE personas ADD COLUMN IF NOT EXISTS learned_playbook_id TEXT;",
                    @"ALTER TABLE captains ADD COLUMN IF NOT EXISTS default_playbooks TEXT;",
                    @"ALTER TABLE captains ADD COLUMN IF NOT EXISTS curate_threshold INTEGER;",
                    @"ALTER TABLE captains ADD COLUMN IF NOT EXISTS learned_playbook_id TEXT;"
                ),
                new SchemaMigration(45, "Add playbook and threshold columns to fleets",
                    @"ALTER TABLE fleets ADD COLUMN IF NOT EXISTS default_playbooks TEXT;",
                    @"ALTER TABLE fleets ADD COLUMN IF NOT EXISTS curate_threshold INTEGER;",
                    @"ALTER TABLE fleets ADD COLUMN IF NOT EXISTS learned_playbook_id TEXT;"
                ),
                new SchemaMigration(46, "Add pipeline and mission review gates",
                    @"ALTER TABLE pipeline_stages ADD COLUMN IF NOT EXISTS requires_review BOOLEAN NOT NULL DEFAULT FALSE;",
                    @"ALTER TABLE pipeline_stages ADD COLUMN IF NOT EXISTS review_deny_action TEXT NOT NULL DEFAULT 'RetryStage';",
                    @"ALTER TABLE missions ADD COLUMN IF NOT EXISTS requires_review BOOLEAN NOT NULL DEFAULT FALSE;",
                    @"ALTER TABLE missions ADD COLUMN IF NOT EXISTS review_deny_action TEXT NOT NULL DEFAULT 'RetryStage';",
                    @"ALTER TABLE missions ADD COLUMN IF NOT EXISTS review_comment TEXT;",
                    @"ALTER TABLE missions ADD COLUMN IF NOT EXISTS reviewed_by_user_id TEXT;",
                    @"ALTER TABLE missions ADD COLUMN IF NOT EXISTS review_requested_utc TIMESTAMP NULL;",
                    @"ALTER TABLE missions ADD COLUMN IF NOT EXISTS reviewed_utc TIMESTAMP NULL;",
                    @"CREATE INDEX IF NOT EXISTS idx_missions_requires_review ON missions(requires_review);"
                ),
                new SchemaMigration(48, "Add mission assignment state column to missions",
                    @"ALTER TABLE missions ADD COLUMN IF NOT EXISTS mission_assignment_state TEXT NOT NULL DEFAULT 'Pending';"
                ),
                new SchemaMigration(49, "Add sibling_repos JSON column to vessels",
                    @"ALTER TABLE vessels ADD COLUMN IF NOT EXISTS sibling_repos TEXT;"
                ),
                new SchemaMigration(50, "Add landing retry counter to missions",
                    @"ALTER TABLE missions ADD COLUMN IF NOT EXISTS landing_retry_count INTEGER NOT NULL DEFAULT 0;"
                ),
                new SchemaMigration(51, "Add durable landing jobs",
                    @"CREATE TABLE IF NOT EXISTS landing_jobs (
                        id TEXT PRIMARY KEY,
                        tenant_id TEXT,
                        user_id TEXT,
                        merge_entry_id TEXT NOT NULL UNIQUE REFERENCES merge_entries(id) ON DELETE CASCADE,
                        mission_id TEXT,
                        vessel_id TEXT,
                        branch_name TEXT NOT NULL,
                        target_branch TEXT NOT NULL DEFAULT 'main',
                        state TEXT NOT NULL DEFAULT 'Queued',
                        retry_count INTEGER NOT NULL DEFAULT 0,
                        created_utc TEXT NOT NULL,
                        last_update_utc TEXT NOT NULL,
                        started_utc TEXT,
                        completed_utc TEXT,
                        last_error TEXT
                    );",
                    @"CREATE INDEX IF NOT EXISTS idx_landing_jobs_state_created ON landing_jobs(state, created_utc);",
                    @"CREATE INDEX IF NOT EXISTS idx_landing_jobs_merge_entry ON landing_jobs(merge_entry_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_landing_jobs_vessel_target ON landing_jobs(vessel_id, target_branch);"
                ),
                new SchemaMigration(52, "Normalize NULL objective tenant_id/user_id to default",
                    @"UPDATE objectives SET tenant_id = 'default' WHERE tenant_id IS NULL;",
                    @"UPDATE objectives SET user_id = 'default' WHERE user_id IS NULL;"
                ),
                new SchemaMigration(53, "Add auto_dispatch_enabled opt-in flag to objectives",
                    @"ALTER TABLE objectives ADD COLUMN IF NOT EXISTS auto_dispatch_enabled BOOLEAN NOT NULL DEFAULT FALSE;"
                ),
                new SchemaMigration(54, "Add architect_max_missions_per_voyage column to vessels",
                    @"ALTER TABLE vessels ADD COLUMN IF NOT EXISTS architect_max_missions_per_voyage INTEGER;"
                ),
                new SchemaMigration(55, "Add captain quarantine columns",
                    @"ALTER TABLE captains ADD COLUMN IF NOT EXISTS quarantine_until_utc TEXT;",
                    @"ALTER TABLE captains ADD COLUMN IF NOT EXISTS quarantine_reason TEXT;"
                ),
                new SchemaMigration(56, "Add capabilityhint column to missions",
                    @"ALTER TABLE missions ADD COLUMN IF NOT EXISTS capabilityhint TEXT;"
                )
                ,
                new SchemaMigration(57, "Add stage_order to missions so parallel sibling stages form an identifiable group",
                    @"ALTER TABLE missions ADD COLUMN IF NOT EXISTS stage_order INTEGER;"
                ),
                new SchemaMigration(59, "Add mission_mode column to missions",
                    @"ALTER TABLE missions ADD COLUMN mission_mode TEXT;"
                ),
                new SchemaMigration(60, "Add per-captain provider credential columns to captains",
                    @"ALTER TABLE captains ADD COLUMN IF NOT EXISTS api_key TEXT;",
                    @"ALTER TABLE captains ADD COLUMN IF NOT EXISTS api_base_url TEXT;"
                ),
                new SchemaMigration(61, "Add retry_skip_captain_ids column to missions so in-place judge re-runs route to a different captain without consuming the rescue budget",
                    @"ALTER TABLE missions ADD COLUMN IF NOT EXISTS retry_skip_captain_ids TEXT;"
                ),
                new SchemaMigration(62, "Add skills directory",
                    @"CREATE TABLE IF NOT EXISTS skills (
                        id TEXT PRIMARY KEY,
                        tenant_id TEXT,
                        user_id TEXT,
                        name TEXT NOT NULL,
                        description TEXT,
                        category TEXT,
                        content TEXT,
                        is_built_in BOOLEAN NOT NULL DEFAULT FALSE,
                        active BOOLEAN NOT NULL DEFAULT TRUE,
                        created_utc TEXT NOT NULL,
                        last_update_utc TEXT NOT NULL
                    );",
                    @"CREATE INDEX IF NOT EXISTS idx_skills_tenant ON skills(tenant_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_skills_category ON skills(category);",
                    @"CREATE INDEX IF NOT EXISTS idx_skills_active ON skills(active);"
                ),
                new SchemaMigration(63, "Add reasoning_effort to captains",
                    @"ALTER TABLE captains ADD COLUMN IF NOT EXISTS reasoning_effort TEXT;"
                ),
                new SchemaMigration(64, "Add redispatch_attempts to missions for no-op completion recovery",
                    @"ALTER TABLE missions ADD COLUMN IF NOT EXISTS redispatch_attempts INTEGER NOT NULL DEFAULT 0;"
                ),
                new SchemaMigration(65, "Add dock-boundary scanner config to vessels",
                    @"ALTER TABLE vessels ADD COLUMN IF NOT EXISTS secret_scan_enabled INTEGER NOT NULL DEFAULT 0;",
                    @"ALTER TABLE vessels ADD COLUMN IF NOT EXISTS protected_path_patterns_json TEXT;",
                    @"ALTER TABLE vessels ADD COLUMN IF NOT EXISTS private_identifier_denylist_json TEXT;"
                ),
                new SchemaMigration(66, "Add jobs table for background job tracking",
                    @"CREATE TABLE IF NOT EXISTS jobs (
                        id TEXT PRIMARY KEY,
                        tenant_id TEXT,
                        user_id TEXT,
                        name TEXT NOT NULL DEFAULT '',
                        kind TEXT NOT NULL,
                        status TEXT NOT NULL,
                        progress INTEGER NOT NULL DEFAULT 0,
                        result_json TEXT,
                        error_reason TEXT,
                        created_utc TEXT NOT NULL,
                        started_utc TEXT,
                        completed_utc TEXT,
                        last_update_utc TEXT NOT NULL
                    );",
                    @"CREATE INDEX IF NOT EXISTS idx_jobs_created ON jobs(created_utc DESC);"
                ),
                new SchemaMigration(67, "Add per-step captain selection (persona default captain, mission requested captain, voyage captain overrides)",
                    @"ALTER TABLE personas ADD COLUMN IF NOT EXISTS default_captain_id TEXT;",
                    @"ALTER TABLE missions ADD COLUMN IF NOT EXISTS requested_captain_id TEXT;",
                    @"ALTER TABLE voyages ADD COLUMN IF NOT EXISTS captain_overrides_json TEXT;"
                ),
                new SchemaMigration(68, "Add token_usage table for per-model token accounting",
                    @"CREATE TABLE IF NOT EXISTS token_usage (
                        id TEXT PRIMARY KEY,
                        tenant_id TEXT,
                        user_id TEXT,
                        model TEXT NOT NULL DEFAULT '',
                        runtime TEXT,
                        source TEXT NOT NULL,
                        source_id TEXT,
                        vessel_id TEXT,
                        captain_id TEXT,
                        input_tokens INTEGER NOT NULL DEFAULT 0,
                        output_tokens INTEGER NOT NULL DEFAULT 0,
                        cached_tokens INTEGER NOT NULL DEFAULT 0,
                        total_tokens INTEGER NOT NULL DEFAULT 0,
                        estimated INTEGER NOT NULL DEFAULT 0,
                        created_utc TEXT NOT NULL
                    );",
                    @"CREATE INDEX IF NOT EXISTS idx_token_usage_created ON token_usage(created_utc DESC);",
                    @"CREATE INDEX IF NOT EXISTS idx_token_usage_tenant_created ON token_usage(tenant_id, created_utc);",
                    @"CREATE INDEX IF NOT EXISTS idx_token_usage_model ON token_usage(model);"
                ),
                new SchemaMigration(69, "Add project profiles for layered persona resolution",
                    @"CREATE TABLE IF NOT EXISTS project_profiles (
                        id TEXT PRIMARY KEY,
                        tenant_id TEXT,
                        user_id TEXT,
                        name TEXT NOT NULL,
                        description TEXT,
                        scope TEXT NOT NULL DEFAULT 'Global',
                        fleet_id TEXT,
                        vessel_id TEXT,
                        is_default BOOLEAN NOT NULL DEFAULT FALSE,
                        active BOOLEAN NOT NULL DEFAULT TRUE,
                        default_pipeline_id TEXT,
                        workflow_profile_id TEXT,
                        persona_overrides_json TEXT,
                        skills_json TEXT,
                        created_utc TEXT NOT NULL,
                        last_update_utc TEXT NOT NULL
                    );",
                    @"CREATE INDEX IF NOT EXISTS idx_project_profiles_tenant ON project_profiles(tenant_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_project_profiles_scope ON project_profiles(scope);",
                    @"CREATE INDEX IF NOT EXISTS idx_project_profiles_fleet ON project_profiles(fleet_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_project_profiles_vessel ON project_profiles(vessel_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_project_profiles_default_scope ON project_profiles(scope, is_default, active);"
                ),
                new SchemaMigration(70, "Add coordination leases for distributed locking",
                    @"CREATE TABLE IF NOT EXISTS coordination_leases (
                        name TEXT PRIMARY KEY,
                        holder TEXT NOT NULL,
                        tenant_id TEXT,
                        acquired_utc TIMESTAMPTZ NOT NULL,
                        expires_utc TIMESTAMPTZ NOT NULL
                    );",
                    @"CREATE INDEX IF NOT EXISTS idx_coordination_leases_expires ON coordination_leases(expires_utc);"
                ),
                new SchemaMigration(71, "Add reasoning_effort to captains",
                    @"ALTER TABLE captains ADD COLUMN IF NOT EXISTS reasoning_effort TEXT;"),
                new SchemaMigration(72, "Add redispatch_attempts to missions",
                    @"ALTER TABLE missions ADD COLUMN IF NOT EXISTS redispatch_attempts INTEGER NOT NULL DEFAULT 0;"),
                new SchemaMigration(73, "Add dock-boundary scanner config to vessels",
                    @"ALTER TABLE vessels ADD COLUMN IF NOT EXISTS secret_scan_enabled BOOLEAN NOT NULL DEFAULT FALSE;",
                    @"ALTER TABLE vessels ADD COLUMN IF NOT EXISTS protected_path_patterns_json TEXT;"),
                new SchemaMigration(74, "Add last_process_alive_utc to captains",
                    @"ALTER TABLE captains ADD COLUMN IF NOT EXISTS last_process_alive_utc TIMESTAMP;"),
                new SchemaMigration(75, "Correct skills and project_profiles boolean columns typed as INTEGER by the upstream port",
                    @"DO $$
                      DECLARE r record;
                      BEGIN
                        FOR r IN
                          SELECT table_name, column_name
                          FROM information_schema.columns
                          WHERE table_schema = current_schema()
                            AND ((table_name = 'skills' AND column_name IN ('is_built_in', 'active'))
                              OR (table_name = 'project_profiles' AND column_name IN ('is_default', 'active')))
                            AND data_type <> 'boolean'
                        LOOP
                          EXECUTE format('ALTER TABLE %I ALTER COLUMN %I DROP DEFAULT', r.table_name, r.column_name);
                          EXECUTE format('ALTER TABLE %I ALTER COLUMN %I TYPE BOOLEAN USING (%I <> 0)', r.table_name, r.column_name, r.column_name);
                          EXECUTE format('ALTER TABLE %I ALTER COLUMN %I SET DEFAULT %s', r.table_name, r.column_name,
                            CASE WHEN r.column_name = 'active' THEN 'TRUE' ELSE 'FALSE' END);
                        END LOOP;
                      END $$;"),
                new SchemaMigration(76, "Add coordination rooms, messages, and participant presence for the shared session chatroom",
                    @"CREATE TABLE IF NOT EXISTS coordination_rooms (
                        id TEXT PRIMARY KEY,
                        tenant_id TEXT,
                        user_id TEXT,
                        key TEXT NOT NULL,
                        name TEXT NOT NULL,
                        description TEXT,
                        created_utc TEXT NOT NULL,
                        last_update_utc TEXT NOT NULL
                    );",
                    @"CREATE UNIQUE INDEX IF NOT EXISTS idx_coordination_rooms_key ON coordination_rooms(key);",
                    @"CREATE INDEX IF NOT EXISTS idx_coordination_rooms_last_update ON coordination_rooms(last_update_utc DESC);",
                    @"CREATE TABLE IF NOT EXISTS coordination_messages (
                        id TEXT PRIMARY KEY,
                        coordination_room_id TEXT NOT NULL,
                        tenant_id TEXT,
                        author_type TEXT NOT NULL DEFAULT 'Operator',
                        author_id TEXT,
                        author_name TEXT NOT NULL,
                        content TEXT NOT NULL,
                        voyage_id TEXT,
                        mission_id TEXT,
                        vessel_id TEXT,
                        incident_id TEXT,
                        created_utc TEXT NOT NULL,
                        last_update_utc TEXT NOT NULL
                    );",
                    @"CREATE INDEX IF NOT EXISTS idx_coordination_messages_room_created ON coordination_messages(coordination_room_id, created_utc);",
                    @"CREATE INDEX IF NOT EXISTS idx_coordination_messages_voyage ON coordination_messages(voyage_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_coordination_messages_mission ON coordination_messages(mission_id);",
                    @"CREATE TABLE IF NOT EXISTS coordination_participants (
                        id TEXT PRIMARY KEY,
                        coordination_room_id TEXT NOT NULL,
                        tenant_id TEXT,
                        participant_key TEXT NOT NULL,
                        display_name TEXT NOT NULL,
                        last_seen_utc TEXT NOT NULL,
                        created_utc TEXT NOT NULL,
                        last_update_utc TEXT NOT NULL
                    );",
                    @"CREATE UNIQUE INDEX IF NOT EXISTS idx_coordination_participants_room_key ON coordination_participants(coordination_room_id, participant_key);",
                    @"CREATE INDEX IF NOT EXISTS idx_coordination_participants_room_last_seen ON coordination_participants(coordination_room_id, last_seen_utc DESC);"
                ),
                new SchemaMigration(77, "Add environment_variables_json to workflow_profiles",
                    @"ALTER TABLE workflow_profiles ADD COLUMN IF NOT EXISTS environment_variables_json TEXT;"
                ),
                new SchemaMigration(78, "Add coordination claims for cross-session work reservations",
                    @"CREATE TABLE IF NOT EXISTS coordination_claims (
                        id TEXT PRIMARY KEY,
                        coordination_room_id TEXT NOT NULL,
                        tenant_id TEXT,
                        participant_key TEXT NOT NULL,
                        display_name TEXT NOT NULL,
                        subject_type TEXT NOT NULL,
                        subject_id TEXT NOT NULL,
                        note TEXT,
                        status TEXT NOT NULL DEFAULT 'Active',
                        expires_utc TEXT NOT NULL,
                        created_utc TEXT NOT NULL,
                        last_update_utc TEXT NOT NULL
                    );",
                    @"CREATE INDEX IF NOT EXISTS idx_coordination_claims_status_subject ON coordination_claims(status, subject_type, subject_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_coordination_claims_room_participant ON coordination_claims(coordination_room_id, participant_key);"
                ),
                new SchemaMigration(79, "Add addressed-to-participant column to coordination messages for session work handoffs",
                    @"ALTER TABLE coordination_messages ADD COLUMN to_participant_key TEXT;",
                    @"CREATE INDEX IF NOT EXISTS idx_coordination_messages_to_key ON coordination_messages(to_participant_key);"
                ),
                new SchemaMigration(80, "Add start_from_ref to objectives and missions",
                    @"ALTER TABLE objectives ADD COLUMN IF NOT EXISTS start_from_ref TEXT;",
                    @"ALTER TABLE missions ADD COLUMN IF NOT EXISTS start_from_ref TEXT;"
                ),
                // The request-history tables were created by an earlier build whose DDL no longer
                // appears in this list, with INTEGER truncation flags. Npgsql binds a .NET bool, so
                // every detail insert failed with 42804 and no request was ever recorded. Create
                // the tables for a fresh database and convert the flags where they already exist;
                // the USING clause reads the column as text so it is valid for an integer column
                // (live) and for a boolean one (fresh) alike.
                new SchemaMigration(81, "Request history tables: create if missing and make the truncation flags BOOLEAN",
                    @"CREATE TABLE IF NOT EXISTS request_history (
                        id TEXT PRIMARY KEY,
                        tenant_id TEXT,
                        user_id TEXT,
                        credential_id TEXT,
                        principal_display TEXT,
                        auth_method TEXT,
                        method TEXT NOT NULL,
                        route TEXT NOT NULL,
                        route_template TEXT,
                        query_string TEXT,
                        status_code INTEGER NOT NULL,
                        duration_ms DOUBLE PRECISION NOT NULL DEFAULT 0,
                        request_size_bytes INTEGER NOT NULL DEFAULT 0,
                        response_size_bytes INTEGER NOT NULL DEFAULT 0,
                        request_content_type TEXT,
                        response_content_type TEXT,
                        is_success BOOLEAN NOT NULL DEFAULT FALSE,
                        client_ip TEXT,
                        correlation_id TEXT,
                        created_utc TEXT NOT NULL
                    );",
                    @"CREATE TABLE IF NOT EXISTS request_history_detail (
                        request_history_id TEXT PRIMARY KEY,
                        path_params_json TEXT,
                        query_params_json TEXT,
                        request_headers_json TEXT,
                        response_headers_json TEXT,
                        request_body_text TEXT,
                        response_body_text TEXT,
                        request_body_truncated BOOLEAN NOT NULL DEFAULT FALSE,
                        response_body_truncated BOOLEAN NOT NULL DEFAULT FALSE,
                        FOREIGN KEY (request_history_id) REFERENCES request_history(id) ON DELETE CASCADE
                    );",
                    @"ALTER TABLE request_history_detail
                        ALTER COLUMN request_body_truncated DROP DEFAULT,
                        ALTER COLUMN request_body_truncated TYPE BOOLEAN USING (request_body_truncated::text IN ('1', 't', 'true')),
                        ALTER COLUMN request_body_truncated SET DEFAULT FALSE;",
                    @"ALTER TABLE request_history_detail
                        ALTER COLUMN response_body_truncated DROP DEFAULT,
                        ALTER COLUMN response_body_truncated TYPE BOOLEAN USING (response_body_truncated::text IN ('1', 't', 'true')),
                        ALTER COLUMN response_body_truncated SET DEFAULT FALSE;"
                ),
                new SchemaMigration(82, "Add durable Judge follow-ups",
                    @"CREATE TABLE IF NOT EXISTS judge_follow_ups (
                        id TEXT PRIMARY KEY,
                        tenant_id TEXT,
                        user_id TEXT,
                        judge_mission_id TEXT NOT NULL,
                        reviewed_mission_id TEXT NOT NULL,
                        voyage_id TEXT,
                        vessel_id TEXT,
                        merge_entry_id TEXT,
                        judge_verdict TEXT NOT NULL,
                        suggested_follow_ups TEXT,
                        audit_verdict TEXT NOT NULL DEFAULT 'Pending',
                        audit_notes TEXT,
                        audit_recommended_action TEXT,
                        audit_completed_utc TIMESTAMPTZ,
                        created_utc TIMESTAMPTZ NOT NULL,
                        last_update_utc TIMESTAMPTZ NOT NULL
                    );",
                    @"CREATE UNIQUE INDEX IF NOT EXISTS ux_judge_follow_ups_judge_mission ON judge_follow_ups(judge_mission_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_judge_follow_ups_reviewed_mission ON judge_follow_ups(reviewed_mission_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_judge_follow_ups_merge_entry ON judge_follow_ups(merge_entry_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_judge_follow_ups_vessel_pending ON judge_follow_ups(vessel_id, audit_verdict, audit_completed_utc, created_utc);",
                    @"CREATE INDEX IF NOT EXISTS idx_judge_follow_ups_tenant_created ON judge_follow_ups(tenant_id, created_utc);"
                ),
                new SchemaMigration(83, "Add objective preparation",
                    @"ALTER TABLE objectives ADD COLUMN IF NOT EXISTS preparation_json TEXT NOT NULL DEFAULT '{}';"
                ),
                new SchemaMigration(84, "Persist vessel preview configuration",
                    @"ALTER TABLE vessels ADD COLUMN require_passing_checks_to_land BOOLEAN NOT NULL DEFAULT FALSE;",
                    @"ALTER TABLE vessels ADD COLUMN protected_branch_patterns TEXT NOT NULL DEFAULT '[]';",
                    @"ALTER TABLE vessels ADD COLUMN release_branch_prefix TEXT NOT NULL DEFAULT 'release/';",
                    @"ALTER TABLE vessels ADD COLUMN hotfix_branch_prefix TEXT NOT NULL DEFAULT 'hotfix/';",
                    @"ALTER TABLE vessels ADD COLUMN require_pull_request_for_protected_branches BOOLEAN NOT NULL DEFAULT FALSE;",
                    @"ALTER TABLE vessels ADD COLUMN require_merge_queue_for_release_branches BOOLEAN NOT NULL DEFAULT FALSE;"
                ),
                new SchemaMigration(85, "Persist routing metadata and planning provenance",
                    @"ALTER TABLE captains ADD COLUMN tier TEXT NULL;",
                    @"ALTER TABLE missions ADD COLUMN tier TEXT NULL;",
                    @"ALTER TABLE voyages ADD COLUMN source_planning_session_id TEXT NULL;",
                    @"ALTER TABLE voyages ADD COLUMN source_planning_message_id TEXT NULL;"
                ),
                new SchemaMigration(86, "Persist bounded dock Git anchors",
                    @"ALTER TABLE docks ADD COLUMN git_anchors_json TEXT NULL;"
                ),
                new SchemaMigration(87, "Add native captain memory",
                    @"CREATE TABLE IF NOT EXISTS memories (
                        id TEXT PRIMARY KEY,
                        tenant_id TEXT,
                        user_id TEXT,
                        scope TEXT NOT NULL DEFAULT 'TenantWide',
                        type TEXT NOT NULL DEFAULT 'Semantic',
                        topic TEXT,
                        memory_key TEXT,
                        summary TEXT,
                        content TEXT NOT NULL,
                        salience DOUBLE PRECISION NOT NULL DEFAULT 0.5,
                        version INTEGER NOT NULL DEFAULT 1,
                        source_kind TEXT NOT NULL DEFAULT 'Manual',
                        source_voyage_id TEXT,
                        source_mission_id TEXT,
                        source_vessel_id TEXT,
                        source_detail TEXT,
                        vessel_id TEXT,
                        created_utc TIMESTAMPTZ NOT NULL,
                        last_update_utc TIMESTAMPTZ NOT NULL
                    );",
                    @"CREATE UNIQUE INDEX IF NOT EXISTS ux_memories_tenant_key ON memories(tenant_id, memory_key);",
                    @"CREATE INDEX IF NOT EXISTS idx_memories_tenant_user ON memories(tenant_id, user_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_memories_tenant_created ON memories(tenant_id, created_utc);",
                    @"CREATE INDEX IF NOT EXISTS idx_memories_vessel ON memories(vessel_id);",
                    @"CREATE TABLE IF NOT EXISTS memory_tags (
                        memory_id TEXT NOT NULL,
                        tag TEXT NOT NULL,
                        PRIMARY KEY (memory_id, tag),
                        FOREIGN KEY (memory_id) REFERENCES memories(id) ON DELETE CASCADE
                    );",
                    @"CREATE INDEX IF NOT EXISTS idx_memory_tags_tag ON memory_tags(tag);"
                ),
                new SchemaMigration(88, "Persist last admission observations",
                    @"ALTER TABLE missions ADD COLUMN last_admission_json TEXT NULL;",
                    @"ALTER TABLE missions ADD COLUMN admission_revision BIGINT NOT NULL DEFAULT 0;"
                ),
                new SchemaMigration(89, "Persist managed model endpoints",
                    @"CREATE TABLE IF NOT EXISTS model_endpoints (id TEXT PRIMARY KEY, tenant_id TEXT, user_id TEXT, name TEXT NOT NULL DEFAULT '', kind TEXT NOT NULL, provider TEXT NOT NULL, base_url TEXT NOT NULL DEFAULT '', api_key TEXT, model TEXT, dimensionality INTEGER NOT NULL DEFAULT 0, timeout_ms INTEGER NOT NULL DEFAULT 120000, enabled BOOLEAN NOT NULL DEFAULT FALSE, health_status TEXT NOT NULL DEFAULT 'Unknown', last_health_check_utc TIMESTAMPTZ NULL, last_health_error TEXT, last_latency_ms INTEGER, health_history_json TEXT, scope TEXT NOT NULL DEFAULT 'TenantWide', created_utc TIMESTAMPTZ NOT NULL, last_update_utc TIMESTAMPTZ NOT NULL);",
                    @"CREATE INDEX IF NOT EXISTS idx_model_endpoints_tenant ON model_endpoints(tenant_id);"
                ),
                new SchemaMigration(90, "Persist captain model endpoint links",
                    @"ALTER TABLE captains ADD COLUMN model_endpoint_id TEXT;",
                    @"ALTER TABLE captains ADD CONSTRAINT fk_captains_model_endpoint FOREIGN KEY (model_endpoint_id) REFERENCES model_endpoints(id) ON DELETE RESTRICT;"
                ),
                new SchemaMigration(91, "Persist Harbor runner enrollments",
                    @"CREATE TABLE IF NOT EXISTS harbor_runner_enrollments (runner_id TEXT PRIMARY KEY, tenant_id TEXT NOT NULL, user_id TEXT NOT NULL, auth_method TEXT NOT NULL, credential_id TEXT, generation BIGINT NOT NULL, active BOOLEAN NOT NULL DEFAULT TRUE, created_utc TIMESTAMPTZ NOT NULL, last_update_utc TIMESTAMPTZ NOT NULL, revoked_utc TIMESTAMPTZ NULL, revoked_by_user_id TEXT);",
                    @"CREATE INDEX IF NOT EXISTS idx_harbor_runner_enrollments_tenant ON harbor_runner_enrollments(tenant_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_harbor_runner_enrollments_active ON harbor_runner_enrollments(active);"
                ),
                new SchemaMigration(92, "Persist project authorization policy",
                    @"ALTER TABLE project_profiles ADD COLUMN IF NOT EXISTS authorization_policy TEXT NULL;"
                ),
                new SchemaMigration(93, "Move terminal objectives out of dispatchable backlog states",
                    @"UPDATE objectives SET backlog_state = 'Inbox' WHERE status IN ('Completed', 'Cancelled') AND (backlog_state IS NULL OR backlog_state <> 'Inbox');"
                ),
                new SchemaMigration(94, "Drop the vessel_pack_hints table, threshold and playbook reference columns and the catalog rows they describe", CatalogAndColumnPruneSchema.PostgresqlStatements),
                new SchemaMigration(95, "Persist mission attempt facts",
                    @"CREATE TABLE IF NOT EXISTS mission_attempt_facts (id TEXT PRIMARY KEY, tenant_id TEXT, user_id TEXT, mission_id TEXT NOT NULL, voyage_id TEXT, vessel_id TEXT, root_mission_id TEXT NOT NULL, parent_mission_id TEXT, fact_type TEXT NOT NULL, is_rescue BOOLEAN NOT NULL DEFAULT FALSE, reason_code TEXT, created_utc TIMESTAMPTZ NOT NULL);",
                    @"CREATE INDEX IF NOT EXISTS idx_mission_attempt_facts_mission ON mission_attempt_facts(mission_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_mission_attempt_facts_root ON mission_attempt_facts(root_mission_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_mission_attempt_facts_created ON mission_attempt_facts(created_utc);"
                ),
                new SchemaMigration(96, "Persist Check regression links",
                    @"ALTER TABLE check_runs ADD COLUMN IF NOT EXISTS regression_purpose TEXT;",
                    @"ALTER TABLE check_runs ADD COLUMN IF NOT EXISTS regression_objective_id TEXT;",
                    @"ALTER TABLE check_runs ADD COLUMN IF NOT EXISTS regression_landed_commit TEXT;",
                    @"CREATE INDEX IF NOT EXISTS idx_check_runs_regression_objective ON check_runs(regression_objective_id);"
                ),
                new SchemaMigration(97, "Persist preparation claim observations",
                    @"CREATE TABLE IF NOT EXISTS preparation_claim_observations (id TEXT PRIMARY KEY, tenant_id TEXT, user_id TEXT, objective_id TEXT NOT NULL, claim_id TEXT NOT NULL, claim_kind TEXT NOT NULL, source_family TEXT NOT NULL, voyage_id TEXT, source_commit TEXT, target_commit TEXT, evidence_fingerprint TEXT NOT NULL, observation TEXT NOT NULL, created_utc TIMESTAMPTZ NOT NULL);",
                    @"CREATE INDEX IF NOT EXISTS idx_preparation_claim_observations_objective ON preparation_claim_observations(objective_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_preparation_claim_observations_created ON preparation_claim_observations(created_utc);"
                ),
                new SchemaMigration(98, "Persist lane state transitions and Check slot requests",
                    @"ALTER TABLE check_runs ADD COLUMN IF NOT EXISTS slot_requested_utc TIMESTAMPTZ NULL;",
                    @"CREATE TABLE IF NOT EXISTS lane_state_transitions (id TEXT PRIMARY KEY, lane_key TEXT NOT NULL, eligible_count INTEGER NOT NULL, occupied INTEGER NOT NULL, capacity INTEGER NOT NULL, block_reason TEXT NOT NULL, eligible_source_families TEXT NOT NULL DEFAULT '', is_checkpoint BOOLEAN NOT NULL DEFAULT FALSE, valid_for_seconds INTEGER NOT NULL, created_utc TIMESTAMPTZ NOT NULL);",
                    @"CREATE INDEX IF NOT EXISTS idx_lane_state_transitions_created ON lane_state_transitions(created_utc);"
                ),
                new SchemaMigration(99, "Persist configuration record ownership",
                    @"ALTER TABLE personas ADD COLUMN user_id TEXT;",
                    @"ALTER TABLE personas ADD COLUMN ownership_scope TEXT NOT NULL DEFAULT 'TenantWide';",
                    @"ALTER TABLE pipelines ADD COLUMN user_id TEXT;",
                    @"ALTER TABLE pipelines ADD COLUMN ownership_scope TEXT NOT NULL DEFAULT 'TenantWide';",
                    @"ALTER TABLE prompt_templates ADD COLUMN user_id TEXT;",
                    @"ALTER TABLE prompt_templates ADD COLUMN ownership_scope TEXT NOT NULL DEFAULT 'TenantWide';"
                ),
                new SchemaMigration(100, "Persist Harbor job records",
                    @"CREATE TABLE IF NOT EXISTS harbor_jobs (job_id TEXT PRIMARY KEY, runner_id TEXT NOT NULL, launch_key TEXT NOT NULL, tenant_id TEXT NOT NULL, user_id TEXT NOT NULL, enrollment_generation BIGINT NOT NULL, session_generation BIGINT NOT NULL, state TEXT NOT NULL, process_id INTEGER NULL, exit_code INTEGER NULL, failure_reason TEXT NULL, next_output_sequence BIGINT NOT NULL DEFAULT 0, mission_id TEXT NULL, captain_id TEXT NULL, revision BIGINT NOT NULL, created_utc TIMESTAMPTZ NOT NULL, last_update_utc TIMESTAMPTZ NOT NULL, completed_utc TIMESTAMPTZ NULL);",
                    @"CREATE INDEX IF NOT EXISTS idx_harbor_jobs_runner ON harbor_jobs(runner_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_harbor_jobs_state ON harbor_jobs(state);",
                    @"CREATE INDEX IF NOT EXISTS idx_harbor_jobs_tenant_user ON harbor_jobs(tenant_id, user_id);"
                ),
                new SchemaMigration(101, "Record terminal-voyage reconciliation on the mission row", MigrationV101Statements),
                new SchemaMigration(102, "Delete unreferenced built-in reviewer personas and their templates", ReviewerPersonaPruneSchema.PostgresqlStatements),
                new SchemaMigration(103, "Cancel missions stored with the WaitingForInput status", MissionInputWaitCancelSchema.PostgresqlStatements),
                new SchemaMigration(104, "Persist the Judge PASS operator-review hold on missions", MissionOperatorHoldPersistence.PostgresqlStatements),
                new SchemaMigration(105, "Persist memory proposals", MemoryProposalSchema.PostgresqlStatements),
                new SchemaMigration(106, "Persist captain preference ranks and persona specialist flags", TierRoutingPersistence.PostgresqlStatements),
                // Request history filters and retention compare created_utc as ISO-8601 UTC text. Rows
                // written as PostgreSQL timestamp text ("yyyy-mm-dd hh:mi:ss+00") sort before every ISO
                // value of the same day, so they are rewritten to the ISO form the queries bind.
                new SchemaMigration(107, "Index request history and store its capture time as ISO-8601 text",
                    @"UPDATE request_history
                        SET created_utc = to_char(created_utc::timestamptz AT TIME ZONE 'UTC', 'YYYY-MM-DD""T""HH24:MI:SS.US""0Z""')
                        WHERE created_utc ~ '^[0-9]{4}-[0-9]{2}-[0-9]{2} ';",
                    @"CREATE INDEX IF NOT EXISTS idx_request_history_created ON request_history(created_utc);",
                    @"CREATE INDEX IF NOT EXISTS idx_request_history_tenant_created ON request_history(tenant_id, created_utc DESC);",
                    @"CREATE INDEX IF NOT EXISTS idx_request_history_user_created ON request_history(user_id, created_utc DESC);",
                    @"CREATE INDEX IF NOT EXISTS idx_request_history_route_created ON request_history(route, created_utc DESC);"
                ),
                // Only the tenant, user and parent-session references carry a foreign key, matching the SQLite
                // schema; a deleted captain's sessions are removed by CascadeCleanup.
                new SchemaMigration(108, "Persist planning sessions and their transcript messages",
                    @"CREATE TABLE IF NOT EXISTS planning_sessions (
                        id TEXT PRIMARY KEY,
                        tenant_id TEXT,
                        user_id TEXT,
                        captain_id TEXT NOT NULL,
                        vessel_id TEXT NOT NULL,
                        fleet_id TEXT,
                        dock_id TEXT,
                        branch_name TEXT,
                        title TEXT NOT NULL,
                        status TEXT NOT NULL DEFAULT 'Created',
                        pipeline_id TEXT,
                        objective_id TEXT,
                        selected_playbooks_json TEXT,
                        process_id INTEGER,
                        failure_reason TEXT,
                        created_utc TIMESTAMPTZ NOT NULL,
                        started_utc TIMESTAMPTZ,
                        completed_utc TIMESTAMPTZ,
                        last_update_utc TIMESTAMPTZ NOT NULL,
                        FOREIGN KEY (tenant_id) REFERENCES tenants(id) ON DELETE CASCADE,
                        FOREIGN KEY (user_id) REFERENCES users(id) ON DELETE SET NULL
                    );",
                    @"CREATE TABLE IF NOT EXISTS planning_session_messages (
                        id TEXT PRIMARY KEY,
                        planning_session_id TEXT NOT NULL,
                        tenant_id TEXT,
                        user_id TEXT,
                        role TEXT NOT NULL,
                        sequence INTEGER NOT NULL,
                        content TEXT,
                        is_selected_for_dispatch BOOLEAN NOT NULL DEFAULT FALSE,
                        created_utc TIMESTAMPTZ NOT NULL,
                        last_update_utc TIMESTAMPTZ NOT NULL,
                        FOREIGN KEY (planning_session_id) REFERENCES planning_sessions(id) ON DELETE CASCADE,
                        FOREIGN KEY (tenant_id) REFERENCES tenants(id) ON DELETE CASCADE,
                        FOREIGN KEY (user_id) REFERENCES users(id) ON DELETE SET NULL
                    );",
                    @"CREATE INDEX IF NOT EXISTS idx_planning_sessions_tenant_user ON planning_sessions(tenant_id, user_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_planning_sessions_captain ON planning_sessions(captain_id);",
                    @"CREATE INDEX IF NOT EXISTS idx_planning_sessions_status ON planning_sessions(status);",
                    @"CREATE INDEX IF NOT EXISTS idx_planning_sessions_last_update ON planning_sessions(last_update_utc DESC);",
                    @"CREATE INDEX IF NOT EXISTS idx_planning_session_messages_session ON planning_session_messages(planning_session_id);",
                    @"CREATE UNIQUE INDEX IF NOT EXISTS idx_planning_session_messages_session_sequence ON planning_session_messages(planning_session_id, sequence);"
                ),
                new SchemaMigration(109, "Drop the unused jobs table", JobsTableDropSchema.PostgresqlStatements),
                new SchemaMigration(110, "Persist persona minimum capability tiers", PersonaMinimumTierPersistence.PostgresqlStatements),
                new SchemaMigration(111, "Persist agent process start times next to process identifiers", ProcessLaunchIdentityPersistence.PostgresqlStatements),
                new SchemaMigration(112, "Persist token usage input buckets and the counting rule, and widen token counts to 64-bit", TokenUsageInputBucketsPersistence.PostgresqlStatements),
                new SchemaMigration(113, "Keep same-order pipeline stages in their submitted order", PipelineStagePositionPersistence.PostgresqlStatements),
                // The planning migration creates its tables only when they are absent, so a database whose planning
                // tables predate it holds their times as text. Each such text column becomes TIMESTAMPTZ with its
                // stored instant; an empty text time becomes no time, and a TIMESTAMPTZ column is left as it is.
                new SchemaMigration(114, "Store planning session and message times as TIMESTAMPTZ on databases that hold them as text",
                    @"DO $convert$
DECLARE
    item record;
BEGIN
    FOR item IN SELECT table_name, column_name FROM information_schema.columns
        WHERE table_schema = current_schema() AND data_type = 'text'
        AND ((table_name = 'planning_sessions' AND column_name IN ('created_utc', 'started_utc', 'completed_utc', 'last_update_utc'))
          OR (table_name = 'planning_session_messages' AND column_name IN ('created_utc', 'last_update_utc')))
    LOOP
        EXECUTE format('ALTER TABLE %I ALTER COLUMN %I TYPE TIMESTAMPTZ USING NULLIF(%I, '''')::timestamptz',
            item.table_name, item.column_name, item.column_name);
    END LOOP;
END
$convert$;"),
                new SchemaMigration(115, "Persist the assignment hold reason on missions", MissionAssignmentHoldPersistence.PostgresqlStatements),
                new SchemaMigration(116, "Drop the unread pipeline stage optional flag", PipelineStageOptionalDropSchema.PostgresqlStatements),
                new SchemaMigration(117, "Persist the workflow profile failed-test line pattern and isolated re-run command", WorkflowProfileIsolatedRerunPersistence.PostgresqlStatements),
                new SchemaMigration(118, "Persist who promoted a memory proposal and the AI-Memory commit that holds it", MemoryProposalPromotionPersistence.PostgresqlStatements),
                new SchemaMigration(119, "Persist Judge follow-up handled-item markers", JudgeFollowUpHandledItemSchema.PostgresqlStatements),
                new SchemaMigration(120, "Index signals by type, read flag and creation time", SignalTypeReadIndexSchema.PostgresqlStatements),
                new SchemaMigration(121, "Pin deployments to a resolved source commit and artifact, and store required Check types per environment", DeploymentCandidatePinPersistence.PostgresqlStatements),
                new SchemaMigration(122, "Persist the workflow profile gate-input paths", WorkflowProfileGateInputPersistence.PostgresqlStatements),
                new SchemaMigration(123, "Persist trace records, trace links and trace cursors", TraceRecordSchema.PostgresqlStatements),
                new SchemaMigration(124, "Persist the workflow profile definition-of-done command time limit", WorkflowProfileGateTimeoutPersistence.PostgresqlStatements),
                new SchemaMigration(125, "Persist the earlier run a check took its result from", CheckRunSatisfiedByPersistence.PostgresqlStatements),
                new SchemaMigration(126, "Add preserved_run_output column to missions so an in-place Judge re-run keeps the prior run's review output and verdict",
                    @"ALTER TABLE missions ADD COLUMN IF NOT EXISTS preserved_run_output TEXT;"
                ),
                new SchemaMigration(127, "Persist fenced Harbor job recovery identity", HarborJobRecoveryPersistence.PostgresqlStatements),
                new SchemaMigration(128, "Persist Harbor-owned checkout identity on docks", HarborCheckoutBindingPersistence.PostgresqlStatements),
                new SchemaMigration(129, "Persist saved Ask threads and durable turns", AskThreadSchema.PostgresqlStatements),
                new SchemaMigration(130, "Persist owner-scoped Ask action proposals", AskActionProposalSchema.PostgresqlStatements),
                new SchemaMigration(131, "Persist fleet mission actions and durable run snapshots", FleetActionSchema.PostgresqlStatements),
                new SchemaMigration(132, "Persist bounded Architect integration barrier membership",
                    @"ALTER TABLE missions ADD COLUMN IF NOT EXISTS integration_barrier_json TEXT NULL;",
                    @"ALTER TABLE missions ADD COLUMN IF NOT EXISTS integration_barrier_revision BIGINT NOT NULL DEFAULT 0;"),
                new SchemaMigration(134, "Persist the shared mission context recall budget",
                    @"ALTER TABLE missions ADD COLUMN IF NOT EXISTS context_recall_calls INTEGER NOT NULL DEFAULT 0;"),
                new SchemaMigration(135, "Persist local context search vectors", ContextEmbeddingSchema.PostgresqlStatements),
                new SchemaMigration(136, "Archive and atomically replay a full Research review chain", ResearchReplaySchema.PostgresqlStatements),
                new SchemaMigration(137, "Persist per-attempt provenance records", MissionAttemptProvenanceSchema.PostgresqlStatements),
                new SchemaMigration(138, "Record whether a mission or voyage is evaluation work", EvaluationFlagSchema.PostgresqlStatements),
                new SchemaMigration(139, "Persist the unread reply count of saved Ask threads",
                    @"ALTER TABLE ask_threads ADD COLUMN IF NOT EXISTS unread_count INTEGER NOT NULL DEFAULT 0;"),
                new SchemaMigration(140, "Persist the optional abbreviated unit-test command on workflow profiles", WorkflowProfileAbbreviatedUnitTestPersistence.PostgresqlStatements),
                new SchemaMigration(141, "Persist the latest state of each incident in an indexed projection table", IncidentSchema.PostgresqlStatements),
                new SchemaMigration(142, "Persist Ask native tool permission requests and remembered rules", AskToolPermissionSchema.PostgresqlStatements),
                new SchemaMigration(143, "Persist launch options on model endpoints", EndpointLaunchOptionsPersistence.PostgresqlStatements),
                new SchemaMigration(144, "Persist fixture battery runs", BatteryRunSchema.PostgresqlStatements),
                new SchemaMigration(145, "Persist objective links on existing planning sessions",
                    @"ALTER TABLE planning_sessions ADD COLUMN IF NOT EXISTS objective_id TEXT NULL;"),
                new SchemaMigration(146, "Persist the dispatch hold and the mission a signal is addressed to", DispatchHoldSchema.PostgresqlStatements.Concat(SignalMissionSchema.PostgresqlStatements).ToArray()),
                new SchemaMigration(147, "Persist the delivery proof of a failed merge entry", MergeDeliveryPersistence.PostgresqlStatements),
                new SchemaMigration(148, "Persist the stage chain identity that scopes the parallel-stage barrier", MissionStageChainSchema.PostgresqlStatements),
                new SchemaMigration(149, "Drop the coordination board tables", CoordinationBoardDropSchema.PostgresqlStatements),
                new SchemaMigration(150, "Persist generated-artifact policy and candidate review",
                    @"ALTER TABLE vessels ADD COLUMN generated_artifacts_json TEXT NULL;",
                    @"ALTER TABLE missions ADD COLUMN generated_artifact_review_json TEXT NULL;"),
                new SchemaMigration(151, "Persist the add-only Markdown landing policy",
                    @"ALTER TABLE vessels ADD COLUMN auto_resolve_add_only_markdown BOOLEAN NOT NULL DEFAULT TRUE;"),
                new SchemaMigration(152, "Persist per-vessel Judge finding thresholds",
                    @"ALTER TABLE vessels ADD COLUMN judge_finding_threshold INTEGER NOT NULL DEFAULT 5;"),
                new SchemaMigration(153, "Persist per-mission automatic-work permission", MissionAutomaticWorkPermissionSchema.PostgresqlStatements),
                new SchemaMigration(154, "Persist verified landing fact metadata", MissionLandedFactSchema.PostgresqlStatements),
                new SchemaMigration(155, "Persist trusted profile resource admission", WorkflowProfileAdmissionPersistence.PostgresqlStatements),
                new SchemaMigration(156, "Persist typed mission notes", MissionNoteSchema.PostgresqlStatements),
                new SchemaMigration(157, "Persist escalation rule cooldowns", EscalationRuleCooldownSchema.PostgresqlStatements),
                new SchemaMigration(158, "Persist durable mission launch intents", MissionLaunchIntentSchema.PostgresqlStatements),
                new SchemaMigration(159, "Persist per-incident auto-close holds", IncidentAutoCloseHoldSchema.PostgresqlStatements),
                new SchemaMigration(160, "Persist configured and discovered context windows on model endpoints", ModelEndpointContextSchema.PostgresqlStatements),
                new SchemaMigration(161, "Persist typed stage submissions", StageSubmissionSchema.PostgresqlStatements),
                new SchemaMigration(162, "Persist stage time budgets and first-response timeouts", StageTimeSchema.PostgresqlStatements),
                new SchemaMigration(163, "Persist plan slice caps, parallel slice limits and slice path ownership", PlanSizingParallelSchema.PostgresqlStatements)
            };
        }

        #endregion
    }
}
