namespace Armada.Core.Services
{
    using System.Collections.Concurrent;
    using System.Diagnostics;
    using System.Runtime.InteropServices;
    using System.Security.Cryptography;
    using System.Text;
    using System.Text.Json;
    using Armada.Core.Database;
    using Armada.Core.Models;

    /// <summary>Linux-native declared admission. Physical flock and durable active markers fence TTL takeover.</summary>
    public sealed class ProfileResourceAdmission : IAsyncDisposable
    {
        private static readonly ConcurrentDictionary<string, ProfileResourceAdmission> Quarantined = new();
        private readonly DatabaseDriver _Database;
        private readonly WorkflowProfile? _Profile;
        private readonly CancellationTokenSource _Run;
        private readonly CancellationTokenSource _RenewStop = new();
        private readonly List<Resource> _Held = new();
        private readonly string? _MissionId;
        private readonly string? _GateOperationId;
        private readonly string? _CommandDigest;
        private readonly string _Attempt = Guid.NewGuid().ToString("N");
        private Task? _Renew;
        private bool _SafeToRelease = true;
        private bool _Disposed;
        private bool _OwnershipLost;
        internal static Action<string>? WaitStarted { get; set; }
        private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(60);

        private sealed class RootBinding
        {
            public string? RootIdentity { get; set; }
            public string? ResourceDigest { get; set; }
        }

        private sealed class Resource
        {
            internal string Name = String.Empty;
            internal string Marker = String.Empty;
            internal FileStream File = null!;
            internal bool MarkerCreated;
        }

        private ProfileResourceAdmission(DatabaseDriver database, WorkflowProfile? profile, CancellationToken token,
        string? missionId = null, string? gateOperationId = null, string? commandDigest = null)
        { _Database = database; _Profile = profile; _Run = CancellationTokenSource.CreateLinkedTokenSource(token);
            _MissionId = missionId; _GateOperationId = gateOperationId; _CommandDigest = commandDigest; }

        /// <summary>Actual admission wait, measured before native execution begins.</summary>
        public TimeSpan Wait { get; private set; }
        /// <summary>Dedicated declared-resource attempt identity, attached to native capture and durable events.</summary>
        public string? AttemptId => Declared ? _Attempt : null;
        /// <summary>True for a declared admission contract.</summary>
        public bool Declared => _Profile?.ResourceAdmission != null;
        /// <summary>Cancellation includes caller cancellation and lost durable ownership.</summary>
        public CancellationToken Token => _Run.Token;
        /// <summary>True when renewal failed; physical ownership still fences every other cooperating caller.</summary>
        public bool OwnershipLost => _OwnershipLost;
        /// <summary>Stable tenant-scoped resource identity; the same algorithm is used for durable and physical locks.</summary>
        public static string ResourceDigest(string tenantId, string resourceKey) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(tenantId + "\0" + resourceKey))).ToLowerInvariant();

        /// <summary>Acquire only after the native host slot, in deterministic ordinal resource order.</summary>
        public static async Task<ProfileResourceAdmission> AcquireAsync(DatabaseDriver database, WorkflowProfile? profile,
        string? directory, CancellationToken token, TimeSpan nativeQueue = default,
        string? missionId = null, string? gateOperationId = null, string? commandDigest = null)
        {
            ProfileResourceAdmissionDeclaration? declaration = ProfileResourceAdmissionDeclaration.Normalize(profile?.ResourceAdmission);
            if (declaration == null) return new ProfileResourceAdmission(database, profile, token);
            if (!OperatingSystem.IsLinux()) throw new InvalidOperationException("profile_admission_native_platform_unsupported");
            if (String.IsNullOrWhiteSpace(profile!.TenantId)) throw new InvalidOperationException("profile_admission_owner_unproven");
            if (String.IsNullOrEmpty(directory) || !Path.IsPathFullyQualified(directory))
            throw new InvalidOperationException("profile_admission_shared_directory_unconfigured");
            Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0
            || (File.GetUnixFileMode(directory) & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
            | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute)) != 0)
            throw new InvalidOperationException("profile_admission_shared_directory_not_private");
            string rootIdentityPath = Path.Combine(directory, ".root-identity");
            if (File.Exists(rootIdentityPath) && (File.GetAttributes(rootIdentityPath) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("profile_admission_root_identity_invalid");
            if (!File.Exists(rootIdentityPath))
            {
                try
                {
                    using (FileStream identity = new(rootIdentityPath, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write,
                        Share = FileShare.Read, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite }))
                    {
                        byte[] bytes = Encoding.UTF8.GetBytes(Guid.NewGuid().ToString("N")); identity.Write(bytes); identity.Flush(true);
                    }
                }
                catch (IOException) when (File.Exists(rootIdentityPath)) { }
            }
            string rootIdentity = File.ReadAllText(rootIdentityPath);
            if (rootIdentity.Length != 32 || rootIdentity.Any(c => !Uri.IsHexDigit(c)))
            throw new InvalidOperationException("profile_admission_root_identity_invalid");
            ProfileResourceAdmission lease = new(database, new WorkflowProfile { Id = profile.Id, TenantId = profile.TenantId,
                UserId = profile.UserId, VesselId = profile.VesselId, ResourceAdmission = declaration }, token, missionId, gateOperationId, commandDigest);
            using (CancellationTokenSource wait = CancellationTokenSource.CreateLinkedTokenSource(lease.Token))
            {
                wait.CancelAfter(TimeSpan.FromSeconds(declaration.WaitTimeoutSeconds));
                Stopwatch elapsed = Stopwatch.StartNew();
                try
                {
                    foreach (string key in declaration.ResourceKeys)
                    {
                        string digest = ResourceDigest(profile.TenantId!, key);
                        await BindRootAsync(database, profile, digest, rootIdentity, wait.Token).ConfigureAwait(false);
                        string path = Path.Combine(directory, digest + ".lock");
                        if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                        throw new InvalidOperationException("profile_admission_lock_symlink_refused");
                        // Native open avoids a FileStream share-mode lock being taken before our bounded
                        // flock loop. O_NOFOLLOW/close-on-exec/nonblocking prevent symlink and special-file waits.
                        int descriptor = NativeOpen(path, NativeOpenFlags(RuntimeInformation.ProcessArchitecture), 384);
                        if (descriptor < 0) throw new InvalidOperationException("profile_admission_lock_open_refused");
                        FileStream file = new(new Microsoft.Win32.SafeHandles.SafeFileHandle((IntPtr)descriptor, true), FileAccess.ReadWrite);
                        if (!file.CanSeek) { file.Dispose(); throw new InvalidOperationException("profile_admission_lock_not_regular"); }
                        bool acquired = false;
                        try
                        {
                            while (Flock(file.SafeFileHandle.DangerousGetHandle().ToInt32(), 2 | 4) != 0)
                            {
                                int error = Marshal.GetLastPInvokeError();
                                WaitStarted?.Invoke(key);
                                if (error != 11 && error != 4) throw new InvalidOperationException("profile_admission_physical_lock_unavailable");
                                await Task.Delay(50, wait.Token).ConfigureAwait(false);
                            }
                            // A crash or uncertain descendant cleanup leaves this marker. A new descriptor or an
                            // expired coordination TTL never proves the old command stopped; refuse, do not reap.
                            string marker = path + ".active";
                            if (File.Exists(marker)) throw new InvalidOperationException("profile_admission_resource_quarantined_or_abandoned");
                            string name = "profile-admission:" + digest;
                            while (!await database.CoordinationLeases.TryAcquireAsync(name, lease._Attempt, Ttl, profile.TenantId, wait.Token).ConfigureAwait(false))
                            await Task.Delay(50, wait.Token).ConfigureAwait(false);
                            Resource resource = new() { Name = name, Marker = marker, File = file };
                            lock (lease._Held) lease._Held.Add(resource);
                            acquired = true;
                            lease._Renew ??= lease.RenewAsync();
                        }
                        finally { if (!acquired) file.Dispose(); }
                    }
                    wait.Token.ThrowIfCancellationRequested();
                    foreach (Resource resource in lease._Held)
                    {
                        using (FileStream marker = new(resource.Marker, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write,
                            Share = FileShare.Read, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite }))
                        {
                            resource.MarkerCreated = true;
                            byte[] body = JsonSerializer.SerializeToUtf8Bytes(new { Attempt = lease._Attempt, ProfileId = profile.Id,
                                State = "admitted_command_must_be_proven_stopped_before_release", CreatedUtc = DateTime.UtcNow });
                            await marker.WriteAsync(body, wait.Token).ConfigureAwait(false); marker.Flush(true);
                        }
                    }
                    lease.Wait = elapsed.Elapsed;
                    await lease.RecordAsync("granted", nativeQueue, TimeSpan.Zero, 0, token).ConfigureAwait(false);
                    return lease;
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    lease.Wait = elapsed.Elapsed;
                    try { await lease.RecordAsync(lease.OwnershipLost ? "ownership_lost_before_execution" : "wait_timeout", nativeQueue, TimeSpan.Zero, 0, CancellationToken.None).ConfigureAwait(false); }
                    finally { await lease.DisposeAsync().ConfigureAwait(false); }
                    throw new InvalidOperationException(lease.OwnershipLost ? "profile_admission_ownership_lost" : "profile_admission_wait_timeout");
                }
                catch (Exception ex)
                {
                    lease.Wait = elapsed.Elapsed;
                    try { await lease.RecordAsync(ex is OperationCanceledException ? "cancelled_before_execution" : "refused_before_execution", nativeQueue, TimeSpan.Zero, 0, CancellationToken.None).ConfigureAwait(false); }
                    finally { await lease.DisposeAsync().ConfigureAwait(false); }
                    throw;
                }
            }
        }

        /// <summary>Fence uncertain process creation/termination until a bounded runner returns cleanup proof.</summary>
        public void CommandStarting() { if (Declared) _SafeToRelease = false; }
        /// <summary>Only proven process/descendant cleanup permits physical release and active-marker removal.</summary>
        public void CommandStopped(bool proven) { if (Declared) _SafeToRelease = proven; }

        /// <summary>Durable separate queue/admission/execution/attempt evidence; no command output is authoritative.</summary>
        public async Task RecordAsync(string outcome, TimeSpan nativeQueue, TimeSpan execution, int attempt, CancellationToken token)
        {
            if (!Declared) return;
            ArmadaEvent evt = new("workflow_profile.resource_admission", "Declared native resource admission: " + outcome)
            { TenantId = _Profile!.TenantId, UserId = _Profile.UserId, MissionId = _MissionId, VesselId = _Profile.VesselId, EntityType = "workflow_profile", EntityId = _Profile.Id,
                Payload = JsonSerializer.Serialize(new { AttemptId = _Attempt, GateOperationId = _GateOperationId, MissionId = _MissionId, CommandSha256 = _CommandDigest, ProfileId = _Profile.Id, Outcome = outcome,
                    Resources = _Held.Select(r => r.Name).ToArray(), NativeQueueWaitMs = nativeQueue.TotalMilliseconds,
                    ConfiguredAdmissionWaitMs = Wait.TotalMilliseconds, CommandExecutionMs = execution.TotalMilliseconds,
                    CommandAttempt = attempt, OwnershipLost, PhysicalReleaseProven = _SafeToRelease }) };
            await _Database.Events.CreateAsync(evt, token).ConfigureAwait(false);
        }

        private static async Task BindRootAsync(DatabaseDriver database, WorkflowProfile profile, string digest,
        string identity, CancellationToken token)
        {
            string id = "evt_padroot_" + digest.Substring(0, 24);
            ArmadaEvent? binding = await database.Events.ReadAsync(id, token).ConfigureAwait(false);
            if (binding == null)
            {
                ArmadaEvent evidence = new("workflow_profile.admission_root", "Immutable native admission resource-root binding")
                { Id = id, TenantId = profile.TenantId, UserId = profile.UserId, EntityType = "workflow_profile",
                    EntityId = profile.Id, Payload = JsonSerializer.Serialize(new { RootIdentity = identity, ResourceDigest = digest }) };
                try { await database.Events.CreateAsync(evidence, token).ConfigureAwait(false); }
                catch (Exception) when (!token.IsCancellationRequested)
                { if (await database.Events.ReadAsync(id, token).ConfigureAwait(false) == null) throw; }
                binding = await database.Events.ReadAsync(id, token).ConfigureAwait(false);
            }
            try
            {
                RootBinding? value = JsonSerializer.Deserialize<RootBinding>(binding?.Payload ?? "{}");
                if (binding?.EventType == "workflow_profile.admission_root" && binding.TenantId == profile.TenantId
                && value?.RootIdentity == identity
                && value.ResourceDigest == digest) return;
            }
            catch (Exception ex) when (ex is JsonException || ex is KeyNotFoundException || ex is InvalidOperationException) { }
            throw new InvalidOperationException("profile_admission_shared_root_identity_mismatch: resource ownership cannot move to another physical namespace");
        }

        private async Task RenewAsync()
        {
            try
            {
                while (true)
                {
                    await Task.Delay(TimeSpan.FromSeconds(10), _RenewStop.Token).ConfigureAwait(false);
                    Resource[] resources; lock (_Held) resources = _Held.ToArray();
                    foreach (Resource resource in resources)
                    if (!await _Database.CoordinationLeases.TryRenewAsync(resource.Name, _Attempt, Ttl, _RenewStop.Token).ConfigureAwait(false))
                    throw new InvalidOperationException("profile_admission_ownership_lost");
                }
            }
            catch (OperationCanceledException) when (_RenewStop.IsCancellationRequested) { }
            catch { _OwnershipLost = true; _Run.Cancel(); }
        }

        /// <inheritdoc />
        public async ValueTask DisposeAsync()
        {
            if (_Disposed) return; _Disposed = true;
            if (!_SafeToRelease)
            {
                // Retain descriptors and active markers. Even after a process/server restart the marker
                // forces explicit operator proof rather than a TTL-based second execution.
                Quarantined.TryAdd(_Attempt, this);
                return;
            }
            _RenewStop.Cancel();
            if (_Renew != null) await _Renew.ConfigureAwait(false);
            bool releaseFailed = false;
            foreach (Resource resource in _Held.AsEnumerable().Reverse())
            {
                try { if (resource.MarkerCreated) File.Delete(resource.Marker); }
                catch { releaseFailed = true; }
                try { await _Database.CoordinationLeases.ReleaseAsync(resource.Name, _Attempt, CancellationToken.None).ConfigureAwait(false); }
                catch { releaseFailed = true; }
                finally { resource.File.Dispose(); }
            }
            _Run.Dispose(); _RenewStop.Dispose();
            if (releaseFailed) throw new InvalidOperationException("profile_admission_release_incomplete: retained metadata requires operator proof");
        }

        private static int NativeOpenFlags(Architecture architecture)
        {
            int noFollow = architecture switch
            {
                Architecture.Arm64 => 32768,
                Architecture.Arm => 32768,
                Architecture.X64 => 131072,
                Architecture.X86 => 131072,
                _ => throw new InvalidOperationException("profile_admission_native_architecture_unsupported")
            };
            return 2 | 64 | 2048 | noFollow | 524288;
        }

        [DllImport("libc", EntryPoint = "open", SetLastError = true)]
        private static extern int NativeOpen([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, int mode);

        [DllImport("libc", EntryPoint = "flock", SetLastError = true)]
        private static extern int Flock(int fileDescriptor, int operation);
    }
}
