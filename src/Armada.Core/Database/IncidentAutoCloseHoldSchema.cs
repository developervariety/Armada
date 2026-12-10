namespace Armada.Core.Database
{
    /// <summary>
    /// Additive per-incident auto-close hold columns for each supported database. A held incident is not closed by
    /// the lifecycle sweep; existing rows read as not held.
    /// </summary>
    internal static class IncidentAutoCloseHoldSchema
    {
        internal static readonly string[] SqliteStatements =
        {
            "ALTER TABLE incidents ADD COLUMN auto_close_held INTEGER NOT NULL DEFAULT 0;",
            "ALTER TABLE incidents ADD COLUMN auto_close_hold_reason TEXT NULL;",
            "ALTER TABLE incidents ADD COLUMN auto_close_held_utc TEXT NULL;",
            "ALTER TABLE incidents ADD COLUMN auto_close_held_by TEXT NULL;"
        };

        internal static readonly string[] PostgresqlStatements =
        {
            "ALTER TABLE incidents ADD COLUMN IF NOT EXISTS auto_close_held BOOLEAN NOT NULL DEFAULT FALSE;",
            "ALTER TABLE incidents ADD COLUMN IF NOT EXISTS auto_close_hold_reason TEXT NULL;",
            "ALTER TABLE incidents ADD COLUMN IF NOT EXISTS auto_close_held_utc TIMESTAMP NULL;",
            "ALTER TABLE incidents ADD COLUMN IF NOT EXISTS auto_close_held_by TEXT NULL;"
        };

        internal static readonly string[] MysqlStatements =
        {
            "ALTER TABLE incidents ADD COLUMN auto_close_held TINYINT(1) NOT NULL DEFAULT 0;",
            "ALTER TABLE incidents ADD COLUMN auto_close_hold_reason LONGTEXT NULL;",
            "ALTER TABLE incidents ADD COLUMN auto_close_held_utc DATETIME(6) NULL;",
            "ALTER TABLE incidents ADD COLUMN auto_close_held_by VARCHAR(256) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NULL;"
        };

        internal static readonly string[] SqlServerStatements =
        {
            "IF COL_LENGTH('incidents', 'auto_close_held') IS NULL ALTER TABLE incidents ADD auto_close_held BIT NOT NULL CONSTRAINT df_incidents_auto_close_held DEFAULT 0;",
            "IF COL_LENGTH('incidents', 'auto_close_hold_reason') IS NULL ALTER TABLE incidents ADD auto_close_hold_reason NVARCHAR(MAX) NULL;",
            "IF COL_LENGTH('incidents', 'auto_close_held_utc') IS NULL ALTER TABLE incidents ADD auto_close_held_utc DATETIME2 NULL;",
            "IF COL_LENGTH('incidents', 'auto_close_held_by') IS NULL ALTER TABLE incidents ADD auto_close_held_by NVARCHAR(256) NULL;"
        };
    }
}
