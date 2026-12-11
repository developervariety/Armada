namespace Armada.Core.Database
{
    using Armada.Core.Enums;
    using Armada.Core.Models;

    /// <summary>
    /// Maps the three stage time columns shared by the <c>pipeline_stages</c>, <c>personas</c> and <c>captains</c>
    /// tables so all four providers read and bind them identically.
    /// </summary>
    internal static class StageTimeColumns
    {
        #region Internal-Methods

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

        #endregion
    }
}
