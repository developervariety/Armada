namespace Armada.Core.Database
{
    /// <summary>
    /// Schema of the durable launch intent table for each supported database. An intent is written before an agent
    /// process is spawned and closed when the started process is recorded on the mission or the launch fails, so an
    /// intent still open after an admiral restart names a process the admiral may have left running.
    /// </summary>
    internal static class MissionLaunchIntentSchema
    {
        internal static readonly string[] SqliteStatements =
        {
            "CREATE TABLE IF NOT EXISTS mission_launch_intents (id TEXT NOT NULL PRIMARY KEY, mission_id TEXT NOT NULL, captain_id TEXT NULL, working_directory TEXT NULL, state TEXT NOT NULL, process_id INTEGER NULL, process_started_utc TEXT NULL, outcome TEXT NULL, created_utc TEXT NOT NULL, completed_utc TEXT NULL);",
            "CREATE INDEX IF NOT EXISTS idx_mission_launch_intents_state ON mission_launch_intents(state, created_utc);"
        };

        internal static readonly string[] PostgresqlStatements =
        {
            "CREATE TABLE IF NOT EXISTS mission_launch_intents (id TEXT PRIMARY KEY, mission_id TEXT NOT NULL, captain_id TEXT NULL, working_directory TEXT NULL, state TEXT NOT NULL, process_id INTEGER NULL, process_started_utc TIMESTAMPTZ NULL, outcome TEXT NULL, created_utc TIMESTAMPTZ NOT NULL, completed_utc TIMESTAMPTZ NULL);",
            "CREATE INDEX IF NOT EXISTS idx_mission_launch_intents_state ON mission_launch_intents(state, created_utc);"
        };

        internal static readonly string[] MysqlStatements =
        {
            "CREATE TABLE IF NOT EXISTS mission_launch_intents (id VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL, mission_id VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL, captain_id VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NULL, working_directory LONGTEXT NULL, state VARCHAR(32) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL, process_id INT NULL, process_started_utc DATETIME(6) NULL, outcome LONGTEXT NULL, created_utc DATETIME(6) NOT NULL, completed_utc DATETIME(6) NULL, PRIMARY KEY (id));",
            "CREATE INDEX idx_mission_launch_intents_state ON mission_launch_intents(state, created_utc);"
        };

        internal static readonly string[] SqlServerStatements =
        {
            "IF OBJECT_ID('mission_launch_intents','U') IS NULL CREATE TABLE mission_launch_intents (id NVARCHAR(128) NOT NULL PRIMARY KEY, mission_id NVARCHAR(128) NOT NULL, captain_id NVARCHAR(128) NULL, working_directory NVARCHAR(MAX) NULL, state NVARCHAR(32) NOT NULL, process_id INT NULL, process_started_utc DATETIME2 NULL, outcome NVARCHAR(MAX) NULL, created_utc DATETIME2 NOT NULL, completed_utc DATETIME2 NULL);",
            "IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='idx_mission_launch_intents_state' AND object_id=OBJECT_ID('mission_launch_intents')) CREATE INDEX idx_mission_launch_intents_state ON mission_launch_intents(state, created_utc);"
        };
    }
}
