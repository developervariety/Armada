namespace Armada.Core.Services
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Security.Cryptography;
    using System.Text;
    using System.Text.Json;
    using System.Threading;
    using System.Threading.Tasks;
    using Armada.Core.Models;

    public partial class CheckRunService
    {
        private const string _CommandAuthorityEventType = "check_run.command_authority";

        private static bool IsGlobalCheckOperator(AuthContext auth)
        {
            return auth.IsAuthenticated && auth.IsAdmin && String.IsNullOrWhiteSpace(auth.MissionId)
                && String.IsNullOrWhiteSpace(auth.AskThreadId) && String.IsNullOrWhiteSpace(auth.AskTurnId);
        }

        private static string CommandAuthorityFingerprint(CheckRun run)
        {
            string binding = JsonSerializer.Serialize(new
            {
                run.Id, run.TenantId, run.UserId, run.VesselId, run.WorkflowProfileId,
                run.Source, run.Type, run.Command
            });
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(binding))).ToLowerInvariant();
        }

        private Task RecordCommandAuthorityAsync(CheckRun run, bool commandOverride, CancellationToken token)
        {
            return CheckCommandAuthorityRecorder.RecordAsync(_Database, run, commandOverride, armed: false, token);
        }

        private async Task<bool> HasProfileCommandAuthorityAsync(CheckRun run, CancellationToken token)
        {
            List<ArmadaEvent> events = await _Database.Events.EnumerateByEntityAsync("check_run", run.Id, 100, token).ConfigureAwait(false);
            List<ArmadaEvent> receipts = events.Where(item => item.EventType == _CommandAuthorityEventType).ToList();
            if (receipts.Count == 0 && run.Status == Armada.Core.Enums.CheckRunStatusEnum.Pending
                && CheckRunGateRules.HasUnresolvedCommand(run))
                return await CheckCommandAuthorityRecorder.HasArmedAsync(_Database, run, token).ConfigureAwait(false);
            if (receipts.Count != 1) return false;
            ArmadaEvent recorded = receipts[0];
            if (recorded.TenantId != run.TenantId || recorded.UserId != run.UserId || String.IsNullOrWhiteSpace(recorded.Payload)) return false;
            try
            {
                CheckCommandAuthorityReceipt? receipt = JsonSerializer.Deserialize<CheckCommandAuthorityReceipt>(recorded.Payload);
                return receipt != null && receipt.Version == 1 && !receipt.WasCommandOverride
                    && receipt.Fingerprint == CommandAuthorityFingerprint(run);
            }
            catch (JsonException) { return false; }
        }
    }
}
