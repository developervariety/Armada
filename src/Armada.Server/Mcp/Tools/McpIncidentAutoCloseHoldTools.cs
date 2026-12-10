namespace Armada.Server.Mcp.Tools
{
    using System;
    using System.Text.Json;
    using System.Text.Json.Serialization;
    using System.Threading.Tasks;
    using Armada.Core.Models;
    using Armada.Core.Services;

    /// <summary>
    /// Registers the MCP tools that hold one incident open against automatic closure and clear that hold:
    /// <c>armada_hold_incident_auto_close</c> and <c>armada_clear_incident_auto_close_hold</c>.
    /// </summary>
    public static class McpIncidentAutoCloseHoldTools
    {
        #region Public-Members

        /// <summary>
        /// Name of the hold tool.
        /// </summary>
        public const string HoldToolName = "armada_hold_incident_auto_close";

        /// <summary>
        /// Name of the clear tool.
        /// </summary>
        public const string ClearToolName = "armada_clear_incident_auto_close_hold";

        #endregion

        #region Private-Members

        private static readonly JsonSerializerOptions _JsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Converters = { new JsonStringEnumConverter() }
        };

        #endregion

        #region Public-Methods

        /// <summary>
        /// Register the hold and clear tools.
        /// </summary>
        /// <param name="register">Tool registration delegate.</param>
        /// <param name="incidentService">Incident service.</param>
        public static void Register(RegisterToolDelegate register, IncidentService incidentService)
        {
            if (register == null) throw new ArgumentNullException(nameof(register));
            if (incidentService == null) throw new ArgumentNullException(nameof(incidentService));

            register(
                HoldToolName,
                "Hold one incident open against automatic closure. The lifecycle sweep keeps recording failing and passing Check evidence as notes but does not close the incident; the global incidentLifecycle settings do not change. A reason is required; a closed or rolled-back incident is refused.",
                new
                {
                    type = "object",
                    properties = new
                    {
                        incidentId = new { type = "string", description = "Incident ID (inc_ prefix)" },
                        reason = new { type = "string", description = "Why the incident stays open, for example an intermittent failure one passing run cannot disprove" }
                    },
                    required = new[] { "incidentId", "reason" }
                },
                async (args) =>
                {
                    AuthContext auth = McpCallerContext.Require();
                    HoldArgs? request = args.HasValue ? JsonSerializer.Deserialize<HoldArgs>(args.Value, _JsonOptions) : null;
                    if (request == null || String.IsNullOrWhiteSpace(request.IncidentId)) return (object)new { Error = "incidentId is required", Code = "incident_id_required" };
                    if (String.IsNullOrWhiteSpace(request.Reason)) return (object)new { Error = "An auto-close hold needs a reason.", Code = "incident_hold_reason_required" };
                    try
                    {
                        return (object)await incidentService.HoldAutoCloseAsync(auth, request.IncidentId, request.Reason, McpCallerContext.CallToken).ConfigureAwait(false);
                    }
                    catch (InvalidOperationException ex)
                    {
                        return Refusal(ex);
                    }
                });

            register(
                ClearToolName,
                "Clear an incident's auto-close hold so the next lifecycle sweep applies the normal quiet-period close, including the rule that recovery evidence must be newer than the last operator status decision.",
                new
                {
                    type = "object",
                    properties = new
                    {
                        incidentId = new { type = "string", description = "Incident ID (inc_ prefix)" }
                    },
                    required = new[] { "incidentId" }
                },
                async (args) =>
                {
                    AuthContext auth = McpCallerContext.Require();
                    HoldArgs? request = args.HasValue ? JsonSerializer.Deserialize<HoldArgs>(args.Value, _JsonOptions) : null;
                    if (request == null || String.IsNullOrWhiteSpace(request.IncidentId)) return (object)new { Error = "incidentId is required", Code = "incident_id_required" };
                    try
                    {
                        return (object)await incidentService.ClearAutoCloseHoldAsync(auth, request.IncidentId, McpCallerContext.CallToken).ConfigureAwait(false);
                    }
                    catch (InvalidOperationException ex)
                    {
                        return Refusal(ex);
                    }
                });
        }

        #endregion

        #region Private-Methods

        private static object Refusal(InvalidOperationException ex)
        {
            bool notFound = ex.Message.Contains("not found", StringComparison.OrdinalIgnoreCase);
            return new { Error = ex.Message, Code = notFound ? "incident_not_found" : "incident_hold_terminal" };
        }

        #endregion

        private sealed class HoldArgs
        {
            public string IncidentId { get; set; } = "";

            public string? Reason { get; set; } = null;
        }
    }
}
