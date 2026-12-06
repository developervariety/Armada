# Managed captain command lease boundary

`RequireManagedCaptainCommandLease` defaults to `false`. Enabling it requires normal source preparation, gates and owner admission. This work does not change any live setting, hold, profile, mission, counter or scheduler limit.

## Supported and unsupported execution routes

| Route | Enforcement when the setting is enabled |
| --- | --- |
| Local API endpoint captain `run_command` | Trusted admission runs before the bounded process runner. Focused tests, full suites and arbitrary scripts all require a lease; no shell classifier is used. |
| Exact server-resolved profile `BuildCommand` at the verified current dock root | Ordinary-build exception. The trusted profile environment is applied by the server-owned permit. Caller cwd/environment overrides, appended tokens and a different command do not qualify. |
| Claude Code, Codex, Cursor, Gemini CLI, OpenCode and Mux native shells | Unsupported. Captain launch refuses `suite_lease_runtime_boundary_unsupported` when enforcement is required. No claim of native hook or OS interception is made. |
| Harbor-owned or remote captain command execution | Unsupported. Required-enforcement launch refuses before starting the runtime. |
| Native Armada Checks, DoD gates and merge-queue commands | Existing host/profile locks remain unchanged; these are not captain managed-shell calls. |
| Dashboard Ask/chat | No managed command tool is enabled by this capability. |

The exact build exception trusts the operator-owned command and its environment, including the build's code, hooks and child commands. A build can itself invoke tests. This is an explicit trusted configuration boundary, not a claim that arbitrary program semantics can be classified or that all OS execution paths are intercepted. No model output or ordinary stdout grants authority.

## Lease authority

`armada_suite_lease` still acquires the existing per-vessel suite lock and host command slot. An acquire response that is queued is not authority. With enforcement enabled, a grant also records a source-bound event and a durable coordination resource through the supported database owners. The binding names mission, tenant, user, captain, dock, launch timestamp, source commit, actual host-grant generation and expiry. A persisted record alone cannot start a command: the same physical host grant must still exist in this server process.

Before a covered command starts, the guard checks the current native mission launch, dock root/resource, durable grant and expiry, and actual Git HEAD. Expiry must cover the requested command timeout. A changed source needs explicit release/reacquire. Wrong mission/owner/launch/source, absent evidence, queued or released slots, expired/insufficient leases and unavailable Git/storage refuse with a named `suite_lease_*` result before any shell process starts. A restart cannot resurrect a persisted grant without the live host slot.

Admission pins the actual slot generation. Release revokes new admissions at once. An already-admitted command keeps the physical slot until its real bounded process ends, so a concurrent release cannot let another suite overlap it. Its real exit code, timeout/cancellation, output bounds and process cleanup remain unchanged. Mission termination still revokes its registry grant. Old durable evidence never authorizes later launches or retroactively approves earlier commands.

## Proof scope

Registered `Run Command Tool` tests execute a marker-writing command through the real process boundary. Missing/queued/released/wrong-owner/expired refusal controls must leave no marker. A valid pin must preserve a real nonzero process exit and dispose only after the command ends. Registered `Captain Suite Lease` controls check supported persistence, exact ownership/source/expiry, release revocation and deferred physical slot release. Source-only checks or a prompt warning are not behavioral proof. Run the focused tests and the full Linux gate before enabling the capability.

## Quarantined command recovery

Uncertain command cleanup blocks new managed commands but preserves the logical
captain lease. Its command pin has no automatic expiry. A global operator with
no mission or Ask scope can use `armada_suite_lease` with `action: "recover"` and
the reported `quarantineId`. The server derives the owner from the real permit;
a request cannot replace that binding or assert cleanup.

A fresh native proof must confirm that the original parent stopped, no marked
descendant remains, every relevant process can be inspected, and the sweep has
no error. A pass that signals a child does not release the pin. Request recovery
again after the child stops. Unreadable host process state stays refused.

The server audits the request and native proof before release and records the
completion. Recovery releases only the proven command pin, not an active
captain grant, and never grants permission to run a suite. Terminal durable
cleanup also requires the exact stopped launch and zero remaining pins. A
storage failure retains the exact recovery identity for an audited retry.
There is no force or time-to-live bypass, and missing state after restart does
not prove that a prior process stopped.

A managed cancellation request is not a confirmed stop. The API runtime waits
for its actual loop to finish before reporting a stopped result. It removes the
exact tracked run before publishing that receipt or exit callbacks. Asynchronous
lease cleanup remains separately fenced; the receipt does not release command pins. If the bounded
wait expires, `managed_loop_stop_unconfirmed` refuses stop-dependent state changes.
After loop completion, exact-launch cleanup returns its physical grant and
clears durable authority only when no command pin remains. Exit handling retries
that cleanup even when cancellation or rerouting changed the mission state.
A superseded process returns only the grant captured before its confirmed stop;
a late exit cannot release a replacement attempt's grant. Unknown cleanup keeps
its fence and requires the existing operator recovery procedure.

The operator stop handler uses the same tracked managed run as the runtime that
launched it. A different runtime instance does not create a separate stop fence.
A grant write rechecks that its committed launch still exists after storage; a
stopped, forgotten or replaced launch cannot receive execution permission from
an in-flight grant write.
