namespace Armada.Core.Database
{
    using Armada.Core.Enums;
    using Armada.Core.Models;

    /// <summary>
    /// The three stage time columns shared by the pipeline_stages, personas and captains rows. Each provider's insert
    /// and update statement for those tables names them with the fragments below, and the column mappers read and bind
    /// them here, so the three tables cannot drift apart.
    /// </summary>
    internal static class StageTimeColumns
    {
        /// <summary>Column names appended to an insert column list, starting with a comma.</summary>
        internal const string InsertNames = ", first_response_timeout_ms, stage_budget_minutes, overrun_action";

        /// <summary>Parameter names appended to an insert value list, starting with a comma.</summary>
        internal const string InsertValues = ", @first_response_timeout_ms, @stage_budget_minutes, @overrun_action";

        /// <summary>Assignments placed in an update set list, ending with a comma and a space.</summary>
        internal const string UpdateAssignments = "first_response_timeout_ms = @first_response_timeout_ms, stage_budget_minutes = @stage_budget_minutes, overrun_action = @overrun_action, ";

        /// <summary>
        /// Read the three columns into a record. An overrun action the code does not know reads as inherit.
        /// </summary>
        /// <param name="row">Stored row.</param>
        /// <param name="target">Record to fill.</param>
        internal static void Read(StoredRow row, IStageTimeOverride target)
        {
            target.FirstResponseTimeoutMs = row.NullableInt(StageTimeSchema.FirstResponseTimeoutColumn);
            target.StageBudgetMinutes = row.NullableInt(StageTimeSchema.StageBudgetColumn);
            target.OverrunAction = row.EnumOrNull<OverrunActionEnum>(StageTimeSchema.OverrunActionColumn, true);
        }

        /// <summary>
        /// Bind the three columns of a record.
        /// </summary>
        /// <param name="parameters">Parameters of the command.</param>
        /// <param name="source">Record to bind.</param>
        /// <returns>The parameters.</returns>
        internal static StoredParameters Write(StoredParameters parameters, IStageTimeOverride source)
        {
            return parameters
                .Int(StageTimeSchema.FirstResponseTimeoutColumn, source.FirstResponseTimeoutMs)
                .Int(StageTimeSchema.StageBudgetColumn, source.StageBudgetMinutes)
                .Text(StageTimeSchema.OverrunActionColumn, source.OverrunAction?.ToString());
        }
    }
}
