namespace Armada.Core.Authorization
{
    using System;
    using System.Collections.Generic;

    /// <summary>
    /// Permission levels for API authorization.
    /// </summary>
    public enum PermissionLevel
    {
        /// <summary>
        /// No authentication required.
        /// </summary>
        NoAuthRequired,

        /// <summary>
        /// Requires a valid authenticated identity.
        /// </summary>
        Authenticated,

        /// <summary>
        /// Requires an authenticated admin identity.
        /// </summary>
        AdminOnly,

        /// <summary>
        /// Requires a global admin or a tenant-scoped admin identity.
        /// </summary>
        TenantAdmin
    }

    /// <summary>
    /// Static authorization matrix mapping API endpoints to required permission levels.
    /// </summary>
    public static class AuthorizationConfig
    {
        #region Public-Members

        /// <summary>
        /// Get the required permission level for an endpoint.
        /// </summary>
        /// <param name="method">HTTP method.</param>
        /// <param name="path">Request path (lowercase, without query string).</param>
        /// <returns>Required permission level.</returns>
        public static PermissionLevel GetPermissionLevel(string method, string path)
        {
            method = method.ToUpperInvariant();
            path = path.ToLowerInvariant();

            // NoAuthRequired endpoints
            if (path.EndsWith("/status/health")) return PermissionLevel.NoAuthRequired;
            if (path.EndsWith("/authenticate") && method == "POST") return PermissionLevel.NoAuthRequired;
            if (path.EndsWith("/tenants/lookup") && method == "POST") return PermissionLevel.NoAuthRequired;
            if (path.EndsWith("/onboarding") && method == "POST") return PermissionLevel.NoAuthRequired;
            if (path.StartsWith("/dashboard")) return PermissionLevel.NoAuthRequired;
            if (path == "/") return PermissionLevel.NoAuthRequired;

            // An enumerate route reads a collection through a POST body, so it takes the level of the GET list it
            // mirrors. Every enumerate handler applies the same caller scope as its GET list.
            if (method == "POST" && path.TrimEnd('/').EndsWith("/enumerate"))
            {
                string collection = path.TrimEnd('/');
                return GetPermissionLevel("GET", collection.Substring(0, collection.Length - "/enumerate".Length));
            }

            // These operator worksheets use the existing owner scope; mission and Ask callers remain refused.
            if (method == "POST" && (path == "/api/v1/objectives/preflight-drafts/sweep"
                || _PreflightDraftPattern.IsMatch(path))) return PermissionLevel.Authenticated;

            // AdminOnly endpoints

            // Fleet status aggregates every tenant's captains, missions, voyages and signals, so only a
            // global administrator may read it, like the WebSocket status snapshot. Health stays open above.
            if (path == "/api/v1/status" || path == "/api/v1/status/") return PermissionLevel.AdminOnly;
            if (path == "/api/v1/vessels/local-checkouts" || path == "/api/v1/vessels/import-checkout") return PermissionLevel.AdminOnly;
            if (path == "/api/v1/fleet-actions" || path.StartsWith("/api/v1/fleet-actions/")
                || path == "/api/v1/fleet-action-runs" || path.StartsWith("/api/v1/fleet-action-runs/")) return PermissionLevel.AdminOnly;
            if (path.StartsWith("/api/v1/server")) return PermissionLevel.AdminOnly;
            if (path.StartsWith("/api/v1/settings")) return PermissionLevel.AdminOnly;
            // These routes manage global decision settings and subscription account credentials.
            if (path == "/api/v1/typed-decisions" || path.StartsWith("/api/v1/typed-decisions/")) return PermissionLevel.AdminOnly;
            if (path == "/api/v1/usage-accounts" || path.StartsWith("/api/v1/usage-accounts/")) return PermissionLevel.AdminOnly;
            // A health sweep probes endpoints across all tenants; individual validation stays caller-scoped.
            if (method == "POST" && path.TrimEnd('/') == "/api/v1/model-endpoints/health-check") return PermissionLevel.AdminOnly;
            if (path.StartsWith("/api/v1/backup")) return PermissionLevel.AdminOnly;
            // Usage pricing refresh fetches remote rate cards, so only a global administrator may trigger it.
            // Reading pricing or estimates stays caller-scoped inside WeathertopRoutes.
            if (method == "POST" && path.TrimEnd('/') == "/api/v1/usage/pricing/refresh") return PermissionLevel.AdminOnly;
            // Full Evaluate runs a fleet-wide battery and probes captains, so only a global administrator may start or read it.
            if (path == "/api/v1/evaluations/full" || path.StartsWith("/api/v1/evaluations/full/")) return PermissionLevel.AdminOnly;
            // A battery run dispatches real captain work and spends its tokens, and every run reads fleet-wide state.
            if (path == "/api/v1/battery" || path.StartsWith("/api/v1/battery/")) return PermissionLevel.AdminOnly;
            // The inventory lists server-wide paths, sizes and database tables across every tenant.
            if (path == "/api/v1/storage" || path.StartsWith("/api/v1/storage/")) return PermissionLevel.AdminOnly;
            if (path.StartsWith("/api/v1/restore")) return PermissionLevel.AdminOnly;
            if (path.EndsWith("/tenants") && method == "GET") return PermissionLevel.AdminOnly;
            if (path.EndsWith("/tenants") && method == "POST") return PermissionLevel.AdminOnly;
            if (_TenantIdPattern.IsMatch(path) && (method == "PUT" || method == "DELETE")) return PermissionLevel.AdminOnly;

            // Prompt templates are shared by every tenant and found by name alone, so a change
            // affects all tenants.
            if (path.StartsWith("/api/v1/prompt-templates") && method != "GET") return PermissionLevel.AdminOnly;

            // The inbox and Ask answer from fleet-wide state that carries no tenant or user
            // scope, so only a global administrator may read them.
            if (path == "/api/v1/inbox" || path.StartsWith("/api/v1/inbox/")) return PermissionLevel.AdminOnly;
            if (path == "/api/v1/ask" || path.StartsWith("/api/v1/ask/")) return PermissionLevel.AdminOnly;

            // Long-running background jobs carry no tenant or user scope, so only a global administrator
            // may read them, as with the armada_job_status tool.
            if (path == "/api/v1/jobs" || path.StartsWith("/api/v1/jobs/")) return PermissionLevel.AdminOnly;

            // Confirming a stopped Harbor orphan releases its durable mission and dock fence, so only a global
            // administrator may assert this external process identity.
            const string harborConfirmPrefix = "/api/v1/harbor-runners/jobs/";
            const string harborConfirmSuffix = "/confirm-stopped";
            if (method == "POST"
                && path.StartsWith(harborConfirmPrefix, StringComparison.Ordinal)
                && path.EndsWith(harborConfirmSuffix, StringComparison.Ordinal))
            {
                int jobIdLength = path.Length - harborConfirmPrefix.Length - harborConfirmSuffix.Length;
                if (jobIdLength > 0
                    && path.IndexOf('/', harborConfirmPrefix.Length, jobIdLength) < 0)
                    return PermissionLevel.AdminOnly;
            }

            // Stopping every captain and processing the whole merge queue act on every tenant at once, so
            // only a global administrator may run them. Processing one merge entry stays tenant-scoped.
            if (path.TrimEnd('/') == "/api/v1/captains/stop-all" && method == "POST") return PermissionLevel.AdminOnly;
            // A captain model probe sends a provider request. Only a global administrator may run one.
            if (method == "POST" && path.StartsWith("/api/v1/captains/") && path.TrimEnd('/').EndsWith("/probe"))
                return PermissionLevel.AdminOnly;
            if (path.TrimEnd('/') == "/api/v1/merge-queue/process" && method == "POST") return PermissionLevel.AdminOnly;
            if (path.StartsWith("/api/v1/merge-queue/") && path.TrimEnd('/').EndsWith("/delivery-evidence") && method == "POST") return PermissionLevel.AdminOnly;

            // A workspace command runs as the server process with the server's filesystem, network and credentials,
            // so it is host shell access: only a global administrator may run one.
            if (method == "POST" && path.StartsWith("/api/v1/workspace/") && path.TrimEnd('/').EndsWith("/exec")) return PermissionLevel.AdminOnly;

            // The Mux routes read the server's own Mux endpoint configuration and pass a caller-chosen config
            // directory to the Mux CLI, so they expose server-wide settings and probe server paths.
            if (path == "/api/v1/runtimes/mux" || path.StartsWith("/api/v1/runtimes/mux/")) return PermissionLevel.AdminOnly;

            // Code-index routes use POST bodies for search/graph reads and refresh requests.
            // Route handlers enforce the vessel ACL after authentication.
            if (path.StartsWith("/api/v1/vessels/") && path.Contains("/code-index/")) return PermissionLevel.Authenticated;

            // TenantAdmin endpoints
            if (path.EndsWith("/users") && method == "POST") return PermissionLevel.TenantAdmin;
            if (path.StartsWith("/api/v1/fleets") && method != "GET") return PermissionLevel.TenantAdmin;
            if (path.StartsWith("/api/v1/vessels") && method != "GET") return PermissionLevel.TenantAdmin;
            if (path.StartsWith("/api/v1/captains") && method != "GET") return PermissionLevel.TenantAdmin;
            if (path.StartsWith("/api/v1/voyages") && method != "GET") return PermissionLevel.TenantAdmin;
            if (path.StartsWith("/api/v1/missions") && method != "GET") return PermissionLevel.TenantAdmin;
            if (path.StartsWith("/api/v1/playbooks") && method != "GET") return PermissionLevel.TenantAdmin;
            if (path.StartsWith("/api/v1/workflow-profiles") && method != "GET") return PermissionLevel.TenantAdmin;
            if (path.StartsWith("/api/v1/environments") && method != "GET") return PermissionLevel.TenantAdmin;
            if (path.StartsWith("/api/v1/releases") && method != "GET") return PermissionLevel.TenantAdmin;
            if (path.StartsWith("/api/v1/deployments") && method != "GET") return PermissionLevel.TenantAdmin;
            if (path.StartsWith("/api/v1/incidents") && method != "GET") return PermissionLevel.TenantAdmin;
            if (path.StartsWith("/api/v1/runbooks") && method != "GET") return PermissionLevel.TenantAdmin;
            if (path.StartsWith("/api/v1/runbook-executions") && method != "GET") return PermissionLevel.TenantAdmin;
            if (path.StartsWith("/api/v1/objectives") && method != "GET") return PermissionLevel.TenantAdmin;
            if (path.StartsWith("/api/v1/backlog") && method != "GET") return PermissionLevel.TenantAdmin;
            if (path.StartsWith("/api/v1/objective-refinement-sessions") && method != "GET") return PermissionLevel.TenantAdmin;
            if (path.StartsWith("/api/v1/planning-sessions") && method != "GET") return PermissionLevel.TenantAdmin;
            if (path.StartsWith("/api/v1/docks") && method != "GET") return PermissionLevel.TenantAdmin;
            if (path.StartsWith("/api/v1/signals") && method != "GET") return PermissionLevel.TenantAdmin;
            if (path.StartsWith("/api/v1/events") && method != "GET") return PermissionLevel.TenantAdmin;
            if (path.StartsWith("/api/v1/merge-queue") && method != "GET") return PermissionLevel.TenantAdmin;
            if (path.StartsWith("/api/v1/request-history") && method != "GET") return PermissionLevel.TenantAdmin;
            if (path.StartsWith("/api/v1/harbor-runners") && method != "GET") return PermissionLevel.TenantAdmin;

            // Writing into a vessel's working tree changes the vessel like any other vessel write. Deleting
            // token-usage records removes accounting evidence, like deleting events or request history.
            if (path.StartsWith("/api/v1/workspace/") && method != "GET") return PermissionLevel.TenantAdmin;
            if (path.StartsWith("/api/v1/token-usage") && method != "GET") return PermissionLevel.TenantAdmin;

            // Reliability reports aggregate across a tenant's users and pipelines, requiring a tenant or global administrator.
            if (path == "/api/v1/reliability" || path.StartsWith("/api/v1/reliability/")) return PermissionLevel.TenantAdmin;
            // Check runs execute commands in a vessel's working directory and write the evidence the Judge and voyage
            // gates read, so running, importing, retrying, syncing or deleting one needs a tenant administrator.
            // A command override is refused inside the service for every caller that is not a global administrator.
            if (path.StartsWith("/api/v1/check-runs") && method != "GET") return PermissionLevel.TenantAdmin;

            // Personas and pipelines belong to a tenant. Their handlers find the record inside the
            // caller's tenant.
            if ((path == "/api/v1/project-profiles" || path.StartsWith("/api/v1/project-profiles/")) && method != "GET") return PermissionLevel.TenantAdmin;
            if ((path == "/api/v1/skills" || path.StartsWith("/api/v1/skills/")) && method != "GET") return PermissionLevel.TenantAdmin;
            if (path.StartsWith("/api/v1/personas") && method != "GET") return PermissionLevel.TenantAdmin;
            if (path.StartsWith("/api/v1/pipelines") && method != "GET") return PermissionLevel.TenantAdmin;

            // User and credential changes need only a login here: a user may change its own account and
            // credentials. Whether the caller may act on the target user is decided by UserManagementRule in the
            // handler, because it depends on the target's privilege.

            // Everything else requires authentication
            return PermissionLevel.Authenticated;
        }

        #endregion

        #region Private-Members

        private static readonly System.Text.RegularExpressions.Regex _PreflightDraftPattern =
            new System.Text.RegularExpressions.Regex(@"\A/api/v1/objectives/[^/]+/preflight-draft(?:/decision)?\z",
                System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

        private static readonly System.Text.RegularExpressions.Regex _TenantIdPattern =
            new System.Text.RegularExpressions.Regex(@"/tenants/[^/]+$", System.Text.RegularExpressions.RegexOptions.Compiled);

        #endregion
    }
}
