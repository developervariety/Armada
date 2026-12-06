namespace Armada.Core.Database
{
    /// <summary>Migration155. Nullable declaration leaves every existing profile's lock behavior unchanged.</summary>
    internal static class WorkflowProfileAdmissionPersistence
    {
        internal static readonly string[] SqliteStatements = { "ALTER TABLE workflow_profiles ADD COLUMN resource_admission_json TEXT NULL;" };
        internal static readonly string[] PostgresqlStatements = { "ALTER TABLE workflow_profiles ADD COLUMN IF NOT EXISTS resource_admission_json TEXT NULL;" };
        internal static readonly string[] MysqlStatements = { "ALTER TABLE workflow_profiles ADD COLUMN resource_admission_json LONGTEXT CHARACTER SET utf8mb4 NULL;" };
        internal static readonly string[] SqlServerStatements = { "IF COL_LENGTH('workflow_profiles', 'resource_admission_json') IS NULL ALTER TABLE workflow_profiles ADD resource_admission_json NVARCHAR(MAX) NULL;" };
    }
}
