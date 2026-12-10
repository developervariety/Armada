namespace Armada.Core.Database
{
    /// <summary>
    /// Schema of the escalation rule cooldown table for each supported database. One row per rule trigger and
    /// entity holds the time the rule last fired, so an admiral restart does not fire a rule again inside its
    /// cooldown.
    /// </summary>
    internal static class EscalationRuleCooldownSchema
    {
        internal static readonly string[] SqliteStatements =
        {
            "CREATE TABLE IF NOT EXISTS escalation_rule_cooldowns (cooldown_key TEXT NOT NULL PRIMARY KEY, last_fired_utc TEXT NOT NULL);"
        };

        internal static readonly string[] PostgresqlStatements =
        {
            "CREATE TABLE IF NOT EXISTS escalation_rule_cooldowns (cooldown_key TEXT PRIMARY KEY, last_fired_utc TIMESTAMPTZ NOT NULL);"
        };

        internal static readonly string[] MysqlStatements =
        {
            "CREATE TABLE IF NOT EXISTS escalation_rule_cooldowns (cooldown_key VARCHAR(255) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL, last_fired_utc DATETIME(6) NOT NULL, PRIMARY KEY (cooldown_key));"
        };

        internal static readonly string[] SqlServerStatements =
        {
            "IF OBJECT_ID('escalation_rule_cooldowns','U') IS NULL CREATE TABLE escalation_rule_cooldowns (cooldown_key NVARCHAR(255) NOT NULL PRIMARY KEY, last_fired_utc DATETIME2 NOT NULL);"
        };
    }
}
