namespace Armada.Core.Database
{
    /// <summary>
    /// Migration 163: plan sizing and parallel slices. Pipelines gain a nullable Architect slice cap and a nullable limit
    /// on parallel slices; missions gain the JSON lists of paths a contractVersion 4 plan slice owns and reads.
    /// </summary>
    internal static class PlanSizingParallelSchema
    {
        #region Internal-Members

        /// <summary>Pipeline column holding the Architect slice cap.</summary>
        internal const string MaxArchitectSlicesColumn = "max_architect_slices";

        /// <summary>Pipeline column holding the parallel slice limit.</summary>
        internal const string MaxParallelSlicesColumn = "max_parallel_slices";

        /// <summary>Mission column holding the owned path list.</summary>
        internal const string OwnedPathsColumn = "owned_paths_json";

        /// <summary>Mission column holding the read path list.</summary>
        internal const string ReadsPathsColumn = "reads_paths_json";

        /// <summary>Sqlite statements.</summary>
        internal static readonly string[] SqliteStatements =
        {
            @"ALTER TABLE pipelines ADD COLUMN max_architect_slices INTEGER NULL;",
            @"ALTER TABLE pipelines ADD COLUMN max_parallel_slices INTEGER NULL;",
            @"ALTER TABLE missions ADD COLUMN owned_paths_json TEXT NULL;",
            @"ALTER TABLE missions ADD COLUMN reads_paths_json TEXT NULL;"
        };

        /// <summary>Postgresql statements.</summary>
        internal static readonly string[] PostgresqlStatements =
        {
            @"ALTER TABLE pipelines ADD COLUMN IF NOT EXISTS max_architect_slices INTEGER NULL;",
            @"ALTER TABLE pipelines ADD COLUMN IF NOT EXISTS max_parallel_slices INTEGER NULL;",
            @"ALTER TABLE missions ADD COLUMN IF NOT EXISTS owned_paths_json TEXT NULL;",
            @"ALTER TABLE missions ADD COLUMN IF NOT EXISTS reads_paths_json TEXT NULL;"
        };

        /// <summary>Mysql statements.</summary>
        internal static readonly string[] MysqlStatements =
        {
            @"ALTER TABLE pipelines ADD COLUMN max_architect_slices INT NULL;",
            @"ALTER TABLE pipelines ADD COLUMN max_parallel_slices INT NULL;",
            @"ALTER TABLE missions ADD COLUMN owned_paths_json LONGTEXT NULL;",
            @"ALTER TABLE missions ADD COLUMN reads_paths_json LONGTEXT NULL;"
        };

        /// <summary>SqlServer statements.</summary>
        internal static readonly string[] SqlServerStatements =
        {
            @"IF COL_LENGTH('pipelines', 'max_architect_slices') IS NULL ALTER TABLE pipelines ADD max_architect_slices INT NULL;",
            @"IF COL_LENGTH('pipelines', 'max_parallel_slices') IS NULL ALTER TABLE pipelines ADD max_parallel_slices INT NULL;",
            @"IF COL_LENGTH('missions', 'owned_paths_json') IS NULL ALTER TABLE missions ADD owned_paths_json NVARCHAR(MAX) NULL;",
            @"IF COL_LENGTH('missions', 'reads_paths_json') IS NULL ALTER TABLE missions ADD reads_paths_json NVARCHAR(MAX) NULL;"
        };

        #endregion
    }
}
