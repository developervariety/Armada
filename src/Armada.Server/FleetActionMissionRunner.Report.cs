namespace Armada.Server
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Threading;
    using System.Threading.Tasks;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services;

    public sealed partial class FleetActionMissionRunner
    {
        /// <summary>Mission mode of a report-only target: an Audit mission delivers a report and commits nothing.</summary>
        internal const string ReportOnlyMissionMode = "Audit";

        // The report of a report-only target is the output of the voyage's last stage that left one.
        private async Task<string?> ReadReportAsync(Voyage voyage, CancellationToken token)
        {
            List<Mission> missions = await _Database.Missions.EnumerateByVoyageAsync(voyage.Id, token).ConfigureAwait(false);
            Mission? reporter = missions
                .OrderBy(mission => mission.StageOrder ?? Int32.MaxValue)
                .ThenBy(mission => mission.CreatedUtc)
                .LastOrDefault(mission => !String.IsNullOrWhiteSpace(mission.AgentOutput));
            return FleetActionBuiltInCatalog.Bound(reporter?.AgentOutput);
        }

        private async Task MarkReportedTargetAsync(FleetActionRun run, string targetId, FleetActionTargetStatusEnum status, string reason, Voyage voyage, CancellationToken token)
        {
            bool succeeded = status is FleetActionTargetStatusEnum.Completed or FleetActionTargetStatusEnum.WorkProduced or FleetActionTargetStatusEnum.Delivered;
            string? report = succeeded ? await ReadReportAsync(voyage, token).ConfigureAwait(false) : null;
            int? findings = report == null ? null : FleetActionBuiltInCatalog.ParseFindings(report);
            string detail = !succeeded
                ? reason
                : report == null
                    ? reason + " The report-only target left no report."
                    : findings == null ? reason + " The report states no findings count." : reason + " The report counts " + findings.Value + " finding(s).";
            FleetActionRun? current = await _Database.FleetActionRuns.ReadAsync(run.TenantId, run.UserId, run.Id, token).ConfigureAwait(false);
            while (current != null)
            {
                FleetActionRunState next = FleetActionRunStateBuilder.Clone(current.State);
                FleetActionRunTargetState? target = next.TargetStates.FirstOrDefault(state => state.TargetId == targetId);
                if (target == null || target.Status is FleetActionTargetStatusEnum.Uncertain or FleetActionTargetStatusEnum.Cancelled) return;
                FleetActionRunStateBuilder.SetTarget(target, status, detail);
                target.Report = report;
                target.FindingsCount = findings;
                target.HasFindings = findings == null ? null : findings.Value > 0;
                FleetActionRun? saved = await SaveStateAsync(current, next, token).ConfigureAwait(false);
                if (saved != null) return;
                current = await _Database.FleetActionRuns.ReadAsync(run.TenantId, run.UserId, run.Id, token).ConfigureAwait(false);
            }
        }
    }
}
