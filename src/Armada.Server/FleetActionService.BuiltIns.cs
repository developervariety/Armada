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

    public sealed partial class FleetActionService
    {
        /// <summary>List the built-in prompt-only Mission actions.</summary>
        public async Task<List<FleetActionBuiltIn>> ListBuiltInsAsync(AuthContext caller, CancellationToken token = default)
        {
            await ValidateOperatorAsync(caller, token).ConfigureAwait(false);
            return FleetActionBuiltInCatalog.All.ToList();
        }

        /// <summary>Install one built-in as an action owned by the current operator.</summary>
        public async Task<FleetAction> InstallBuiltInAsync(AuthContext caller, string key, CancellationToken token = default)
        {
            await ValidateOperatorAsync(caller, token).ConfigureAwait(false);
            FleetActionBuiltIn builtIn = FleetActionBuiltInCatalog.Find(key) ?? throw new KeyNotFoundException("Built-in fleet action was not found.");
            return await CreateAsync(caller, new FleetActionUpsertRequest
            {
                Name = builtIn.Name,
                Active = true,
                PromptTemplate = builtIn.PromptTemplate,
                Concurrency = 1
            }, token).ConfigureAwait(false);
        }

        /// <summary>
        /// Create or replay a run scoped to the targets of an ended report-only run whose reports counted findings.
        /// Each target's prompt carries its own report.
        /// </summary>
        public async Task<FleetActionRun> StartFollowUpAsync(AuthContext caller, string runId, FleetActionFollowUpRequest request, CancellationToken token = default)
        {
            AuthContext actor = await ValidateOperatorAsync(caller, token).ConfigureAwait(false);
            if (String.IsNullOrWhiteSpace(runId) || runId.Length > 128 || runId != runId.Trim())
                throw new ArgumentException("A canonical run ID is required.", nameof(runId));
            if (request == null) throw new ArgumentNullException(nameof(request));
            if (String.IsNullOrWhiteSpace(request.RequestId) || request.RequestId.Length > _MaximumRequestIdLength)
                throw new ArgumentException("A request ID of at most 128 characters is required.", nameof(request));

            FleetActionRun? source = await _Database.FleetActionRuns.ReadAsync(actor.TenantId!, actor.UserId!, runId, token).ConfigureAwait(false);
            if (source == null) throw new KeyNotFoundException("Fleet action run was not found.");
            if (!source.Snapshot.ReportOnly) throw new InvalidOperationException("A follow-up run needs a report-only run.");
            if (source.State.Status is FleetActionRunStatusEnum.Pending or FleetActionRunStatusEnum.Running)
                throw new InvalidOperationException("The report-only run has not ended.");

            Dictionary<string, string> reports = new Dictionary<string, string>(StringComparer.Ordinal);
            List<string> vesselIds = new List<string>();
            foreach (FleetActionRunTarget target in source.Snapshot.Targets)
            {
                FleetActionRunTargetState? state = source.State.TargetStates.FirstOrDefault(item => item.TargetId == target.TargetId);
                if (state == null
                    || !(state.Status is FleetActionTargetStatusEnum.Completed or FleetActionTargetStatusEnum.WorkProduced or FleetActionTargetStatusEnum.Delivered)
                    || state.HasFindings != true
                    || reports.ContainsKey(target.VesselId))
                    continue;
                vesselIds.Add(target.VesselId);
                reports[target.VesselId] = state.Report ?? String.Empty;
            }
            if (vesselIds.Count == 0) throw new InvalidOperationException("No target of the report-only run reported findings.");

            string actionId = Normalize(request.ActionId) ?? source.ActionId;
            if (actionId.Length > 128) throw new ArgumentException("A canonical action ID is required.", nameof(request));
            string fingerprint = FleetActionSnapshotBuilder.Fingerprint(actionId, vesselIds, request.ReportOnly, source.Id);
            FleetActionRun? replay = await _Database.FleetActionRuns.ReadByRequestIdAsync(
                actor.TenantId!, actor.UserId!, request.RequestId, token).ConfigureAwait(false);
            if (replay != null) return RequireMatchingReplay(replay, fingerprint);

            FleetAction? action = await _Database.FleetActions.ReadAsync(actor.TenantId!, actor.UserId!, actionId, token).ConfigureAwait(false);
            if (action == null) throw new KeyNotFoundException("Fleet action was not found.");
            if (!action.Active) throw new InvalidOperationException("The fleet action is inactive.");
            FleetActionRun run = await FleetActionSnapshotBuilder.BuildAsync(
                _Database, _Admiral, actor, action, request.RequestId, vesselIds, fingerprint, token).ConfigureAwait(false);
            bool reportOnly = request.ReportOnly ?? FleetActionBuiltInCatalog.IsReportOnlyTemplate(action.PromptTemplate);
            FleetActionSnapshotBuilder.ApplyReportMode(run, reportOnly, source.Id, reports);
            FleetActionRun saved = await _Database.FleetActionRuns.CreateOrReadAsync(run, token).ConfigureAwait(false);
            return RequireMatchingReplay(saved, fingerprint);
        }
    }
}
