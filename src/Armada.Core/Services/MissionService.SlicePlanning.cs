namespace Armada.Core.Services
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Linq;
    using System.Text.Json;
    using System.Threading;
    using System.Threading.Tasks;
    using Armada.Core.Enums;
    using Armada.Core.Models;

    /// <summary>
    /// Plan sizing and disjoint parallel slices. An Architect plan is checked against the slice cap its brief was
    /// sized with: the first plan over the cap is sent back once for a smaller plan, and a second one is accepted and
    /// recorded. A contract-version-4 slice starts only when the slice ownership gate admits it against every running
    /// slice of its voyage and the pipeline's parallel slice limit has room.
    /// </summary>
    public partial class MissionService
    {
        #region Public-Members

        /// <summary>Event recorded when an Architect plan over its slice cap is sent back for a smaller plan.</summary>
        public const string ArchitectSliceCorrectionEventType = "mission.architect_slice_correction";

        /// <summary>Event recorded when a second Architect plan over its slice cap is accepted.</summary>
        public const string PlanOverCapEventType = "voyage.plan_over_cap";

        /// <summary>Heading the slice cap correction appends to the Architect brief; it records that the one correction was used.</summary>
        public const string ArchitectSliceCapCorrectionHeading = "## Architect Slice Cap Correction";

        /// <summary>How long a slice admitted by the gate counts as running while its assignment completes.</summary>
        public static readonly TimeSpan SliceReservationLifetime = TimeSpan.FromMinutes(2);

        #endregion

        #region Private-Members

        private readonly object _SliceGateLock = new object();
        private readonly ConcurrentDictionary<string, DateTime> _SliceReservations = new ConcurrentDictionary<string, DateTime>(StringComparer.Ordinal);

        #endregion

        #region Private-Methods

        private async Task<Pipeline?> ReadVoyagePipelineAsync(string? voyageId, CancellationToken token)
        {
            if (String.IsNullOrWhiteSpace(voyageId)) return null;
            Pipeline? recorded = await VoyagePipelineRecord.ReadAsync(_Database, voyageId, _Logging, token).ConfigureAwait(false);
            if (recorded == null || String.IsNullOrWhiteSpace(recorded.Id)) return null;
            return await _Database.Pipelines.ReadAsync(recorded.Id, token).ConfigureAwait(false);
        }

        // The cap the brief was sized with; with no sizing record the pipeline cap or the server's Medium cap applies.
        private async Task<ArchitectSliceCapDecision?> TryReadRecordedArchitectSizingAsync(string missionId, CancellationToken token)
        {
            List<ArmadaEvent> events = await _Database.Events.EnumerateByMissionAsync(missionId, 200, token).ConfigureAwait(false);
            ArmadaEvent? sized = events
                .Where(item => String.Equals(item.EventType, ArchitectSizedEventType, StringComparison.Ordinal))
                .OrderByDescending(item => item.CreatedUtc)
                .FirstOrDefault();
            if (sized != null && !String.IsNullOrWhiteSpace(sized.Payload))
            {
                try
                {
                    ArchitectSliceCapDecision? recorded = JsonSerializer.Deserialize<ArchitectSliceCapDecision>(sized.Payload);
                    if (recorded != null) return recorded;
                }
                catch (JsonException ex)
                {
                    _Logging.Warn(_Header + "unreadable " + ArchitectSizedEventType + " event " + sized.Id + ": " + ex.Message);
                }
            }

            return null;
        }

        private async Task<ArchitectSliceCapDecision> ResolveArchitectSliceCapAsync(Mission architect, CancellationToken token)
        {
            ArchitectSliceCapDecision? recorded = await TryReadRecordedArchitectSizingAsync(architect.Id, token).ConfigureAwait(false);
            if (recorded != null) return recorded;

            Pipeline? pipeline = await ReadVoyagePipelineAsync(architect.VoyageId, token).ConfigureAwait(false);
            int cap = ArchitectSizeProbe.ResolveSliceCap(_Settings, pipeline, ArchitectPlanSizeEnum.Medium, out string source);
            return new ArchitectSliceCapDecision { Size = ArchitectPlanSizeEnum.Medium, Cap = cap, Source = source };
        }

        /// <summary>
        /// Act on a plan over its slice cap. The first time, the cap and the slice count are appended to the Architect
        /// brief under the correction heading and the Architect runs again in place without using the recovery budget;
        /// returns true. When the brief already carries the heading the plan is accepted, a
        /// <c>voyage.plan_over_cap</c> event is recorded, and false is returned so the fan-out continues.
        /// </summary>
        private async Task<bool> HandleArchitectSliceOverCapAsync(Mission architect, int sliceCount, int maxSlices, CancellationToken token)
        {
            string description = architect.Description ?? String.Empty;
            if (!description.Contains(ArchitectSliceCapCorrectionHeading, StringComparison.Ordinal))
            {
                architect.Description = description.TrimEnd() + "\n\n" + ArchitectSliceCapCorrectionHeading + "\n\n"
                    + "Your plan has " + sliceCount + " slice(s); the cap is " + maxSlices + ". Write the plan again with at most "
                    + maxSlices + " slice(s), not counting the final integration mission. Merge related changes into one slice. "
                    + "This is the only correction: a second plan over the cap is accepted as written.\n";
                await AppendMissionActivityAsync(architect.Id, "Architect plan has " + sliceCount + " slices over the cap of "
                    + maxSlices + "; one smaller plan requested", token).ConfigureAwait(false);
                await ResetMissionForReRunAsync(architect, "architect_slice_cap", token, countRecoveryBudget: false).ConfigureAwait(false);
                await RecordSlicePlanEventAsync(architect, ArchitectSliceCorrectionEventType,
                    "Architect mission " + architect.Id + " planned " + sliceCount + " slices over the cap of " + maxSlices + "; one smaller plan requested",
                    sliceCount, maxSlices, token).ConfigureAwait(false);
                _Logging.Info(_Header + "architect " + architect.Id + " plan over slice cap (" + sliceCount + " > " + maxSlices + "); correction re-run requested");
                return true;
            }

            await RecordSlicePlanEventAsync(architect, PlanOverCapEventType,
                "Architect mission " + architect.Id + " planned " + sliceCount + " slices over the cap of " + maxSlices
                + " after its one correction; the plan is accepted",
                sliceCount, maxSlices, token).ConfigureAwait(false);
            _Logging.Warn(_Header + "architect " + architect.Id + " plan still over slice cap after correction (" + sliceCount + " > " + maxSlices + "); accepted");
            return false;
        }

        private async Task RecordSlicePlanEventAsync(Mission architect, string eventType, string message, int sliceCount, int maxSlices, CancellationToken token)
        {
            try
            {
                ArmadaEvent evt = new ArmadaEvent(eventType, message);
                EventOwnerScope.ApplyFromMission(evt, architect);
                evt.EntityType = eventType.StartsWith("voyage.", StringComparison.Ordinal) && !String.IsNullOrWhiteSpace(architect.VoyageId) ? "voyage" : "mission";
                evt.EntityId = evt.EntityType == "voyage" ? architect.VoyageId : architect.Id;
                evt.MissionId = architect.Id;
                evt.VesselId = architect.VesselId;
                evt.VoyageId = architect.VoyageId;
                evt.Payload = JsonSerializer.Serialize(new { MissionId = architect.Id, SliceCount = sliceCount, MaxSlices = maxSlices });
                await _Database.Events.CreateAsync(evt, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _Logging.Warn(_Header + "could not record " + eventType + " for mission " + architect.Id + ": " + ex.Message);
            }
        }

        /// <summary>
        /// Evaluate whether a contract-version-4 slice may start now or must be held by the slice ownership gate. A
        /// slice that is not such a slice, or a final integration slice, returns <see cref="SliceGateOutcome.NotApplicable"/>.
        /// An admitted slice holds an in-memory reservation that the caller must release if downstream assignment fails.
        /// </summary>
        private async Task<SliceGateOutcome> EvaluateSliceGateAsync(Mission mission, CancellationToken token)
        {
            if (mission.OwnedPaths == null || String.IsNullOrWhiteSpace(mission.VoyageId) || HasIntegrationBarrierRecord(mission))
                return SliceGateOutcome.NotApplicable;
            List<Mission> voyageMissions = await _Database.Missions.EnumerateByVoyageAsync(mission.VoyageId!, token).ConfigureAwait(false);
            Pipeline? pipeline = await ReadVoyagePipelineAsync(mission.VoyageId, token).ConfigureAwait(false);
            int parallelLimit = pipeline?.MaxParallelSlices ?? 0;

            SliceGateDecision decision = DecideSliceGate(mission, voyageMissions, parallelLimit, DateTime.UtcNow);
            if (decision.Admitted) return SliceGateOutcome.Reserved;
            await HoldForAssignmentAsync(mission, decision.HoldReason!, decision.EntityId, decision.Detail, token).ConfigureAwait(false);
            return SliceGateOutcome.Held;
        }

        /// <summary>
        /// Release an in-process slice reservation once assignment fails or the mission finishes, so sibling slices
        /// do not wait for the reservation lifetime to expire.
        /// </summary>
        internal void ReleaseSliceReservation(string missionId)
        {
            if (String.IsNullOrEmpty(missionId)) return;
            lock (_SliceGateLock)
            {
                _SliceReservations.TryRemove(missionId, out _);
            }
        }

        /// <summary>
        /// The gate decision for one slice against the running slices of its voyage. A slice the gate admits is
        /// reserved for <see cref="SliceReservationLifetime"/>, so a second slice checked during the same assignment
        /// pass sees it as running.
        /// </summary>
        internal SliceGateDecision DecideSliceGate(Mission mission, List<Mission> voyageMissions, int parallelLimit, DateTime nowUtc)
        {
            lock (_SliceGateLock)
            {
                List<Mission> running = new List<Mission>();
                foreach (Mission other in voyageMissions)
                {
                    if (other == null || other.Id == mission.Id || other.OwnedPaths == null || HasIntegrationBarrierRecord(other)) continue;
                    bool active = other.Status == MissionStatusEnum.Assigned || other.Status == MissionStatusEnum.InProgress;
                    if (!active && other.Status == MissionStatusEnum.Pending
                        && _SliceReservations.TryGetValue(other.Id, out DateTime reservedUtc)
                        && nowUtc - reservedUtc < SliceReservationLifetime)
                        active = true;
                    if (active) running.Add(other);
                }

                if (parallelLimit > 0 && running.Count >= parallelLimit)
                {
                    return SliceGateDecision.Hold(MissionAssignmentHold.SliceParallelLimit, null,
                        running.Count + " slice(s) are running and the pipeline allows " + parallelLimit + " at a time.");
                }

                foreach (Mission other in running)
                {
                    if (!SliceOwnershipGate.CanRunTogether(mission, other, out string? reason))
                        return SliceGateDecision.Hold(MissionAssignmentHold.SliceOverlap, other.Id,
                            "The slice may not run beside slice " + other.Id + ": " + reason + ".");
                }

                _SliceReservations[mission.Id] = nowUtc;
                foreach (string reservedId in _SliceReservations.Keys.ToList())
                {
                    if (_SliceReservations.TryGetValue(reservedId, out DateTime reservedUtc) && nowUtc - reservedUtc >= SliceReservationLifetime)
                        _SliceReservations.TryRemove(reservedId, out _);
                }

                return SliceGateDecision.Admit();
            }
        }

        #endregion

        #region Internal-Classes

        /// <summary>
        /// Result of evaluating the slice ownership gate for one assignment pass.
        /// </summary>
        internal enum SliceGateOutcome
        {
            /// <summary>The mission is not a contract-version-4 parallel slice.</summary>
            NotApplicable,

            /// <summary>The slice was admitted and holds an active reservation that must be released if assignment fails.</summary>
            Reserved,

            /// <summary>The slice could not run beside active slices and was held.</summary>
            Held
        }

        /// <summary>
        /// Outcome of the slice ownership gate for one slice.
        /// </summary>
        internal sealed class SliceGateDecision
        {
            /// <summary>Whether the slice may start.</summary>
            public bool Admitted { get; private set; }

            /// <summary>Hold reason when the slice waits.</summary>
            public string? HoldReason { get; private set; }

            /// <summary>The running slice the hold names, or null.</summary>
            public string? EntityId { get; private set; }

            /// <summary>Plain description of the hold.</summary>
            public string Detail { get; private set; } = String.Empty;

            /// <summary>An admitted slice.</summary>
            /// <returns>The decision.</returns>
            public static SliceGateDecision Admit() => new SliceGateDecision { Admitted = true };

            /// <summary>A held slice.</summary>
            /// <param name="reason">Hold reason.</param>
            /// <param name="entityId">Running slice the hold names, or null.</param>
            /// <param name="detail">Plain description.</param>
            /// <returns>The decision.</returns>
            public static SliceGateDecision Hold(string reason, string? entityId, string detail)
                => new SliceGateDecision { Admitted = false, HoldReason = reason, EntityId = entityId, Detail = detail };
        }

        #endregion
    }
}
