namespace Armada.Server.Mcp
{
    using System;
    using System.Collections.Generic;
    using Armada.Core.Models;
    using Armada.Server.Mcp.Tools;

    /// <summary>
    /// Decides which MCP tools an authenticated caller may list and call.
    ///
    /// Most of the catalog is operator control with no tenant or user scope: dispatch, landing,
    /// deployment, restore, purge and server control. Only a global administrator may use it. Any
    /// other authenticated caller reaches only the tools that apply the caller's own scope, so MCP
    /// never grants a narrower role more than the REST API does.
    ///
    /// A captain calls with a mission token, which carries the mission owner's identity. The token
    /// reaches the caller-scoped tools and the read-only voyage tools, and never operator control,
    /// even when the owner is an administrator: a mission is not the operator. Every tool a caller may
    /// call is also listed to it, and a model pays for each listed definition on every request.
    /// </summary>
    public static class McpToolAccessPolicy
    {
        #region Public-Members

        /// <summary>
        /// Tools that read or change only what the caller may see under the shared ownership rule.
        /// </summary>
        public static IReadOnlyCollection<string> CallerScopedTools => _CallerScopedTools;

        /// <summary>
        /// Tools a tenant administrator may also call. Each finds its record through the shared caller scope and
        /// changes it only when the shared ownership rule lets the caller edit it, as the REST routes do, so a tenant
        /// administrator changes only their own tenant's records.
        /// </summary>
        public static IReadOnlyCollection<string> TenantAdminTools => _TenantAdminTools;

        /// <summary>
        /// Read-only tools a mission caller may reach in addition to <see cref="CallerScopedTools"/>.
        /// </summary>
        public static IReadOnlyCollection<string> MissionReadTools => _MissionReadTools;

        #endregion

        #region Private-Members

        private static readonly HashSet<string> _CallerScopedTools = new HashSet<string>(StringComparer.Ordinal)
        {
            "get_persona",
            "get_pipeline",
            "get_prompt_template",
            "list_prompt_templates",
            "create_memory",
            "get_memory",
            "search_memory",
            McpContextSearchTools.ToolName,
            "update_memory",
            "delete_memory",

            // The captain-facing typed-decision tool, its pre-shaped helpers, and the runner for an
            // operator's own custom decisions. They redact before egress, record one event per call,
            // and have no side effect on any Armada record, so a mission caller may reach them like
            // the memory tools. A custom decision is advisory by construction: its surface and its
            // binding come from a fixed non-approving list, so running one lands, dispatches and
            // approves nothing either. Creating or editing a custom decision stays a settings write,
            // which a mission caller cannot make.
            "armada_typed_decision",
            "armada_score_items",
            "armada_check_premise",
            "armada_memory_triage",
            "armada_check_prior_art",
            "armada_change_quality",
            "armada_corpus_prelabel",
            "armada_run_custom_decision",

            // The mission change summary. It takes no vessel, path, URL or commit argument: the mission comes from
            // the caller (a mission credential reads only its own), and the vessel and both commits come from that
            // mission's recorded evidence. It is read-only, bounded, and budgeted per mission credential.
            "armada_mission_change_summary",

            // Harbor job tools apply the shared runner authorization rule to every job, and stopping also needs
            // the tenant administrator level the REST route requires.
            "armada_harbor_jobs",
            "armada_harbor_job",
            "armada_harbor_job_stop",

            // Captain suite lease: acquire and release the same host and per-vessel full-suite slots
            // the definition-of-done gate and armed checks use. Scoped to the mission credential.
            McpSuiteLeaseTools.ToolName,

            // Typed stage submissions. A submit tool stores only for the caller's own mission credential, its own
            // running mission, and the kind its persona produces; every other caller is refused inside the tool. The
            // read tool reads through the caller's scope and writes no record.
            McpStageSubmissionTools.SubmitPlanToolName,
            McpStageSubmissionTools.SubmitVerdictToolName,
            McpStageSubmissionTools.SubmitResultToolName,
            McpStageSubmissionTools.ReadToolName
        };

        // Read-only voyage tools a mission caller may also reach, so a captain can reconstruct its own
        // voyage (the Recorder does). Each reads through the caller's scope and writes no record.
        private static readonly HashSet<string> _MissionReadTools = new HashSet<string>(StringComparer.Ordinal)
        {
            "armada_enumerate",
            "armada_mission_status",
            "armada_get_mission_log",
            "armada_voyage_status",
            "armada_mission_output",
            "armada_research_replay_output",
            "get_objective"
        };

        private static readonly HashSet<string> _TenantAdminTools = new HashSet<string>(StringComparer.Ordinal)
        {
            "create_persona",
            "update_persona",
            "delete_persona",
            "create_pipeline",
            "update_pipeline",
            "delete_pipeline",
            McpReliabilityTools.ModelScorecardToolName,
            McpReliabilityTools.PipelineToolName
        };

        #endregion

        #region Public-Methods

        /// <summary>
        /// Decide whether a caller may list and call a tool.
        /// </summary>
        /// <param name="caller">Authenticated caller.</param>
        /// <param name="toolName">Tool name.</param>
        /// <returns>True when allowed.</returns>
        public static bool IsAllowed(AuthContext caller, string toolName)
        {
            if (caller == null || !caller.IsAuthenticated) return false;
            if (String.IsNullOrEmpty(toolName)) return false;
            if (AskToolPolicy.IsPermissionPrompt(toolName)) return AskToolPolicy.HasScope(caller) && AskToolPolicy.IsAllowed(caller, toolName);
            if (AskToolPolicy.HasScope(caller)) return AskToolPolicy.IsAllowed(caller, toolName);
            if (!String.IsNullOrEmpty(caller.MissionId))
                return _CallerScopedTools.Contains(toolName) || _MissionReadTools.Contains(toolName)
                    || toolName == McpMissionMailTools.ToolName;
            if (caller.IsAdmin) return true;
            if (caller.IsTenantAdmin && _TenantAdminTools.Contains(toolName)) return true;
            return _CallerScopedTools.Contains(toolName);
        }

        #endregion
    }
}
