namespace Armada.Server.Mcp.Tools
{
    using System;
    using System.Text.Json;
    using System.Threading.Tasks;
    using Armada.Core.Models;
    using Armada.Core.Services;

    /// <summary>
    /// Registers the read-only stage speed tool. It reads completed production stage durations under the caller's
    /// scope and changes nothing. A mission caller is refused.
    /// </summary>
    public static class McpStageSpeedTools
    {
        #region Public-Members

        /// <summary>Registered name of the stage speed tool.</summary>
        public const string StageSpeedToolName = "armada_stage_speed";

        #endregion

        #region Private-Members

        private static readonly JsonSerializerOptions _JsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        };

        #endregion

        #region Public-Methods

        /// <summary>
        /// Register the stage speed tool.
        /// </summary>
        /// <param name="register">Tool registration delegate.</param>
        /// <param name="speed">Stage speed service.</param>
        public static void Register(RegisterToolDelegate register, StageSpeedService speed)
        {
            if (register == null) throw new ArgumentNullException(nameof(register));
            if (speed == null) throw new ArgumentNullException(nameof(speed));

            register(
                StageSpeedToolName,
                "Read-only stage speed figures: p50 and p95 of completed production stage durations per captain and persona over the most recent observation window, with the routing strategy and the minimum sample count. Captain routing uses the median only as an ordering key and never removes a captain. Evaluation missions are excluded. A global administrator sees every captain; other callers see their own.",
                new
                {
                    type = "object",
                    properties = new
                    {
                        persona = new { type = "string", description = "Only entries of this persona" },
                        captainId = new { type = "string", description = "Only entries of this captain (cpt_ prefix)" }
                    },
                    required = new string[] { }
                },
                async (args) =>
                {
                    AuthContext caller = McpCallerContext.Require();
                    QueryArgs request = Read(args);
                    try
                    {
                        return (object)await speed.BuildAsync(caller, request.Persona, request.CaptainId, McpCallerContext.CallToken).ConfigureAwait(false);
                    }
                    catch (UnauthorizedAccessException ex)
                    {
                        return new { Error = ex.Message, Reason = "stage_speed_forbidden" };
                    }
                });
        }

        #endregion

        #region Private-Methods

        private static QueryArgs Read(JsonElement? args)
        {
            if (!args.HasValue || args.Value.ValueKind != JsonValueKind.Object) return new QueryArgs();
            return JsonSerializer.Deserialize<QueryArgs>(args.Value, _JsonOptions) ?? new QueryArgs();
        }

        #endregion

        #region Private-Types

        private sealed class QueryArgs
        {
            public string? Persona { get; set; } = null;

            public string? CaptainId { get; set; } = null;
        }

        #endregion
    }
}
