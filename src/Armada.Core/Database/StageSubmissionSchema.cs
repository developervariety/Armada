namespace Armada.Core.Database
{
    /// <summary>
    /// Schema of the stage submissions table for each supported database. A row holds one typed plan, verdict or
    /// result a captain submitted for its mission through a submit tool: the payload as submitted, whether the
    /// stage's own parser accepted it, and the parser errors when it did not. Rows are append-only; the latest valid
    /// row of a mission is the one completion reads.
    /// </summary>
    internal static class StageSubmissionSchema
    {
        internal static readonly string[] SqliteStatements =
        {
            "CREATE TABLE IF NOT EXISTS stage_submissions (id TEXT NOT NULL PRIMARY KEY, tenant_id TEXT NULL, user_id TEXT NULL, mission_id TEXT NOT NULL, attempt_id TEXT NULL, captain_id TEXT NULL, persona TEXT NULL, kind TEXT NOT NULL, payload_json TEXT NOT NULL, valid INTEGER NOT NULL DEFAULT 0, errors_json TEXT NULL, created_utc TEXT NOT NULL);",
            "CREATE INDEX IF NOT EXISTS idx_stage_submissions_mission_created ON stage_submissions(mission_id, created_utc);",
            "CREATE INDEX IF NOT EXISTS idx_stage_submissions_tenant ON stage_submissions(tenant_id);"
        };

        internal static readonly string[] PostgresqlStatements =
        {
            "CREATE TABLE IF NOT EXISTS stage_submissions (id TEXT PRIMARY KEY, tenant_id TEXT NULL, user_id TEXT NULL, mission_id TEXT NOT NULL, attempt_id TEXT NULL, captain_id TEXT NULL, persona TEXT NULL, kind TEXT NOT NULL, payload_json TEXT NOT NULL, valid BOOLEAN NOT NULL DEFAULT FALSE, errors_json TEXT NULL, created_utc TIMESTAMPTZ NOT NULL);",
            "CREATE INDEX IF NOT EXISTS idx_stage_submissions_mission_created ON stage_submissions(mission_id, created_utc);",
            "CREATE INDEX IF NOT EXISTS idx_stage_submissions_tenant ON stage_submissions(tenant_id);"
        };

        internal static readonly string[] MysqlStatements =
        {
            "CREATE TABLE IF NOT EXISTS stage_submissions (id VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL, tenant_id VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NULL, user_id VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NULL, mission_id VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL, attempt_id VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NULL, captain_id VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NULL, persona VARCHAR(128) NULL, kind VARCHAR(32) NOT NULL, payload_json LONGTEXT NOT NULL, valid TINYINT(1) NOT NULL DEFAULT 0, errors_json LONGTEXT NULL, created_utc DATETIME(6) NOT NULL, PRIMARY KEY (id));",
            "CREATE INDEX idx_stage_submissions_mission_created ON stage_submissions(mission_id, created_utc);",
            "CREATE INDEX idx_stage_submissions_tenant ON stage_submissions(tenant_id);"
        };

        internal static readonly string[] SqlServerStatements =
        {
            "IF OBJECT_ID('stage_submissions','U') IS NULL CREATE TABLE stage_submissions (id NVARCHAR(128) NOT NULL PRIMARY KEY, tenant_id NVARCHAR(128) NULL, user_id NVARCHAR(128) NULL, mission_id NVARCHAR(128) NOT NULL, attempt_id NVARCHAR(128) NULL, captain_id NVARCHAR(128) NULL, persona NVARCHAR(128) NULL, kind NVARCHAR(32) NOT NULL, payload_json NVARCHAR(MAX) NOT NULL, valid BIT NOT NULL DEFAULT 0, errors_json NVARCHAR(MAX) NULL, created_utc DATETIME2 NOT NULL);",
            "IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='idx_stage_submissions_mission_created' AND object_id=OBJECT_ID('stage_submissions')) CREATE INDEX idx_stage_submissions_mission_created ON stage_submissions(mission_id, created_utc);",
            "IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='idx_stage_submissions_tenant' AND object_id=OBJECT_ID('stage_submissions')) CREATE INDEX idx_stage_submissions_tenant ON stage_submissions(tenant_id);"
        };
    }
}
