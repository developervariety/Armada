namespace Armada.Server.Mcp.Tools
{
    using System;
    using System.Text.Json;
    using System.Threading;
    using System.Threading.Tasks;
    using Armada.Core.Database;
    using Armada.Core.Enums;
    using Armada.Core.Models;
    using Armada.Core.Services;

    /// <summary>
    /// Registers the typed stage submit tools (<c>armada_submit_plan</c>, <c>armada_submit_verdict</c>,
    /// <c>armada_submit_result</c>) and the read tool <c>get_mission_submissions</c>. A submit tool takes the stage's
    /// text in the stage's own format, validates it with the same parser that reads the marker text, and stores it.
    /// Only a captain's mission credential may submit, only for its own running mission, and only the kind its
    /// persona produces. The read tool and the REST route <c>GET /api/v1/missions/{id}/submissions</c> share
    /// <see cref="StageSubmissionReader"/>.
    /// </summary>
    public static class McpStageSubmissionTools
    {
        #region Public-Members

        /// <summary>Registered name of the plan submit tool.</summary>
        public const string SubmitPlanToolName = "armada_submit_plan";

        /// <summary>Registered name of the verdict submit tool.</summary>
        public const string SubmitVerdictToolName = "armada_submit_verdict";

        /// <summary>Registered name of the result submit tool.</summary>
        public const string SubmitResultToolName = "armada_submit_result";

        /// <summary>Registered name of the read tool.</summary>
        public const string ReadToolName = "get_mission_submissions";

        #endregion

        #region Private-Members

        private static readonly JsonSerializerOptions _JsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        };

        #endregion

        #region Public-Methods

        /// <summary>
        /// Register the submit and read tools.
        /// </summary>
        /// <param name="register">Tool registration delegate.</param>
        /// <param name="database">Database driver.</param>
        /// <param name="submissions">Stage submission service.</param>
        public static void Register(RegisterToolDelegate register, DatabaseDriver database, StageSubmissionService submissions)
        {
            if (register == null) throw new ArgumentNullException(nameof(register));
            if (database == null) throw new ArgumentNullException(nameof(database));
            if (submissions == null) throw new ArgumentNullException(nameof(submissions));

            register(
                SubmitPlanToolName,
                "Architect only: submit your plan for your own mission. 'plan' is the full plan text, including the ```armada-plan fence, exactly as you would print it. Armada validates it with the plan parser (including the final-integration barrier rules) and stores it. The answer says 'Valid' and lists 'Errors' when the parser refused it; fix them and submit again. Completion uses your latest valid submission; your printed output stays the fallback.",
                new
                {
                    type = "object",
                    properties = new
                    {
                        plan = new { type = "string", description = "The plan text with its armada-plan fence." },
                        missionId = new { type = "string", description = "Optional: your own mission id. Any other id is refused." }
                    },
                    required = new[] { "plan" }
                },
                (args) => SubmitAsync(args, submissions, StageSubmissionKindEnum.Plan));

            register(
                SubmitVerdictToolName,
                "Judge only: submit your verdict for your own mission. 'verdict' is PASS, FAIL or NEEDS_REVISION; 'report' is your full review report. A PASS report must hold the acceptance walk (one evidenced MET entry per criterion), and any [ARMADA:VERDICT] line in the report must agree with 'verdict'. The answer says 'Valid' and lists 'Errors' when validation refused it; fix them and submit again. Completion uses your latest valid submission and still applies every Judge evidence and check rule.",
                new
                {
                    type = "object",
                    properties = new
                    {
                        verdict = new { type = "string", @enum = new[] { "PASS", "FAIL", "NEEDS_REVISION" }, description = "Your verdict." },
                        report = new { type = "string", description = "Your full review report." },
                        missionId = new { type = "string", description = "Optional: your own mission id. Any other id is refused." }
                    },
                    required = new[] { "verdict", "report" }
                },
                (args) => SubmitAsync(args, submissions, StageSubmissionKindEnum.Verdict));

            register(
                SubmitResultToolName,
                "Every persona except Architect and Judge: submit your stage report for your own mission. 'report' is the full report with every section your persona's template requires. The answer says 'Valid' and lists 'Errors' (missing sections) when validation refused it; fix them and submit again. Completion uses your latest valid submission; your printed output stays the fallback and still carries your [ARMADA:RESULT] line.",
                new
                {
                    type = "object",
                    properties = new
                    {
                        report = new { type = "string", description = "Your full stage report." },
                        missionId = new { type = "string", description = "Optional: your own mission id. Any other id is refused." }
                    },
                    required = new[] { "report" }
                },
                (args) => SubmitAsync(args, submissions, StageSubmissionKindEnum.Result));

            register(
                ReadToolName,
                "List the typed plan, verdict and result submissions of one mission, newest first, with each one's validity and validation errors. Reads only missions in the caller's scope; a mission credential reads only its own mission. An unreadable mission answers not found.",
                new
                {
                    type = "object",
                    properties = new
                    {
                        missionId = new { type = "string", description = "Mission id (msn_ prefix)." }
                    },
                    required = new[] { "missionId" }
                },
                (args) => ReadAsync(args, database));
        }

        #endregion

        #region Private-Methods

        private static async Task<object> SubmitAsync(JsonElement? args, StageSubmissionService submissions, StageSubmissionKindEnum kind)
        {
            SubmitArgs request = new SubmitArgs();
            if (args.HasValue && args.Value.ValueKind == JsonValueKind.Object)
                request = JsonSerializer.Deserialize<SubmitArgs>(args.Value, _JsonOptions) ?? new SubmitArgs();

            AuthContext caller = McpCallerContext.Require();
            CancellationToken callCancellation = McpCallerContext.CallToken;
            string? text = kind == StageSubmissionKindEnum.Plan ? request.Plan : request.Report;
            StageSubmissionOutcome outcome = await submissions.SubmitAsync(
                caller, request.MissionId, kind, text, request.Verdict, callCancellation).ConfigureAwait(false);
            if (outcome.Submission == null)
                return new { Error = outcome.RefusalMessage, Code = outcome.RefusalCode };
            return new
            {
                SubmissionId = outcome.Submission.Id,
                Kind = outcome.Submission.Kind,
                Valid = outcome.Submission.Valid,
                Errors = outcome.Errors
            };
        }

        private static async Task<object> ReadAsync(JsonElement? args, DatabaseDriver database)
        {
            ReadArgs request = new ReadArgs();
            if (args.HasValue && args.Value.ValueKind == JsonValueKind.Object)
                request = JsonSerializer.Deserialize<ReadArgs>(args.Value, _JsonOptions) ?? new ReadArgs();

            AuthContext caller = McpCallerContext.Require();
            CancellationToken callCancellation = McpCallerContext.CallToken;
            StageSubmissionReport? report = await StageSubmissionReader.ReadAsync(
                database, caller, request.MissionId, callCancellation).ConfigureAwait(false);
            if (report == null) return new { Error = "Mission not found" };
            return report;
        }

        #endregion

        #region Private-Classes

        private sealed class SubmitArgs
        {
            public string? MissionId { get; set; } = null;

            public string? Plan { get; set; } = null;

            public string? Verdict { get; set; } = null;

            public string? Report { get; set; } = null;
        }

        private sealed class ReadArgs
        {
            public string? MissionId { get; set; } = null;
        }

        #endregion
    }
}
