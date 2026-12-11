namespace Armada.Core.Database
{
    /// <summary>
    /// Adds the context-window columns on a model endpoint. <c>context_length</c> is the window an operator
    /// configures; the three <c>discovered_context_*</c> columns hold the window the endpoint's model server reported
    /// the last time the endpoint was validated. Every column is nullable: a null configured window falls back to the
    /// discovered one, and a null discovered window means the size is unknown.
    /// </summary>
    internal static class ModelEndpointContextSchema
    {
        internal static readonly string[] SqliteStatements =
        {
            @"ALTER TABLE model_endpoints ADD COLUMN context_length INTEGER NULL;",
            @"ALTER TABLE model_endpoints ADD COLUMN discovered_context_length INTEGER NULL;",
            @"ALTER TABLE model_endpoints ADD COLUMN discovered_context_source TEXT NULL;",
            @"ALTER TABLE model_endpoints ADD COLUMN discovered_context_utc TEXT NULL;"
        };

        internal static readonly string[] PostgresqlStatements =
        {
            @"ALTER TABLE model_endpoints ADD COLUMN IF NOT EXISTS context_length INTEGER NULL;",
            @"ALTER TABLE model_endpoints ADD COLUMN IF NOT EXISTS discovered_context_length INTEGER NULL;",
            @"ALTER TABLE model_endpoints ADD COLUMN IF NOT EXISTS discovered_context_source TEXT NULL;",
            @"ALTER TABLE model_endpoints ADD COLUMN IF NOT EXISTS discovered_context_utc TIMESTAMPTZ NULL;"
        };

        internal static readonly string[] MysqlStatements =
        {
            @"ALTER TABLE model_endpoints ADD COLUMN context_length INT NULL;",
            @"ALTER TABLE model_endpoints ADD COLUMN discovered_context_length INT NULL;",
            @"ALTER TABLE model_endpoints ADD COLUMN discovered_context_source VARCHAR(128) NULL;",
            @"ALTER TABLE model_endpoints ADD COLUMN discovered_context_utc DATETIME(6) NULL;"
        };

        internal static readonly string[] SqlServerStatements =
        {
            @"IF COL_LENGTH('model_endpoints', 'context_length') IS NULL ALTER TABLE model_endpoints ADD context_length INT NULL;",
            @"IF COL_LENGTH('model_endpoints', 'discovered_context_length') IS NULL ALTER TABLE model_endpoints ADD discovered_context_length INT NULL;",
            @"IF COL_LENGTH('model_endpoints', 'discovered_context_source') IS NULL ALTER TABLE model_endpoints ADD discovered_context_source NVARCHAR(128) NULL;",
            @"IF COL_LENGTH('model_endpoints', 'discovered_context_utc') IS NULL ALTER TABLE model_endpoints ADD discovered_context_utc DATETIME2 NULL;"
        };
    }
}
