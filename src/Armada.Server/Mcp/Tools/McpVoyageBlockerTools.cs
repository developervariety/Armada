namespace Armada.Server.Mcp.Tools
{
    using System;
    using System.Text.Json;
    using System.Threading.Tasks;
    using Armada.Core.Models;
    using Armada.Core.Services;

    /// <summary>
    /// Registers the read-only voyage blocker tool. It reads a voyage the caller can see and changes nothing.
    /// </summary>
    public static class McpVoyageBlockerTools
    {
        #region Public-Members

        /// <summary>Registered name of the voyage blocker tool.</summary>
        public const string ToolName = "armada_voyage_blockers";

        #endregion

        #region Private-Members

        private static readonly JsonSerializerOptions _JsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        };

        #endregion

        #region Public-Methods

        /// <summary>
        /// Register the voyage blocker tool.
        /// </summary>
        /// <param name="register">Tool registration delegate.</param>
        /// <param name="service">Voyage blocker service.</param>
        public static void Register(RegisterToolDelegate register, VoyageBlockerService service)
        {
            if (register == null) throw new ArgumentNullException(nameof(register));
            if (service == null) throw new ArgumentNullException(nameof(service));

            register(
                ToolName,
                "Explain why a voyage has not finished: one blocker per unfinished stage with a typed reason (Running, WaitingForCapacity, NoEligibleCaptain, WaitingOnDependency, DispatchHeld, VesselHeld, WaitingOnChecks, ChecksFailed, HeldForOperator, HeldForReview, AwaitingLanding, LandingInProgress, AwaitingPullRequest, LandingFailed, Failed, Unknown), since when, the owner who must act and the next action. Read-only.",
                new
                {
                    type = "object",
                    properties = new { voyageId = new { type = "string", description = "Voyage id (vyg_ prefix)" } },
                    required = new[] { "voyageId" }
                },
                async (args) =>
                {
                    AuthContext caller = McpCallerContext.Require();
                    VoyageArgs request = args.HasValue && args.Value.ValueKind == JsonValueKind.Object
                        ? JsonSerializer.Deserialize<VoyageArgs>(args.Value, _JsonOptions) ?? new VoyageArgs()
                        : new VoyageArgs();
                    if (String.IsNullOrWhiteSpace(request.VoyageId)) return (object)new { Error = "voyageId is required." };
                    VoyageBlockerReport? report = await service.GetAsync(caller, request.VoyageId, McpCallerContext.CallToken).ConfigureAwait(false);
                    if (report == null) return (object)new { Error = "Voyage not found" };
                    return (object)report;
                });
        }

        #endregion

        #region Private-Types

        private sealed class VoyageArgs
        {
            public string? VoyageId { get; set; } = null;
        }

        #endregion
    }
}
