namespace Armada.Core.Services
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Runtime.CompilerServices;
    using System.Security.Cryptography;
    using System.Text;
    using System.Text.Json;
    using System.Threading;
    using System.Threading.Tasks;
    using Armada.Core.Authorization;
    using Armada.Core.Database;
    using Armada.Core.Enums;
    using Armada.Core.Models;

    /// <summary>Launch-bound next-MCP-tool-turn mail offers and explicit read receipts. Never writes process stdin.</summary>
    public sealed class MissionToolMailbox
    {
        /// <summary>Mail larger than this bound is not truncated or falsely acknowledged.</summary>
        public const int MaximumMessageBytes = 8192;
        private readonly DatabaseDriver _Database;
        private readonly SemaphoreSlim _Gate = new SemaphoreSlim(1, 1);
        private readonly Dictionary<string, Launch> _Launches = new Dictionary<string, Launch>(StringComparer.Ordinal);
        private static readonly ConditionalWeakTable<DatabaseDriver, MissionToolMailbox> _Instances = new ConditionalWeakTable<DatabaseDriver, MissionToolMailbox>();

        private MissionToolMailbox(DatabaseDriver database) { _Database = database; }

        /// <summary>Get the same private mailbox owner used by launch preparation and the HTTP MCP transport.</summary>
        public static MissionToolMailbox For(DatabaseDriver database) => _Instances.GetValue(database, owner => new MissionToolMailbox(owner));

        internal static string CredentialFingerprint(string token) => Digest(token);

        /// <summary>Bind only the credential actually installed in a launch. Probes must not call this method.</summary>
        public void BindLaunch(Mission mission, Captain captain, string? dockId, McpCredentialReference credential, bool enabled = true)
        {
            _Gate.Wait();
            try
            {
                _Launches.Remove(mission.Id);
                if (!enabled || !SupportsRuntime(captain.Runtime) || !credential.HasToken || String.IsNullOrWhiteSpace(dockId)
                    || String.IsNullOrWhiteSpace(credential.MissionOwnerTenantId) || String.IsNullOrWhiteSpace(credential.MissionOwnerUserId)) return;
                foreach (string stale in _Launches.Where(pair => pair.Value.PreparedUtc < DateTime.UtcNow.AddDays(-1)).Select(pair => pair.Key).ToList())
                    _Launches.Remove(stale);
                if (_Launches.Count >= 10000) return;
                _Launches[mission.Id] = new Launch
                {
                    MissionId = mission.Id, CaptainId = captain.Id, DockId = dockId,
                    TenantId = credential.MissionOwnerTenantId, UserId = credential.MissionOwnerUserId,
                    Credential = CredentialFingerprint(credential.Token), Generation = MissionExecutionBoundary.GenerationOf(mission),
                    PreparedUtc = DateTime.UtcNow
                };
            }
            finally { _Gate.Release(); }
        }

        /// <summary>Only runtimes with a real configured Armada HTTP MCP connection can receive tool-result offers.</summary>
        public static bool SupportsRuntime(AgentRuntimeEnum runtime) => runtime == AgentRuntimeEnum.ClaudeCode
            || runtime == AgentRuntimeEnum.Codex || runtime == AgentRuntimeEnum.Cursor || runtime == AgentRuntimeEnum.Gemini
            || runtime == AgentRuntimeEnum.OpenCode || runtime == AgentRuntimeEnum.Mux;

        /// <summary>Whether this exact stored signal can be offered to the current active launch. No read is recorded.</summary>
        public async Task<bool> CanOfferSignalAsync(Captain captain, Signal signal, CancellationToken token = default)
        {
            if (String.IsNullOrWhiteSpace(captain.CurrentMissionId)) return false;
            await _Gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (!_Launches.TryGetValue(captain.CurrentMissionId, out Launch? launch)) return false;
                Mission? mission = await _Database.Missions.ReadAsync(launch.MissionId, token).ConfigureAwait(false);
                return MatchesActiveLaunch(launch, mission, captain)
                    && await MatchesOwnerAsync(launch, mission!, token).ConfigureAwait(false)
                    && (launch.LiveFence == null || launch.LiveFence == LiveFence(mission!)) && IsEligibleSignal(launch, signal);
            }
            finally { _Gate.Release(); }
        }

        /// <summary>Whether a stored running captain currently has a locally bound next-tool-turn channel.</summary>
        public async Task<bool> HasBoundChannelAsync(Captain captain, CancellationToken token = default)
        {
            if (String.IsNullOrWhiteSpace(captain.CurrentMissionId)) return false;
            await _Gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (!_Launches.TryGetValue(captain.CurrentMissionId, out Launch? launch)) return false;
                Mission? mission = await _Database.Missions.ReadAsync(launch.MissionId, token).ConfigureAwait(false);
                return MatchesActiveLaunch(launch, mission, captain)
                    && await MatchesOwnerAsync(launch, mission!, token).ConfigureAwait(false)
                    && (launch.LiveFence == null || launch.LiveFence == LiveFence(mission!));
            }
            finally { _Gate.Release(); }
        }

        /// <summary>Append only current recipient Mail to an authenticated mission's actual tool result. Offering never marks it read.</summary>
        public async Task<MissionMailOffer?> OfferAsync(AuthContext caller, CancellationToken token = default)
        {
            if (!IsMissionCaller(caller)) return null;
            using (IDisposable boundary = await MissionExecutionBoundary.AcquireOutputAsync(caller.MissionId!, token).ConfigureAwait(false))
            {
                await _Gate.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    Launch? launch = await ResolveAsync(caller, token).ConfigureAwait(false);
                    if (launch == null) return null;
                    List<Signal> unread = await _Database.Signals.EnumerateByRecipientAsync(launch.TenantId, launch.CaptainId, true, token).ConfigureAwait(false);
                    List<Signal> mail = unread.Where(signal => MatchesSignal(launch, signal))
                        .OrderBy(signal => signal.CreatedUtc).ThenBy(signal => signal.Id, StringComparer.Ordinal).ToList();
                    if (launch.Pending != null && launch.Pending.ExpiresUtc > DateTime.UtcNow
                        && launch.Pending.Rows.All(row => mail.Any(current => SameRow(row, current))))
                        return Project(launch.Pending);
                    launch.Pending = null;
                    if (mail.Count == 0) return null;
                    Batch batch = new Batch { Nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant(), ExpiresUtc = DateTime.UtcNow.AddMinutes(30) };
                    int bytes = 0;
                    foreach (Signal signal in mail)
                    {
                        int size = Encoding.UTF8.GetByteCount(signal.Payload!);
                        if (!IsEligibleSignal(launch, signal))
                        {
                            batch.Notice = "mail_delivery_deferred_oversized: " + signal.Id + ". No message was truncated; use an admitted corrected brief or cancel/redispatch.";
                            continue;
                        }
                        if (batch.Rows.Count >= 8 || bytes + size > 32768) break;
                        batch.Rows.Add(signal); bytes += size;
                    }
                    if (batch.Rows.Count == 0) batch.Nonce = String.Empty;
                    else launch.Pending = batch;
                    return Project(batch);
                }
                finally { _Gate.Release(); }
            }
        }

        /// <summary>Mark exactly the offered rows read only after an explicit acknowledgement by the same current launch credential.</summary>
        public async Task<MissionMailAcknowledgement> AcknowledgeAsync(AuthContext caller, string receiptToken, CancellationToken token = default)
        {
            if (!IsMissionCaller(caller)) throw new UnauthorizedAccessException("mail_ack_mission_session_required");
            using (IDisposable boundary = await MissionExecutionBoundary.AcquireOutputAsync(caller.MissionId!, token).ConfigureAwait(false))
            {
                await _Gate.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    Launch? launch = await ResolveAsync(caller, token).ConfigureAwait(false);
                    if (launch == null) throw new UnauthorizedAccessException("mail_ack_current_launch_required");
                    if (launch.LastNonce == receiptToken && launch.LastAcknowledgement != null) return launch.LastAcknowledgement;
                    Batch? batch = launch.Pending;
                    if (String.IsNullOrWhiteSpace(receiptToken) || batch == null || batch.Nonce != receiptToken || batch.ExpiresUtc <= DateTime.UtcNow)
                        throw new InvalidOperationException("mail_ack_receipt_not_offered_or_expired");
                    MissionMailAcknowledgement result = new MissionMailAcknowledgement();
                    foreach (Signal offered in batch.Rows)
                    {
                        if (await _Database.Signals.TryMarkMailReadAsync(offered, token).ConfigureAwait(false)) result.AcknowledgedIds.Add(offered.Id);
                        else result.UnchangedIds.Add(offered.Id);
                    }
                    if (result.UnchangedIds.Count > 0) result.Status = "partially_acknowledged";
                    launch.LastNonce = batch.Nonce; launch.LastAcknowledgement = result; launch.Pending = null;
                    await _Database.Events.CreateAsync(new ArmadaEvent
                    {
                        TenantId = launch.TenantId, UserId = launch.UserId, EventType = "mission.mail_acknowledged",
                        EntityType = "mission", EntityId = launch.MissionId, MissionId = launch.MissionId, CaptainId = launch.CaptainId,
                        Message = "Current mission session explicitly acknowledged offered operator mail.",
                        Payload = JsonSerializer.Serialize(result)
                    }, token).ConfigureAwait(false);
                    return result;
                }
                finally { _Gate.Release(); }
            }
        }

        private async Task<Launch?> ResolveAsync(AuthContext caller, CancellationToken token)
        {
            if (!_Launches.TryGetValue(caller.MissionId!, out Launch? launch)
                || caller.MissionCredentialFingerprint != launch.Credential
                || OwnershipPolicy.TenantOf(caller) != launch.TenantId || OwnershipPolicy.UserOf(caller) != launch.UserId) return null;
            Mission? mission = await _Database.Missions.ReadAsync(launch.MissionId, token).ConfigureAwait(false);
            Captain? captain = await _Database.Captains.ReadAsync(launch.CaptainId, token).ConfigureAwait(false);
            if (captain == null || !MatchesActiveLaunch(launch, mission, captain)
                || !await MatchesOwnerAsync(launch, mission!, token).ConfigureAwait(false)) return null;
            string fence = LiveFence(mission!);
            if (launch.LiveFence != null && launch.LiveFence != fence) return null;
            launch.LiveFence = fence;
            return launch;
        }

        private static string LiveFence(Mission mission) => Digest(JsonSerializer.Serialize(new
        {
            mission.Id, mission.CaptainId, mission.DockId, mission.StartedUtc, mission.ProcessId, mission.ProcessStartedUtc,
            Generation = MissionExecutionBoundary.GenerationOf(mission)
        }));

        private static bool MatchesActiveLaunch(Launch launch, Mission? mission, Captain captain) => mission != null
            && mission.Status == MissionStatusEnum.InProgress && captain.State == CaptainStateEnum.Working
            && mission.Id == launch.MissionId && mission.CaptainId == launch.CaptainId && mission.DockId == launch.DockId
            && captain.CurrentMissionId == mission.Id && captain.CurrentDockId == mission.DockId
            && SupportsRuntime(captain.Runtime) && OwnershipPolicy.TenantOfRecord(captain.TenantId) == launch.TenantId
            && mission.ProcessId.HasValue && mission.ProcessStartedUtc.HasValue && mission.StartedUtc.HasValue
            && mission.ProcessId == captain.ProcessId && mission.ProcessStartedUtc == captain.ProcessStartedUtc
            && MissionExecutionBoundary.GenerationOf(mission) == launch.Generation;

        private async Task<bool> MatchesOwnerAsync(Launch launch, Mission mission, CancellationToken token)
        {
            string? tenant = mission.TenantId; string? user = mission.UserId;
            if ((String.IsNullOrWhiteSpace(tenant) || String.IsNullOrWhiteSpace(user)) && !String.IsNullOrWhiteSpace(mission.VoyageId))
            {
                Voyage? voyage = await _Database.Voyages.ReadAsync(mission.VoyageId!, token).ConfigureAwait(false);
                if (voyage == null) return false;
                if (String.IsNullOrWhiteSpace(tenant)) tenant = voyage.TenantId;
                if (String.IsNullOrWhiteSpace(user)) user = voyage.UserId;
            }
            return OwnershipPolicy.TenantOfRecord(tenant) == launch.TenantId && OwnershipPolicy.UserOfRecord(user) == launch.UserId;
        }

        private static bool MatchesSignal(Launch launch, Signal signal) => signal.Type == SignalTypeEnum.Mail && !signal.Read
            && !String.IsNullOrWhiteSpace(signal.Payload) && signal.ToCaptainId == launch.CaptainId
            && OwnershipPolicy.TenantOfRecord(signal.TenantId) == launch.TenantId
            && (signal.MissionId == launch.MissionId || (signal.MissionId == null && signal.CreatedUtc >= launch.PreparedUtc));

        private static bool IsEligibleSignal(Launch launch, Signal signal) => MatchesSignal(launch, signal)
            && Encoding.UTF8.GetByteCount(signal.Payload!) <= MaximumMessageBytes;

        private static bool IsMissionCaller(AuthContext caller) => caller.IsAuthenticated && !String.IsNullOrWhiteSpace(caller.MissionId)
            && !String.IsNullOrWhiteSpace(caller.MissionCredentialFingerprint) && String.IsNullOrWhiteSpace(caller.AskThreadId) && String.IsNullOrWhiteSpace(caller.AskTurnId);

        private static bool SameRow(Signal left, Signal right) => left.Id == right.Id && left.TenantId == right.TenantId && left.UserId == right.UserId
            && left.ToCaptainId == right.ToCaptainId && left.MissionId == right.MissionId && left.Payload == right.Payload && left.CreatedUtc == right.CreatedUtc && !right.Read;

        private static MissionMailOffer Project(Batch batch) => new MissionMailOffer { ReceiptToken = batch.Nonce, Mail = batch.Rows.ToList(), Notice = batch.Notice };
        private static string Digest(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

        private sealed class Launch
        {
            /// <summary>Private launch-bound mailbox state; never serialized as credential evidence.</summary>
            public string MissionId = String.Empty;
            /// <summary>Private launch-bound mailbox state; never serialized as credential evidence.</summary>
            public string CaptainId = String.Empty;
            /// <summary>Private launch-bound mailbox state; never serialized as credential evidence.</summary>
            public string DockId = String.Empty;
            /// <summary>Private launch-bound mailbox state; never serialized as credential evidence.</summary>
            public string TenantId = String.Empty;
            /// <summary>Private launch-bound mailbox state; never serialized as credential evidence.</summary>
            public string UserId = String.Empty;
            /// <summary>Private launch-bound mailbox state; never serialized as credential evidence.</summary>
            public string Credential = String.Empty;
            /// <summary>Private launch-bound mailbox state; never serialized as credential evidence.</summary>
            public string Generation = String.Empty;
            /// <summary>Private launch-bound mailbox state; never serialized as credential evidence.</summary>
            public DateTime PreparedUtc;
            /// <summary>Private launch-bound mailbox state; never serialized as credential evidence.</summary>
            public string? LiveFence;
            /// <summary>Private launch-bound mailbox state; never serialized as credential evidence.</summary>
            public Batch? Pending;
            /// <summary>Private launch-bound mailbox state; never serialized as credential evidence.</summary>
            public string? LastNonce;
            /// <summary>Private launch-bound mailbox state; never serialized as credential evidence.</summary>
            public MissionMailAcknowledgement? LastAcknowledgement;
        }
        private sealed class Batch
        {
            /// <summary>Private launch-bound mailbox state; never serialized as credential evidence.</summary>
            public string Nonce = String.Empty;
            /// <summary>Private launch-bound mailbox state; never serialized as credential evidence.</summary>
            public DateTime ExpiresUtc;
            /// <summary>Private launch-bound mailbox state; never serialized as credential evidence.</summary>
            public List<Signal> Rows = new List<Signal>();
            /// <summary>Private launch-bound mailbox state; never serialized as credential evidence.</summary>
            public string? Notice;
        }
    }
}
