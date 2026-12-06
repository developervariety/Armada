# Explicit original-base DoD verification

`POST /api/v1/missions/{id}/rerun-definition-of-done` is a gate-only operator action. It runs the current full workflow profile build and unit-test commands and verifies declared consumers. The changed paths for consumer tests use the verified first-run base, not the current dock start or a moving default branch. Consumer producer worktrees are detached at the retained source commit, never a mutable branch fallback. In this explicit route, unreadable vessel/declaration data and consumer preparation failures are errors even if the ordinary advisory consumer policy would permit a pass. The retained source is checked again after verification. Later-stage persona and doc-only skips do not suppress this explicit verification. Disabled verification is refused.

The caller must be an authenticated global administrator without a mission token or saved Ask scope. The service also enforces this rule. The request has these fields:

```json
{
  "expectedStartedUtc": "LAUNCH_UTC",
  "sourceCommit": "FULL_RETAINED_COMMIT",
  "originalStageBaseCommit": "FULL_FIRST_BASE_COMMIT",
  "reason": "Operator reason for verification"
}
```

The source, launch and base fields are concurrency expectations, not authority. The service reads the immutable `mission.original_stage_base` event that first provisioning writes through the supported database event owner. Its deterministic key permits one first-base record for the mission. Ordinary restarts never replace this event or change mission creation time. A legacy stage record, prior attempt history or restart without that event cannot establish the original base. The service refuses unknown evidence instead of treating a new dock start as the first base.

Only an idle Failed mission with its retained local dock is supported. The dock must have the same owner and vessel. HEAD must equal the retained commit, the tracked checkout must be clean, and Git must prove that the original base precedes the retained commit. The full original-base diff must obey the current mission file scope. A reaped dock, an active captain or rescue, a source mismatch, an unknown base, a Git failure, a permission hold or Harbor checkout gets a named `definition_of_done_rerun_*` refusal. Harbor reconstruction is not supported. No new dock is provisioned.

The action holds the recovery-family and completion/launch boundaries and leases the dock. It does not enter Pending or WorkProduced, so health-loop gate recovery cannot retry this action. A caller must make each later request explicitly.

Each completed execution writes one `mission.definition_of_done_operator_rerun` event. Its event ID is the dedicated durable request/attempt identity. One database insert binds the authenticated operator, request, original base, retained source and result, including cancelled/error outcomes. There is no queued request or mission write that can leave an orphan active attempt. A failed result does not cause an automatic retry.

**NoAutoAcceptance:** The response is verification evidence only. A pass never changes status, clears a hold, resets a counter, launches a captain, hands off a stage, approves a source, or lands work. Existing owner approvals, required reviews, Checks and landing requirements still apply. Default REST, WebSocket and MCP restart behavior is unchanged. This new action is REST-only.

Errors: 400 for an invalid body/reason; 403 for a forbidden caller; 409 for a named state, evidence, source, scope, dock, capability or permission refusal. An executed failing gate returns 200 with its actual evaluation outcome, not a false successful mission state.
