namespace Armada.Core.Services
{
    using System;
    using Armada.Core.Models;

    /// <summary>
    /// Applies the stage time fields of a create or update request to a stored record. Pipelines, personas and every
    /// client surface that writes them share this one rule.
    /// </summary>
    public static class StageTimeWrite
    {
        #region Public-Methods

        /// <summary>
        /// Copy each supplied field of the request to the target; a field the request left out keeps the value of
        /// <paramref name="previous"/> (the stored record), or stays as it is when there is none.
        /// </summary>
        /// <param name="request">Request fields.</param>
        /// <param name="target">Record to change.</param>
        /// <param name="previous">Stored record whose values an omitted field keeps, or null.</param>
        public static void Apply(IStageTimeWriteRequest request, IStageTimeOverride target, IStageTimeOverride? previous)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            if (target == null) throw new ArgumentNullException(nameof(target));
            target.FirstResponseTimeoutMs = request.FirstResponseTimeoutMsSupplied ? request.FirstResponseTimeoutMs
                : previous != null ? previous.FirstResponseTimeoutMs : target.FirstResponseTimeoutMs;
            target.StageBudgetMinutes = request.StageBudgetMinutesSupplied ? request.StageBudgetMinutes
                : previous != null ? previous.StageBudgetMinutes : target.StageBudgetMinutes;
            target.OverrunAction = request.OverrunActionSupplied ? request.OverrunAction
                : previous != null ? previous.OverrunAction : target.OverrunAction;
        }

        /// <summary>
        /// Copy the three stage time fields from one record to another.
        /// </summary>
        /// <param name="source">Record to copy from.</param>
        /// <param name="target">Record to copy to.</param>
        public static void Copy(IStageTimeOverride source, IStageTimeOverride target)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            if (target == null) throw new ArgumentNullException(nameof(target));
            target.FirstResponseTimeoutMs = source.FirstResponseTimeoutMs;
            target.StageBudgetMinutes = source.StageBudgetMinutes;
            target.OverrunAction = source.OverrunAction;
        }

        #endregion
    }
}
