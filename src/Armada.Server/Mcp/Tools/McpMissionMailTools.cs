namespace Armada.Server.Mcp.Tools
{
    using System;
    using System.Text.Json;
    using Armada.Core.Database;
    using Armada.Core.Services;

    /// <summary>Only acknowledges a batch already offered to this exact current launch credential.</summary>
    public static class McpMissionMailTools
    {
        /// <summary>Scoped acknowledgement tool; no arbitrary signal read/write authority.</summary>
        public const string ToolName = "armada_acknowledge_mail";

        /// <summary>Register the mission-session acknowledgement owner.</summary>
        public static void Register(RegisterToolDelegate register, DatabaseDriver database)
        {
            register(ToolName,
                "After reading operator Mail offered in an Armada tool result, acknowledge its receiptToken. This marks only those unchanged rows read for the same current mission launch. It cannot fetch arbitrary mail, acknowledge another session or send commands.",
                new { type = "object", properties = new { receiptToken = new { type = "string" } }, required = new[] { "receiptToken" } },
                async args =>
                {
                    try
                    {
                        MissionMailAckArgs request = args.HasValue
                            ? JsonSerializer.Deserialize<MissionMailAckArgs>(args.Value, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new MissionMailAckArgs()
                            : new MissionMailAckArgs();
                        return (object)await MissionToolMailbox.For(database).AcknowledgeAsync(McpCallerContext.Require(), request.ReceiptToken,
                            McpCallerContext.CallToken).ConfigureAwait(false);
                    }
                    catch (Exception exception) when (exception is UnauthorizedAccessException || exception is InvalidOperationException || exception is JsonException)
                    {
                        return (object)new { error = "mail_ack_refused", reason = exception is JsonException ? "mail_ack_request_invalid" : exception.Message };
                    }
                });
        }
    }
}
