namespace Armada.Core.Database
{
    /// <summary>Additive verified landing metadata; historical facts remain unchanged.</summary>
    internal static class MissionLandedFactSchema
    {
        internal static readonly string[] SqliteStatements = new string[]
        {
            "ALTER TABLE mission_attempt_facts ADD COLUMN landed_commit_hash TEXT NULL;",
            "ALTER TABLE mission_attempt_facts ADD COLUMN target_branch TEXT NULL;"
        };
        internal static readonly string[] PostgresqlStatements = new string[]
        {
            "ALTER TABLE mission_attempt_facts ADD COLUMN IF NOT EXISTS landed_commit_hash TEXT NULL;",
            "ALTER TABLE mission_attempt_facts ADD COLUMN IF NOT EXISTS target_branch TEXT NULL;"
        };
        internal static readonly string[] MysqlStatements = new string[]
        {
            "ALTER TABLE mission_attempt_facts ADD COLUMN landed_commit_hash VARCHAR(128) NULL;",
            "ALTER TABLE mission_attempt_facts ADD COLUMN target_branch LONGTEXT NULL;"
        };
        internal static readonly string[] SqlServerStatements = new string[]
        {
            "IF COL_LENGTH('mission_attempt_facts', 'landed_commit_hash') IS NULL ALTER TABLE mission_attempt_facts ADD landed_commit_hash NVARCHAR(128) NULL;",
            "IF COL_LENGTH('mission_attempt_facts', 'target_branch') IS NULL ALTER TABLE mission_attempt_facts ADD target_branch NVARCHAR(MAX) NULL;"
        };
    }
}
