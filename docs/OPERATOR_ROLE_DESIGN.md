# Proposed non-admin Operator role

## Status and scope

This is a completed design, not a role activation or credential migration. The source change adds command-origin refusal and telemetry privacy controls under the existing roles. It does not add a role enum, grant a permission, change the default user's administrator flag, change credentials, or approve a deployment.

The proposed role is **Operator**. Its binding is explicit to a tenant and user, not a global administrator and not a tenant administrator. The role can read caller-scoped Check evidence, run commands resolved from existing approved workflow profiles, and retry a profile-origin Check under current profile resolution. It cannot submit raw shell text, edit workflow profiles, import arbitrary execution proof, replace command-origin receipts, bypass required Checks, change owner holds, or obtain global filesystem, provider, credential, restore, purge or server control.

## Complete operation map

[OPERATOR_CAPABILITY_MAP.json](OPERATOR_CAPABILITY_MAP.json) names each current explicit MCP and REST registration with its exact registration file/line, current static authorization anchor and proposed disposition. It includes all 238 MCP and 402 REST registrations in the reviewed source. There are no unresolved operation names; the generic MCP forwarding wrapper is identified separately and creates no additional tool. Source aliases are resolved to their registered names. REST generic-body registrations are included.

Only these MCP operations move from the ordinary global-admin catalog to the proposed caller-scoped Operator capability: `get_check_run`, `run_check` without `commandOverride`, and `retry_check_run` with exact profile-origin provenance. Every other ordinary admin-only MCP operation remains admin-only. Existing caller-scoped tools keep their present scope; existing tenant-admin tools are not granted by the new role. Mission and Ask catalogs stay separate, and their restrictions run before the administrator exception.

The proposed REST capability covers `GET /api/v1/check-runs`, `POST /api/v1/check-runs/enumerate`, `GET /api/v1/check-runs/{id}`, `POST /api/v1/check-runs` for profile commands only, and `POST /api/v1/check-runs/{id}/retry` for profile-origin provenance only. Read routes already require authentication and ownership; the design adds no broader read scope. The two execution routes currently require TenantAdmin and would receive a separate explicit Operator capability only during an approved future role implementation. Other AdminOnly and TenantAdmin operations retain their existing level. Public/authenticated entry points retain their present rules and handler ownership checks. An Operator binding never implies TenantAdmin or IsAdmin.

The authoritative current boundaries are `src/Armada.Server/Mcp/McpToolAccessPolicy.cs::IsAllowed`, `src/Armada.Server/Mcp/AskToolPolicy.cs`, and `src/Armada.Core/Authorization/AuthorizationConfig.cs::GetPermissionLevel`. Every map row links its actual registration and the relevant boundary. Actual record ownership remains enforced by the operation's service; the table is not a substitute for that check. The map is a source inventory, not a claim that these new grants are active.

## Raw commands and exact retry provenance

`CheckRunService.RunCoreAsync` rejects a raw `commandOverride` unless the actor is authenticated, globally administrative and has no mission or Ask scope. An administrator-owned captain or Ask token cannot borrow that raw-command authority. Both direct service entry and registered MCP handlers use the same owner. Transport catalog checks remain in place as an additional boundary.

Every new Check records `check_run.command_authority` before a process can start. The receipt records only a version, an opaque fingerprint and whether the request used a raw override. The fingerprint binds Check ID, tenant, user, vessel, workflow profile, source, Check type and exact command. It stores no command or environment text. A non-global retry requires exactly one valid server receipt with profile origin and an unchanged binding. An override-origin receipt, missing or unknown legacy provenance, duplicate receipt, changed binding or malformed receipt refuses with the existing `CheckRunService.CommandOverrideRefusal`. No new Check or process starts on refusal. An imported record keeps its existing explicit imported-Check refusal.

The server has no general event-creation REST route or MCP tool that a captain can use to mint provenance. Mission and Ask catalogs cannot call raw Check execution tools or create events. Existing event deletion cannot increase authority: loss of a receipt makes retry fail closed.

Legacy Checks are not backfilled from their command text or from equality with a current profile. Equal text does not establish original authority. The supported migration is a new profile-resolved Check, which records fresh server provenance. An unscoped global administrator retains the existing explicit raw retry authority. That is not granted to the proposed Operator role.

## Privacy and shared cache disclosure

`DOTNET_CLI_TELEMETRY_OPTOUT=1` reaches Check and definition-of-done commands after configured profile/retry overlays. A configured `0` does not opt the host into telemetry. The common POSIX controller and remote Linux gate build export `1` before dotnet children. Existing nonprivacy environment configuration remains supported.

Check commands share the Admiral operating-system account's NuGet global-packages cache unless the workflow selects another cache. The usual cache is `$HOME/.nuget/packages` or `%USERPROFILE%\.nuget\packages`. A Check can read packages restored by other work under that account. The shared cache is not a per-Check or per-tenant isolation boundary. Telemetry opt-out does not stop package restore network access or isolate that cache. The present-tense Check disclosure is also in [delivery operations](DELIVERY_OPERATIONS.md#check-privacy-and-shared-package-cache).

## Migration and rollback

1. Keep all existing administrator flags and credentials unchanged. Obtain explicit owner approval for a separate role implementation and migration. Do not demote or rotate the default user as a side effect of this design.
2. Implement a distinct tenant/user Operator binding and only the map's five REST and three MCP Check capabilities. Keep global/tenant-admin exceptions separate. Review every handler's ownership and command-argument validation. An Operator cannot write profiles or impersonate an owner.
3. Before any grant, prove non-admin run/retry raw refusals, mission/Ask refusal, own-versus-other scope, unknown legacy provenance, ordinary profile retry, and required normal gates. Preview the capability delta for the exact proposed identity. Obtain the owner's approval of that delta.
4. Only then issue a separately scoped Operator credential through the normal authenticated account-management path. Use a controlled canary, read its actual evidence, and retain the unchanged administrator credential for recovery. No credential is issued by this source change or document.
5. Rollback revokes only that separately approved Operator grant/credential, stops new Operator Check requests, and restores the previously approved binary/configuration under the normal release process. Existing default admin flags and credentials remain unchanged. Preserve Check records, original output and command-origin receipts. Do not manufacture legacy receipts, rewrite historical commands, or mark unrun Checks as passed. A missing receipt continues to require a new profile Check.

## Proof owners and remaining release evidence

The registered MCP Check Run Tools owner tests invoke the actual `run_check` and `retry_check_run` handlers with non-admin, administrator-owned mission and Ask contexts. They use real marker commands to prove process refusal, not source text. A positive profile-origin retry remains executable; changed command provenance is refused. The existing Workflow Profile Check Run Service owner retains its non-admin run refusal and profile retry tests.

Build Server Environment tests remove inherited variables and read the effective environment from actual Check and definition-of-done child commands, including profiles that try telemetry `0`. A second test launches the real common gate controller with an SDK fixture and reads both child environments with an unset or configured-zero parent value. The SDK fixture proves shell-controller environment propagation only; it is not SDK build/test proof.

Focused RED/GREEN/rollback, the full Linux gate and independent review must be read before source acceptance. No actual credential migration or production role rollout is authorized by green source tests. Deployment remains a separate operator release.

### Newly armed Check provenance

New voyage and stale-supersession arming records receive an exact `check_run.profile_armed` receipt. This authorizes only an unchanged Armada Pending record whose command is still unresolved; it does not authorize placeholder shell execution. The existing pending owner must still find reviewable work, pass readiness, and resolve the profile command. That owner then writes one final `check_run.command_authority` receipt before execution. Native Slop creation writes its actual native command receipt. Changed, imported, unknown legacy, or override-origin commands do not gain authority from this migration. Both receipt event types must remain while their Check records remain. No existing credentials or roles are changed.
