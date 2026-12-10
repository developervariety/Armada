namespace Armada.Server.Mcp.Tools
{
    using System;
    using System.Text.Json;
    using System.Threading.Tasks;
    using Armada.Core.Models;
    using Armada.Core.Services;
    using Armada.Server.Routes;

    /// <summary>
    /// Registers the read-only reliability tools: the model scorecard and the pipeline metrics. Each reads the
    /// production projection under the caller's scope and changes nothing. A mission caller is refused.
    /// </summary>
    public static class McpReliabilityTools
    {
        #region Public-Members

        /// <summary>Registered name of the model scorecard tool.</summary>
        public const string ModelScorecardToolName = "armada_model_reliability";

        /// <summary>Registered name of the pipeline metrics tool.</summary>
        public const string PipelineToolName = "armada_pipeline_reliability";

        #endregion

        #region Private-Members

        private static readonly JsonSerializerOptions _JsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        };

        #endregion

        #region Public-Methods

        /// <summary>
        /// Register the reliability tools.
        /// </summary>
        /// <param name="register">Tool registration delegate.</param>
        /// <param name="scorecard">Model scorecard service.</param>
        /// <param name="pipelines">Pipeline reliability service.</param>
        public static void Register(RegisterToolDelegate register, ModelReliabilityScorecardService scorecard, PipelineReliabilityService pipelines)
        {
            if (register == null) throw new ArgumentNullException(nameof(register));
            if (scorecard == null) throw new ArgumentNullException(nameof(scorecard));
            if (pipelines == null) throw new ArgumentNullException(nameof(pipelines));

            register(
                ModelScorecardToolName,
                "Read-only reliability scorecard keyed by model string over production attempts: attempt outcomes with a 95% Wilson lower bound, durations, mission outcomes, repairs, escalations, review denials, top reason codes and a per-persona split. Evaluation missions are excluded and only counted. Requires a tenant or global administrator.",
                Schema(),
                async (args) => await RunAsync(args, (caller, query) => scorecard.BuildAsync(caller, query, McpCallerContext.CallToken)).ConfigureAwait(false));

            register(
                PipelineToolName,
                "Read-only pipeline reliability metrics by pipeline shape (the personas of a voyage's missions in stage order) and stage persona: attempt durations, repairs, escalations, review denials and mission outcomes. Evaluation missions are excluded and only counted. Requires a tenant or global administrator.",
                Schema(),
                async (args) => await RunAsync(args, (caller, query) => pipelines.BuildAsync(caller, query, McpCallerContext.CallToken)).ConfigureAwait(false));
        }

        #endregion

        #region Private-Methods

        private static object Schema()
        {
            return new
            {
                type = "object",
                properties = new
                {
                    fromUtc = new { type = "string", description = "Window start, ISO 8601 (default 30 days before toUtc)" },
                    toUtc = new { type = "string", description = "Window end, ISO 8601 (default now); at most 180 days after fromUtc" },
                    tenantId = new { type = "string", description = "Tenant to report (global administrator only)" },
                    model = new { type = "string", description = "Only attempts whose model contains this text" },
                    persona = new { type = "string", description = "Only attempts of this persona" },
                    limit = new { type = "integer", description = "Most attempt rows to read (1 to 50000)" }
                },
                required = new string[] { }
            };
        }

        private static async Task<object> RunAsync<T>(JsonElement? args, Func<AuthContext, ReliabilityQuery, Task<T>> build) where T : class
        {
            AuthContext caller = McpCallerContext.Require();
            try
            {
                QueryArgs request = Read(args);
                ReliabilityQuery query = new ReliabilityQuery
                {
                    FromUtc = ReliabilityRoutes.ParseTime(request.FromUtc, "fromUtc"),
                    ToUtc = ReliabilityRoutes.ParseTime(request.ToUtc, "toUtc"),
                    TenantId = request.TenantId,
                    Model = request.Model,
                    Persona = request.Persona
                };
                if (request.Limit.HasValue) query.Limit = request.Limit.Value;
                return await build(caller, query).ConfigureAwait(false);
            }
            catch (UnauthorizedAccessException ex)
            {
                return new { Error = ex.Message, Reason = "reliability_report_forbidden" };
            }
            catch (ArgumentException ex)
            {
                return new { Error = ex.Message };
            }
        }

        private static QueryArgs Read(JsonElement? args)
        {
            if (!args.HasValue || args.Value.ValueKind != JsonValueKind.Object) return new QueryArgs();
            return JsonSerializer.Deserialize<QueryArgs>(args.Value, _JsonOptions) ?? new QueryArgs();
        }

        #endregion

        #region Private-Types

        private sealed class QueryArgs
        {
            public string? FromUtc { get; set; } = null;

            public string? ToUtc { get; set; } = null;

            public string? TenantId { get; set; } = null;

            public string? Model { get; set; } = null;

            public string? Persona { get; set; } = null;

            public int? Limit { get; set; } = null;
        }

        #endregion
    }
}
