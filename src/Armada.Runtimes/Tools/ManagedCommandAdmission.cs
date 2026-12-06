namespace Armada.Runtimes.Tools
{
    using System.Collections.Concurrent;
    using System.Diagnostics;
    using Armada.Core.Services;
    using Armada.Core.Database;

    /// <summary>Own a managed command permit through proven process and descendant stop, never through TTL alone.</summary>
    public sealed class ManagedCommandAdmission : IDisposable
    {
        private static readonly ConcurrentDictionary<string, ManagedCommandAdmission> Quarantined = new(StringComparer.Ordinal);
        private readonly object _Sync = new();
        private readonly IDisposable? _Permit;
        private string? _ContainmentId;
        private bool _Safe = true;
        private bool _ParentStopped;
        private bool _Disposed;
        private bool _Released;
        private string? _ReleaseProofEventId;
        private bool _TerminalCleanupCompleted;

        /// <summary>Dedicated quarantine identity. It is not a credential or permission to release the permit.</summary>
        public string Id { get; } = Guid.NewGuid().ToString("N");

        /// <summary>Own the trusted command permit; null preserves ordinary, non-opt-in command behavior.</summary>
        public ManagedCommandAdmission(IDisposable? permit) { _Permit = permit; }

        /// <summary>Tag this owned process family before the bounded runner starts it.</summary>
        public void Starting(ProcessStartInfo startInfo)
        {
            if (_Permit == null) return;
            lock (_Sync)
            {
                _ContainmentId = ContainmentMarker.Apply(startInfo);
                _Safe = false;
            }
        }

        /// <summary>Accept only the bounded runner's complete process, containment and pipe-drain proof.</summary>
        public bool Complete(BoundedProcessResult result)
        {
            if (_Permit == null) return true;
            lock (_Sync)
            {
                _ParentStopped = !result.StillRunningAfterKill && result.KillError == null;
                _Safe = _ParentStopped && result.ContainmentSweepError == null
                    && result.ContainmentUnreadableProcesses == 0 && !result.OutputDrainTimedOut;
                return _Safe;
            }
        }

        /// <summary>Release a proven stopped command, or retain its actual permit with no automatic expiry.</summary>
        public void Dispose()
        {
            lock (_Sync)
            {
                if (_Disposed) return;
                _Disposed = true;
                if (!_Safe)
                {
                    if (_Permit is IManagedCommandLeasePermit bound) bound.Quarantine(Id);
                    Quarantined.TryAdd(Id, this);
                    return;
                }
                _Permit?.Dispose();
                _Released = true;
            }
        }

        /// <summary>
        /// Trusted host recovery only: release a quarantined permit after its original parent was proven stopped
        /// and a fresh Linux sweep finds no marked descendant and no unreadable process. This is not a model tool,
        /// a timeout, or an automatic release. A sweep that signals any process requires another explicit proof pass.
        /// </summary>
        public static bool TryReleaseQuarantined(string id) => TryReleaseQuarantinedDetailed(id, out string refusal);

        /// <summary>Report conservative cleanup refusal without exposing process identities or weakening proof.</summary>
        public static bool TryReleaseQuarantinedDetailed(string id, out string refusal)
        {
            if (!Quarantined.TryGetValue(id, out ManagedCommandAdmission? admission))
            { refusal = "suite_lease_quarantine_not_found"; return false; }
            lock (admission._Sync)
            {
                if (!Inspect(admission, out refusal)) return false;
                return Release(admission, out refusal);
            }
        }

        /// <summary>Read only a real platform permit from this exact database owner, never a caller's owner claims.</summary>
        public static bool TryReadRecoveryOwner(string id, DatabaseDriver database, out IManagedCommandLeasePermit? owner,
            out bool released, out string? releaseProofEventId)
        {
            owner = null; released = false; releaseProofEventId = null;
            if (!Quarantined.TryGetValue(id, out ManagedCommandAdmission? admission)) return false;
            lock (admission._Sync)
            {
                if (admission._Permit is not IManagedCommandLeasePermit bound || !ReferenceEquals(bound.Database, database)) return false;
                owner = bound; released = admission._Released; releaseProofEventId = admission._ReleaseProofEventId;
                return true;
            }
        }

        /// <summary>Run fresh native proof without releasing the permit, so an operator can durably audit proof first.</summary>
        public static bool InspectRecovery(string id, DatabaseDriver database, out string refusal)
        {
            if (!TryReadRecoveryOwner(id, database, out IManagedCommandLeasePermit? owner, out bool released, out string? proof))
            { refusal = "suite_lease_quarantine_owner_unavailable"; return false; }
            if (!Quarantined.TryGetValue(id, out ManagedCommandAdmission? admission))
            { refusal = "suite_lease_quarantine_not_found"; return false; }
            lock (admission._Sync) return Inspect(admission, out refusal);
        }

        /// <summary>Release only after another fresh proof and bind the actual release to its supported proof event.</summary>
        public static bool RecoverForOperator(string id, DatabaseDriver database, string proofEventId, out string refusal)
        {
            if (String.IsNullOrWhiteSpace(proofEventId)
                || !TryReadRecoveryOwner(id, database, out IManagedCommandLeasePermit? owner, out bool released, out string? proof))
            { refusal = "suite_lease_quarantine_owner_unavailable"; return false; }
            if (!Quarantined.TryGetValue(id, out ManagedCommandAdmission? admission))
            { refusal = "suite_lease_quarantine_not_found"; return false; }
            lock (admission._Sync)
            {
                if (!TryReleaseQuarantinedDetailed(id, out refusal)) return false;
                admission._ReleaseProofEventId = proofEventId;
                return true;
            }
        }

        /// <summary>Read or record this released permit's exact completed terminal cleanup for completion-audit retries.</summary>
        public static bool TerminalCleanupRecorded(string id, DatabaseDriver database, string grantEventId, bool record = false)
        {
            if (!Quarantined.TryGetValue(id, out ManagedCommandAdmission? admission)) return false;
            lock (admission._Sync)
            {
                if (!admission._Released || admission._Permit is not IManagedCommandLeasePermit owner
                    || !ReferenceEquals(owner.Database, database) || owner.GrantEventId != grantEventId) return false;
                if (record) admission._TerminalCleanupCompleted = true;
                return admission._TerminalCleanupCompleted;
            }
        }

        /// <summary>Forget a released permit only after the operator's supported audit and cleanup have completed.</summary>
        public static void AcknowledgeRecovery(string id, DatabaseDriver database, string grantEventId)
        {
            if (!Quarantined.TryGetValue(id, out ManagedCommandAdmission? admission)) return;
            lock (admission._Sync)
                if (admission._Released && admission._Permit is IManagedCommandLeasePermit owner
                    && ReferenceEquals(owner.Database, database) && owner.GrantEventId == grantEventId)
                    Quarantined.TryRemove(id, out ManagedCommandAdmission? removed);
        }

        private static bool Inspect(ManagedCommandAdmission admission, out string refusal)
        {
            if (admission._Released || !admission._Disposed)
            { refusal = "suite_lease_quarantine_not_active"; return false; }
            if (!admission._ParentStopped)
            { refusal = "suite_lease_quarantine_parent_stop_unproven"; return false; }
            if (admission._ContainmentId == null || !ContainmentMarker.Supported)
            { refusal = "suite_lease_quarantine_host_containment_unsupported"; return false; }
            ContainmentSweepOutcome proof = ContainmentMarker.Sweep(admission._ContainmentId);
            if (proof.Error != null)
            { refusal = "suite_lease_quarantine_sweep_incomplete"; return false; }
            if (proof.Unreadable != 0)
            { refusal = "suite_lease_quarantine_unreadable_processes:" + proof.Unreadable; return false; }
            if (proof.Killed != 0)
            { refusal = "suite_lease_quarantine_signalled_descendants:" + proof.Killed; return false; }
            refusal = String.Empty; return true;
        }

        private static bool Release(ManagedCommandAdmission admission, out string refusal)
        {
            try { admission._Permit?.Dispose(); }
            catch { refusal = "suite_lease_quarantine_permit_release_failed"; return false; }
            admission._Released = true;
            if (admission._Permit is not IManagedCommandLeasePermit)
                Quarantined.TryRemove(admission.Id, out ManagedCommandAdmission? removed);
            refusal = String.Empty; return true;
        }
    }
}
