namespace Armada.Core.Services
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Threading;
    using System.Threading.Tasks;
    using Armada.Core.Models;

    /// <summary>
    /// Per-mission suite leases captains take before a full-suite run. The lease is the same host command
    /// slot and per-vessel suite slot the definition-of-done gate and armed checks use, so a captain check
    /// counts against those limits. A lease is released when the captain releases it, when the mission ends,
    /// or when the acquire is cancelled.
    /// </summary>
    public static class CaptainSuiteLeaseRegistry
    {
        #region Public-Members

        /// <summary>Event written when a captain starts waiting for a suite lease.</summary>
        public const string WaitEventType = "captain.suite_lease_wait";

        #endregion

        #region Private-Members

        private static readonly ConcurrentDictionary<string, HeldLease> _Held =
            new ConcurrentDictionary<string, HeldLease>(StringComparer.Ordinal);

        private static readonly ConcurrentDictionary<string, Lazy<Task<IDisposable>>> _InFlight =
            new ConcurrentDictionary<string, Lazy<Task<IDisposable>>>(StringComparer.Ordinal);

        private static readonly ConcurrentDictionary<string, CancellationTokenSource> _WaitCancels =
            new ConcurrentDictionary<string, CancellationTokenSource>(StringComparer.Ordinal);

        // Serializes a grant against a withdrawal, so a lease granted while its wait is being cancelled is
        // either recorded before the release reads it or returned to the host lock unrecorded.
        private static readonly object _GrantLock = new object();
        private static readonly Dictionary<string, int> _CommandPins = new(StringComparer.Ordinal);
        private static readonly Dictionary<string, string> _RevokedGenerations = new(StringComparer.Ordinal);
        private static readonly Dictionary<string, string> _DurableGenerations = new(StringComparer.Ordinal);
        private static readonly Dictionary<string, HashSet<string>> _CommandQuarantines = new(StringComparer.Ordinal);

        #endregion

        #region Public-Methods

        /// <summary>
        /// True when the mission is waiting for or holding a captain suite lease.
        /// </summary>
        /// <param name="missionId">Mission identifier.</param>
        /// <returns>True when the lease is active.</returns>
        public static bool IsActive(string? missionId)
        {
            if (String.IsNullOrWhiteSpace(missionId)) return false;
            return _WaitCancels.ContainsKey(missionId) || _Held.ContainsKey(missionId);
        }

        /// <summary>
        /// True when the mission is waiting for a suite lease and does not yet hold one.
        /// </summary>
        /// <param name="missionId">Mission identifier.</param>
        /// <returns>True when the mission is queued.</returns>
        public static bool IsWaiting(string? missionId)
        {
            if (String.IsNullOrWhiteSpace(missionId)) return false;
            return _WaitCancels.ContainsKey(missionId);
        }

        /// <summary>
        /// Acquire the suite lease for a mission. The request takes the vessel suite slot and then a host
        /// command slot. A second acquire for the same mission returns the held lease, or joins the wait
        /// already queued for it and so keeps that wait's place.
        /// </summary>
        /// <param name="missionId">Mission that holds the lease.</param>
        /// <param name="vesselKey">Vessel whose suite the captain will run.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The granted lease. Dispose it, or call <see cref="Release"/>, to free the slots.</returns>
        public static async Task<IDisposable> AcquireAsync(string missionId, string? vesselKey, CancellationToken token)
        {
            if (String.IsNullOrWhiteSpace(missionId)) throw new ArgumentException("A mission id is required.", nameof(missionId));
            string id = missionId.Trim();
            if (_Held.TryGetValue(id, out HeldLease? existing) && existing != null) return existing;

            // Two acquires for one mission share one wait: a second call must not take another vessel slot
            // behind the first, which would deadlock the mission against itself.
            Lazy<Task<IDisposable>> inflight = _InFlight.GetOrAdd(id, key =>
                new Lazy<Task<IDisposable>>(
                    () => AcquireCoreAsync(key, vesselKey, token),
                    LazyThreadSafetyMode.ExecutionAndPublication));
            try
            {
                return await inflight.Value.ConfigureAwait(false);
            }
            finally
            {
                _InFlight.TryRemove(new KeyValuePair<string, Lazy<Task<IDisposable>>>(id, inflight));
            }
        }

        private static async Task<IDisposable> AcquireCoreAsync(string missionId, string? vesselKey, CancellationToken token)
        {
            using (CancellationTokenSource wait = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                _WaitCancels[missionId] = wait;
                try
                {
                    IDisposable lease = await HostWideCommandLock.AcquireAsync(
                        missionId,
                        "captain suite lease for mission " + missionId,
                        vesselKey,
                        wait.Token).ConfigureAwait(false);
                    lock (_GrantLock)
                    {
                        if (wait.IsCancellationRequested)
                        {
                            lease.Dispose();
                            wait.Token.ThrowIfCancellationRequested();
                        }
                        HeldLease held = new HeldLease(missionId, lease);
                        _Held[missionId] = held;
                        return held;
                    }
                }
                finally
                {
                    _WaitCancels.TryRemove(new KeyValuePair<string, CancellationTokenSource>(missionId, wait));
                }
            }
        }

        /// <summary>True only for a granted host slot; a queued request is never execution authority.</summary>
        public static bool IsGranted(string missionId)
        {
            lock (_GrantLock) return _Held.TryGetValue(missionId, out HeldLease? held) && !held.Released;
        }

        /// <summary>Identity of the actual granted slot, not its queued request.</summary>
        public static string? GrantedGeneration(string missionId)
        {
            lock (_GrantLock) return _Held.TryGetValue(missionId, out HeldLease? held) && !held.Released ? held.Generation : null;
        }

        /// <summary>Remember only the exact physical generation whose supported durable grant was committed.</summary>
        public static void RememberDurableGrant(string missionId, string generation)
        {
            lock (_GrantLock)
            {
                if (!_Held.TryGetValue(missionId, out HeldLease? held) || held.Released || held.Generation != generation)
                    throw new InvalidOperationException("suite_lease_released");
                _DurableGenerations[missionId] = generation;
            }
        }

        /// <summary>Capture only this exact held object or queued request; later cleanup cannot revoke its replacement.</summary>
        public static Action CaptureRelease(string missionId, string? expectedGeneration = null)
        {
            HeldLease? held; CancellationTokenSource? wait = null; Lazy<Task<IDisposable>>? inflight = null;
            lock (_GrantLock)
            {
                _Held.TryGetValue(missionId, out held);
                if (expectedGeneration != null && held?.Generation != expectedGeneration) held = null;
                if (expectedGeneration == null)
                {
                    _WaitCancels.TryGetValue(missionId, out wait);
                    _InFlight.TryGetValue(missionId, out inflight);
                }
            }
            int completed = 0;
            return () =>
            {
                if (Interlocked.Exchange(ref completed, 1) != 0) return;
                lock (_GrantLock)
                {
                    if (wait != null && _WaitCancels.TryRemove(new KeyValuePair<string, CancellationTokenSource>(missionId, wait)))
                    {
                        if (inflight != null) _InFlight.TryRemove(new KeyValuePair<string, Lazy<Task<IDisposable>>>(missionId, inflight));
                        try { wait.Cancel(); } catch (ObjectDisposedException) { }
                    }
                    held?.Dispose();
                    if (inflight?.IsValueCreated == true && inflight.Value.IsCompletedSuccessfully)
                        inflight.Value.Result.Dispose();
                }
            };
        }

        /// <summary>Whether any current or revoked command still pins this mission's actual physical slot.</summary>
        public static bool HasPinnedCommands(string missionId)
        { lock (_GrantLock) return _CommandPins.TryGetValue(missionId, out int count) && count > 0; }

        /// <summary>Locally known exact generation for an explicit release, never new execution authority.</summary>
        public static string? KnownReleaseGeneration(string missionId)
        {
            lock (_GrantLock)
                return _Held.TryGetValue(missionId, out HeldLease? held) ? held.Generation
                    : _RevokedGenerations.TryGetValue(missionId, out string? revoked) ? revoked : null;
        }

        /// <summary>Forget only a durable generation whose release was acknowledged.</summary>
        public static void ForgetReleasedGeneration(string missionId, string generation)
        {
            lock (_GrantLock)
            {
                if (_RevokedGenerations.TryGetValue(missionId, out string? current) && current == generation) _RevokedGenerations.Remove(missionId);
                if (_DurableGenerations.TryGetValue(missionId, out string? durable) && durable == generation) _DurableGenerations.Remove(missionId);
            }
        }

        /// <summary>Block new commands of this exact generation while preserving its legitimate logical lease.</summary>
        public static void QuarantineCommand(string missionId, string generation, string quarantineId)
        {
            lock (_GrantLock)
            {
                string key = missionId + ":" + generation;
                if (!_CommandQuarantines.TryGetValue(key, out HashSet<string>? ids))
                    _CommandQuarantines[key] = ids = new(StringComparer.Ordinal);
                ids.Add(quarantineId);
            }
        }

        /// <summary>Clear only the recovered command's block; other pins and the captain grant remain unchanged.</summary>
        public static void ClearCommandQuarantine(string missionId, string generation, string quarantineId)
        {
            lock (_GrantLock)
            {
                string key = missionId + ":" + generation;
                if (!_CommandQuarantines.TryGetValue(key, out HashSet<string>? ids)) return;
                ids.Remove(quarantineId);
                if (ids.Count == 0) _CommandQuarantines.Remove(key);
            }
        }

        /// <summary>Whether this mission has any unresolved command cleanup fence, including a revoked generation.</summary>
        public static bool IsCommandQuarantined(string missionId)
        {
            lock (_GrantLock)
                return _CommandQuarantines.Keys.Any(key => key.StartsWith(missionId + ":", StringComparison.Ordinal));
        }

        /// <summary>Pin an already-granted physical host slot for a command; release revokes new pins immediately.</summary>
        public static IDisposable PinGranted(string missionId, string? expectedGeneration = null)
        {
            lock (_GrantLock)
            {
                if (!_Held.TryGetValue(missionId, out HeldLease? held) || held.Released
                    || expectedGeneration != null && held.Generation != expectedGeneration)
                    throw new InvalidOperationException(IsWaiting(missionId) ? "suite_lease_queued" : "suite_lease_not_granted");
                if (IsCommandQuarantined(missionId))
                    throw new InvalidOperationException("suite_lease_cleanup_quarantined");
                held.Pins++;
                _CommandPins.TryGetValue(missionId, out int count); _CommandPins[missionId] = count + 1;
                return new CommandPin(held);
            }
        }

        /// <summary>
        /// Release the suite lease this mission holds, if any.
        /// </summary>
        /// <param name="missionId">Mission identifier.</param>
        /// <param name="expectedGeneration">Optional exact grant generation to revoke.</param>
        /// <returns>True when a held lease was released.</returns>
        public static bool Release(string? missionId, string? expectedGeneration = null)
        {
            if (String.IsNullOrWhiteSpace(missionId)) return false;
            HeldLease? lease;
            lock (_GrantLock)
            {
                if (expectedGeneration != null && (!_Held.TryGetValue(missionId.Trim(), out HeldLease? current)
                    || current.Generation != expectedGeneration)) return false;
                if (!_Held.TryRemove(missionId.Trim(), out lease) || lease == null) return false;
            }
            lease.Dispose();
            return true;
        }

        /// <summary>
        /// Cancel the mission's queued acquire, if any, so it gives up its place and is never granted. The
        /// mission stops reading as waiting at once, and a later acquire starts a new request.
        /// </summary>
        /// <param name="missionId">Mission identifier.</param>
        /// <returns>True when a queued acquire was cancelled.</returns>
        public static bool CancelWait(string? missionId)
        {
            if (String.IsNullOrWhiteSpace(missionId)) return false;
            string id = missionId.Trim();
            lock (_GrantLock)
            {
                if (!_WaitCancels.TryRemove(id, out CancellationTokenSource? wait) || wait == null) return false;
                _InFlight.TryRemove(id, out Lazy<Task<IDisposable>>? _);
                try { wait.Cancel(); }
                catch (ObjectDisposedException) { return false; }
            }
            return true;
        }

        /// <summary>
        /// End the mission's lease when its captain process exits or the mission ends: a waiting acquire is
        /// cancelled and a held lease is released. A process that has exited can no longer run or release a
        /// suite, so a lease it kept would hold the vessel slot its own definition-of-done gate needs.
        /// </summary>
        /// <param name="missionId">Mission identifier.</param>
        public static void ReleaseForMission(string? missionId)
        {
            if (String.IsNullOrWhiteSpace(missionId)) return;
            CancelWait(missionId);
            Release(missionId);
        }

        /// <summary>
        /// Wait position for a mission that is queued for a vessel or host slot, or 0 when it is not waiting.
        /// </summary>
        /// <param name="missionId">Mission identifier.</param>
        /// <returns>The position, or 0.</returns>
        public static int ReadWaitPosition(string? missionId)
        {
            if (String.IsNullOrWhiteSpace(missionId)) return 0;
            HostSlotSnapshot snapshot = HostWideCommandLock.Snapshot();
            HostVesselWaiter? vesselWaiter = snapshot.FindVesselWaiter(missionId);
            if (vesselWaiter != null) return vesselWaiter.Position;
            HostSlotWaiter? hostWaiter = snapshot.FindWaiter(missionId);
            return hostWaiter?.Position ?? 0;
        }

        private sealed class HeldLease : IDisposable
        {
            internal readonly string MissionId;
            internal readonly string Generation = Guid.NewGuid().ToString("N");
            internal readonly IDisposable Slot;
            internal bool Released;
            internal int Pins;
            internal HeldLease(string missionId, IDisposable slot) { MissionId = missionId; Slot = slot; }
            public void Dispose()
            {
                lock (_GrantLock)
                {
                    if (Released) return;
                    Released = true;
                    if (_DurableGenerations.TryGetValue(MissionId, out string? durable) && durable == Generation)
                        _RevokedGenerations[MissionId] = Generation;
                    _Held.TryRemove(new KeyValuePair<string, HeldLease>(MissionId, this));
                    if (Pins == 0) Slot.Dispose();
                }
            }
        }

        private sealed class CommandPin : IDisposable
        {
            private HeldLease? _HeldLease;
            internal CommandPin(HeldLease held) { _HeldLease = held; }
            public void Dispose()
            {
                lock (_GrantLock)
                {
                    HeldLease? held = _HeldLease;
                    if (held == null) return;
                    _HeldLease = null;
                    held.Pins--;
                    int count = _CommandPins[held.MissionId] - 1;
                    if (count == 0) _CommandPins.Remove(held.MissionId); else _CommandPins[held.MissionId] = count;
                    if (held.Released && held.Pins == 0) held.Slot.Dispose();
                }
            }
        }

        #endregion
    }
}
