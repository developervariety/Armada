namespace Armada.Core.Database
{
    /// <summary>
    /// Schema of the typed mission notes table for each supported database. A note carries text that a launch
    /// renders after the mission's brief (review feedback, reviewer guidance, output repair, resume, escalation,
    /// integration and orchestrator notes), so the stored description stays as it was created. One row is kept per
    /// mission, kind and key; writing the same kind and key again replaces the text.
    /// </summary>
    internal static class MissionNoteSchema
    {
        internal static readonly string[] SqliteStatements =
        {
            "CREATE TABLE IF NOT EXISTS mission_notes (id TEXT NOT NULL PRIMARY KEY, mission_id TEXT NOT NULL, kind TEXT NOT NULL, note_key TEXT NOT NULL, content TEXT NOT NULL, created_utc TEXT NOT NULL, last_update_utc TEXT NOT NULL);",
            "CREATE UNIQUE INDEX IF NOT EXISTS idx_mission_notes_mission_kind_key ON mission_notes(mission_id, kind, note_key);"
        };

        internal static readonly string[] PostgresqlStatements =
        {
            "CREATE TABLE IF NOT EXISTS mission_notes (id TEXT PRIMARY KEY, mission_id TEXT NOT NULL, kind TEXT NOT NULL, note_key TEXT NOT NULL, content TEXT NOT NULL, created_utc TIMESTAMPTZ NOT NULL, last_update_utc TIMESTAMPTZ NOT NULL);",
            "CREATE UNIQUE INDEX IF NOT EXISTS idx_mission_notes_mission_kind_key ON mission_notes(mission_id, kind, note_key);"
        };

        internal static readonly string[] MysqlStatements =
        {
            "CREATE TABLE IF NOT EXISTS mission_notes (id VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL, mission_id VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL, kind VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL, note_key VARCHAR(191) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL, content LONGTEXT NOT NULL, created_utc DATETIME(6) NOT NULL, last_update_utc DATETIME(6) NOT NULL, PRIMARY KEY (id));",
            "CREATE UNIQUE INDEX idx_mission_notes_mission_kind_key ON mission_notes(mission_id, kind, note_key);"
        };

        internal static readonly string[] SqlServerStatements =
        {
            "IF OBJECT_ID('mission_notes','U') IS NULL CREATE TABLE mission_notes (id NVARCHAR(128) NOT NULL PRIMARY KEY, mission_id NVARCHAR(128) NOT NULL, kind NVARCHAR(64) NOT NULL, note_key NVARCHAR(191) NOT NULL, content NVARCHAR(MAX) NOT NULL, created_utc DATETIME2 NOT NULL, last_update_utc DATETIME2 NOT NULL);",
            "IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='idx_mission_notes_mission_kind_key' AND object_id=OBJECT_ID('mission_notes')) CREATE UNIQUE INDEX idx_mission_notes_mission_kind_key ON mission_notes(mission_id, kind, note_key);"
        };
    }
}
