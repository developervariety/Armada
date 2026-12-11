namespace Armada.Core.Database
{
    /// <summary>
    /// Migration 162: the stage time fields. Pipeline stages, personas and captains each gain a nullable first-response
    /// timeout, stage budget and overrun action; model endpoints gain a nullable first-response timeout; missions gain
    /// the milliseconds the current captain has spent on the stage in ended runs. Every added column is nullable or has a
    /// default, so an existing row reads as one that inherits every value and has spent no time.
    /// </summary>
    internal static class StageTimeSchema
    {
        #region Internal-Members

        /// <summary>First-response timeout column, in milliseconds.</summary>
        internal const string FirstResponseTimeoutColumn = "first_response_timeout_ms";

        /// <summary>Stage budget column, in minutes.</summary>
        internal const string StageBudgetColumn = "stage_budget_minutes";

        /// <summary>Overrun action column.</summary>
        internal const string OverrunActionColumn = "overrun_action";

        /// <summary>Mission column holding the milliseconds spent on the stage in ended runs.</summary>
        internal const string StageRunColumn = "stage_run_ms";

        /// <summary>Sqlite statements.</summary>
        internal static readonly string[] SqliteStatements =
        {
            @"ALTER TABLE pipeline_stages ADD COLUMN first_response_timeout_ms INTEGER NULL;",
            @"ALTER TABLE pipeline_stages ADD COLUMN stage_budget_minutes INTEGER NULL;",
            @"ALTER TABLE pipeline_stages ADD COLUMN overrun_action TEXT NULL;",
            @"ALTER TABLE personas ADD COLUMN first_response_timeout_ms INTEGER NULL;",
            @"ALTER TABLE personas ADD COLUMN stage_budget_minutes INTEGER NULL;",
            @"ALTER TABLE personas ADD COLUMN overrun_action TEXT NULL;",
            @"ALTER TABLE captains ADD COLUMN first_response_timeout_ms INTEGER NULL;",
            @"ALTER TABLE captains ADD COLUMN stage_budget_minutes INTEGER NULL;",
            @"ALTER TABLE captains ADD COLUMN overrun_action TEXT NULL;",
            @"ALTER TABLE model_endpoints ADD COLUMN first_response_timeout_ms INTEGER NULL;",
            @"ALTER TABLE missions ADD COLUMN stage_run_ms INTEGER NOT NULL DEFAULT 0;"
        };

        /// <summary>Postgresql statements.</summary>
        internal static readonly string[] PostgresqlStatements =
        {
            @"ALTER TABLE pipeline_stages ADD COLUMN IF NOT EXISTS first_response_timeout_ms INTEGER NULL;",
            @"ALTER TABLE pipeline_stages ADD COLUMN IF NOT EXISTS stage_budget_minutes INTEGER NULL;",
            @"ALTER TABLE pipeline_stages ADD COLUMN IF NOT EXISTS overrun_action TEXT NULL;",
            @"ALTER TABLE personas ADD COLUMN IF NOT EXISTS first_response_timeout_ms INTEGER NULL;",
            @"ALTER TABLE personas ADD COLUMN IF NOT EXISTS stage_budget_minutes INTEGER NULL;",
            @"ALTER TABLE personas ADD COLUMN IF NOT EXISTS overrun_action TEXT NULL;",
            @"ALTER TABLE captains ADD COLUMN IF NOT EXISTS first_response_timeout_ms INTEGER NULL;",
            @"ALTER TABLE captains ADD COLUMN IF NOT EXISTS stage_budget_minutes INTEGER NULL;",
            @"ALTER TABLE captains ADD COLUMN IF NOT EXISTS overrun_action TEXT NULL;",
            @"ALTER TABLE model_endpoints ADD COLUMN IF NOT EXISTS first_response_timeout_ms INTEGER NULL;",
            @"ALTER TABLE missions ADD COLUMN IF NOT EXISTS stage_run_ms BIGINT NOT NULL DEFAULT 0;"
        };

        /// <summary>Mysql statements.</summary>
        internal static readonly string[] MysqlStatements =
        {
            @"ALTER TABLE pipeline_stages ADD COLUMN first_response_timeout_ms INT NULL;",
            @"ALTER TABLE pipeline_stages ADD COLUMN stage_budget_minutes INT NULL;",
            @"ALTER TABLE pipeline_stages ADD COLUMN overrun_action VARCHAR(32) NULL;",
            @"ALTER TABLE personas ADD COLUMN first_response_timeout_ms INT NULL;",
            @"ALTER TABLE personas ADD COLUMN stage_budget_minutes INT NULL;",
            @"ALTER TABLE personas ADD COLUMN overrun_action VARCHAR(32) NULL;",
            @"ALTER TABLE captains ADD COLUMN first_response_timeout_ms INT NULL;",
            @"ALTER TABLE captains ADD COLUMN stage_budget_minutes INT NULL;",
            @"ALTER TABLE captains ADD COLUMN overrun_action VARCHAR(32) NULL;",
            @"ALTER TABLE model_endpoints ADD COLUMN first_response_timeout_ms INT NULL;",
            @"ALTER TABLE missions ADD COLUMN stage_run_ms BIGINT NOT NULL DEFAULT 0;"
        };

        /// <summary>SqlServer statements.</summary>
        internal static readonly string[] SqlServerStatements =
        {
            @"IF COL_LENGTH('pipeline_stages', 'first_response_timeout_ms') IS NULL ALTER TABLE pipeline_stages ADD first_response_timeout_ms INT NULL;",
            @"IF COL_LENGTH('pipeline_stages', 'stage_budget_minutes') IS NULL ALTER TABLE pipeline_stages ADD stage_budget_minutes INT NULL;",
            @"IF COL_LENGTH('pipeline_stages', 'overrun_action') IS NULL ALTER TABLE pipeline_stages ADD overrun_action NVARCHAR(32) NULL;",
            @"IF COL_LENGTH('personas', 'first_response_timeout_ms') IS NULL ALTER TABLE personas ADD first_response_timeout_ms INT NULL;",
            @"IF COL_LENGTH('personas', 'stage_budget_minutes') IS NULL ALTER TABLE personas ADD stage_budget_minutes INT NULL;",
            @"IF COL_LENGTH('personas', 'overrun_action') IS NULL ALTER TABLE personas ADD overrun_action NVARCHAR(32) NULL;",
            @"IF COL_LENGTH('captains', 'first_response_timeout_ms') IS NULL ALTER TABLE captains ADD first_response_timeout_ms INT NULL;",
            @"IF COL_LENGTH('captains', 'stage_budget_minutes') IS NULL ALTER TABLE captains ADD stage_budget_minutes INT NULL;",
            @"IF COL_LENGTH('captains', 'overrun_action') IS NULL ALTER TABLE captains ADD overrun_action NVARCHAR(32) NULL;",
            @"IF COL_LENGTH('model_endpoints', 'first_response_timeout_ms') IS NULL ALTER TABLE model_endpoints ADD first_response_timeout_ms INT NULL;",
            @"IF COL_LENGTH('missions', 'stage_run_ms') IS NULL ALTER TABLE missions ADD stage_run_ms BIGINT NOT NULL CONSTRAINT df_missions_stage_run_ms DEFAULT 0;"
        };

        #endregion
    }
}
