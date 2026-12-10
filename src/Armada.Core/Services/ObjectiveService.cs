namespace Armada.Core.Services
{
    using System;
    using System.Collections.Concurrent;
    using System.Runtime.CompilerServices;
    using System.Security.Cryptography;
    using System.Text;
    using System.Collections.Generic;
    using System.Linq;
    using System.Threading;
    using System.Text.Json;
    using System.Text.Json.Serialization;
    using Armada.Core.Authorization;
    using Armada.Core.Database;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using SyslogLogging;

    /// <summary>
    /// Event-backed objective records that capture scoped work before and alongside execution.
    /// </summary>
    public partial class ObjectiveService
    {
        /// <summary>
        /// Event type of an objective deletion tombstone. The tombstone stops snapshot backfill from
        /// resurrecting a deleted objective, so it is kept whatever its age.
        /// </summary>
        public const string DeletedEventType = "objective.deleted";

        private const int _MaxPreparationClaims = 50;
        private const int _MaxPreparationIdChars = 255;
        private const int _MaxPreparationClaimTextChars = 2000;
        private const int _MaxPreparationEvidenceLinks = 20;
        private const int _MaxPreparationValueChars = 2048;
        private const int _MaxPreparationAnchorChars = 512;
        private const int _MaxPreparationReasonChars = 1000;
        private const int _MaxPreparationSiblingInputs = 20;
        /// <summary>
        /// Optional callback invoked whenever an objective changes.
        /// </summary>
        public Action<Objective>? OnObjectiveChanged { get; set; }

        /// <summary>
        /// Optional callback invoked after an objective is deleted. The argument is the deleted record, or,
        /// when only orphan snapshots remained, a record carrying the id and the snapshot owner.
        /// </summary>
        public Action<Objective>? OnObjectiveDeleted { get; set; }

        /// <summary>Event recorded when the snapshot backfill drops a suggested pipeline that no longer exists.</summary>
        public const string SnapshotPipelineDroppedEventType = "objective.snapshot_pipeline_dropped";

        /// <summary>Event recorded when the snapshot backfill cannot restore one objective and skips it.</summary>
        public const string SnapshotRestoreSkippedEventType = "objective.snapshot_restore_skipped";

        private readonly DatabaseDriver _Database;
        private readonly LoggingModule? _Logging;
        private const string _Header = "[ObjectiveService] ";
        // The snapshot backfill runs once per database, shared by every ObjectiveService over it. Many callers
        // build a short-lived service per request, and a per-instance flag replayed every snapshot on each one.
        private static readonly ConditionalWeakTable<DatabaseDriver, SnapshotBackfillState> _BackfillStates =
            new ConditionalWeakTable<DatabaseDriver, SnapshotBackfillState>();
        private static readonly SemaphoreSlim _DependencyWriteLock = new SemaphoreSlim(1, 1);
        // Serializes voyage linking per objective inside this process. Static so every
        // ObjectiveService instance in the process shares it. This is local defense-in-depth only:
        // the durable dispatch admission lease is the cross-instance guarantee. Entries exist only
        // while a caller holds or awaits an objective, so the lock set stays bounded.
        private static readonly KeyedAsyncLock _VoyageLinkLocks = new KeyedAsyncLock(StringComparer.OrdinalIgnoreCase);
        private readonly TimeSpan _DispatchAdmissionTtl;
        private static readonly JsonSerializerOptions _JsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            Converters = { new JsonStringEnumConverter() }
        };

        /// <summary>
        /// Reads the paths a preparation anchor's branch move changed, so a re-pinned anchor invalidates only
        /// the claims that cite a changed path. Null leaves every claim that depends on a changed anchor
        /// needing a recheck; the admiral sets it at startup.
        /// </summary>
        public PreparationAnchorChangeReader? AnchorChanges { get; set; }

        /// <summary>
        /// Instantiate.
        /// </summary>
        /// <param name="database">Database driver.</param>
        /// <param name="logging">Optional logging module used to warn about tolerated dangling links.</param>
        /// <param name="dispatchAdmissionTtl">Optional lease duration override for deterministic tests.</param>
        /// <param name="dispatchAdmissionWait">Optional bound on how long a busy admission is awaited before a retryable busy result.</param>
        public ObjectiveService(
            DatabaseDriver database,
            LoggingModule? logging = null,
            TimeSpan? dispatchAdmissionTtl = null,
            TimeSpan? dispatchAdmissionWait = null)
        {
            _Database = database ?? throw new ArgumentNullException(nameof(database));
            _Logging = logging;
            _DispatchAdmissionTtl = dispatchAdmissionTtl ?? TimeSpan.FromMinutes(2);
            if (_DispatchAdmissionTtl <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(dispatchAdmissionTtl));
            _DispatchAdmissionWait = dispatchAdmissionWait ?? DefaultDispatchAdmissionWait;
            if (_DispatchAdmissionWait < TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(dispatchAdmissionWait));
        }

        /// <summary>
        /// Default bound on waiting for a busy objective admission.
        /// </summary>
        public static readonly TimeSpan DefaultDispatchAdmissionWait = TimeSpan.FromSeconds(5);

        private readonly TimeSpan _DispatchAdmissionWait;

        /// <summary>
        /// Acquire admission for every objective one dispatch will link. Leases are acquired in stable
        /// lease-name order, so two dispatches over overlapping objective sets never wait on each other
        /// in opposite orders, and each busy lease is awaited only within the bounded admission wait.
        /// A busy lease raises <see cref="ObjectiveDispatchBusyException"/>; an objective with a
        /// nonterminal voyage raises <see cref="ObjectiveAlreadyDispatchedException"/>. Either way every
        /// lease already acquired is released and nothing is created. On success a durable attempt
        /// record is written before the admission is returned.
        /// </summary>
        public async Task<ObjectiveDispatchAdmission> AcquireDispatchAdmissionAsync(
            AuthContext auth,
            IEnumerable<string> objectiveIds,
            ObjectiveDispatchAttemptDescriptor? descriptor,
            CancellationToken token = default)
        {
            if (auth == null) throw new ArgumentNullException(nameof(auth));
            if (objectiveIds == null) throw new ArgumentNullException(nameof(objectiveIds));

            List<AdmissionKey> keys = objectiveIds
                .Where(id => !String.IsNullOrWhiteSpace(id))
                .Select(id => id.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(id => new AdmissionKey(id, BuildDispatchAdmissionLeaseName(auth.TenantId, id)))
                .OrderBy(key => key.LeaseName, StringComparer.Ordinal)
                .ToList();
            if (keys.Count == 0) throw new ArgumentException("At least one objective id is required.", nameof(objectiveIds));

            string holder = "dispatch-" + Guid.NewGuid().ToString("N");
            List<string> acquired = new List<string>();
            DateTime deadline = DateTime.UtcNow + _DispatchAdmissionWait;
            try
            {
                foreach (AdmissionKey key in keys)
                {
                    while (true)
                    {
                        token.ThrowIfCancellationRequested();
                        bool won = await _Database.CoordinationLeases.TryAcquireAsync(
                            key.LeaseName,
                            holder,
                            _DispatchAdmissionTtl,
                            auth.TenantId,
                            token).ConfigureAwait(false);
                        if (won)
                        {
                            acquired.Add(key.LeaseName);
                            break;
                        }

                        TimeSpan remaining = deadline - DateTime.UtcNow;
                        if (remaining <= TimeSpan.Zero)
                            throw new ObjectiveDispatchBusyException(key.ObjectiveId, await ReadRetryAfterAsync(key.LeaseName, token).ConfigureAwait(false));
                        await Task.Delay(remaining < TimeSpan.FromMilliseconds(25) ? remaining : TimeSpan.FromMilliseconds(25), token).ConfigureAwait(false);
                    }
                }

                List<Objective> objectives = new List<Objective>();
                foreach (AdmissionKey key in keys)
                {
                    Objective objective = await ReadAsync(auth, key.ObjectiveId, token).ConfigureAwait(false)
                        ?? throw new InvalidOperationException("Objective not found: " + key.ObjectiveId);
                    string? activeVoyageId = await FindActiveLinkedVoyageIdAsync(objective, token).ConfigureAwait(false);
                    if (activeVoyageId != null)
                        throw new ObjectiveAlreadyDispatchedException(key.ObjectiveId, activeVoyageId);
                    objectives.Add(objective);
                }

                ObjectiveDispatchAttemptRecord record = new ObjectiveDispatchAttemptRecord
                {
                    AttemptId = holder,
                    TenantId = auth.TenantId,
                    ObjectiveIds = keys.Select(key => key.ObjectiveId).ToList(),
                    LeaseNames = keys.Select(key => key.LeaseName).ToList(),
                    Title = descriptor?.Title,
                    VesselId = descriptor?.VesselId,
                    StartedUtc = DateTime.UtcNow
                };
                await ObjectiveDispatchAdmission.WriteAttemptEventAsync(
                    _Database.Events,
                    ObjectiveDispatchAdmission.StartedEventType,
                    record,
                    "Objective dispatch attempt " + holder + " admitted " + String.Join(", ", record.ObjectiveIds) + ".",
                    token).ConfigureAwait(false);

                return new ObjectiveDispatchAdmission(
                    _Database.CoordinationLeases,
                    _Database.Events,
                    record,
                    _DispatchAdmissionTtl,
                    objectives,
                    _Logging);
            }
            catch
            {
                await ReleaseLeasesAsync(acquired, holder).ConfigureAwait(false);
                throw;
            }
        }

        /// <summary>
        /// Undo a voyage link made by an admitted dispatch that then failed, restoring the objective's
        /// lineage and lifecycle fields from the state read under admission. A row that no longer
        /// carries the voyage is left unchanged.
        /// </summary>
        public async Task<Objective?> RevertVoyageLinkAsync(
            AuthContext auth,
            Objective admitted,
            string voyageId,
            CancellationToken token = default)
        {
            if (auth == null) throw new ArgumentNullException(nameof(auth));
            if (admitted == null) throw new ArgumentNullException(nameof(admitted));
            if (String.IsNullOrWhiteSpace(voyageId)) throw new ArgumentNullException(nameof(voyageId));

            using (await _VoyageLinkLocks.AcquireAsync(admitted.Id, token).ConfigureAwait(false))
            {
                Objective? current = await ReadAsync(auth, admitted.Id, token).ConfigureAwait(false);
                if (current == null || !current.VoyageIds.Contains(voyageId, StringComparer.OrdinalIgnoreCase))
                    return current;

                current.VoyageIds = admitted.VoyageIds.ToList();
                current.MissionIds = admitted.MissionIds.ToList();
                current.VesselIds = admitted.VesselIds.ToList();
                current.FleetIds = admitted.FleetIds.ToList();
                current.Status = admitted.Status;
                current.BacklogState = admitted.BacklogState;
                return await PersistLinkedObjectiveAsync(auth, current, token).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Reconcile dispatch attempts that were never closed and whose owner no longer holds a live
        /// admission lease. Reconciliation takes the attempt's admission itself before acting, keeps a
        /// voyage already linked to any admitted objective (and links it to the remaining admitted
        /// objectives that have no other active voyage), cancels an active voyage no objective links,
        /// and closes the attempt. A voyage never recorded by the attempt is matched by the recorded
        /// title, vessel and start time; an ambiguous match cancels nothing and is reported.
        /// </summary>
        /// <param name="recallCaptain">Optional captain recall used when cancelling an orphan voyage.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>Counts for this pass.</returns>
        public async Task<ObjectiveDispatchAttemptReconciliationResult> ReconcileDispatchAttemptsAsync(
            Func<string, CancellationToken, Task>? recallCaptain = null,
            CancellationToken token = default)
        {
            ObjectiveDispatchAttemptReconciliationResult result = new ObjectiveDispatchAttemptReconciliationResult();
            List<ArmadaEvent> started = await _Database.Events
                .EnumerateByTypeAsync(ObjectiveDispatchAdmission.StartedEventType, 500, token).ConfigureAwait(false);
            if (started.Count == 0) return result;

            HashSet<string> closed = (await _Database.Events
                    .EnumerateByTypeAsync(ObjectiveDispatchAdmission.ClosedEventType, 5000, token).ConfigureAwait(false))
                .Where(evt => !String.IsNullOrWhiteSpace(evt.EntityId))
                .Select(evt => evt.EntityId!)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, string> voyageByAttempt = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (ArmadaEvent evt in await _Database.Events
                .EnumerateByTypeAsync(ObjectiveDispatchAdmission.VoyageCreatedEventType, 5000, token).ConfigureAwait(false))
            {
                ObjectiveDispatchAttemptRecord? voyageRecord = DeserializeAttempt(evt.Payload);
                if (voyageRecord != null && !String.IsNullOrWhiteSpace(voyageRecord.VoyageId))
                    voyageByAttempt[voyageRecord.AttemptId] = voyageRecord.VoyageId;
            }

            DateTime cutoff = DateTime.UtcNow - ObjectiveDispatchAdmission.ReconciliationLookBack;
            foreach (ArmadaEvent evt in started.OrderBy(item => item.CreatedUtc))
            {
                if (String.IsNullOrWhiteSpace(evt.EntityId) || closed.Contains(evt.EntityId)) continue;
                if (evt.CreatedUtc < cutoff) continue;

                result.Examined++;
                ObjectiveDispatchAttemptRecord? record = DeserializeAttempt(evt.Payload);
                if (record == null || String.IsNullOrWhiteSpace(record.AttemptId))
                {
                    string unreadable = evt.EntityId + ": attempt record is unreadable";
                    result.Unresolved.Add(unreadable);
                    _Logging?.Warn(_Header + "dispatch attempt " + unreadable + "; closing it without action.");
                    await ObjectiveDispatchAdmission.WriteAttemptEventAsync(
                        _Database.Events,
                        ObjectiveDispatchAdmission.ClosedEventType,
                        new ObjectiveDispatchAttemptRecord { AttemptId = evt.EntityId, TenantId = evt.TenantId, Outcome = "unreadable_record" },
                        "Objective dispatch attempt " + evt.EntityId + " closed: unreadable record.",
                        token).ConfigureAwait(false);
                    continue;
                }

                if (await IsAttemptOwnerLiveAsync(record, token).ConfigureAwait(false))
                {
                    result.LiveOwners++;
                    continue;
                }

                string reconcileHolder = "reconcile-" + Guid.NewGuid().ToString("N");
                List<string> held = new List<string>();
                try
                {
                    bool allHeld = true;
                    foreach (string leaseName in record.LeaseNames.OrderBy(name => name, StringComparer.Ordinal))
                    {
                        if (!await _Database.CoordinationLeases.TryAcquireAsync(
                            leaseName, reconcileHolder, _DispatchAdmissionTtl, record.TenantId, token).ConfigureAwait(false))
                        {
                            allHeld = false;
                            break;
                        }
                        held.Add(leaseName);
                    }

                    if (!allHeld)
                    {
                        result.Busy++;
                        continue;
                    }

                    string? recordedVoyageId;
                    voyageByAttempt.TryGetValue(record.AttemptId, out recordedVoyageId);
                    record.VoyageId = recordedVoyageId;
                    record.Outcome = await ReconcileAttemptAsync(
                        record,
                        new HashSet<string>(voyageByAttempt.Values, StringComparer.OrdinalIgnoreCase),
                        recallCaptain,
                        result,
                        token).ConfigureAwait(false);
                    await ObjectiveDispatchAdmission.WriteAttemptEventAsync(
                        _Database.Events,
                        ObjectiveDispatchAdmission.ClosedEventType,
                        record,
                        "Objective dispatch attempt " + record.AttemptId + " reconciled: " + record.Outcome + ".",
                        token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    result.Unresolved.Add(record.AttemptId + ": " + ex.Message);
                    _Logging?.Warn(_Header + "could not reconcile dispatch attempt " + record.AttemptId
                        + "; it stays open for the next pass: " + ex.Message);
                }
                finally
                {
                    await ReleaseLeasesAsync(held, reconcileHolder).ConfigureAwait(false);
                }
            }

            return result;
        }

        private sealed class AdmissionKey
        {
            public AdmissionKey(string objectiveId, string leaseName)
            {
                ObjectiveId = objectiveId;
                LeaseName = leaseName;
            }

            public string ObjectiveId { get; }

            public string LeaseName { get; }
        }

        private async Task<string> ReconcileAttemptAsync(
            ObjectiveDispatchAttemptRecord record,
            HashSet<string> recordedVoyageIds,
            Func<string, CancellationToken, Task>? recallCaptain,
            ObjectiveDispatchAttemptReconciliationResult result,
            CancellationToken token)
        {
            Voyage? voyage;
            if (!String.IsNullOrWhiteSpace(record.VoyageId))
            {
                voyage = await _Database.Voyages.ReadAsync(record.VoyageId, token).ConfigureAwait(false);
                if (voyage == null)
                {
                    result.ClosedWithoutVoyage++;
                    return "voyage_missing";
                }
            }
            else
            {
                List<Voyage> candidates = await FindUnrecordedAttemptVoyagesAsync(record, recordedVoyageIds, token).ConfigureAwait(false);
                if (candidates.Count == 0)
                {
                    result.ClosedWithoutVoyage++;
                    return "no_voyage";
                }
                if (candidates.Count > 1)
                {
                    string ambiguous = record.AttemptId + ": " + candidates.Count + " unlinked voyages match the attempt ("
                        + String.Join(", ", candidates.Select(item => item.Id)) + "); none was cancelled";
                    result.Unresolved.Add(ambiguous);
                    _Logging?.Warn(_Header + "dispatch attempt " + ambiguous + ".");
                    return "ambiguous_voyage";
                }
                voyage = candidates[0];
                record.VoyageId = voyage.Id;
            }

            List<Objective> objectives = new List<Objective>();
            foreach (string objectiveId in record.ObjectiveIds)
            {
                Objective? objective = await _Database.Objectives.ReadAsync(objectiveId, token).ConfigureAwait(false);
                if (objective != null) objectives.Add(objective);
            }

            bool linkedAnywhere = objectives.Any(item => item.VoyageIds.Contains(voyage.Id, StringComparer.OrdinalIgnoreCase));
            if (linkedAnywhere)
            {
                result.Kept++;
                if (IsActiveVoyageStatus(voyage.Status))
                {
                    AuthContext systemAuth = AuthContext.Authenticated(
                        record.TenantId ?? Armada.Core.Constants.DefaultTenantId,
                        Armada.Core.Constants.DefaultUserId,
                        true,
                        true,
                        "DispatchAttemptReconciliation");
                    foreach (Objective objective in objectives.Where(item =>
                        !item.VoyageIds.Contains(voyage.Id, StringComparer.OrdinalIgnoreCase)
                        && !ObjectiveLifecycleRules.IsTerminalStatus(item.Status)))
                    {
                        try
                        {
                            await LinkVoyageAsync(systemAuth, objective.Id, voyage.Id, token).ConfigureAwait(false);
                        }
                        catch (ObjectiveAlreadyDispatchedException ex)
                        {
                            _Logging?.Warn(_Header + "dispatch attempt " + record.AttemptId + " kept voyage " + voyage.Id
                                + " but objective " + objective.Id + " already runs voyage " + ex.WinningVoyageId + "; left unlinked.");
                        }
                    }
                }
                return "kept_linked_voyage";
            }

            if (!IsActiveVoyageStatus(voyage.Status))
            {
                result.ClosedWithoutVoyage++;
                return "voyage_already_terminal";
            }

            await VoyageCancellation.CancelVoyageAsync(
                _Database,
                voyage,
                "Voyage cancelled: its objective dispatch attempt stopped before linking.",
                token,
                recallCaptain).ConfigureAwait(false);
            result.CancelledOrphans++;
            _Logging?.Warn(_Header + "dispatch attempt " + record.AttemptId + " stopped before linking; cancelled orphan voyage " + voyage.Id + ".");
            return "cancelled_orphan";
        }

        private async Task<List<Voyage>> FindUnrecordedAttemptVoyagesAsync(
            ObjectiveDispatchAttemptRecord record,
            HashSet<string> recordedVoyageIds,
            CancellationToken token)
        {
            List<Voyage> matches = new List<Voyage>();
            if (String.IsNullOrWhiteSpace(record.Title)) return matches;

            List<Voyage> active = new List<Voyage>();
            active.AddRange(await _Database.Voyages.EnumerateByStatusAsync(VoyageStatusEnum.Building, token).ConfigureAwait(false));
            active.AddRange(await _Database.Voyages.EnumerateByStatusAsync(VoyageStatusEnum.Open, token).ConfigureAwait(false));
            active.AddRange(await _Database.Voyages.EnumerateByStatusAsync(VoyageStatusEnum.InProgress, token).ConfigureAwait(false));
            if (active.Count == 0) return matches;

            HashSet<string> linkedVoyageIds = (await _Database.Objectives.EnumerateAsync(token).ConfigureAwait(false))
                .SelectMany(item => item.VoyageIds)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            DateTime earliest = record.StartedUtc - TimeSpan.FromSeconds(5);
            foreach (Voyage voyage in active)
            {
                if (!String.Equals(voyage.Title, record.Title, StringComparison.Ordinal)) continue;
                if (voyage.CreatedUtc < earliest) continue;
                if (recordedVoyageIds.Contains(voyage.Id) || linkedVoyageIds.Contains(voyage.Id)) continue;
                if (!String.IsNullOrWhiteSpace(record.VesselId))
                {
                    List<Mission> missions = await _Database.Missions.EnumerateByVoyageAsync(voyage.Id, token).ConfigureAwait(false);
                    if (missions.Any(mission => !String.Equals(mission.VesselId, record.VesselId, StringComparison.OrdinalIgnoreCase)))
                        continue;
                }
                matches.Add(voyage);
            }

            return matches;
        }

        private async Task<bool> IsAttemptOwnerLiveAsync(ObjectiveDispatchAttemptRecord record, CancellationToken token)
        {
            foreach (string leaseName in record.LeaseNames)
            {
                CoordinationLease? lease = await _Database.CoordinationLeases.ReadAsync(leaseName, token).ConfigureAwait(false);
                if (lease != null
                    && String.Equals(lease.Holder, record.AttemptId, StringComparison.Ordinal)
                    && lease.ExpiresUtc > DateTime.UtcNow)
                    return true;
            }
            return false;
        }

        private async Task<TimeSpan> ReadRetryAfterAsync(string leaseName, CancellationToken token)
        {
            CoordinationLease? lease = await _Database.CoordinationLeases.ReadAsync(leaseName, token).ConfigureAwait(false);
            TimeSpan remaining = lease == null ? TimeSpan.Zero : lease.ExpiresUtc - DateTime.UtcNow;
            if (remaining < TimeSpan.FromSeconds(1)) return TimeSpan.FromSeconds(1);
            return remaining > _DispatchAdmissionTtl ? _DispatchAdmissionTtl : remaining;
        }

        private async Task ReleaseLeasesAsync(List<string> leaseNames, string holder)
        {
            foreach (string leaseName in leaseNames)
            {
                try
                {
                    await _Database.CoordinationLeases.ReleaseAsync(leaseName, holder, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception releaseEx)
                {
                    _Logging?.Warn(_Header + "could not release dispatch admission " + leaseName + ": " + releaseEx.Message);
                }
            }
        }

        private static ObjectiveDispatchAttemptRecord? DeserializeAttempt(string? payload)
        {
            if (String.IsNullOrWhiteSpace(payload)) return null;
            try
            {
                return JsonSerializer.Deserialize<ObjectiveDispatchAttemptRecord>(payload, _JsonOptions);
            }
            catch (JsonException)
            {
                // The caller reports an unreadable record by attempt id.
                return null;
            }
        }

        /// <summary>
        /// Number of per-objective link locks currently held or awaited in this process.
        /// </summary>
        public static int ActiveVoyageLinkLockCount => _VoyageLinkLocks.Count;

        /// <summary>
        /// Acquire the durable reservation shared by scheduler and operator dispatch for one objective.
        /// The caller must hold the returned admission from before voyage creation until after
        /// objective linking.
        /// </summary>
        public Task<ObjectiveDispatchAdmission> AcquireDispatchAdmissionAsync(
            AuthContext auth,
            string objectiveId,
            CancellationToken token = default)
        {
            if (String.IsNullOrWhiteSpace(objectiveId)) throw new ArgumentNullException(nameof(objectiveId));
            return AcquireDispatchAdmissionAsync(auth, new[] { objectiveId }, null, token);
        }

        /// <summary>
        /// Build the tenant-scoped durable lease name used by every objective dispatch path.
        /// </summary>
        public static string BuildDispatchAdmissionLeaseName(string? tenantId, string objectiveId)
        {
            if (String.IsNullOrWhiteSpace(objectiveId)) throw new ArgumentNullException(nameof(objectiveId));
            byte[] input = Encoding.UTF8.GetBytes((tenantId ?? String.Empty).Trim() + "\n" + objectiveId.Trim());
            return "objective-dispatch:" + Convert.ToHexString(SHA256.HashData(input)).ToLowerInvariant();
        }

        /// <summary>
        /// Count the objectives visible to the caller by lifecycle status and by backlog state. The counts
        /// equal the totals of <see cref="EnumerateAsync"/> filtered on each value, from one read instead of
        /// one read per value.
        /// </summary>
        public async Task<ObjectiveCountSummary> CountAsync(AuthContext auth, CancellationToken token = default)
        {
            if (auth == null) throw new ArgumentNullException(nameof(auth));

            await EnsureBackfilledAsync(token).ConfigureAwait(false);
            List<Objective> objectives = await ReadAllObjectivesAsync(auth, token).ConfigureAwait(false);
            ObjectiveCountSummary summary = new ObjectiveCountSummary();
            foreach (Objective objective in objectives)
            {
                summary.ByStatus.TryGetValue(objective.Status, out int statusCount);
                summary.ByStatus[objective.Status] = statusCount + 1;
                summary.ByBacklogState.TryGetValue(objective.BacklogState, out int stateCount);
                summary.ByBacklogState[objective.BacklogState] = stateCount + 1;
            }

            return summary;
        }

        /// <summary>
        /// Enumerate objectives visible to the caller.
        /// </summary>
        public Task<EnumerationResult<Objective>> EnumerateAsync(
            AuthContext auth,
            ObjectiveQuery query,
            CancellationToken token = default)
        {
            return EnumerateAsync(auth, query, null, token);
        }

        /// <summary>
        /// Enumerate objectives visible to the caller, limited to the given ids before paging, so the
        /// totals count only the objectives the caller may read.
        /// </summary>
        /// <param name="auth">Caller.</param>
        /// <param name="query">Filters and paging.</param>
        /// <param name="restrictToIds">Objective ids the result may contain, or null for no limit.</param>
        /// <param name="token">Cancellation token.</param>
        public async Task<EnumerationResult<Objective>> EnumerateAsync(
            AuthContext auth,
            ObjectiveQuery query,
            ISet<string>? restrictToIds,
            CancellationToken token = default)
        {
            if (auth == null) throw new ArgumentNullException(nameof(auth));
            if (query == null) throw new ArgumentNullException(nameof(query));

            await EnsureBackfilledAsync(token).ConfigureAwait(false);
            List<Objective> objectives = await ReadAllObjectivesAsync(auth, token).ConfigureAwait(false);
            IEnumerable<Objective> filtered = objectives;
            if (restrictToIds != null)
                filtered = filtered.Where(item => restrictToIds.Contains(item.Id));

            if (!String.IsNullOrWhiteSpace(query.Owner))
                filtered = filtered.Where(item => ContainsIgnoreCase(item.Owner, query.Owner));
            if (!String.IsNullOrWhiteSpace(query.Category))
                filtered = filtered.Where(item => ContainsIgnoreCase(item.Category, query.Category));
            if (!String.IsNullOrWhiteSpace(query.ParentObjectiveId))
                filtered = filtered.Where(item => String.Equals(item.ParentObjectiveId, query.ParentObjectiveId, StringComparison.OrdinalIgnoreCase));
            if (!String.IsNullOrWhiteSpace(query.VesselId))
                filtered = filtered.Where(item => item.VesselIds.Contains(query.VesselId, StringComparer.OrdinalIgnoreCase));
            if (!String.IsNullOrWhiteSpace(query.FleetId))
                filtered = filtered.Where(item => item.FleetIds.Contains(query.FleetId, StringComparer.OrdinalIgnoreCase));
            if (!String.IsNullOrWhiteSpace(query.PlanningSessionId))
                filtered = filtered.Where(item => item.PlanningSessionIds.Contains(query.PlanningSessionId, StringComparer.OrdinalIgnoreCase));
            if (!String.IsNullOrWhiteSpace(query.VoyageId))
                filtered = filtered.Where(item => item.VoyageIds.Contains(query.VoyageId, StringComparer.OrdinalIgnoreCase));
            if (!String.IsNullOrWhiteSpace(query.MissionId))
                filtered = filtered.Where(item => item.MissionIds.Contains(query.MissionId, StringComparer.OrdinalIgnoreCase));
            if (!String.IsNullOrWhiteSpace(query.CheckRunId))
                filtered = filtered.Where(item => item.CheckRunIds.Contains(query.CheckRunId, StringComparer.OrdinalIgnoreCase));
            if (!String.IsNullOrWhiteSpace(query.ReleaseId))
                filtered = filtered.Where(item => item.ReleaseIds.Contains(query.ReleaseId, StringComparer.OrdinalIgnoreCase));
            if (!String.IsNullOrWhiteSpace(query.DeploymentId))
                filtered = filtered.Where(item => item.DeploymentIds.Contains(query.DeploymentId, StringComparer.OrdinalIgnoreCase));
            if (!String.IsNullOrWhiteSpace(query.IncidentId))
                filtered = filtered.Where(item => item.IncidentIds.Contains(query.IncidentId, StringComparer.OrdinalIgnoreCase));
            if (!String.IsNullOrWhiteSpace(query.Tag))
                filtered = filtered.Where(item => item.Tags.Contains(query.Tag, StringComparer.OrdinalIgnoreCase));
            if (query.Status.HasValue)
                filtered = filtered.Where(item => item.Status == query.Status.Value);
            if (query.BacklogState.HasValue)
                filtered = filtered.Where(item => item.BacklogState == query.BacklogState.Value);
            if (query.Kind.HasValue)
                filtered = filtered.Where(item => item.Kind == query.Kind.Value);
            if (query.Priority.HasValue)
                filtered = filtered.Where(item => item.Priority == query.Priority.Value);
            if (query.Effort.HasValue)
                filtered = filtered.Where(item => item.Effort == query.Effort.Value);
            if (!String.IsNullOrWhiteSpace(query.TargetVersion))
                filtered = filtered.Where(item => String.Equals(item.TargetVersion, query.TargetVersion, StringComparison.OrdinalIgnoreCase));
            if (query.FromUtc.HasValue)
                filtered = filtered.Where(item => item.CreatedUtc >= query.FromUtc.Value.ToUniversalTime());
            if (query.ToUtc.HasValue)
                filtered = filtered.Where(item => item.CreatedUtc <= query.ToUtc.Value.ToUniversalTime());

            string? search = Normalize(query.Search);
            if (!String.IsNullOrWhiteSpace(search))
            {
                filtered = filtered.Where(item =>
                    ContainsIgnoreCase(item.Id, search)
                    || ContainsIgnoreCase(item.Title, search)
                    || ContainsIgnoreCase(item.Description, search)
                    || ContainsIgnoreCase(item.Owner, search)
                    || ContainsIgnoreCase(item.Category, search)
                    || ContainsIgnoreCase(item.TargetVersion, search)
                    || ContainsIgnoreCase(item.RefinementSummary, search)
                    || item.Preparation.Claims.Any(claim =>
                        ContainsIgnoreCase(claim.Text, search)
                        || claim.EvidenceLinks.Any(link => ContainsIgnoreCase(link, search)))
                    || ContainsIgnoreCase(item.SourceProvider, search)
                    || ContainsIgnoreCase(item.SourceType, search)
                    || ContainsIgnoreCase(item.SourceId, search)
                    || ContainsIgnoreCase(item.SourceUrl, search)
                    || item.Tags.Any(tag => ContainsIgnoreCase(tag, search))
                    || item.AcceptanceCriteria.Any(criteria => ContainsIgnoreCase(criteria, search))
                    || item.NonGoals.Any(nonGoal => ContainsIgnoreCase(nonGoal, search))
                    || item.RolloutConstraints.Any(constraint => ContainsIgnoreCase(constraint, search))
                    || item.EvidenceLinks.Any(link => ContainsIgnoreCase(link, search))
                    || item.BlockedByObjectiveIds.Any(blockedBy => ContainsIgnoreCase(blockedBy, search)));
            }

            List<Objective> ordered = filtered
                .OrderByDescending(item => item.LastUpdateUtc)
                .ThenByDescending(item => item.Id, StringComparer.Ordinal)
                .ToList();

            return EnumerationResult<Objective>.Page(ordered, query.PageNumber, query.PageSize);
        }

        /// <summary>
        /// Read one objective.
        /// </summary>
        public async Task<Objective?> ReadAsync(AuthContext auth, string id, CancellationToken token = default)
        {
            if (auth == null) throw new ArgumentNullException(nameof(auth));
            if (String.IsNullOrWhiteSpace(id)) throw new ArgumentNullException(nameof(id));

            await EnsureBackfilledAsync(token).ConfigureAwait(false);
            Objective? objective = await ReadObjectiveRowAsync(auth, id, token).ConfigureAwait(false);
            if (objective != null)
                return objective;

            Objective? restored = await TryRehydrateObjectiveFromSnapshotsAsync(auth, id, token).ConfigureAwait(false);
            if (restored == null)
                return null;

            return await ReadObjectiveRowAsync(auth, id, token).ConfigureAwait(false);
        }

        /// <summary>
        /// Create an objective.
        /// </summary>
        public async Task<Objective> CreateAsync(AuthContext auth, ObjectiveUpsertRequest request, CancellationToken token = default)
        {
            if (auth == null) throw new ArgumentNullException(nameof(auth));
            if (request == null) throw new ArgumentNullException(nameof(request));
            if (request.Preparation?.PreflightDraft != null) throw new InvalidOperationException("preflight_draft_server_owned");
            await EnsureBackfilledAsync(token).ConfigureAwait(false);
            await PipelineReferenceRule.EnsureNotInactiveAsync(
                _Database, request.SuggestedPipelineId, null, PipelineReferenceRule.ObjectiveSource, token).ConfigureAwait(false);

            Objective objective = new Objective
            {
                TenantId = auth.IsAdmin ? null : auth.TenantId,
                UserId = auth.UserId,
                Title = NormalizeRequired(request.Title, nameof(request.Title)),
                Description = Normalize(request.Description),
                Status = request.Status ?? ObjectiveStatusEnum.Draft,
                Kind = request.Kind ?? ObjectiveKindEnum.Feature,
                Category = Normalize(request.Category),
                Priority = request.Priority ?? ObjectivePriorityEnum.P2,
                Rank = await ResolveRankAsync(auth, request.Rank, token).ConfigureAwait(false),
                AutoDispatchEnabled = request.AutoDispatchEnabled ?? false,
                StartFromRef = String.IsNullOrWhiteSpace(request.StartFromRef) ? null : request.StartFromRef.Trim(),
                BacklogState = request.BacklogState ?? ObjectiveBacklogStateEnum.Inbox,
                Effort = request.Effort ?? ObjectiveEffortEnum.M,
                Owner = Normalize(request.Owner),
                TargetVersion = Normalize(request.TargetVersion),
                DueUtc = request.DueUtc?.ToUniversalTime(),
                ParentObjectiveId = Normalize(request.ParentObjectiveId),
                BlockedByObjectiveIds = DistinctNormalized(request.BlockedByObjectiveIds),
                RefinementSummary = Normalize(request.RefinementSummary),
                Preparation = request.Preparation ?? new ObjectivePreparation(),
                SuggestedPipelineId = Normalize(request.SuggestedPipelineId),
                SuggestedPlaybooks = DistinctPlaybooks(request.SuggestedPlaybooks),
                Tags = DistinctNormalized(request.Tags),
                AcceptanceCriteria = DistinctNormalized(request.AcceptanceCriteria),
                NonGoals = DistinctNormalized(request.NonGoals),
                RolloutConstraints = DistinctNormalized(request.RolloutConstraints),
                EvidenceLinks = DistinctNormalized(request.EvidenceLinks),
                FleetIds = DistinctNormalized(request.FleetIds),
                VesselIds = DistinctNormalized(request.VesselIds),
                PlanningSessionIds = DistinctNormalized(request.PlanningSessionIds),
                RefinementSessionIds = DistinctNormalized(request.RefinementSessionIds),
                VoyageIds = DistinctNormalized(request.VoyageIds),
                MissionIds = DistinctNormalized(request.MissionIds),
                CheckRunIds = DistinctNormalized(request.CheckRunIds),
                ReleaseIds = DistinctNormalized(request.ReleaseIds),
                DeploymentIds = DistinctNormalized(request.DeploymentIds),
                IncidentIds = DistinctNormalized(request.IncidentIds),
                CreatedUtc = DateTime.UtcNow,
                LastUpdateUtc = DateTime.UtcNow
            };

            SanitizeObjective(objective);
            ApplyStageSkipConfirmation(auth, objective.Preparation!, request.ConfirmStageSkip, null);
            bool dependencyLockTaken = false;
            try
            {
                if (request.BlockedByObjectiveIds != null)
                {
                    await _DependencyWriteLock.WaitAsync(token).ConfigureAwait(false);
                    dependencyLockTaken = true;
                }
                await ValidateLinksAsync(auth, objective, token).ConfigureAwait(false);
                if (request.BlockedByObjectiveIds != null)
                    await ValidateDependencyCycleAsync(auth, objective, token).ConfigureAwait(false);
                await ValidateCampaignCompletionAsync(auth, objective, token).ConfigureAwait(false);
                ApplyLifecycleTimestamps(objective);
                await PersistObjectiveAsync(auth, objective, token).ConfigureAwait(false);
                await PreparationClaimObservationRecorder.RecordChangesAsync(_Database, new PreparationClaimSnapshot(), objective, _Logging, token).ConfigureAwait(false);
            }
            finally
            {
                if (dependencyLockTaken) _DependencyWriteLock.Release();
            }
            OnObjectiveChanged?.Invoke(objective);
            return objective;
        }

        /// <summary>
        /// Update an objective.
        /// </summary>
        public async Task<Objective> UpdateAsync(AuthContext auth, string id, ObjectiveUpsertRequest request, CancellationToken token = default)
        {
            if (auth == null) throw new ArgumentNullException(nameof(auth));
            if (String.IsNullOrWhiteSpace(id)) throw new ArgumentNullException(nameof(id));
            if (request == null) throw new ArgumentNullException(nameof(request));
            await EnsureBackfilledAsync(token).ConfigureAwait(false);

            id = await ResolveLinkIdAsync(id, async candidate => await ReadObjectiveExistsAsync(auth, candidate, token).ConfigureAwait(false), "Objective").ConfigureAwait(false);
            Objective objective = await ReadAsync(auth, id, token).ConfigureAwait(false)
                ?? throw new ObjectiveNotFoundException();

            objective = await ReadObjectiveRowAsync(auth, objective.Id, token, applyLifecycle: false).ConfigureAwait(false)
                ?? throw new ObjectiveNotFoundException();
            Objective expectedWrite = CopyDraftObjective(objective);
            if (request.Preparation?.PreflightDraft != null) throw new InvalidOperationException("preflight_draft_server_owned");
            ObjectivePreflightDraft? retainedDraft = objective.Preparation?.PreflightDraft;
            ObjectivePreparationAnchor? priorSourceAnchor = CopyAnchor(objective.Preparation?.Source);
            ObjectivePreparationAnchor? priorTargetAnchor = CopyAnchor(objective.Preparation?.Target);
            StageSkipRequest? priorStageSkip = CopyStageSkip(objective.Preparation?.StageSkip);
            string? priorStartFromRef = objective.StartFromRef;
            List<string> priorVesselIds = objective.VesselIds.ToList();
            Dictionary<string, DateTime?> priorClaimVerification = (objective.Preparation?.Claims ?? new List<ObjectivePreparationClaim>())
                .Where(claim => claim != null && !String.IsNullOrWhiteSpace(claim.Id))
                .GroupBy(claim => claim.Id, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.First().VerifiedUtc, StringComparer.OrdinalIgnoreCase);
            PreparationClaimSnapshot priorClaims = PreparationClaimObservationRecorder.Capture(objective);
            ObjectiveStatusEnum priorStatus = objective.Status;

            objective.Title = Normalize(request.Title) ?? objective.Title;
            objective.Description = request.Description != null ? Normalize(request.Description) : objective.Description;
            objective.Status = request.Status ?? objective.Status;
            objective.Kind = request.Kind ?? objective.Kind;
            if (request.Category != null) objective.Category = Normalize(request.Category);
            objective.Priority = request.Priority ?? objective.Priority;
            if (request.Rank.HasValue) objective.Rank = request.Rank.Value;
            if (request.AutoDispatchEnabled.HasValue) objective.AutoDispatchEnabled = request.AutoDispatchEnabled.Value;
            if (request.StartFromRef != null) objective.StartFromRef = String.IsNullOrWhiteSpace(request.StartFromRef) ? null : request.StartFromRef.Trim();
            objective.BacklogState = request.BacklogState ?? objective.BacklogState;
            objective.Effort = request.Effort ?? objective.Effort;
            objective.Owner = request.Owner != null ? Normalize(request.Owner) : objective.Owner;
            if (request.TargetVersion != null) objective.TargetVersion = Normalize(request.TargetVersion);
            if (request.DueUtc.HasValue) objective.DueUtc = request.DueUtc.Value.ToUniversalTime();
            if (request.ParentObjectiveId != null) objective.ParentObjectiveId = Normalize(request.ParentObjectiveId);
            if (request.BlockedByObjectiveIds != null) objective.BlockedByObjectiveIds = DistinctNormalized(request.BlockedByObjectiveIds);
            if (request.RefinementSummary != null) objective.RefinementSummary = Normalize(request.RefinementSummary);
            if (request.Preparation != null) objective.Preparation = request.Preparation;
            if (request.SuggestedPipelineId != null)
            {
                await PipelineReferenceRule.EnsureNotInactiveAsync(
                    _Database, request.SuggestedPipelineId, objective.SuggestedPipelineId, PipelineReferenceRule.ObjectiveSource, token).ConfigureAwait(false);
                objective.SuggestedPipelineId = Normalize(request.SuggestedPipelineId);
            }
            if (request.SuggestedPlaybooks != null) objective.SuggestedPlaybooks = DistinctPlaybooks(request.SuggestedPlaybooks);
            if (request.Tags != null) objective.Tags = DistinctNormalized(request.Tags);
            if (request.AcceptanceCriteria != null) objective.AcceptanceCriteria = DistinctNormalized(request.AcceptanceCriteria);
            if (request.NonGoals != null) objective.NonGoals = DistinctNormalized(request.NonGoals);
            if (request.RolloutConstraints != null) objective.RolloutConstraints = DistinctNormalized(request.RolloutConstraints);
            if (request.EvidenceLinks != null) objective.EvidenceLinks = DistinctNormalized(request.EvidenceLinks);
            if (request.FleetIds != null) objective.FleetIds = DistinctNormalized(request.FleetIds);
            if (request.VesselIds != null) objective.VesselIds = DistinctNormalized(request.VesselIds);
            if (request.PlanningSessionIds != null) objective.PlanningSessionIds = DistinctNormalized(request.PlanningSessionIds);
            if (request.RefinementSessionIds != null) objective.RefinementSessionIds = DistinctNormalized(request.RefinementSessionIds);
            if (request.VoyageIds != null) objective.VoyageIds = DistinctNormalized(request.VoyageIds);
            if (request.MissionIds != null) objective.MissionIds = DistinctNormalized(request.MissionIds);
            if (request.CheckRunIds != null) objective.CheckRunIds = DistinctNormalized(request.CheckRunIds);
            if (request.ReleaseIds != null) objective.ReleaseIds = DistinctNormalized(request.ReleaseIds);
            if (request.DeploymentIds != null) objective.DeploymentIds = DistinctNormalized(request.DeploymentIds);
            if (request.IncidentIds != null) objective.IncidentIds = DistinctNormalized(request.IncidentIds);
            objective.LastUpdateUtc = DateTime.UtcNow;

            SanitizeObjective(objective);
            objective.Preparation!.PreflightDraft = retainedDraft;
            ApplyStageSkipConfirmation(auth, objective.Preparation!, request.ConfirmStageSkip, priorStageSkip);
            if (request.Preparation != null || request.StartFromRef != null || request.VesselIds != null)
            {
                ObjectivePreparation preparation = objective.Preparation!;
                bool sourceChanged = !AnchorsEqual(priorSourceAnchor, preparation.Source);
                bool targetAnchorChanged = !AnchorsEqual(priorTargetAnchor, preparation.Target);
                bool startRefChanged = request.StartFromRef != null
                    && !String.Equals(priorStartFromRef, objective.StartFromRef, StringComparison.Ordinal);
                bool vesselChanged = request.VesselIds != null
                    && !priorVesselIds.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(objective.VesselIds);
                bool dispatchTargetChanged = startRefChanged || vesselChanged;
                bool targetChanged = targetAnchorChanged || dispatchTargetChanged;
                IReadOnlyList<string>? sourceMovedPaths = sourceChanged
                    ? await ReadAnchorMovePathsAsync(auth, priorSourceAnchor, preparation.Source, token).ConfigureAwait(false)
                    : null;
                IReadOnlyList<string>? targetMovedPaths = targetChanged && !vesselChanged
                    ? await ReadTargetMovePathsAsync(
                        auth,
                        objective,
                        priorTargetAnchor,
                        preparation.Target,
                        priorStartFromRef,
                        objective.StartFromRef,
                        targetAnchorChanged,
                        startRefChanged,
                        request.Preparation != null,
                        token).ConfigureAwait(false)
                    : null;
                InvalidatePreparationClaims(
                    preparation,
                    priorClaimVerification,
                    sourceChanged,
                    targetChanged,
                    sourceMovedPaths,
                    targetMovedPaths,
                    DateTime.UtcNow);
            }
            // Validate only link fields the caller supplied. Persisted objectives can contain
            // legacy links created under an older ownership model (for example, a user-owned
            // objective linked to a null-user fleet). Revalidating every unchanged link made
            // unrelated evidence, status, and refinement edits impossible. Explicitly supplied
            // links remain strict, so this does not weaken authorization for new link changes.
            bool dependencyLockTaken = false;
            try
            {
                if (request.BlockedByObjectiveIds != null)
                {
                    await _DependencyWriteLock.WaitAsync(token).ConfigureAwait(false);
                    dependencyLockTaken = true;
                }
                await ValidateUpdatedLinksAsync(auth, objective, request, token).ConfigureAwait(false);
                if (request.BlockedByObjectiveIds != null)
                    await ValidateDependencyCycleAsync(auth, objective, token).ConfigureAwait(false);
                if (priorStatus != ObjectiveStatusEnum.Completed)
                    await ValidateCampaignCompletionAsync(auth, objective, token).ConfigureAwait(false);
                ApplyLifecycleTimestamps(objective, priorStatus);
                ObjectiveLifecycleRules.ApplyTerminalBacklogState(objective);
                bool repairedReadiness = ObjectiveLifecycleRules.ApplyDispatchReadiness(objective);
                if (!await _Database.Objectives.TryUpdateAsync(objective, expectedWrite, token).ConfigureAwait(false))
                    throw new InvalidOperationException("objective_inputs_changed: reload before updating");
                await WriteSnapshotAsync(auth, objective, token).ConfigureAwait(false);
                await ClearTombstoneAsync(objective.Id, token).ConfigureAwait(false);
                if (repairedReadiness)
                    await _Database.Events.CreateAsync(new ArmadaEvent
                    {
                        TenantId = objective.TenantId, UserId = objective.UserId,
                        EventType = "objective.readiness_repaired", EntityType = "objective", EntityId = objective.Id,
                        Message = "ReadyForDispatch changed to Triaged: objective_preflight_incomplete.",
                        Payload = JsonSerializer.Serialize(new
                        {
                            Reason = "objective_preflight_incomplete",
                            BlockingQuestions = ObjectivePreflightEvaluator.BlockingQuestions(objective.Preparation?.Preflight)
                        }, _JsonOptions)
                    }, token).ConfigureAwait(false);
                if (request.Preparation != null || request.StartFromRef != null || request.VesselIds != null)
                    await PreparationClaimObservationRecorder.RecordChangesAsync(_Database, priorClaims, objective, _Logging, token).ConfigureAwait(false);
            }
            finally
            {
                if (dependencyLockTaken) _DependencyWriteLock.Release();
            }
            if (priorStatus != ObjectiveStatusEnum.Completed && objective.Status == ObjectiveStatusEnum.Completed)
            {
                await PropagateCompletedObjectiveCommitAsync(auth, objective, token).ConfigureAwait(false);
            }
            OnObjectiveChanged?.Invoke(objective);
            return objective;
        }

        /// <summary>
        /// Apply a batch of backlog rank updates.
        /// </summary>
        public async Task<List<Objective>> ReorderAsync(
            AuthContext auth,
            ObjectiveReorderRequest request,
            CancellationToken token = default)
        {
            if (auth == null) throw new ArgumentNullException(nameof(auth));
            if (request == null) throw new ArgumentNullException(nameof(request));
            await EnsureBackfilledAsync(token).ConfigureAwait(false);

            if (request.Items == null || request.Items.Count < 1)
                throw new InvalidOperationException("At least one reorder item is required.");

            HashSet<string> objectiveIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            HashSet<int> ranks = new HashSet<int>();
            List<Objective> updated = new List<Objective>();
            DateTime now = DateTime.UtcNow;

            foreach (ObjectiveReorderItem item in request.Items)
            {
                if (item == null)
                    throw new InvalidOperationException("Reorder items must not be null.");

                string objectiveId = NormalizeRequired(item.ObjectiveId, nameof(item.ObjectiveId));
                if (!objectiveIds.Add(objectiveId))
                    throw new InvalidOperationException("Duplicate objective ID in reorder request: " + objectiveId);
                if (!ranks.Add(item.Rank))
                    throw new InvalidOperationException("Duplicate rank in reorder request: " + item.Rank);

                Objective objective = await ReadAsync(auth, objectiveId, token).ConfigureAwait(false)
                    ?? throw new ObjectiveNotFoundException();

                objective.Rank = item.Rank;
                objective.LastUpdateUtc = now;

                SanitizeObjective(objective);
                await ValidateLinksAsync(auth, objective, token).ConfigureAwait(false);
                ApplyLifecycleTimestamps(objective);
                await PersistObjectiveAsync(auth, objective, token).ConfigureAwait(false);
                OnObjectiveChanged?.Invoke(objective);
                updated.Add(objective);
            }

            return updated
                .OrderBy(item => item.Rank)
                .ThenBy(item => item.Id, StringComparer.Ordinal)
                .ToList();
        }

        /// <summary>
        /// Persist an imported or externally refreshed objective snapshot.
        /// </summary>
        public async Task<Objective> PersistImportedAsync(AuthContext auth, Objective objective, CancellationToken token = default)
        {
            if (auth == null) throw new ArgumentNullException(nameof(auth));
            if (objective == null) throw new ArgumentNullException(nameof(objective));
            await EnsureBackfilledAsync(token).ConfigureAwait(false);

            objective.LastUpdateUtc = DateTime.UtcNow;
            SanitizeObjective(objective);
            await ValidateLinksAsync(auth, objective, token).ConfigureAwait(false);
            ApplyLifecycleTimestamps(objective);
            await PersistObjectiveAsync(auth, objective, token).ConfigureAwait(false);
            OnObjectiveChanged?.Invoke(objective);
            return objective;
        }

        /// <summary>
        /// Delete an objective and all of its snapshots.
        /// </summary>
        public async Task DeleteAsync(AuthContext auth, string id, CancellationToken token = default)
        {
            if (auth == null) throw new ArgumentNullException(nameof(auth));
            if (String.IsNullOrWhiteSpace(id)) throw new ArgumentNullException(nameof(id));
            await EnsureBackfilledAsync(token).ConfigureAwait(false);

            Objective? existing = await ReadObjectiveRowAsync(auth, id, token).ConfigureAwait(false);

            // Purge snapshots tenant-agnostically: objective ids are globally unique (obj_ PrettyId),
            // so an unscoped enumerate-by-entity surfaces snapshots that admin/null-tenant imports left
            // behind even when the caller is a tenant-admin that cannot see them through scoped reads.
            List<ArmadaEvent> snapshots = await ReadObjectiveSnapshotEventsUnscopedAsync(id, token).ConfigureAwait(false);
            if (existing == null && snapshots.Count == 0)
                throw new ObjectiveNotFoundException();

            // The unscoped snapshot read must never turn another tenant's backlog item into a
            // deletable target: without this, a caller who cannot see the row still purged the
            // owner's snapshot chain and tombstoned the id, and the route answered 204. An
            // invisible row that belongs to some other tenant is simply not found. Orphan
            // snapshots with no row anywhere stay purgeable, which is what this path is for.
            if (existing == null && await ObjectiveRowExistsUnscopedAsync(id, token).ConfigureAwait(false))
                throw new ObjectiveNotFoundException();

            // With no row, only the caller's own tenant's orphan snapshots are purgeable; a snapshot without a
            // tenant belongs to the default tenant. Another tenant's orphan chain reads as not found.
            if (existing == null && !auth.IsAdmin)
            {
                snapshots = snapshots.Where(snapshot => Armada.Core.Authorization.OwnershipPolicy.SameTenant(snapshot.TenantId, auth.TenantId)).ToList();
                if (snapshots.Count == 0)
                    throw new InvalidOperationException("Objective not found.");
            }

            if (existing != null)
            {
                await DeleteObjectiveRowAsync(auth, id, token).ConfigureAwait(false);
            }

            foreach (ArmadaEvent snapshot in snapshots)
            {
                await _Database.Events.DeleteAsync(snapshot.Id, token).ConfigureAwait(false);
            }

            // Durable guard: even if a snapshot escapes the purge, the tombstone keeps the objective
            // deleted across both resurrection paths until something deliberately re-persists the id.
            await WriteTombstoneAsync(id, token).ConfigureAwait(false);

            Objective deleted = existing ?? new Objective
            {
                Id = id,
                TenantId = snapshots[0].TenantId,
                UserId = snapshots[0].UserId
            };
            OnObjectiveDeleted?.Invoke(deleted);
        }

        /// <summary>
        /// Create an objective and report the outcome instead of throwing. REST and MCP both call this, so a
        /// missing title, an invalid field or a link outside the caller's scope is refused the same way.
        /// </summary>
        /// <param name="auth">Caller.</param>
        /// <param name="request">Requested fields; null is refused.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>Write result.</returns>
        public async Task<RecordWriteResult<Objective>> CreateRecordAsync(AuthContext auth, ObjectiveUpsertRequest? request, CancellationToken token = default)
        {
            if (auth == null) throw new ArgumentNullException(nameof(auth));
            if (request == null) return RecordWriteResult<Objective>.Invalid("title is required");
            if (String.IsNullOrWhiteSpace(request.Title)) return RecordWriteResult<Objective>.Invalid("title is required");
            try
            {
                return RecordWriteResult<Objective>.Success(await CreateAsync(auth, request, token).ConfigureAwait(false));
            }
            catch (Exception ex) when (IsWriteRefusal(ex))
            {
                return RefusalFor(ex);
            }
        }

        /// <summary>
        /// Update an objective and report the outcome instead of throwing. Only supplied fields change; an
        /// empty string clears a clearable text field.
        /// </summary>
        /// <param name="auth">Caller.</param>
        /// <param name="id">Objective identifier.</param>
        /// <param name="request">Requested fields; null changes nothing.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>Write result.</returns>
        public async Task<RecordWriteResult<Objective>> UpdateRecordAsync(AuthContext auth, string? id, ObjectiveUpsertRequest? request, CancellationToken token = default)
        {
            if (auth == null) throw new ArgumentNullException(nameof(auth));
            if (String.IsNullOrWhiteSpace(id)) return RecordWriteResult<Objective>.Invalid("objectiveId is required");
            try
            {
                return RecordWriteResult<Objective>.Success(await UpdateAsync(auth, id!.Trim(), request ?? new ObjectiveUpsertRequest(), token).ConfigureAwait(false));
            }
            catch (Exception ex) when (IsWriteRefusal(ex))
            {
                return RefusalFor(ex);
            }
        }

        /// <summary>
        /// Delete an objective and its snapshots and report the outcome instead of throwing.
        /// </summary>
        /// <param name="auth">Caller.</param>
        /// <param name="id">Objective identifier.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>Write result carrying the deleted objective's identifier.</returns>
        public async Task<RecordWriteResult<Objective>> DeleteRecordAsync(AuthContext auth, string? id, CancellationToken token = default)
        {
            if (auth == null) throw new ArgumentNullException(nameof(auth));
            if (String.IsNullOrWhiteSpace(id)) return RecordWriteResult<Objective>.Invalid("objectiveId is required");
            try
            {
                await DeleteAsync(auth, id!.Trim(), token).ConfigureAwait(false);
                return RecordWriteResult<Objective>.Success(new Objective { Id = id!.Trim() });
            }
            catch (Exception ex) when (IsWriteRefusal(ex))
            {
                return RefusalFor(ex);
            }
        }

        /// <summary>
        /// Enumerate objectives linked to a planning session.
        /// </summary>
        public async Task<List<Objective>> EnumerateByPlanningSessionAsync(
            AuthContext auth,
            string planningSessionId,
            CancellationToken token = default)
        {
            if (auth == null) throw new ArgumentNullException(nameof(auth));
            if (String.IsNullOrWhiteSpace(planningSessionId)) throw new ArgumentNullException(nameof(planningSessionId));

            EnumerationResult<Objective> results = await EnumerateAsync(auth, new ObjectiveQuery
            {
                PageNumber = 1,
                PageSize = 500,
                PlanningSessionId = planningSessionId
            }, token).ConfigureAwait(false);

            return results.Objects;
        }

        /// <summary>
        /// Link a refinement session to an objective and promote the objective into refinement.
        /// </summary>
        public async Task<Objective> LinkRefinementSessionAsync(
            AuthContext auth,
            string objectiveId,
            string refinementSessionId,
            CancellationToken token = default)
        {
            if (auth == null) throw new ArgumentNullException(nameof(auth));
            if (String.IsNullOrWhiteSpace(objectiveId)) throw new ArgumentNullException(nameof(objectiveId));
            if (String.IsNullOrWhiteSpace(refinementSessionId)) throw new ArgumentNullException(nameof(refinementSessionId));

            Objective objective = await ReadAsync(auth, objectiveId, token).ConfigureAwait(false)
                ?? throw new ObjectiveNotFoundException();
            ObjectiveRefinementSession? session = await ReadObjectiveRefinementSessionEntityAsync(auth, refinementSessionId, token).ConfigureAwait(false);
            if (session == null)
                throw new InvalidOperationException("Objective refinement session not found or not accessible: " + refinementSessionId);

            AddIfMissing(objective.RefinementSessionIds, session.Id);
            AddIfMissing(objective.VesselIds, session.VesselId);
            AddIfMissing(objective.FleetIds, session.FleetId);
            PromoteStatus(objective, ObjectiveStatusEnum.Scoped);
            objective.BacklogState = ObjectiveBacklogStateEnum.Refining;
            return await PersistLinkedObjectiveAsync(auth, objective, token).ConfigureAwait(false);
        }

        /// <summary>
        /// Remove a refinement session link from an objective.
        /// </summary>
        public async Task<Objective> UnlinkRefinementSessionAsync(
            AuthContext auth,
            string objectiveId,
            string refinementSessionId,
            CancellationToken token = default)
        {
            if (auth == null) throw new ArgumentNullException(nameof(auth));
            if (String.IsNullOrWhiteSpace(objectiveId)) throw new ArgumentNullException(nameof(objectiveId));
            if (String.IsNullOrWhiteSpace(refinementSessionId)) throw new ArgumentNullException(nameof(refinementSessionId));

            Objective objective = await ReadAsync(auth, objectiveId, token).ConfigureAwait(false)
                ?? throw new ObjectiveNotFoundException();

            objective.RefinementSessionIds = objective.RefinementSessionIds
                .Where(id => !String.Equals(id, refinementSessionId, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (objective.BacklogState == ObjectiveBacklogStateEnum.Refining && objective.RefinementSessionIds.Count == 0)
            {
                objective.BacklogState = objective.VesselIds.Count > 0
                    ? ObjectiveBacklogStateEnum.ReadyForPlanning
                    : ObjectiveBacklogStateEnum.Triaged;
            }

            return await PersistLinkedObjectiveAsync(auth, objective, token).ConfigureAwait(false);
        }

        /// <summary>
        /// Link a planning session to an objective and promote the objective into planning.
        /// </summary>
        public async Task<Objective> LinkPlanningSessionAsync(
            AuthContext auth,
            string objectiveId,
            string planningSessionId,
            CancellationToken token = default)
        {
            if (auth == null) throw new ArgumentNullException(nameof(auth));
            if (String.IsNullOrWhiteSpace(objectiveId)) throw new ArgumentNullException(nameof(objectiveId));
            if (String.IsNullOrWhiteSpace(planningSessionId)) throw new ArgumentNullException(nameof(planningSessionId));

            Objective objective = await ReadAsync(auth, objectiveId, token).ConfigureAwait(false)
                ?? throw new ObjectiveNotFoundException();
            PlanningSession? session = await ReadPlanningSessionEntityAsync(auth, planningSessionId, token).ConfigureAwait(false);
            if (session == null)
                throw new InvalidOperationException("Planning session not found or not accessible: " + planningSessionId);

            AddIfMissing(objective.PlanningSessionIds, session.Id);
            AddIfMissing(objective.VesselIds, session.VesselId);
            AddIfMissing(objective.FleetIds, session.FleetId);
            PromoteStatus(objective, ObjectiveStatusEnum.Planned);
            objective.BacklogState = ObjectiveBacklogStateEnum.ReadyForDispatch;
            return await PersistLinkedObjectiveAsync(auth, objective, token).ConfigureAwait(false);
        }

        /// <summary>
        /// Link a voyage and its current mission scope to an objective.
        /// </summary>
        /// <remarks>
        /// This is the objective-level dispatch admission guard. A scheduler sweep and an operator
        /// dispatch can race for the same ReadyForDispatch row: both read no active voyage, both
        /// create one, and both link, leaving two active voyages. Linking is therefore serialized
        /// per objective and re-reads the objective inside the guard; a second nonterminal voyage
        /// is refused with <see cref="ObjectiveAlreadyDispatchedException"/> naming the winner.
        /// Terminal (cancelled, failed, completed) voyages never block an intentional successor,
        /// and a rescue voyage (the recovery orchestrator's own continuation of failed work) is
        /// exempt because it deliberately runs beside a parent voyage that may still be active.
        /// </remarks>
        public async Task<Objective> LinkVoyageAsync(
            AuthContext auth,
            string objectiveId,
            string voyageId,
            CancellationToken token = default,
            bool isRescueLink = false,
            ObjectiveDispatchAdmission? admission = null)
        {
            if (auth == null) throw new ArgumentNullException(nameof(auth));
            if (String.IsNullOrWhiteSpace(objectiveId)) throw new ArgumentNullException(nameof(objectiveId));
            if (String.IsNullOrWhiteSpace(voyageId)) throw new ArgumentNullException(nameof(voyageId));

            using (await _VoyageLinkLocks.AcquireAsync(objectiveId, token).ConfigureAwait(false))
            {
                Objective objective = await ReadAsync(auth, objectiveId, token).ConfigureAwait(false)
                    ?? throw new ObjectiveNotFoundException();
                Voyage? voyage = await ReadVoyageEntityAsync(auth, voyageId, token).ConfigureAwait(false);
                if (voyage == null)
                    throw new InvalidOperationException("Voyage not found or not accessible: " + voyageId);

                if (!isRescueLink)
                {
                    string? activeVoyageId = await FindActiveLinkedVoyageIdAsync(objective, token).ConfigureAwait(false);
                    if (activeVoyageId != null
                        && !String.Equals(activeVoyageId, voyage.Id, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new ObjectiveAlreadyDispatchedException(objectiveId, activeVoyageId);
                    }
                }

                bool newlyLinked = !objective.VoyageIds.Contains(voyage.Id, StringComparer.OrdinalIgnoreCase);
                AddIfMissing(objective.VoyageIds, voyage.Id);

                List<Mission> missions = await ReadAccessibleMissionsForVoyageAsync(auth, voyage.Id, token).ConfigureAwait(false);
                foreach (Mission mission in missions)
                {
                    AddIfMissing(objective.MissionIds, mission.Id);
                    AddIfMissing(objective.VesselIds, mission.VesselId);
                    await AppendFleetForVesselAsync(auth, objective, mission.VesselId, token).ConfigureAwait(false);
                }

                PromoteStatus(objective, ObjectiveStatusEnum.InProgress);
                objective.BacklogState = ObjectiveBacklogStateEnum.Dispatched;

                // Fence the write: an admitted dispatch links only while it still owns every lease.
                if (admission != null)
                    await admission.ConfirmOwnershipAsync(token).ConfigureAwait(false);
                Objective linked = await PersistLinkedObjectiveAsync(auth, objective, token).ConfigureAwait(false);
                if (newlyLinked)
                    await PreparationClaimObservationRecorder.RecordReuseAsync(_Database, linked, voyage.Id, _Logging, token).ConfigureAwait(false);
                return linked;
            }
        }

        /// <summary>
        /// True when a voyage is still running and therefore counts as an active dispatch.
        /// </summary>
        public static bool IsActiveVoyageStatus(VoyageStatusEnum status)
        {
            return status == VoyageStatusEnum.Building || status == VoyageStatusEnum.Open || status == VoyageStatusEnum.InProgress;
        }

        /// <summary>
        /// Return the id of the first nonterminal voyage already linked to the objective, or null
        /// when every linked voyage has ended. Shared by the link admission guard and the
        /// scheduler's pre-dispatch check so both read one definition of "already dispatched".
        /// </summary>
        public async Task<string?> FindActiveLinkedVoyageIdAsync(Objective objective, CancellationToken token = default)
        {
            ObjectiveActiveWork? work = await FindActiveWorkAsync(objective, new ObjectiveActiveWorkQuery(), token).ConfigureAwait(false);
            return work?.EntityId;
        }

        /// <summary>
        /// Return the work that already owns the objective, or null when nothing does. The one rule the
        /// objective scheduler and autonomous recovery both read before they start work on an objective:
        /// an active linked voyage owns it, and, when the query asks, so does a Challenger still ruling on
        /// a failed Judge of the objective, whose rescue follows the ruling.
        /// </summary>
        /// <param name="objective">Objective.</param>
        /// <param name="query">What counts as owning work.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The owning work, or null.</returns>
        public async Task<ObjectiveActiveWork?> FindActiveWorkAsync(
            Objective objective,
            ObjectiveActiveWorkQuery query,
            CancellationToken token = default)
        {
            if (objective == null || objective.VoyageIds == null) return null;
            if (query == null) throw new ArgumentNullException(nameof(query));

            foreach (string voyageId in objective.VoyageIds)
            {
                if (query.ExcludeVoyageIds.Contains(voyageId, StringComparer.OrdinalIgnoreCase)) continue;
                Voyage? voyage = await _Database.Voyages.ReadAsync(voyageId, token).ConfigureAwait(false);
                if (voyage == null || !IsActiveVoyageStatus(voyage.Status)) continue;
                if (query.CreatedAfterUtc.HasValue && voyage.CreatedUtc <= query.CreatedAfterUtc.Value) continue;
                return new ObjectiveActiveWork { Kind = ObjectiveActiveWorkKindEnum.ActiveVoyage, EntityId = voyage.Id };
            }

            if (!query.JudgeChallengeTimeout.HasValue || objective.MissionIds == null) return null;

            foreach (string missionId in objective.MissionIds)
            {
                Mission? mission = await _Database.Missions.ReadAsync(missionId, token).ConfigureAwait(false);
                if (mission == null || mission.Status != MissionStatusEnum.Failed) continue;
                if (!JudgeChallenge.IsChallengeableFailure(mission)) continue;

                string? challengerId = await JudgeChallengePending
                    .FindPendingChallengerIdAsync(_Database, mission, query.JudgeChallengeTimeout.Value, token)
                    .ConfigureAwait(false);
                if (challengerId != null)
                {
                    return new ObjectiveActiveWork
                    {
                        Kind = ObjectiveActiveWorkKindEnum.JudgeChallengePending,
                        EntityId = challengerId,
                        FailedMissionId = mission.Id
                    };
                }
            }

            return null;
        }

        /// <summary>
        /// Link a release and its derived work scope to an objective.
        /// </summary>
        public async Task<Objective> LinkReleaseAsync(
            AuthContext auth,
            string objectiveId,
            string releaseId,
            CancellationToken token = default)
        {
            if (auth == null) throw new ArgumentNullException(nameof(auth));
            if (String.IsNullOrWhiteSpace(objectiveId)) throw new ArgumentNullException(nameof(objectiveId));
            if (String.IsNullOrWhiteSpace(releaseId)) throw new ArgumentNullException(nameof(releaseId));

            Objective objective = await ReadAsync(auth, objectiveId, token).ConfigureAwait(false)
                ?? throw new ObjectiveNotFoundException();
            Release? release = await ReadReleaseEntityAsync(auth, releaseId, token).ConfigureAwait(false);
            if (release == null)
                throw new InvalidOperationException("Release not found or not accessible: " + releaseId);

            AddIfMissing(objective.ReleaseIds, release.Id);
            AddIfMissing(objective.VesselIds, release.VesselId);
            await AppendFleetForVesselAsync(auth, objective, release.VesselId, token).ConfigureAwait(false);

            foreach (string voyageId in release.VoyageIds)
                AddIfMissing(objective.VoyageIds, voyageId);
            foreach (string missionId in release.MissionIds)
                AddIfMissing(objective.MissionIds, missionId);
            foreach (string checkRunId in release.CheckRunIds)
                AddIfMissing(objective.CheckRunIds, checkRunId);

            PromoteStatus(objective, ObjectiveStatusEnum.Released);
            return await PersistLinkedObjectiveAsync(auth, objective, token).ConfigureAwait(false);
        }

        /// <summary>
        /// Link a deployment and its derived delivery scope to an objective.
        /// </summary>
        public async Task<Objective> LinkDeploymentAsync(
            AuthContext auth,
            string objectiveId,
            string deploymentId,
            CancellationToken token = default)
        {
            if (auth == null) throw new ArgumentNullException(nameof(auth));
            if (String.IsNullOrWhiteSpace(objectiveId)) throw new ArgumentNullException(nameof(objectiveId));
            if (String.IsNullOrWhiteSpace(deploymentId)) throw new ArgumentNullException(nameof(deploymentId));

            Objective objective = await ReadAsync(auth, objectiveId, token).ConfigureAwait(false)
                ?? throw new ObjectiveNotFoundException();
            Deployment? deployment = await ReadDeploymentEntityAsync(auth, deploymentId, token).ConfigureAwait(false);
            if (deployment == null)
                throw new InvalidOperationException("Deployment not found or not accessible: " + deploymentId);

            AddIfMissing(objective.DeploymentIds, deployment.Id);
            AddIfMissing(objective.VesselIds, deployment.VesselId);
            await AppendFleetForVesselAsync(auth, objective, deployment.VesselId, token).ConfigureAwait(false);
            AddIfMissing(objective.ReleaseIds, deployment.ReleaseId);
            AddIfMissing(objective.MissionIds, deployment.MissionId);
            AddIfMissing(objective.VoyageIds, deployment.VoyageId);
            foreach (string checkRunId in deployment.CheckRunIds)
                AddIfMissing(objective.CheckRunIds, checkRunId);

            PromoteStatus(objective, ObjectiveStatusEnum.Deployed);
            objective.BacklogState = ObjectiveBacklogStateEnum.Dispatched;
            return await PersistLinkedObjectiveAsync(auth, objective, token).ConfigureAwait(false);
        }

        /// <summary>
        /// Link an incident and its related delivery context (release, deployment, vessel) to an
        /// objective. The incident's voyage and mission are NOT copied: those lists are the
        /// objective's own dispatch lineage, and a linked voyage removes the objective from
        /// autonomous dispatch.
        /// </summary>
        public async Task<Objective> LinkIncidentAsync(
            AuthContext auth,
            string objectiveId,
            string incidentId,
            CancellationToken token = default)
        {
            if (auth == null) throw new ArgumentNullException(nameof(auth));
            if (String.IsNullOrWhiteSpace(objectiveId)) throw new ArgumentNullException(nameof(objectiveId));
            if (String.IsNullOrWhiteSpace(incidentId)) throw new ArgumentNullException(nameof(incidentId));

            Objective objective = await ReadAsync(auth, objectiveId, token).ConfigureAwait(false)
                ?? throw new ObjectiveNotFoundException();
            Incident? incident = await ReadIncidentEntityAsync(auth, incidentId, token).ConfigureAwait(false);
            if (incident == null)
                throw new InvalidOperationException("Incident not found or not accessible: " + incidentId);

            // An incident link is an annotation. The incident already records its own voyage and
            // mission, and the objective's VoyageIds/MissionIds are its DISPATCH lineage: the
            // autonomous selector refuses any objective with a linked voyage, so copying the
            // incident's voyage here would silently make a never-dispatched objective
            // undispatchable. Release/deployment evidence is still carried; incident context may
            // infer an empty target, but must not expand targets the operator already selected.
            AddIfMissing(objective.IncidentIds, incident.Id);
            AddIfMissing(objective.DeploymentIds, incident.DeploymentId);
            AddIfMissing(objective.DeploymentIds, incident.RollbackDeploymentId);
            AddIfMissing(objective.ReleaseIds, incident.ReleaseId);
            if (objective.VesselIds.Count == 0)
                AddIfMissing(objective.VesselIds, incident.VesselId);
            if (!String.IsNullOrWhiteSpace(incident.VesselId)
                && objective.VesselIds.Contains(incident.VesselId, StringComparer.OrdinalIgnoreCase))
                await AppendFleetForVesselAsync(auth, objective, incident.VesselId, token).ConfigureAwait(false);
            return await PersistLinkedObjectiveAsync(auth, objective, token).ConfigureAwait(false);
        }

        private async Task<List<Objective>> ReadAllObjectivesAsync(AuthContext auth, CancellationToken token)
        {
            List<Objective> objectives;
            if (auth.IsAdmin)
                objectives = await _Database.Objectives.EnumerateAsync(token).ConfigureAwait(false);
            else if (auth.IsTenantAdmin)
                objectives = await _Database.Objectives.EnumerateAsync(auth.TenantId!, token).ConfigureAwait(false);
            else
                objectives = await _Database.Objectives.EnumerateAsync(auth.TenantId!, auth.UserId!, token).ConfigureAwait(false);

            // A row written before the terminal backlog rule existed must still never read as dispatchable.
            foreach (Objective objective in objectives)
                ObjectiveLifecycleRules.ApplyTerminalBacklogState(objective);
            return objectives;
        }

        /// <summary>
        /// True when an objective row with this id exists for any tenant. Used to tell "no such
        /// objective anywhere" (orphan snapshots, safe to purge) apart from "exists but belongs to
        /// a tenant this caller cannot see" (must read as not found, never deleted).
        /// </summary>
        private async Task<bool> ObjectiveRowExistsUnscopedAsync(string id, CancellationToken token)
        {
            return await _Database.Objectives.ReadAsync(id, token).ConfigureAwait(false) != null;
        }

        private async Task<Objective?> ReadObjectiveRowAsync(AuthContext auth, string id, CancellationToken token, bool applyLifecycle = true)
        {
            Objective? objective;
            if (auth.IsAdmin)
                objective = await _Database.Objectives.ReadAsync(id, token).ConfigureAwait(false);
            else if (auth.IsTenantAdmin)
                objective = await _Database.Objectives.ReadAsync(auth.TenantId!, id, token).ConfigureAwait(false);
            else
                objective = await _Database.Objectives.ReadAsync(auth.TenantId!, auth.UserId!, id, token).ConfigureAwait(false);

            if (objective != null && applyLifecycle)
                ObjectiveLifecycleRules.ApplyTerminalBacklogState(objective);
            return objective;
        }

        private async Task DeleteObjectiveRowAsync(AuthContext auth, string id, CancellationToken token)
        {
            if (auth.IsAdmin)
            {
                await _Database.Objectives.DeleteAsync(id, token).ConfigureAwait(false);
                return;
            }

            await _Database.Objectives.DeleteAsync(auth.TenantId!, id, token).ConfigureAwait(false);
        }

        /// <summary>
        /// Clear the suggested pipeline of every objective that names <paramref name="pipelineId"/>, through the
        /// objective write path: each change bumps the objective's update time and writes a snapshot, so the
        /// snapshot backfill never restores the reference after the pipeline is deleted. Call it before the
        /// pipeline row is deleted.
        /// </summary>
        /// <param name="pipelineId">Identifier of the pipeline being deleted.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The number of objectives changed.</returns>
        public async Task<int> ClearSuggestedPipelineAsync(string pipelineId, CancellationToken token = default)
        {
            if (String.IsNullOrWhiteSpace(pipelineId)) throw new ArgumentNullException(nameof(pipelineId));
            await EnsureBackfilledAsync(token).ConfigureAwait(false);

            int cleared = 0;
            List<Objective> objectives = await _Database.Objectives.EnumerateAsync(token).ConfigureAwait(false);
            foreach (Objective objective in objectives.Where(item => String.Equals(item.SuggestedPipelineId, pipelineId, StringComparison.Ordinal)))
            {
                objective.SuggestedPipelineId = null;
                objective.LastUpdateUtc = DateTime.UtcNow;
                AuthContext owner = AuthContext.Authenticated(
                    objective.TenantId ?? Armada.Core.Constants.DefaultTenantId,
                    objective.UserId ?? Armada.Core.Constants.DefaultUserId,
                    objective.TenantId == null,
                    true,
                    "PipelineDelete");
                await PersistObjectiveAsync(owner, objective, token).ConfigureAwait(false);
                cleared++;
            }

            if (cleared > 0)
                WarnBackfill("cleared the suggested pipeline " + pipelineId + " from " + cleared + " objective(s) before the pipeline was deleted");
            return cleared;
        }

        private async Task EnsureBackfilledAsync(CancellationToken token)
        {
            SnapshotBackfillState state = _BackfillStates.GetValue(_Database, _ => new SnapshotBackfillState());
            if (state.Completed)
                return;

            await state.Lock.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (state.Completed)
                    return;

                await BackfillFromSnapshotsAsync(token).ConfigureAwait(false);
                await RepairStaleReadyRowsAsync(token).ConfigureAwait(false);
                state.Completed = true;
            }
            finally
            {
                state.Lock.Release();
            }
        }

        private async Task RepairStaleReadyRowsAsync(CancellationToken token)
        {
            foreach (Objective row in await _Database.Objectives.EnumerateAsync(token).ConfigureAwait(false))
            {
                if (row.BacklogState != ObjectiveBacklogStateEnum.ReadyForDispatch
                    || ObjectiveLifecycleRules.IsTerminalStatus(row.Status)
                    || ObjectivePreflightEvaluator.IsComplete(row.Preparation?.Preflight)) continue;
                row.LastUpdateUtc = DateTime.UtcNow;
                AuthContext owner = AuthContext.Authenticated(
                    row.TenantId ?? Constants.DefaultTenantId, row.UserId ?? Constants.DefaultUserId,
                    row.TenantId == null, true, "ReadinessRepair");
                await PersistObjectiveAsync(owner, row, token).ConfigureAwait(false);
                OnObjectiveChanged?.Invoke(row);
            }
        }

        private sealed class SnapshotBackfillState
        {
            public SemaphoreSlim Lock { get; } = new SemaphoreSlim(1, 1);
            public bool Completed { get; set; }
        }

        private async Task BackfillFromSnapshotsAsync(CancellationToken token)
        {
            HashSet<string> tombstoned = await ReadTombstonedObjectiveIdsAsync(token).ConfigureAwait(false);
            Dictionary<string, ArmadaEvent> latestByObjectiveId = new Dictionary<string, ArmadaEvent>(StringComparer.OrdinalIgnoreCase);
            int pageNumber = 1;

            while (true)
            {
                EnumerationResult<ArmadaEvent> page = await _Database.Events.EnumerateAsync(new EnumerationQuery
                {
                    PageNumber = pageNumber,
                    PageSize = 1000,
                    EventType = "objective.snapshot"
                }, token).ConfigureAwait(false);

                foreach (ArmadaEvent snapshot in page.Objects.Where(evt =>
                    String.Equals(evt.EntityType, "objective", StringComparison.OrdinalIgnoreCase)
                    && String.Equals(evt.EventType, "objective.snapshot", StringComparison.OrdinalIgnoreCase)))
                {
                    if (String.IsNullOrWhiteSpace(snapshot.EntityId))
                        continue;

                    if (tombstoned.Contains(snapshot.EntityId))
                        continue;

                    if (!latestByObjectiveId.TryGetValue(snapshot.EntityId, out ArmadaEvent? existing)
                        || IsSnapshotNewer(snapshot, existing))
                    {
                        latestByObjectiveId[snapshot.EntityId] = snapshot;
                    }
                }

                if (page.PageNumber >= page.TotalPages || page.Objects.Count == 0)
                    break;

                pageNumber++;
            }

            // A snapshot that cannot be restored is left for repair and named; it must not stop the backfill,
            // which every objective read waits on, for every other objective. A suggested pipeline that no longer
            // exists is dropped from the restored row rather than written back against the pipeline reference.
            HashSet<string> pipelineIds = new HashSet<string>(
                (await _Database.Pipelines.EnumerateAsync(token).ConfigureAwait(false)).Select(pipeline => pipeline.Id),
                StringComparer.Ordinal);
            List<string> skipped = new List<string>();
            List<string> droppedPipelines = new List<string>();
            foreach (ArmadaEvent snapshot in latestByObjectiveId.Values)
            {
                Objective? objective = DeserializeObjective(snapshot);
                if (objective == null)
                    continue;

                SanitizeObjective(objective);
                if (!String.IsNullOrWhiteSpace(objective.SuggestedPipelineId) && !pipelineIds.Contains(objective.SuggestedPipelineId))
                {
                    string missingPipelineId = objective.SuggestedPipelineId;
                    droppedPipelines.Add(objective.Id + " (" + missingPipelineId + ")");
                    objective.SuggestedPipelineId = null;
                    await RecordBackfillEventAsync(objective, SnapshotPipelineDroppedEventType,
                        "Snapshot backfill dropped suggested pipeline " + missingPipelineId + ", which no longer exists.",
                        new { ObjectiveId = objective.Id, PipelineId = missingPipelineId }, token).ConfigureAwait(false);
                }

                string? skipReason = null;
                try
                {
                    await UpsertObjectiveRowAsync(objective, token, skipIfExistingNewer: true).ConfigureAwait(false);
                }
                catch (StoredObjectiveDataException ex)
                {
                    skipReason = "unreadable " + ex.Field;
                }
                catch (Exception ex) when (!(ex is OperationCanceledException))
                {
                    skipReason = ex.GetType().Name + ": " + ex.Message;
                }

                if (skipReason != null)
                {
                    skipped.Add(objective.Id + " (" + skipReason + ")");
                    await RecordBackfillEventAsync(objective, SnapshotRestoreSkippedEventType,
                        "Snapshot backfill skipped this objective: " + skipReason,
                        new { ObjectiveId = objective.Id, Reason = skipReason }, token).ConfigureAwait(false);
                }
            }

            if (droppedPipelines.Count > 0)
                WarnBackfill("snapshot backfill dropped " + droppedPipelines.Count
                    + " suggested pipeline reference(s) to pipelines that no longer exist: " + String.Join("; ", droppedPipelines));
            if (skipped.Count > 0)
                WarnBackfill("snapshot backfill skipped " + skipped.Count
                    + " objective(s) whose snapshot could not be restored: " + String.Join("; ", skipped));
        }

        private async Task RecordBackfillEventAsync(Objective objective, string eventType, string message, object payload, CancellationToken token)
        {
            try
            {
                await _Database.Events.CreateAsync(new ArmadaEvent
                {
                    TenantId = objective.TenantId,
                    UserId = objective.UserId,
                    EventType = eventType,
                    EntityType = "objective",
                    EntityId = objective.Id,
                    Message = message,
                    Payload = JsonSerializer.Serialize(payload, _JsonOptions),
                    CreatedUtc = DateTime.UtcNow
                }, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                WarnBackfill("could not record " + eventType + " for objective " + objective.Id + ": " + ex.Message);
            }
        }

        private void WarnBackfill(string message)
        {
            if (_Logging != null) _Logging.Warn(_Header + message);
            else Console.Error.WriteLine(_Header + message);
        }

        private async Task<Objective?> TryRehydrateObjectiveFromSnapshotsAsync(AuthContext auth, string id, CancellationToken token)
        {
            if (await IsObjectiveTombstonedAsync(id, token).ConfigureAwait(false))
                return null;

            List<ArmadaEvent> snapshots = await ReadObjectiveSnapshotEventsAsync(auth, id, token).ConfigureAwait(false);
            Objective? objective = ProjectLatestObjective(snapshots);
            if (objective == null)
                return null;

            SanitizeObjective(objective);
            await UpsertObjectiveRowAsync(objective, token, skipIfExistingNewer: true).ConfigureAwait(false);
            return objective;
        }

        private async Task ValidateCampaignCompletionAsync(AuthContext auth, Objective objective, CancellationToken token)
        {
            if (objective.Status != ObjectiveStatusEnum.Completed) return;
            List<Objective> snapshot = await ReadAllObjectivesAsync(auth, token).ConfigureAwait(false);
            bool hasChildren = snapshot.Any(row => String.Equals(row.ParentObjectiveId, objective.Id, StringComparison.OrdinalIgnoreCase));
            if (!hasChildren && CampaignRoomResolver.ReadCampaignName(objective) == null) return;
            snapshot.RemoveAll(row => String.Equals(row.Id, objective.Id, StringComparison.OrdinalIgnoreCase));
            snapshot.Add(objective);
            CampaignCloseoutReport report = CampaignCloseoutEvaluator.Evaluate(objective.Id, snapshot);
            if (report.Items.Count > 0)
                throw new InvalidOperationException("campaign_closeout_incomplete: " + String.Join(", ",
                    report.Items.Select(item => item.ObjectiveId + ":" + item.Reason)));
        }

        private async Task PersistObjectiveAsync(AuthContext auth, Objective objective, CancellationToken token)
        {
            await UpsertObjectiveRowAsync(objective, token, skipIfExistingNewer: false).ConfigureAwait(false);
            await WriteSnapshotAsync(auth, objective, token).ConfigureAwait(false);

            // A deliberate (re)persist of an id must win over a stale tombstone from a prior delete,
            // otherwise the resurrection guards would keep a legitimately re-created objective hidden.
            await ClearTombstoneAsync(objective.Id, token).ConfigureAwait(false);
        }

        private async Task UpsertObjectiveRowAsync(Objective objective, CancellationToken token, bool skipIfExistingNewer)
        {
            // Every objective row write passes here, so the terminal status and its backlog state
            // are always written together in one row update.
            ObjectiveLifecycleRules.ApplyTerminalBacklogState(objective);
            Objective? existing = await _Database.Objectives.ReadAsync(objective.Id, token).ConfigureAwait(false);
            if (skipIfExistingNewer && existing != null && existing.LastUpdateUtc > objective.LastUpdateUtc) return;
            bool repairedReadiness = ObjectiveLifecycleRules.ApplyDispatchReadiness(objective);
            if (existing == null)
                await _Database.Objectives.CreateAsync(objective, token).ConfigureAwait(false);
            else
                await _Database.Objectives.UpdateAsync(objective, token).ConfigureAwait(false);
            if (repairedReadiness)
                await _Database.Events.CreateAsync(new ArmadaEvent
                {
                    TenantId = objective.TenantId, UserId = objective.UserId,
                    EventType = "objective.readiness_repaired", EntityType = "objective", EntityId = objective.Id,
                    Message = "ReadyForDispatch changed to Triaged: objective_preflight_incomplete.",
                    Payload = JsonSerializer.Serialize(new
                    {
                        Reason = "objective_preflight_incomplete",
                        BlockingQuestions = ObjectivePreflightEvaluator.BlockingQuestions(objective.Preparation?.Preflight)
                    }, _JsonOptions)
                }, token).ConfigureAwait(false);
        }

        private async Task<List<ArmadaEvent>> ReadObjectiveSnapshotEventsAsync(
            AuthContext auth,
            string? objectiveId,
            CancellationToken token)
        {
            if (!String.IsNullOrWhiteSpace(objectiveId))
            {
                if (auth.IsAdmin)
                    return await _Database.Events.EnumerateByEntityAsync("objective", objectiveId, 500, token).ConfigureAwait(false);
                if (auth.IsTenantAdmin)
                    return await _Database.Events.EnumerateByEntityAsync(auth.TenantId!, "objective", objectiveId, 500, token).ConfigureAwait(false);
                return (await _Database.Events.EnumerateAsync(auth.TenantId!, auth.UserId!, new EnumerationQuery
                {
                    PageNumber = 1,
                    PageSize = 500
                }, token).ConfigureAwait(false)).Objects
                    .Where(item =>
                        String.Equals(item.EntityType, "objective", StringComparison.OrdinalIgnoreCase)
                        && String.Equals(item.EntityId, objectiveId, StringComparison.OrdinalIgnoreCase)
                        && String.Equals(item.EventType, "objective.snapshot", StringComparison.OrdinalIgnoreCase))
                    .ToList();
            }

            List<ArmadaEvent> events;
            if (auth.IsAdmin)
                events = await _Database.Events.EnumerateByTypeAsync("objective.snapshot", 5000, token).ConfigureAwait(false);
            else if (auth.IsTenantAdmin)
                events = await _Database.Events.EnumerateByTypeAsync(auth.TenantId!, "objective.snapshot", 5000, token).ConfigureAwait(false);
            else
                events = (await _Database.Events.EnumerateAsync(auth.TenantId!, auth.UserId!, new EnumerationQuery
                {
                    PageNumber = 1,
                    PageSize = 5000
                }, token).ConfigureAwait(false)).Objects
                    .Where(item => String.Equals(item.EventType, "objective.snapshot", StringComparison.OrdinalIgnoreCase))
                    .ToList();

            return events
                .Where(item => String.Equals(item.EntityType, "objective", StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        /// <summary>
        /// Validate every outbound reference on an objective.
        /// </summary>
        /// <param name="tolerateDanglingIncidents">
        /// When true, an incident reference that no longer resolves is logged and skipped instead of
        /// throwing. Set only on link-time paths (attaching a voyage, mission, check, and so on),
        /// where the incident ids are PRE-EXISTING data the caller did not supply and cannot fix:
        /// letting a stale one throw there aborts an operation that has nothing to do with incidents.
        /// Write paths that actually accept incident ids stay strict so a bad link is still rejected.
        /// The stale id is left in place rather than pruned, because a read can also miss for tenant
        /// or permission scoping and silently dropping the link would lose real data.
        /// </param>
        private async Task ValidateLinksAsync(AuthContext auth, Objective objective, CancellationToken token, bool tolerateDanglingIncidents = false)
        {
            if (!String.IsNullOrWhiteSpace(objective.ParentObjectiveId))
                await ValidateParentAsync(auth, objective, token).ConfigureAwait(false);

            await ValidateIdsAsync(objective.BlockedByObjectiveIds, async id => await ReadObjectiveExistsAsync(auth, id, token).ConfigureAwait(false), "Blocking objective").ConfigureAwait(false);
            await ValidateIdsAsync(objective.FleetIds, async id => await ReadFleetAsync(auth, id, token).ConfigureAwait(false), "Fleet").ConfigureAwait(false);
            await ValidateIdsAsync(objective.VesselIds, async id => await ReadVesselAsync(auth, id, token).ConfigureAwait(false), "Vessel").ConfigureAwait(false);
            await ValidateIdsAsync(objective.PlanningSessionIds, async id => await ReadPlanningSessionAsync(auth, id, token).ConfigureAwait(false), "Planning session").ConfigureAwait(false);
            await ValidateIdsAsync(objective.RefinementSessionIds, async id => await ReadObjectiveRefinementSessionAsync(auth, id, token).ConfigureAwait(false), "Refinement session").ConfigureAwait(false);
            await ValidateIdsAsync(objective.VoyageIds, async id => await ReadVoyageAsync(auth, id, token).ConfigureAwait(false), "Voyage").ConfigureAwait(false);
            await ValidateIdsAsync(objective.MissionIds, async id => await ReadMissionAsync(auth, id, token).ConfigureAwait(false), "Mission").ConfigureAwait(false);
            await ValidateIdsAsync(objective.CheckRunIds, async id => await ReadCheckRunAsync(auth, id, token).ConfigureAwait(false), "Check run").ConfigureAwait(false);
            await ValidateIdsAsync(objective.ReleaseIds, async id => await ReadReleaseAsync(auth, id, token).ConfigureAwait(false), "Release").ConfigureAwait(false);
            await ValidateIdsAsync(objective.DeploymentIds, async id => await ReadDeploymentAsync(auth, id, token).ConfigureAwait(false), "Deployment").ConfigureAwait(false);
            if (tolerateDanglingIncidents)
            {
                await SkipMissingIdsWithWarningAsync(
                    objective.IncidentIds,
                    async id => await ReadIncidentAsync(auth, id, token).ConfigureAwait(false),
                    "Incident",
                    objective.Id).ConfigureAwait(false);
            }
            else
            {
                await ValidateIdsAsync(objective.IncidentIds, async id => await ReadIncidentAsync(auth, id, token).ConfigureAwait(false), "Incident").ConfigureAwait(false);
            }

            if (!String.IsNullOrWhiteSpace(objective.SuggestedPipelineId)
                && !await ReadPipelineAsync(auth, objective.SuggestedPipelineId, token).ConfigureAwait(false))
            {
                throw new InvalidOperationException("Pipeline not found or not accessible: " + objective.SuggestedPipelineId);
            }
        }

        /// <summary>
        /// Validate only outbound-reference fields explicitly supplied by an update request.
        /// Unchanged persisted links are grandfathered so legacy ownership normalization cannot
        /// block an unrelated objective edit, while every caller-supplied link remains strict.
        /// </summary>
        private async Task ValidateUpdatedLinksAsync(
            AuthContext auth,
            Objective objective,
            ObjectiveUpsertRequest request,
            CancellationToken token)
        {
            if (request.ParentObjectiveId != null && !String.IsNullOrWhiteSpace(objective.ParentObjectiveId))
                await ValidateParentAsync(auth, objective, token).ConfigureAwait(false);

            if (request.BlockedByObjectiveIds != null)
                await ValidateIdsAsync(objective.BlockedByObjectiveIds, async id => await ReadObjectiveExistsAsync(auth, id, token).ConfigureAwait(false), "Blocking objective").ConfigureAwait(false);
            if (request.FleetIds != null)
                await ValidateIdsAsync(objective.FleetIds, async id => await ReadFleetAsync(auth, id, token).ConfigureAwait(false), "Fleet").ConfigureAwait(false);
            if (request.VesselIds != null)
                await ValidateIdsAsync(objective.VesselIds, async id => await ReadVesselAsync(auth, id, token).ConfigureAwait(false), "Vessel").ConfigureAwait(false);
            if (request.PlanningSessionIds != null)
                await ValidateIdsAsync(objective.PlanningSessionIds, async id => await ReadPlanningSessionAsync(auth, id, token).ConfigureAwait(false), "Planning session").ConfigureAwait(false);
            if (request.RefinementSessionIds != null)
                await ValidateIdsAsync(objective.RefinementSessionIds, async id => await ReadObjectiveRefinementSessionAsync(auth, id, token).ConfigureAwait(false), "Refinement session").ConfigureAwait(false);
            if (request.VoyageIds != null)
                await ValidateIdsAsync(objective.VoyageIds, async id => await ReadVoyageAsync(auth, id, token).ConfigureAwait(false), "Voyage").ConfigureAwait(false);
            if (request.MissionIds != null)
                await ValidateIdsAsync(objective.MissionIds, async id => await ReadMissionAsync(auth, id, token).ConfigureAwait(false), "Mission").ConfigureAwait(false);
            if (request.CheckRunIds != null)
                await ValidateIdsAsync(objective.CheckRunIds, async id => await ReadCheckRunAsync(auth, id, token).ConfigureAwait(false), "Check run").ConfigureAwait(false);
            if (request.ReleaseIds != null)
                await ValidateIdsAsync(objective.ReleaseIds, async id => await ReadReleaseAsync(auth, id, token).ConfigureAwait(false), "Release").ConfigureAwait(false);
            if (request.DeploymentIds != null)
                await ValidateIdsAsync(objective.DeploymentIds, async id => await ReadDeploymentAsync(auth, id, token).ConfigureAwait(false), "Deployment").ConfigureAwait(false);
            if (request.IncidentIds != null)
                await ValidateIdsAsync(objective.IncidentIds, async id => await ReadIncidentAsync(auth, id, token).ConfigureAwait(false), "Incident").ConfigureAwait(false);

            if (request.SuggestedPipelineId != null
                && !String.IsNullOrWhiteSpace(objective.SuggestedPipelineId)
                && !await ReadPipelineAsync(auth, objective.SuggestedPipelineId, token).ConfigureAwait(false))
            {
                throw new InvalidOperationException("Pipeline not found or not accessible: " + objective.SuggestedPipelineId);
            }
        }

        /// <summary>
        /// Reject a blocker change that makes the changed objective depend on itself through any
        /// number of intermediate objectives. The caller invokes this only when it supplied the
        /// blocker field, so an unrelated edit remains possible when legacy data contains a cycle.
        /// </summary>
        private async Task ValidateDependencyCycleAsync(
            AuthContext auth,
            Objective candidate,
            CancellationToken token)
        {
            List<Objective> snapshot = await ReadAllObjectivesAsync(auth, token).ConfigureAwait(false);
            int existingIndex = snapshot.FindIndex(item =>
                String.Equals(item.Id, candidate.Id, StringComparison.OrdinalIgnoreCase));
            if (existingIndex >= 0) snapshot[existingIndex] = candidate;
            else snapshot.Add(candidate);

            List<string> candidateCycle = ObjectiveDependencyAnalyzer.FindStructuralCycle(candidate, snapshot);
            if (candidateCycle.Count == 0) return;

            throw new InvalidOperationException(
                "Objective dependency cycle is not permitted: "
                + String.Join(" -> ", candidateCycle)
                + ".");
        }

        // Each id resolves through the shared abbreviated-id resolver against the same scoped read that
        // validates it, and the full id replaces the one given, so a link is always stored in full.
        private async Task ValidateIdsAsync(
            List<string> ids,
            Func<string, Task<bool>> exists,
            string label)
        {
            for (int index = 0; index < ids.Count; index++)
            {
                string id = await ResolveLinkIdAsync(ids[index], exists, label).ConfigureAwait(false);
                bool present = await exists(id).ConfigureAwait(false);
                if (!present)
                    throw new InvalidOperationException(label + " not found or not accessible: " + id);
                ids[index] = id;
            }

            List<string> distinct = ids.Distinct(StringComparer.Ordinal).ToList();
            if (distinct.Count != ids.Count)
            {
                ids.Clear();
                ids.AddRange(distinct);
            }
        }

        private async Task ValidateParentAsync(AuthContext auth, Objective objective, CancellationToken token)
        {
            Func<string, Task<bool>> exists = async id => await ReadObjectiveExistsAsync(auth, id, token).ConfigureAwait(false);
            string parentId = await ResolveLinkIdAsync(objective.ParentObjectiveId!, exists, "Parent objective").ConfigureAwait(false);
            if (!await exists(parentId).ConfigureAwait(false))
                throw new InvalidOperationException("Parent objective not found or not accessible: " + parentId);
            objective.ParentObjectiveId = parentId;
        }

        private async Task<string> ResolveLinkIdAsync(string id, Func<string, Task<bool>> exists, string label)
        {
            AbbreviatedIdResolution resolved = await AbbreviatedIdResolver.ResolveAsync(_Database, id, exists).ConfigureAwait(false);
            if (resolved.Ambiguous) throw new InvalidOperationException(AbbreviatedIdResolver.DescribeAmbiguous(label, id));
            return resolved.Id;
        }

        /// <summary>
        /// Report references that no longer resolve without throwing, so a stale link cannot abort an
        /// unrelated operation. Used only by link-time paths; write paths use ValidateIdsAsync.
        /// </summary>
        private async Task SkipMissingIdsWithWarningAsync(
            IEnumerable<string> ids,
            Func<string, Task<bool>> exists,
            string label,
            string objectiveId)
        {
            foreach (string id in ids)
            {
                bool present = await exists(id).ConfigureAwait(false);
                if (!present)
                {
                    _Logging?.Warn(_Header + "objective " + objectiveId + " references a " + label.ToLowerInvariant() +
                        " that is no longer resolvable: " + id + "; skipping it rather than failing this operation");
                }
            }
        }

        private async Task<bool> ReadFleetAsync(AuthContext auth, string id, CancellationToken token)
        {
            if (auth.IsAdmin)
                return await _Database.Fleets.ReadAsync(id, token).ConfigureAwait(false) != null;

            Fleet? tenantFleet = await _Database.Fleets.ReadAsync(auth.TenantId!, id, token).ConfigureAwait(false);
            if (tenantFleet != null)
                return true;

            // A fleet with a NULL/empty tenant is a shared global fleet visible to every tenant.
            // Legacy and migration-created fleets carry no tenant, and the tenant-scoped read above
            // cannot match them; without this fallback, linking such a fleet to an objective failed
            // with "Fleet not found or not accessible" even though armada_get_fleet resolved it.
            Fleet? sharedFleet = await _Database.Fleets.ReadAsync(id, token).ConfigureAwait(false);
            return sharedFleet != null && String.IsNullOrWhiteSpace(sharedFleet.TenantId);
        }

        private async Task<bool> ReadVesselAsync(AuthContext auth, string id, CancellationToken token)
        {
            Vessel? vessel = auth.IsAdmin
                ? await _Database.Vessels.ReadAsync(id, token).ConfigureAwait(false)
                : await _Database.Vessels.ReadAsync(auth.TenantId!, id, token).ConfigureAwait(false);
            return vessel != null;
        }

        private async Task<bool> ReadPlanningSessionAsync(AuthContext auth, string id, CancellationToken token)
        {
            PlanningSession? session = auth.IsAdmin
                ? await _Database.PlanningSessions.ReadAsync(id, token).ConfigureAwait(false)
                : auth.IsTenantAdmin
                    ? await _Database.PlanningSessions.ReadAsync(auth.TenantId!, id, token).ConfigureAwait(false)
                    : await _Database.PlanningSessions.ReadAsync(auth.TenantId!, auth.UserId!, id, token).ConfigureAwait(false);
            return session != null;
        }

        private async Task<PlanningSession?> ReadPlanningSessionEntityAsync(AuthContext auth, string id, CancellationToken token)
        {
            if (auth.IsAdmin)
                return await _Database.PlanningSessions.ReadAsync(id, token).ConfigureAwait(false);
            if (auth.IsTenantAdmin)
                return await _Database.PlanningSessions.ReadAsync(auth.TenantId!, id, token).ConfigureAwait(false);
            return await _Database.PlanningSessions.ReadAsync(auth.TenantId!, auth.UserId!, id, token).ConfigureAwait(false);
        }

        private async Task<bool> ReadVoyageAsync(AuthContext auth, string id, CancellationToken token)
        {
            Voyage? voyage = auth.IsAdmin
                ? await _Database.Voyages.ReadAsync(id, token).ConfigureAwait(false)
                : await _Database.Voyages.ReadAsync(auth.TenantId!, id, token).ConfigureAwait(false);
            return voyage != null;
        }

        private async Task<Voyage?> ReadVoyageEntityAsync(AuthContext auth, string id, CancellationToken token)
        {
            if (auth.IsAdmin)
                return await _Database.Voyages.ReadAsync(id, token).ConfigureAwait(false);
            if (auth.IsTenantAdmin)
                return await _Database.Voyages.ReadAsync(auth.TenantId!, id, token).ConfigureAwait(false);
            return await _Database.Voyages.ReadAsync(auth.TenantId!, auth.UserId!, id, token).ConfigureAwait(false);
        }

        private async Task<bool> ReadMissionAsync(AuthContext auth, string id, CancellationToken token)
        {
            Mission? mission = auth.IsAdmin
                ? await _Database.Missions.ReadAsync(id, token).ConfigureAwait(false)
                : auth.IsTenantAdmin
                    ? await _Database.Missions.ReadAsync(auth.TenantId!, id, token).ConfigureAwait(false)
                    : await _Database.Missions.ReadAsync(auth.TenantId!, auth.UserId!, id, token).ConfigureAwait(false);
            return mission != null;
        }

        private async Task<bool> ReadCheckRunAsync(AuthContext auth, string id, CancellationToken token)
        {
            CheckRunQuery query = BuildCheckRunScopeQuery(auth);
            CheckRun? run = await _Database.CheckRuns.ReadAsync(id, query, token).ConfigureAwait(false);
            return run != null;
        }

        private async Task<bool> ReadReleaseAsync(AuthContext auth, string id, CancellationToken token)
        {
            ReleaseQuery query = BuildReleaseScopeQuery(auth);
            Release? release = await _Database.Releases.ReadAsync(id, query, token).ConfigureAwait(false);
            return release != null;
        }

        private async Task<Release?> ReadReleaseEntityAsync(AuthContext auth, string id, CancellationToken token)
        {
            ReleaseQuery query = BuildReleaseScopeQuery(auth);
            return await _Database.Releases.ReadAsync(id, query, token).ConfigureAwait(false);
        }

        private async Task<bool> ReadDeploymentAsync(AuthContext auth, string id, CancellationToken token)
        {
            DeploymentQuery query = BuildDeploymentScopeQuery(auth);
            Deployment? deployment = await _Database.Deployments.ReadAsync(id, query, token).ConfigureAwait(false);
            return deployment != null;
        }

        private async Task<Deployment?> ReadDeploymentEntityAsync(AuthContext auth, string id, CancellationToken token)
        {
            DeploymentQuery query = BuildDeploymentScopeQuery(auth);
            return await _Database.Deployments.ReadAsync(id, query, token).ConfigureAwait(false);
        }

        private async Task<bool> ReadIncidentAsync(AuthContext auth, string id, CancellationToken token)
        {
            IncidentService incidents = new IncidentService(_Database);
            Incident? incident = await incidents.ReadAsync(auth, id, token).ConfigureAwait(false);
            return incident != null;
        }

        private async Task<Incident?> ReadIncidentEntityAsync(AuthContext auth, string id, CancellationToken token)
        {
            IncidentService incidents = new IncidentService(_Database);
            return await incidents.ReadAsync(auth, id, token).ConfigureAwait(false);
        }

        private async Task<bool> ReadObjectiveExistsAsync(AuthContext auth, string id, CancellationToken token)
        {
            Objective? objective = await ReadObjectiveRowAsync(auth, id, token).ConfigureAwait(false);
            return objective != null;
        }

        private async Task<bool> ReadObjectiveRefinementSessionAsync(AuthContext auth, string id, CancellationToken token)
        {
            ObjectiveRefinementSession? session = auth.IsAdmin
                ? await _Database.ObjectiveRefinementSessions.ReadAsync(id, token).ConfigureAwait(false)
                : auth.IsTenantAdmin
                    ? await _Database.ObjectiveRefinementSessions.ReadAsync(auth.TenantId!, id, token).ConfigureAwait(false)
                    : await _Database.ObjectiveRefinementSessions.ReadAsync(auth.TenantId!, auth.UserId!, id, token).ConfigureAwait(false);
            return session != null;
        }

        private async Task<ObjectiveRefinementSession?> ReadObjectiveRefinementSessionEntityAsync(AuthContext auth, string id, CancellationToken token)
        {
            if (auth.IsAdmin)
                return await _Database.ObjectiveRefinementSessions.ReadAsync(id, token).ConfigureAwait(false);
            if (auth.IsTenantAdmin)
                return await _Database.ObjectiveRefinementSessions.ReadAsync(auth.TenantId!, id, token).ConfigureAwait(false);
            return await _Database.ObjectiveRefinementSessions.ReadAsync(auth.TenantId!, auth.UserId!, id, token).ConfigureAwait(false);
        }

        private async Task<bool> ReadPipelineAsync(AuthContext auth, string id, CancellationToken token)
        {
            // A suggested pipeline must be one the caller may read, so an objective cannot point at
            // another user's private pipeline by id.
            Pipeline? pipeline = await _Database.Pipelines.ReadAsync(id, token).ConfigureAwait(false);
            return pipeline != null && Armada.Core.Authorization.OwnershipPolicy.CanView(auth, pipeline);
        }

        private async Task WriteSnapshotAsync(AuthContext auth, Objective objective, CancellationToken token)
        {
            ArmadaEvent snapshot = new ArmadaEvent
            {
                TenantId = auth.IsAdmin ? null : auth.TenantId,
                UserId = auth.UserId,
                EventType = "objective.snapshot",
                EntityType = "objective",
                EntityId = objective.Id,
                VesselId = objective.VesselIds.Count > 0 ? objective.VesselIds[0] : null,
                VoyageId = objective.VoyageIds.Count > 0 ? objective.VoyageIds[0] : null,
                Message = objective.Title,
                Payload = JsonSerializer.Serialize(objective, _JsonOptions),
                CreatedUtc = objective.LastUpdateUtc
            };
            await _Database.Events.CreateAsync(snapshot, token).ConfigureAwait(false);
        }

        private async Task DeleteEventAsync(AuthContext auth, string eventId, CancellationToken token)
        {
            if (auth.IsAdmin)
            {
                await _Database.Events.DeleteAsync(eventId, token).ConfigureAwait(false);
                return;
            }

            await _Database.Events.DeleteAsync(auth.TenantId!, eventId, token).ConfigureAwait(false);
        }

        /// <summary>
        /// Read every snapshot event for an objective id regardless of tenant stamping.
        /// </summary>
        private async Task<List<ArmadaEvent>> ReadObjectiveSnapshotEventsUnscopedAsync(string id, CancellationToken token)
        {
            List<ArmadaEvent> events = await _Database.Events.EnumerateByEntityAsync("objective", id, 5000, token).ConfigureAwait(false);
            return events
                .Where(item =>
                    String.Equals(item.EntityType, "objective", StringComparison.OrdinalIgnoreCase)
                    && String.Equals(item.EventType, "objective.snapshot", StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        /// <summary>
        /// Record a tombstone marking an objective id as deleted. Stamped with a null tenant so the
        /// unscoped resurrection reads can always observe it.
        /// </summary>
        private async Task WriteTombstoneAsync(string id, CancellationToken token)
        {
            ArmadaEvent tombstone = new ArmadaEvent
            {
                TenantId = null,
                EventType = DeletedEventType,
                EntityType = "objective",
                EntityId = id,
                CreatedUtc = DateTime.UtcNow
            };
            await _Database.Events.CreateAsync(tombstone, token).ConfigureAwait(false);
        }

        /// <summary>
        /// Load the set of objective ids that carry a deletion tombstone (unscoped).
        /// </summary>
        private async Task<HashSet<string>> ReadTombstonedObjectiveIdsAsync(CancellationToken token)
        {
            List<ArmadaEvent> tombstones = await _Database.Events.EnumerateByTypeAsync(DeletedEventType, 5000, token).ConfigureAwait(false);
            HashSet<string> ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (ArmadaEvent tombstone in tombstones)
            {
                if (!String.IsNullOrWhiteSpace(tombstone.EntityId)
                    && String.Equals(tombstone.EntityType, "objective", StringComparison.OrdinalIgnoreCase))
                {
                    ids.Add(tombstone.EntityId);
                }
            }
            return ids;
        }

        /// <summary>
        /// Determine whether a specific objective id carries a deletion tombstone (unscoped).
        /// </summary>
        private async Task<bool> IsObjectiveTombstonedAsync(string id, CancellationToken token)
        {
            List<ArmadaEvent> events = await _Database.Events.EnumerateByEntityAsync("objective", id, 5000, token).ConfigureAwait(false);
            return events.Any(item =>
                String.Equals(item.EntityType, "objective", StringComparison.OrdinalIgnoreCase)
                && String.Equals(item.EventType, DeletedEventType, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// Remove any deletion tombstones for an objective id (unscoped) after a deliberate (re)persist.
        /// </summary>
        private async Task ClearTombstoneAsync(string id, CancellationToken token)
        {
            List<ArmadaEvent> events = await _Database.Events.EnumerateByEntityAsync("objective", id, 5000, token).ConfigureAwait(false);
            foreach (ArmadaEvent tombstone in events.Where(item =>
                String.Equals(item.EntityType, "objective", StringComparison.OrdinalIgnoreCase)
                && String.Equals(item.EventType, DeletedEventType, StringComparison.OrdinalIgnoreCase)))
            {
                await _Database.Events.DeleteAsync(tombstone.Id, token).ConfigureAwait(false);
            }
        }

        private async Task<Objective> PersistLinkedObjectiveAsync(AuthContext auth, Objective objective, CancellationToken token)
        {
            objective.LastUpdateUtc = DateTime.UtcNow;
            SanitizeObjective(objective);
            // Link-time path: the incident ids here are pre-existing state, not caller input. A stale
            // one must not abort attaching a voyage/mission/check -- that surfaced as a generic
            // internal error AFTER the voyage had already been created and dispatched.
            await ValidateLinksAsync(auth, objective, token, tolerateDanglingIncidents: true).ConfigureAwait(false);
            ApplyLifecycleTimestamps(objective);
            await PersistObjectiveAsync(auth, objective, token).ConfigureAwait(false);
            OnObjectiveChanged?.Invoke(objective);
            return objective;
        }

        private async Task AppendFleetForVesselAsync(AuthContext auth, Objective objective, string? vesselId, CancellationToken token)
        {
            string? normalizedVesselId = Normalize(vesselId);
            if (String.IsNullOrWhiteSpace(normalizedVesselId))
                return;

            Vessel? vessel = auth.IsAdmin
                ? await _Database.Vessels.ReadAsync(normalizedVesselId, token).ConfigureAwait(false)
                : auth.IsTenantAdmin
                    ? await _Database.Vessels.ReadAsync(auth.TenantId!, normalizedVesselId, token).ConfigureAwait(false)
                    : await _Database.Vessels.ReadAsync(auth.TenantId!, auth.UserId!, normalizedVesselId, token).ConfigureAwait(false);
            if (vessel == null)
                return;

            AddIfMissing(objective.FleetIds, vessel.FleetId);
        }

        private async Task<List<Mission>> ReadAccessibleMissionsForVoyageAsync(AuthContext auth, string voyageId, CancellationToken token)
        {
            if (auth.IsAdmin)
                return await _Database.Missions.EnumerateByVoyageAsync(voyageId, token).ConfigureAwait(false);
            if (auth.IsTenantAdmin)
                return await _Database.Missions.EnumerateByVoyageAsync(auth.TenantId!, voyageId, token).ConfigureAwait(false);

            List<Mission> tenantMissions = await _Database.Missions.EnumerateByVoyageAsync(auth.TenantId!, voyageId, token).ConfigureAwait(false);
            return tenantMissions
                .Where(mission => String.Equals(mission.UserId, auth.UserId, StringComparison.Ordinal))
                .ToList();
        }

        private static Objective? DeserializeObjective(ArmadaEvent snapshot)
        {
            if (String.IsNullOrWhiteSpace(snapshot.Payload))
                return null;

            try
            {
                Objective? objective = JsonSerializer.Deserialize<Objective>(snapshot.Payload, _JsonOptions);
                objective?.NormalizeTenancy();
                return objective;
            }
            catch
            {
                return null;
            }
        }

        private static Objective? ProjectLatestObjective(List<ArmadaEvent> snapshots)
        {
            ArmadaEvent? latest = snapshots
                .Where(item => String.Equals(item.EventType, "objective.snapshot", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(item => item.CreatedUtc)
                .FirstOrDefault();
            if (latest == null)
                return null;

            return DeserializeObjective(latest);
        }

        private static void ApplyLifecycleTimestamps(Objective objective, ObjectiveStatusEnum? priorStatus = null)
        {
            if (objective.Status == ObjectiveStatusEnum.Completed)
            {
                if (priorStatus.HasValue && priorStatus.Value != ObjectiveStatusEnum.Completed)
                    objective.CompletedUtc = DateTime.UtcNow;
                else
                    objective.CompletedUtc ??= DateTime.UtcNow;
            }
            else
            {
                if (priorStatus == ObjectiveStatusEnum.Completed)
                    objective.CompletedUtc = null;
                if (objective.Status == ObjectiveStatusEnum.Cancelled)
                    objective.CompletedUtc ??= DateTime.UtcNow;
            }
        }

        private static void PromoteStatus(Objective objective, ObjectiveStatusEnum targetStatus)
        {
            if (objective.Status == ObjectiveStatusEnum.Blocked
                || objective.Status == ObjectiveStatusEnum.Cancelled
                || objective.Status == ObjectiveStatusEnum.Completed)
                return;

            if ((int)objective.Status < (int)targetStatus)
                objective.Status = targetStatus;
        }

        private static void AddIfMissing(List<string> values, string? value)
        {
            string? normalized = Normalize(value);
            if (String.IsNullOrWhiteSpace(normalized))
                return;

            if (!values.Contains(normalized, StringComparer.OrdinalIgnoreCase))
                values.Add(normalized);
        }

        private static CheckRunQuery BuildCheckRunScopeQuery(AuthContext auth)
        {
            CheckRunQuery query = new CheckRunQuery();
            if (!auth.IsAdmin)
            {
                query.TenantId = auth.TenantId;
                if (!auth.IsTenantAdmin)
                    query.UserId = auth.UserId;
            }

            return query;
        }

        private static ReleaseQuery BuildReleaseScopeQuery(AuthContext auth)
        {
            ReleaseQuery query = new ReleaseQuery();
            if (!auth.IsAdmin)
            {
                query.TenantId = auth.TenantId;
                if (!auth.IsTenantAdmin)
                    query.UserId = auth.UserId;
            }

            return query;
        }

        private static DeploymentQuery BuildDeploymentScopeQuery(AuthContext auth)
        {
            DeploymentQuery query = new DeploymentQuery();
            if (!auth.IsAdmin)
            {
                query.TenantId = auth.TenantId;
                if (!auth.IsTenantAdmin)
                    query.UserId = auth.UserId;
            }

            return query;
        }

        private async Task<int> ResolveRankAsync(AuthContext auth, int? requestedRank, CancellationToken token)
        {
            if (requestedRank.HasValue)
                return requestedRank.Value;

            List<Objective> existing = await ReadAllObjectivesAsync(auth, token).ConfigureAwait(false);
            return existing.Count == 0 ? 0 : existing.Max(item => item.Rank) + 1;
        }

        private static void SanitizeObjective(Objective objective)
        {
            objective.Description = Normalize(objective.Description);
            objective.Category = Normalize(objective.Category);
            objective.Owner = Normalize(objective.Owner);
            objective.TargetVersion = Normalize(objective.TargetVersion);
            objective.ParentObjectiveId = Normalize(objective.ParentObjectiveId);
            objective.RefinementSummary = Normalize(objective.RefinementSummary);
            objective.SuggestedPipelineId = Normalize(objective.SuggestedPipelineId);
            objective.SourceProvider = Normalize(objective.SourceProvider);
            objective.SourceType = Normalize(objective.SourceType);
            objective.SourceId = Normalize(objective.SourceId);
            objective.SourceUrl = Normalize(objective.SourceUrl);
            objective.Tags = DistinctNormalized(objective.Tags);
            objective.AcceptanceCriteria = DistinctNormalized(objective.AcceptanceCriteria);
            objective.NonGoals = DistinctNormalized(objective.NonGoals);
            objective.RolloutConstraints = DistinctNormalized(objective.RolloutConstraints);
            objective.EvidenceLinks = DistinctNormalized(objective.EvidenceLinks);
            objective.FleetIds = DistinctNormalized(objective.FleetIds);
            objective.VesselIds = DistinctNormalized(objective.VesselIds);
            objective.PlanningSessionIds = DistinctNormalized(objective.PlanningSessionIds);
            objective.RefinementSessionIds = DistinctNormalized(objective.RefinementSessionIds);
            objective.VoyageIds = DistinctNormalized(objective.VoyageIds);
            objective.MissionIds = DistinctNormalized(objective.MissionIds);
            objective.CheckRunIds = DistinctNormalized(objective.CheckRunIds);
            objective.ReleaseIds = DistinctNormalized(objective.ReleaseIds);
            objective.DeploymentIds = DistinctNormalized(objective.DeploymentIds);
            objective.IncidentIds = DistinctNormalized(objective.IncidentIds);
            objective.BlockedByObjectiveIds = DistinctNormalized(objective.BlockedByObjectiveIds);
            objective.SuggestedPlaybooks = DistinctPlaybooks(objective.SuggestedPlaybooks);
            SanitizePreparation(objective);
        }

        private static void SanitizePreparation(Objective objective)
        {
            objective.Preparation ??= new ObjectivePreparation();
            objective.Preparation.Source = SanitizePreparationAnchor(objective.Preparation.Source);
            objective.Preparation.Target = SanitizePreparationAnchor(objective.Preparation.Target);
            string? gateSourceError = WorkflowGateInputs.ValidateSources(objective.Preparation.GateInputSources);
            if (gateSourceError != null) throw new InvalidOperationException(gateSourceError);
            objective.Preparation.GateInputSources ??= new List<ObjectiveGateInputSources>();
            foreach (ObjectiveGateInputSources mapping in objective.Preparation.GateInputSources)
            {
                mapping.InputPath = WorkflowGateInputs.Normalize(new[] { mapping.InputPath })[0];
                mapping.SourcePaths = WorkflowGateInputs.Normalize(mapping.SourcePaths);
            }
            objective.Preparation.Claims ??= new List<ObjectivePreparationClaim>();
            objective.Preparation.RequiredClaimKinds ??= new List<ObjectivePreparationClaimKindEnum>();
            objective.Preparation.RequiredClaimKinds = objective.Preparation.RequiredClaimKinds.Distinct().ToList();
            if (objective.Preparation.RequiredClaimKinds.Any(kind => !Enum.IsDefined(kind)))
                throw new InvalidOperationException("Objective preparation contains an invalid required claim kind.");
            objective.Preparation.RequiredSiblingInputs ??= new List<ObjectivePreparationSiblingInput>();
            if (objective.Preparation.RequiredSiblingInputs.Count > _MaxPreparationSiblingInputs)
                throw new InvalidOperationException("Objective preparation cannot contain more than " + _MaxPreparationSiblingInputs + " required sibling inputs.");
            foreach (ObjectivePreparationSiblingInput sibling in objective.Preparation.RequiredSiblingInputs)
            {
                if (sibling == null)
                    throw new InvalidOperationException("Objective preparation sibling inputs cannot contain null entries.");
                sibling.VesselRef = Normalize(sibling.VesselRef)
                    ?? throw new InvalidOperationException("Each objective preparation sibling input must have a vessel reference.");
                sibling.RelativePath = Normalize(sibling.RelativePath)
                    ?? throw new InvalidOperationException("Each objective preparation sibling input must have a relative path.");
                EnsureMaximumLength(sibling.VesselRef, _MaxPreparationAnchorChars, "Objective preparation sibling vessel reference");
                EnsureMaximumLength(sibling.RelativePath, _MaxPreparationAnchorChars, "Objective preparation sibling relative path");
                sibling.RequiredArtifactPaths = DistinctNormalized(sibling.RequiredArtifactPaths);
                if (sibling.RequiredArtifactPaths.Count > _MaxPreparationEvidenceLinks)
                    throw new InvalidOperationException("Objective preparation sibling input cannot contain more than " + _MaxPreparationEvidenceLinks + " required artifact paths.");
                foreach (string artifactPath in sibling.RequiredArtifactPaths)
                    EnsureMaximumLength(artifactPath, _MaxPreparationValueChars, "Objective preparation sibling artifact path");
                sibling.PinnedCommit = Normalize(sibling.PinnedCommit);
                if (sibling.PinnedCommit != null)
                    EnsureMaximumLength(sibling.PinnedCommit, _MaxPreparationAnchorChars, "Objective preparation sibling pinned commit");
                if (sibling.ProvisionPinnedCommit && sibling.PinnedCommit == null)
                    throw new InvalidOperationException("Objective preparation sibling input " + sibling.RelativePath + " sets provisionPinnedCommit without a pinned commit.");
                if (sibling.LandBeforeSibling && !sibling.ProvisionPinnedCommit)
                    throw new InvalidOperationException("Objective preparation sibling input " + sibling.RelativePath + " sets landBeforeSibling without provisionPinnedCommit.");
            }

            SanitizeExecutionRequirements(objective.Preparation);
            SanitizeStageSkip(objective.Preparation);

            if (objective.Preparation.Claims.Count > _MaxPreparationClaims)
                throw new InvalidOperationException("Objective preparation cannot contain more than " + _MaxPreparationClaims + " claims.");

            HashSet<string> claimIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (ObjectivePreparationClaim claim in objective.Preparation.Claims)
            {
                if (claim == null)
                    throw new InvalidOperationException("Objective preparation claims cannot contain null entries.");

                claim.Id = Normalize(claim.Id) ?? throw new InvalidOperationException("Each objective preparation claim must have an id.");
                EnsureMaximumLength(claim.Id, _MaxPreparationIdChars, "Objective preparation claim id");
                if (!claimIds.Add(claim.Id))
                    throw new InvalidOperationException("Objective preparation claim ids must be unique: " + claim.Id + ".");

                claim.Text = Normalize(claim.Text) ?? throw new InvalidOperationException("Each objective preparation claim must have text.");
                EnsureMaximumLength(claim.Text, _MaxPreparationClaimTextChars, "Objective preparation claim text");

                if ((claim.DependsOn & ~(ObjectivePreparationDependencyEnum.Source | ObjectivePreparationDependencyEnum.Target)) != 0)
                    throw new InvalidOperationException("Objective preparation claim " + claim.Id + " has an invalid dependency value.");
                if (!Enum.IsDefined(claim.Kind))
                    throw new InvalidOperationException("Objective preparation claim " + claim.Id + " has an invalid kind value.");
                if (!Enum.IsDefined(claim.State))
                    throw new InvalidOperationException("Objective preparation claim " + claim.Id + " has an invalid state value.");

                claim.EvidenceLinks = DistinctNormalized(claim.EvidenceLinks);
                if (claim.EvidenceLinks.Count > _MaxPreparationEvidenceLinks)
                    throw new InvalidOperationException("Objective preparation claim " + claim.Id + " cannot contain more than " + _MaxPreparationEvidenceLinks + " evidence links.");
                foreach (string evidenceLink in claim.EvidenceLinks)
                    EnsureMaximumLength(evidenceLink, _MaxPreparationValueChars, "Objective preparation evidence link");

                claim.VerifiedUtc = claim.VerifiedUtc?.ToUniversalTime();
                claim.InvalidatedUtc = claim.InvalidatedUtc?.ToUniversalTime();
                claim.InvalidationReason = Normalize(claim.InvalidationReason);
                if (claim.InvalidationReason != null)
                    EnsureMaximumLength(claim.InvalidationReason, _MaxPreparationReasonChars, "Objective preparation invalidation reason");

                if (claim.State == ObjectivePreparationClaimStateEnum.Verified)
                {
                    claim.InvalidatedUtc = null;
                    claim.InvalidationReason = null;
                }

                bool unresolvedSource = (claim.DependsOn & ObjectivePreparationDependencyEnum.Source) != 0
                    && String.IsNullOrWhiteSpace(objective.Preparation.Source?.ResolvedCommit);
                bool unresolvedTarget = (claim.DependsOn & ObjectivePreparationDependencyEnum.Target) != 0
                    && String.IsNullOrWhiteSpace(objective.Preparation.Target?.ResolvedCommit);
                if (claim.State == ObjectivePreparationClaimStateEnum.Verified && (unresolvedSource || unresolvedTarget))
                {
                    claim.State = ObjectivePreparationClaimStateEnum.NeedsRecheck;
                    claim.InvalidatedUtc = DateTime.UtcNow;
                    claim.InvalidationReason = unresolvedSource && unresolvedTarget
                        ? "Source and target revisions are unresolved."
                        : unresolvedSource ? "Source revision is unresolved." : "Target revision is unresolved.";
                }
            }


            SanitizePreflight(objective.Preparation);

            if (objective.VesselIds.Count == 1
                && objective.Preparation.Target?.VesselId != null
                && !String.Equals(objective.VesselIds[0], objective.Preparation.Target.VesselId, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Objective preparation target vessel must match the objective dispatch vessel.");
        }

        private static void SanitizePreflight(ObjectivePreparation preparation)
        {
            preparation.Preflight ??= new ObjectivePreflight();
            preparation.Preflight.Questions ??= new List<ObjectivePreflightAnswer>();
            ObjectiveReviewRetry? retry = preparation.Preflight.ReviewRetry;
            if (retry != null)
            {
                EnsureMaximumLength(retry.JudgeMissionId, _MaxPreparationIdChars, "Review retry Judge");
                EnsureMaximumLength(retry.CandidateHash, 64, "Review retry candidate hash");
                EnsureMaximumLength(retry.InputHash, 64, "Review retry input hash");
                EnsureMaximumLength(retry.ChangedInput, _MaxPreparationClaimTextChars, "Review retry changed input");
                EnsureMaximumLength(retry.FindingsEvidence, _MaxPreparationClaimTextChars, "Review retry findings evidence");
            }

            HashSet<int> seen = new HashSet<int>();
            foreach (ObjectivePreflightAnswer answer in preparation.Preflight.Questions)
            {
                if (answer == null)
                    throw new InvalidOperationException("Objective preflight answers cannot contain null entries.");
                if (answer.Number < 1 || answer.Number > ObjectivePreflight.QuestionCount)
                    throw new InvalidOperationException("Objective preflight answers must number 1 to " + ObjectivePreflight.QuestionCount + ".");
                if (!seen.Add(answer.Number))
                    throw new InvalidOperationException("Objective preflight answers must not repeat question " + answer.Number + ".");
                if (!Enum.IsDefined(answer.Answer))
                    throw new InvalidOperationException("Objective preflight question " + answer.Number + " has an invalid answer value.");

                answer.Note = Normalize(answer.Note) ?? String.Empty;
                EnsureMaximumLength(answer.Note, _MaxPreparationClaimTextChars, "Objective preflight note");
                answer.AnsweredBy = Normalize(answer.AnsweredBy) ?? String.Empty;
                EnsureMaximumLength(answer.AnsweredBy, _MaxPreparationIdChars, "Objective preflight answered-by");
                answer.AnsweredUtc = answer.AnsweredUtc?.ToUniversalTime();
            }
        }

        private static ObjectivePreparationAnchor? SanitizePreparationAnchor(ObjectivePreparationAnchor? anchor)
        {
            if (anchor == null) return null;

            anchor.VesselId = Normalize(anchor.VesselId);
            anchor.Ref = Normalize(anchor.Ref);
            anchor.ResolvedCommit = Normalize(anchor.ResolvedCommit);
            if (anchor.VesselId != null) EnsureMaximumLength(anchor.VesselId, _MaxPreparationAnchorChars, "Objective preparation anchor vessel id");
            if (anchor.Ref != null) EnsureMaximumLength(anchor.Ref, _MaxPreparationAnchorChars, "Objective preparation anchor ref");
            if (anchor.ResolvedCommit != null) EnsureMaximumLength(anchor.ResolvedCommit, _MaxPreparationAnchorChars, "Objective preparation anchor commit");

            return anchor.VesselId == null && anchor.Ref == null && anchor.ResolvedCommit == null ? null : anchor;
        }

        private static void SanitizeStageSkip(ObjectivePreparation preparation)
        {
            StageSkipRequest? skip = preparation.StageSkip;
            if (skip == null) return;

            skip.Stages = DistinctNormalized(skip.Stages);
            if (skip.Stages.Count == 0)
            {
                preparation.StageSkip = null;
                return;
            }
            if (skip.Stages.Count > _MaxPreparationSiblingInputs)
                throw new InvalidOperationException("Objective stage skip cannot list more than " + _MaxPreparationSiblingInputs + " stages.");
            foreach (string stage in skip.Stages)
                EnsureMaximumLength(stage, _MaxPreparationIdChars, "Objective stage skip persona");

            // The Judge refusal is the same shared rule dispatch applies, checked here so a stored skip
            // that could never dispatch is refused when it is written.
            PipelineStageSkip.ValidateNamesOrThrow(skip);

            skip.Reason = Normalize(skip.Reason);
            if (skip.Reason != null) EnsureMaximumLength(skip.Reason, _MaxPreparationReasonChars, "Objective stage skip reason");
            skip.ConfirmedBy = Normalize(skip.ConfirmedBy);
            if (skip.ConfirmedBy != null) EnsureMaximumLength(skip.ConfirmedBy, _MaxPreparationIdChars, "Objective stage skip confirmed-by");
            skip.ConfirmedUtc = skip.ConfirmedUtc?.ToUniversalTime();
            skip.OperatorConfirmationId = Normalize(skip.OperatorConfirmationId);
            if (skip.OperatorConfirmationId != null) EnsureMaximumLength(skip.OperatorConfirmationId, _MaxPreparationIdChars, "Objective stage skip confirmation id");
        }

        private static void ApplyStageSkipConfirmation(
            AuthContext auth,
            ObjectivePreparation preparation,
            bool confirmStageSkip,
            StageSkipRequest? prior)
        {
            StageSkipRequest? skip = preparation.StageSkip;
            if (confirmStageSkip)
            {
                if (!StageSkipRequest.HasStages(skip))
                    throw new InvalidOperationException("confirmStageSkip requires a stageSkip with at least one stage.");

                if (!auth.IsAuthenticated
                    || !String.IsNullOrWhiteSpace(auth.MissionId)
                    || (!auth.IsAdmin && !auth.IsTenantAdmin)
                    || String.IsNullOrWhiteSpace(auth.UserId))
                {
                    throw new InvalidOperationException("Only an authenticated operator can confirm an objective stage skip.");
                }

                skip!.ConfirmedBy = NormalizeRequired(auth.UserId, nameof(auth.UserId));
                EnsureMaximumLength(skip.ConfirmedBy, _MaxPreparationIdChars, "Objective stage skip confirmed-by");
                skip.ConfirmedUtc = DateTime.UtcNow;
                skip.OperatorConfirmationId = Guid.NewGuid().ToString("N");
                skip.ConfirmationNotice = null;
                skip.DroppedConfirmation = null;
                return;
            }

            if (!StageSkipRequest.HasStages(skip)) return;

            if (prior != null && SameSemanticStageSkip(skip!, prior))
            {
                // A full-preparation round trip, including refinement's preserved value, carries no new
                // confirmation. Restore the persisted proof so inbound fields cannot forge or erase it.
                CopyConfirmationProof(prior, skip!);
                skip!.ConfirmationNotice = prior.ConfirmationNotice;
                skip.DroppedConfirmation = CopyConfirmedSkip(prior.DroppedConfirmation);
                return;
            }

            // The last confirmation an operator gave: the prior skip's own proof, or the copy kept when an
            // earlier write dropped it. Only persisted state is read, so inbound fields cannot forge it.
            StageSkipRequest? lastConfirmed = StageSkipRequest.HasTrustedConfirmation(prior)
                ? CopyConfirmedSkip(prior)
                : CopyConfirmedSkip(prior?.DroppedConfirmation);

            if (lastConfirmed != null && SameSemanticStageSkip(skip!, lastConfirmed))
            {
                // The write returns the skip to exactly what the operator confirmed, so that proof holds.
                CopyConfirmationProof(lastConfirmed, skip!);
                skip!.ConfirmationNotice = null;
                skip.DroppedConfirmation = null;
                return;
            }

            // A changed or new skip remains stored for review but cannot authorize dispatch until the
            // operator explicitly confirms it through confirmStageSkip. A dropped confirmation is named on
            // the stored skip, so the write that dropped it says so.
            skip!.ConfirmedBy = null;
            skip.ConfirmedUtc = null;
            skip.OperatorConfirmationId = null;
            skip.DroppedConfirmation = lastConfirmed;
            skip.ConfirmationNotice = lastConfirmed == null ? null : DescribeDroppedConfirmation(skip, lastConfirmed);
        }

        private static string DescribeDroppedConfirmation(StageSkipRequest skip, StageSkipRequest lastConfirmed)
        {
            HashSet<string> stages = (skip.Stages ?? new List<string>()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            bool stagesChanged = !stages.SetEquals(lastConfirmed.Stages ?? new List<string>());
            string changed = stagesChanged ? "the skipped stages" : "the reason";
            return "The operator confirmation of this stage skip ("
                + lastConfirmed.ConfirmedBy + ", "
                + lastConfirmed.ConfirmedUtc.GetValueOrDefault().ToString("u")
                + ") was dropped because a write changed " + changed
                + ". Dispatch does not apply the skip until it is confirmed again: write confirmStageSkip=true,"
                + " or write back the confirmed stages ["
                + String.Join(", ", lastConfirmed.Stages ?? new List<string>())
                + "] and reason, which restores that confirmation.";
        }

        private static void CopyConfirmationProof(StageSkipRequest source, StageSkipRequest target)
        {
            target.ConfirmedBy = source.ConfirmedBy;
            target.ConfirmedUtc = source.ConfirmedUtc;
            target.OperatorConfirmationId = source.OperatorConfirmationId;
        }

        private static StageSkipRequest? CopyConfirmedSkip(StageSkipRequest? skip)
        {
            if (!StageSkipRequest.HasTrustedConfirmation(skip)) return null;
            return new StageSkipRequest
            {
                Stages = skip!.Stages.ToList(),
                Reason = skip.Reason,
                ConfirmedBy = skip.ConfirmedBy,
                ConfirmedUtc = skip.ConfirmedUtc,
                OperatorConfirmationId = skip.OperatorConfirmationId
            };
        }

        private static StageSkipRequest? CopyStageSkip(StageSkipRequest? skip)
        {
            if (skip == null) return null;
            return new StageSkipRequest
            {
                Stages = skip.Stages?.ToList() ?? new List<string>(),
                Reason = skip.Reason,
                ConfirmedBy = skip.ConfirmedBy,
                ConfirmedUtc = skip.ConfirmedUtc,
                OperatorConfirmationId = skip.OperatorConfirmationId,
                ConfirmationNotice = skip.ConfirmationNotice,
                DroppedConfirmation = CopyConfirmedSkip(skip.DroppedConfirmation)
            };
        }

        private static bool SameSemanticStageSkip(StageSkipRequest left, StageSkipRequest right)
        {
            HashSet<string> leftStages = (left.Stages ?? new List<string>())
                .Where(stage => !String.IsNullOrWhiteSpace(stage))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            HashSet<string> rightStages = (right.Stages ?? new List<string>())
                .Where(stage => !String.IsNullOrWhiteSpace(stage))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            return leftStages.SetEquals(rightStages)
                && String.Equals(left.Reason, right.Reason, StringComparison.Ordinal);
        }

        private static void SanitizeExecutionRequirements(ObjectivePreparation preparation)
        {
            ObjectiveExecutionRequirements? requirements = preparation.ExecutionRequirements;
            if (requirements == null) return;

            requirements.OperatingSystem = NormalizeChoice(requirements.OperatingSystem, _ExecutionOperatingSystems, "operating system");
            requirements.IsolationBoundary = NormalizeChoice(requirements.IsolationBoundary, _ExecutionIsolationBoundaries, "isolation boundary");

            requirements.Architecture = Normalize(requirements.Architecture);
            if (requirements.Architecture != null)
                EnsureMaximumLength(requirements.Architecture, _MaxExecutionNameChars, "Objective execution architecture");

            requirements.Executables = DistinctNormalized(requirements.Executables);
            requirements.DependencyPaths = DistinctNormalized(requirements.DependencyPaths);
            if (requirements.Executables.Count > _MaxPreparationSiblingInputs)
                throw new InvalidOperationException("Objective execution requirements cannot list more than " + _MaxPreparationSiblingInputs + " executables.");
            if (requirements.DependencyPaths.Count > _MaxPreparationSiblingInputs)
                throw new InvalidOperationException("Objective execution requirements cannot list more than " + _MaxPreparationSiblingInputs + " dependency paths.");
            foreach (string executable in requirements.Executables)
                EnsureMaximumLength(executable, _MaxPreparationAnchorChars, "Objective execution executable");
            foreach (string dependency in requirements.DependencyPaths)
                EnsureMaximumLength(dependency, _MaxPreparationValueChars, "Objective execution dependency path");

            // A licensed context is recorded by name so preview can check availability. A value that is not
            // a short identifier is refused outright: it is how a license key or credential would arrive.
            requirements.LicensedContext = Normalize(requirements.LicensedContext);
            if (requirements.LicensedContext != null
                && !System.Text.RegularExpressions.Regex.IsMatch(requirements.LicensedContext, "^[A-Za-z0-9._-]{1," + _MaxExecutionNameChars + "}$"))
            {
                throw new InvalidOperationException("Objective execution licensed context must be a short name (letters, digits, dot, dash, underscore); never record license material or credentials.");
            }

            if (!requirements.HasAny) preparation.ExecutionRequirements = null;
        }

        private static string? NormalizeChoice(string? value, string[] choices, string label)
        {
            string? normalized = Normalize(value);
            if (normalized == null) return null;
            string? match = choices.FirstOrDefault(choice => String.Equals(choice, normalized, StringComparison.OrdinalIgnoreCase));
            return match ?? throw new InvalidOperationException("Objective execution " + label + " must be one of " + String.Join(", ", choices) + ".");
        }

        private static readonly string[] _ExecutionOperatingSystems = { "Linux", "Windows", "MacOS" };
        private static readonly string[] _ExecutionIsolationBoundaries = { "Container", "Host" };
        private const int _MaxExecutionNameChars = 64;

        private static void EnsureMaximumLength(string value, int maximum, string fieldName)
        {
            if (value.Length > maximum)
                throw new InvalidOperationException(fieldName + " cannot exceed " + maximum + " characters.");
        }

        private static ObjectivePreparationAnchor? CopyAnchor(ObjectivePreparationAnchor? anchor)
        {
            if (anchor == null) return null;
            return new ObjectivePreparationAnchor
            {
                VesselId = anchor.VesselId,
                Ref = anchor.Ref,
                ResolvedCommit = anchor.ResolvedCommit
            };
        }

        private static bool AnchorsEqual(ObjectivePreparationAnchor? left, ObjectivePreparationAnchor? right)
        {
            if (ReferenceEquals(left, right)) return true;
            if (left == null || right == null) return false;
            return String.Equals(left.VesselId, right.VesselId, StringComparison.OrdinalIgnoreCase)
                && String.Equals(left.Ref, right.Ref, StringComparison.Ordinal)
                && String.Equals(left.ResolvedCommit, right.ResolvedCommit, StringComparison.OrdinalIgnoreCase);
        }

        // Paths a commit move changed on the same vessel when both revisions are full 40-character commits and
        // the whole change was read. Null means the move cannot be compared path by path, and every dependent
        // claim is invalidated as before.
        private async Task<IReadOnlyList<string>?> ReadAnchorMovePathsAsync(
            AuthContext auth,
            ObjectivePreparationAnchor? prior,
            ObjectivePreparationAnchor? current,
            CancellationToken token)
        {
            if (AnchorChanges == null || prior == null || current == null) return null;
            if (String.IsNullOrWhiteSpace(prior.VesselId)
                || !String.Equals(prior.VesselId, current.VesselId, StringComparison.OrdinalIgnoreCase)
                || String.IsNullOrWhiteSpace(prior.Ref)
                || String.IsNullOrWhiteSpace(current.Ref))
                return null;
            if (!PreparationAnchorChangeReader.IsFullCommit(prior.ResolvedCommit)
                || !PreparationAnchorChangeReader.IsFullCommit(current.ResolvedCommit))
                return null;

            try
            {
                Vessel? vessel = await ReadAnchorVesselAsync(auth, prior.VesselId, token).ConfigureAwait(false);
                if (vessel == null) return null;
                return await AnchorChanges.ReadChangedPathsAsync(vessel, prior.ResolvedCommit, current.ResolvedCommit, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _Logging?.Warn(_Header + "preparation anchor move could not be compared, so every dependent claim needs a recheck: " + ex.Message);
                return null;
            }
        }

        private async Task<IReadOnlyList<string>?> ReadTargetMovePathsAsync(
            AuthContext auth,
            Objective objective,
            ObjectivePreparationAnchor? priorTargetAnchor,
            ObjectivePreparationAnchor? currentTargetAnchor,
            string? priorStartFromRef,
            string? currentStartFromRef,
            bool targetAnchorChanged,
            bool startRefChanged,
            bool preparationSupplied,
            CancellationToken token)
        {
            if (AnchorChanges == null) return null;
            if (!startRefChanged)
                return await ReadAnchorMovePathsAsync(auth, priorTargetAnchor, currentTargetAnchor, token).ConfigureAwait(false);

            try
            {
                string? vesselId = objective.VesselIds.Count == 1
                    ? objective.VesselIds[0]
                    : (currentTargetAnchor?.VesselId ?? priorTargetAnchor?.VesselId);
                Vessel? vessel = await ReadAnchorVesselAsync(auth, vesselId, token).ConfigureAwait(false);
                if (vessel == null) return null;

                string? fromCommit = null;
                if (!String.IsNullOrWhiteSpace(priorStartFromRef))
                {
                    fromCommit = await AnchorChanges.ResolveCommitAsync(vessel, priorStartFromRef, token).ConfigureAwait(false)
                        ?? (PreparationAnchorChangeReader.IsFullCommit(priorStartFromRef) ? priorStartFromRef!.Trim() : null);
                }
                else if (priorTargetAnchor != null
                    && VesselMatches(priorTargetAnchor.VesselId, vessel)
                    && PreparationAnchorChangeReader.IsFullCommit(priorTargetAnchor.ResolvedCommit))
                {
                    fromCommit = priorTargetAnchor.ResolvedCommit!.Trim();
                }

                string? toCommit = null;
                if (!String.IsNullOrWhiteSpace(currentStartFromRef))
                {
                    toCommit = await AnchorChanges.ResolveCommitAsync(vessel, currentStartFromRef, token).ConfigureAwait(false);
                }
                else if (currentTargetAnchor != null
                    && VesselMatches(currentTargetAnchor.VesselId, vessel)
                    && PreparationAnchorChangeReader.IsFullCommit(currentTargetAnchor.ResolvedCommit))
                {
                    toCommit = currentTargetAnchor.ResolvedCommit!.Trim();
                }

                if (!PreparationAnchorChangeReader.IsFullCommit(fromCommit)
                    || !PreparationAnchorChangeReader.IsFullCommit(toCommit))
                    return null;

                IReadOnlyList<string>? startMovedPaths = await AnchorChanges
                    .ReadChangedPathsAsync(vessel, fromCommit, toCommit, token)
                    .ConfigureAwait(false);
                if (startMovedPaths == null) return null;

                if (!preparationSupplied
                    && currentTargetAnchor != null
                    && VesselMatches(currentTargetAnchor.VesselId, vessel)
                    && String.Equals(currentTargetAnchor.ResolvedCommit, fromCommit, StringComparison.OrdinalIgnoreCase)
                    && !String.IsNullOrWhiteSpace(currentStartFromRef))
                {
                    if (String.Equals(currentTargetAnchor.Ref, fromCommit, StringComparison.OrdinalIgnoreCase))
                        currentTargetAnchor.Ref = currentStartFromRef!.Trim();
                    currentTargetAnchor.ResolvedCommit = toCommit;
                }

                if (!targetAnchorChanged)
                    return startMovedPaths;

                IReadOnlyList<string>? anchorMovedPaths = await ReadAnchorMovePathsAsync(
                    auth, priorTargetAnchor, currentTargetAnchor, token).ConfigureAwait(false);
                if (anchorMovedPaths == null) return null;

                return startMovedPaths
                    .Concat(anchorMovedPaths)
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _Logging?.Warn(_Header + "target start-ref move could not be compared, so every dependent claim needs a recheck: " + ex.Message);
                return null;
            }
        }

        private async Task<Vessel?> ReadAnchorVesselAsync(
            AuthContext auth,
            string? vesselRef,
            CancellationToken token)
        {
            if (String.IsNullOrWhiteSpace(vesselRef)) return null;
            string trimmed = vesselRef!.Trim();
            Vessel? byId = auth.IsAdmin
                ? await _Database.Vessels.ReadAsync(trimmed, token).ConfigureAwait(false)
                : String.IsNullOrWhiteSpace(auth.TenantId)
                    ? null
                    : auth.IsTenantAdmin
                        ? await _Database.Vessels.ReadAsync(auth.TenantId!, trimmed, token).ConfigureAwait(false)
                        : String.IsNullOrWhiteSpace(auth.UserId)
                            ? null
                            : await _Database.Vessels.ReadAsync(auth.TenantId!, auth.UserId!, trimmed, token).ConfigureAwait(false);
            if (byId != null) return byId;

            Vessel? byName = await _Database.Vessels.ReadByNameAsync(trimmed, token).ConfigureAwait(false);
            if (byName != null && (auth.IsAdmin || Armada.Core.Authorization.OwnershipPolicy.SameTenant(byName.TenantId, auth.TenantId)))
                return byName;
            return null;
        }

        private static bool VesselMatches(string? vesselRef, Vessel vessel)
        {
            if (String.IsNullOrWhiteSpace(vesselRef) || vessel == null) return false;
            string trimmed = vesselRef!.Trim();
            return String.Equals(trimmed, vessel.Id, StringComparison.OrdinalIgnoreCase)
                || (!String.IsNullOrWhiteSpace(vessel.Name)
                    && String.Equals(trimmed, vessel.Name, StringComparison.OrdinalIgnoreCase));
        }

        private async Task PropagateCompletedObjectiveCommitAsync(
            AuthContext auth,
            Objective completed,
            CancellationToken token)
        {
            if (completed == null || completed.VesselIds.Count != 1) return;

            try
            {
                Vessel? producerVessel = await ReadAnchorVesselAsync(auth, completed.VesselIds[0], token).ConfigureAwait(false);
                if (producerVessel == null) return;

                string? landedCommit = await ResolveCompletedObjectiveCommitAsync(auth, completed, producerVessel, token).ConfigureAwait(false);
                if (!PreparationAnchorChangeReader.IsFullCommit(landedCommit)) return;

                List<Objective> allObjectives = await ReadAllObjectivesAsync(auth, token).ConfigureAwait(false);
                foreach (Objective dependent in allObjectives)
                {
                    if (dependent == null || String.Equals(dependent.Id, completed.Id, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (dependent.Status == ObjectiveStatusEnum.Completed || dependent.Status == ObjectiveStatusEnum.Cancelled)
                        continue;
                    if (dependent.BlockedByObjectiveIds == null
                        || !dependent.BlockedByObjectiveIds.Contains(completed.Id, StringComparer.OrdinalIgnoreCase))
                        continue;

                    try
                    {
                        ObjectivePreparation nextPrep = JsonSerializer.Deserialize<ObjectivePreparation>(
                            JsonSerializer.Serialize(dependent.Preparation ?? new ObjectivePreparation(), _JsonOptions),
                            _JsonOptions) ?? new ObjectivePreparation();
                        string? nextStartFromRef = dependent.StartFromRef;
                        bool changed = false;

                        if (nextPrep.Source != null
                            && VesselMatches(nextPrep.Source.VesselId, producerVessel)
                            && PreparationAnchorChangeReader.IsFullCommit(nextPrep.Source.ResolvedCommit)
                            && !String.Equals(nextPrep.Source.ResolvedCommit, landedCommit, StringComparison.OrdinalIgnoreCase)
                            && await IsAncestorOrUncheckedAsync(producerVessel, nextPrep.Source.ResolvedCommit, landedCommit!, token).ConfigureAwait(false))
                        {
                            string oldSourceCommit = nextPrep.Source.ResolvedCommit!;
                            if (PreparationAnchorChangeReader.IsFullCommit(nextPrep.Source.Ref)
                                && String.Equals(nextPrep.Source.Ref, oldSourceCommit, StringComparison.OrdinalIgnoreCase))
                            {
                                nextPrep.Source.Ref = landedCommit;
                            }
                            nextPrep.Source.ResolvedCommit = landedCommit;
                            changed = true;
                        }

                        foreach (ObjectivePreparationSiblingInput sibling in nextPrep.RequiredSiblingInputs ?? new List<ObjectivePreparationSiblingInput>())
                        {
                            if (sibling == null || sibling.ProvisionPinnedCommit || !VesselMatches(sibling.VesselRef, producerVessel))
                                continue;
                            if (!PreparationAnchorChangeReader.IsFullCommit(sibling.PinnedCommit)
                                || String.Equals(sibling.PinnedCommit, landedCommit, StringComparison.OrdinalIgnoreCase))
                                continue;
                            if (!await IsAncestorOrUncheckedAsync(producerVessel, sibling.PinnedCommit, landedCommit!, token).ConfigureAwait(false))
                                continue;

                            sibling.PinnedCommit = landedCommit;
                            changed = true;
                        }

                        if (dependent.VesselIds.Count == 1 && VesselMatches(dependent.VesselIds[0], producerVessel))
                        {
                            if (nextPrep.Target != null
                                && VesselMatches(nextPrep.Target.VesselId, producerVessel)
                                && PreparationAnchorChangeReader.IsFullCommit(nextPrep.Target.ResolvedCommit)
                                && !String.Equals(nextPrep.Target.ResolvedCommit, landedCommit, StringComparison.OrdinalIgnoreCase)
                                && await IsAncestorOrUncheckedAsync(producerVessel, nextPrep.Target.ResolvedCommit, landedCommit!, token).ConfigureAwait(false))
                            {
                                string oldTargetCommit = nextPrep.Target.ResolvedCommit!;
                                if (PreparationAnchorChangeReader.IsFullCommit(nextPrep.Target.Ref)
                                    && String.Equals(nextPrep.Target.Ref, oldTargetCommit, StringComparison.OrdinalIgnoreCase))
                                {
                                    nextPrep.Target.Ref = landedCommit;
                                }
                                nextPrep.Target.ResolvedCommit = landedCommit;
                                changed = true;
                            }

                            if (PreparationAnchorChangeReader.IsFullCommit(nextStartFromRef)
                                && !String.Equals(nextStartFromRef, landedCommit, StringComparison.OrdinalIgnoreCase)
                                && await IsAncestorOrUncheckedAsync(producerVessel, nextStartFromRef, landedCommit!, token).ConfigureAwait(false))
                            {
                                nextStartFromRef = landedCommit;
                                changed = true;
                            }
                        }

                        if (!changed) continue;

                        ObjectiveUpsertRequest update = new ObjectiveUpsertRequest
                        {
                            Preparation = nextPrep
                        };
                        if (!String.Equals(nextStartFromRef, dependent.StartFromRef, StringComparison.Ordinal))
                            update.StartFromRef = nextStartFromRef;

                        await UpdateAsync(auth, dependent.Id, update, token).ConfigureAwait(false);
                    }
                    catch (Exception depEx) when (depEx is not OperationCanceledException)
                    {
                        _Logging?.Warn(_Header + "failed to propagate completed commit from objective " + completed.Id
                            + " to dependent objective " + dependent.Id + ": " + depEx.Message);
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _Logging?.Warn(_Header + "failed to evaluate completed objective commit propagation for " + completed.Id + ": " + ex.Message);
            }
        }

        private async Task<string?> ResolveCompletedObjectiveCommitAsync(
            AuthContext auth,
            Objective completed,
            Vessel producerVessel,
            CancellationToken token)
        {
            List<Mission> missions = new List<Mission>();
            foreach (string voyageId in completed.VoyageIds ?? new List<string>())
            {
                if (String.IsNullOrWhiteSpace(voyageId)) continue;
                List<Mission> voyageMissions = await ReadAccessibleMissionsForVoyageAsync(auth, voyageId, token).ConfigureAwait(false);
                missions.AddRange(voyageMissions);
            }
            foreach (string missionId in completed.MissionIds ?? new List<string>())
            {
                if (String.IsNullOrWhiteSpace(missionId)) continue;
                if (missions.Any(item => String.Equals(item.Id, missionId, StringComparison.OrdinalIgnoreCase))) continue;
                Mission? mission = await _Database.Missions.ReadAsync(missionId, token).ConfigureAwait(false);
                if (mission != null) missions.Add(mission);
            }

            string? missionCommit = missions
                .Where(item => item != null
                    && item.Status == MissionStatusEnum.Complete
                    && (String.IsNullOrWhiteSpace(item.VesselId) || VesselMatches(item.VesselId, producerVessel))
                    && PreparationAnchorChangeReader.IsFullCommit(item.CommitHash))
                .OrderByDescending(item => item.CompletedUtc ?? item.LastUpdateUtc)
                .Select(item => item.CommitHash!.Trim())
                .FirstOrDefault();

            string? evidenceCommit = null;
            foreach (string link in completed.EvidenceLinks ?? new List<string>())
            {
                if (String.IsNullOrWhiteSpace(link)) continue;
                System.Text.RegularExpressions.Match match = System.Text.RegularExpressions.Regex.Match(link, @"\b[0-9a-fA-F]{40}\b");
                if (match.Success)
                {
                    evidenceCommit = match.Value;
                    break;
                }
            }

            if (AnchorChanges != null)
            {
                string defaultBranch = !String.IsNullOrWhiteSpace(producerVessel.DefaultBranch) ? producerVessel.DefaultBranch : "main";
                string? branchTip = await AnchorChanges.ResolveCommitAsync(producerVessel, "refs/heads/" + defaultBranch, token).ConfigureAwait(false)
                    ?? await AnchorChanges.ResolveCommitAsync(producerVessel, defaultBranch, token).ConfigureAwait(false)
                    ?? await AnchorChanges.ResolveCommitAsync(producerVessel, "HEAD", token).ConfigureAwait(false);
                if (PreparationAnchorChangeReader.IsFullCommit(branchTip))
                {
                    if (missionCommit != null)
                    {
                        bool? isAncestor = await AnchorChanges.IsAncestorAsync(producerVessel, missionCommit, branchTip, token).ConfigureAwait(false);
                        return isAncestor == false ? null : branchTip;
                    }
                    if (evidenceCommit != null)
                    {
                        bool? isAncestor = await AnchorChanges.IsAncestorAsync(producerVessel, evidenceCommit, branchTip, token).ConfigureAwait(false);
                        if (isAncestor == true) return branchTip;
                    }
                    if (((completed.VoyageIds?.Count ?? 0) > 0 || (completed.MissionIds?.Count ?? 0) > 0)
                        && completed.Kind != ObjectiveKindEnum.Research)
                    {
                        return branchTip;
                    }
                }
            }

            return missionCommit ?? evidenceCommit;
        }

        private async Task<bool> IsAncestorOrUncheckedAsync(
            Vessel vessel,
            string? ancestorCommit,
            string descendantCommit,
            CancellationToken token)
        {
            if (AnchorChanges == null) return true;
            bool? isAncestor = await AnchorChanges.IsAncestorAsync(vessel, ancestorCommit, descendantCommit, token).ConfigureAwait(false);
            return isAncestor != false;
        }

        // A claim that depends on a changed anchor needs a recheck, unless the change is a branch move whose
        // changed paths were read in full and touch none of the paths the claim cites. A claim that cites no
        // path always needs a recheck, because nothing names what it rests on.
        private static void InvalidatePreparationClaims(
            ObjectivePreparation preparation,
            Dictionary<string, DateTime?> priorClaimVerification,
            bool sourceChanged,
            bool targetChanged,
            IReadOnlyList<string>? sourceMovedPaths,
            IReadOnlyList<string>? targetMovedPaths,
            DateTime invalidatedUtc)
        {
            if (!sourceChanged && !targetChanged) return;

            ObjectivePreparationDependencyEnum changed = ObjectivePreparationDependencyEnum.None;
            if (sourceChanged) changed |= ObjectivePreparationDependencyEnum.Source;
            if (targetChanged) changed |= ObjectivePreparationDependencyEnum.Target;

            foreach (ObjectivePreparationClaim claim in preparation.Claims)
            {
                if ((claim.DependsOn & changed) == 0) continue;
                if (!priorClaimVerification.TryGetValue(claim.Id, out DateTime? priorVerifiedUtc)) continue;
                bool explicitlyReverified = claim.State == ObjectivePreparationClaimStateEnum.Verified
                    && claim.VerifiedUtc.HasValue
                    && (!priorVerifiedUtc.HasValue || claim.VerifiedUtc.Value > priorVerifiedUtc.Value);
                if (explicitlyReverified) continue;

                bool sourceInvalidates = sourceChanged
                    && (claim.DependsOn & ObjectivePreparationDependencyEnum.Source) != 0
                    && !(sourceMovedPaths != null && PreparationAnchorChangeReader.ClaimUnaffected(claim, sourceMovedPaths));
                bool targetInvalidates = targetChanged
                    && (claim.DependsOn & ObjectivePreparationDependencyEnum.Target) != 0
                    && !(targetMovedPaths != null && PreparationAnchorChangeReader.ClaimUnaffected(claim, targetMovedPaths));
                if (!sourceInvalidates && !targetInvalidates) continue;

                string reason = sourceInvalidates && targetInvalidates
                    ? "Source and target preparation anchors changed."
                    : sourceInvalidates
                        ? "Source preparation anchor changed."
                        : "Target preparation anchor changed.";
                List<string> touched = TouchedClaimPaths(claim,
                    sourceInvalidates ? sourceMovedPaths : null,
                    targetInvalidates ? targetMovedPaths : null);
                if (touched.Count > 0)
                    reason += " The move changed cited path(s): " + String.Join(", ", touched.Take(5).Select(path => "`" + path + "`"))
                        + (touched.Count > 5 ? " and " + (touched.Count - 5) + " more" : String.Empty) + ".";
                claim.State = ObjectivePreparationClaimStateEnum.NeedsRecheck;
                claim.InvalidatedUtc = invalidatedUtc;
                claim.InvalidationReason = reason.Length > _MaxPreparationReasonChars ? reason.Substring(0, _MaxPreparationReasonChars) : reason;
            }
        }

        private static List<string> TouchedClaimPaths(
            ObjectivePreparationClaim claim,
            IReadOnlyList<string>? sourceMovedPaths,
            IReadOnlyList<string>? targetMovedPaths)
        {
            List<string> cited = PreparationAnchorChangeReader.ClaimPaths(claim, out bool _);
            return (sourceMovedPaths ?? new List<string>())
                .Concat(targetMovedPaths ?? new List<string>())
                .Where(changedPath => cited.Any(path => PreparationAnchorChangeReader.PathCovers(path, changedPath)))
                .Distinct(StringComparer.Ordinal)
                .ToList();
        }

        private static List<string> DistinctNormalized(IEnumerable<string>? values)
        {
            if (values == null) return new List<string>();
            return values
                .Select(Normalize)
                .Where(value => !String.IsNullOrWhiteSpace(value))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Cast<string>()
                .ToList();
        }

        private static List<SelectedPlaybook> DistinctPlaybooks(IEnumerable<SelectedPlaybook>? values)
        {
            if (values == null) return new List<SelectedPlaybook>();

            return values
                .Where(item => item != null && !String.IsNullOrWhiteSpace(item.PlaybookId))
                .Select(item => new SelectedPlaybook
                {
                    PlaybookId = Normalize(item.PlaybookId) ?? String.Empty,
                    DeliveryMode = item.DeliveryMode
                })
                .Where(item => !String.IsNullOrWhiteSpace(item.PlaybookId))
                .GroupBy(item => item.PlaybookId + "|" + item.DeliveryMode, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First())
                .ToList();
        }

        private static bool IsWriteRefusal(Exception ex)
        {
            return ex is InvalidOperationException || ex is ArgumentException;
        }

        private static RecordWriteResult<Objective> RefusalFor(Exception ex)
        {
            if (ex is ObjectiveNotFoundException) return RecordWriteResult<Objective>.NotFound(ex.Message);
            if (ex is ArgumentNullException missing && !String.IsNullOrEmpty(missing.ParamName))
                return RecordWriteResult<Objective>.Invalid(JsonNamingPolicy.CamelCase.ConvertName(missing.ParamName!) + " is required");
            return RecordWriteResult<Objective>.Invalid(ex.Message);
        }

        private static string NormalizeRequired(string? value, string paramName)
        {
            string? normalized = Normalize(value);
            if (String.IsNullOrWhiteSpace(normalized))
                throw new ArgumentNullException(paramName);
            return normalized;
        }

        private static string? Normalize(string? value)
        {
            return String.IsNullOrWhiteSpace(value) ? null : value.Trim();
        }

        private static bool ContainsIgnoreCase(string? text, string? fragment)
        {
            if (String.IsNullOrWhiteSpace(text) || String.IsNullOrWhiteSpace(fragment))
                return false;
            return text.Contains(fragment, StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsSnapshotNewer(ArmadaEvent candidate, ArmadaEvent existing)
        {
            if (candidate.CreatedUtc > existing.CreatedUtc)
                return true;
            if (candidate.CreatedUtc < existing.CreatedUtc)
                return false;

            string candidateId = candidate.Id ?? String.Empty;
            string existingId = existing.Id ?? String.Empty;
            return StringComparer.Ordinal.Compare(candidateId, existingId) > 0;
        }
    }
}
