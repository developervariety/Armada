namespace Armada.Core.Services
{
    using System;
    using System.Linq;
    using System.Text;
    using System.Text.Json;
    using System.Security.Cryptography;
    using System.Threading;
    using System.Threading.Tasks;
    using Armada.Core.Database;
    using Armada.Core.Enums;
    using Armada.Core.Models;

    /// <summary>Trusted Check creation/stamping owners record immutable origin; unknown rows gain no authority.</summary>
    internal static class CheckCommandAuthorityRecorder
    {
        internal const string ArmedEventType = "check_run.profile_armed";
        internal const string FinalEventType = "check_run.command_authority";

        internal static string Fingerprint(CheckRun run) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            run.Id, run.TenantId, run.UserId, run.VesselId, run.WorkflowProfileId, run.Source, run.Type, run.Command
        })))).ToLowerInvariant();

        internal static async Task RecordAsync(DatabaseDriver database, CheckRun run, bool commandOverride, bool armed, CancellationToken token)
        {
            if (armed && (run.Source != CheckRunSourceEnum.Armada || run.Status != CheckRunStatusEnum.Pending || !CheckRunGateRules.HasUnresolvedCommand(run)))
                throw new InvalidOperationException("check_profile_armed_origin_invalid");
            string eventType = armed ? ArmedEventType : FinalEventType;
            ArmadaEvent[] prior = (await database.Events.EnumerateByEntityAsync("check_run", run.Id, 100, token).ConfigureAwait(false))
                .Where(item => item.EventType == eventType).ToArray();
            if (prior.Length == 1 && Matches(prior[0], run, commandOverride)) return;
            if (prior.Length != 0) throw new InvalidOperationException("check_command_authority_conflict");
            await database.Events.CreateAsync(new ArmadaEvent
            {
                TenantId = run.TenantId, UserId = run.UserId, EntityType = "check_run", EntityId = run.Id,
                EventType = eventType, Message = armed ? "Trusted profile Check armed; command resolution remains required." : "Check command authority recorded.",
                Payload = JsonSerializer.Serialize(new CheckCommandAuthorityReceipt { Fingerprint = Fingerprint(run), WasCommandOverride = commandOverride })
            }, token).ConfigureAwait(false);
        }

        internal static async Task<bool> HasArmedAsync(DatabaseDriver database, CheckRun run, CancellationToken token)
        {
            if (run.Source != CheckRunSourceEnum.Armada || run.Status != CheckRunStatusEnum.Pending || !CheckRunGateRules.HasUnresolvedCommand(run)) return false;
            ArmadaEvent[] rows = (await database.Events.EnumerateByEntityAsync("check_run", run.Id, 100, token).ConfigureAwait(false))
                .Where(item => item.EventType == ArmedEventType).ToArray();
            return rows.Length == 1 && Matches(rows[0], run, false);
        }

        private static bool Matches(ArmadaEvent item, CheckRun run, bool commandOverride)
        {
            if (item.TenantId != run.TenantId || item.UserId != run.UserId || String.IsNullOrWhiteSpace(item.Payload)) return false;
            try
            {
                CheckCommandAuthorityReceipt? receipt = JsonSerializer.Deserialize<CheckCommandAuthorityReceipt>(item.Payload);
                return receipt != null && receipt.Version == 1 && receipt.WasCommandOverride == commandOverride && receipt.Fingerprint == Fingerprint(run);
            }
            catch (JsonException) { return false; }
        }
    }
}
