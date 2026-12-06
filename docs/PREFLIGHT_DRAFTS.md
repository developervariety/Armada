# Objective preflight drafts

These REST actions require an authenticated non-mission operator under the existing objective ownership rules. An admin flag is not required; an ordinary operator can act only on its own objectives. Mission-scoped and Ask-scoped credentials cannot act, even when the owner is an administrator. No action uses a model, runs a command, starts a voyage, changes AutoDispatch, or approves automatically. The normal scheduler, role requirements and admission checks remain in force.

## Create and inspect

`POST /api/v1/objectives/{id}/preflight-draft` creates a proposal only for a nonterminal AutoDispatch ON objective whose recorded preflight is incomplete. Read the proposal through the response or the objective's `preparation.preflightDraft`. It is stored in existing objective preparation JSON, separately from `preparation.preflight`. No database schema change is required.

The deterministic draft reads the exact objective snapshot, including source and target anchors, claim states and Check IDs. Each of the fourteen answers stays `Unanswered` with the input digest and a reason that operator evidence review is required. The draft does not infer a Yes or infer No for owner-only question 13. It proposes a review worksheet, not verified answers. A pending proposal must be reviewed or rejected before another draft can replace it.

The proposal carries `id`, `inputSha256`, `questions`, `state`, `createdBy`, `createdUtc`, decision identity/time/reason, and cumulative `draftedCount`, `approvedCount`, `rejectedCount`, `staleCount`, `failedCount`. Actor and time come from the authenticated caller and server. The audit also stores `createdCredentialId`, `createdPrincipalDisplay`, `decidedCredentialId` and `decidedPrincipalDisplay`. A credential identifier can be null for an authentication method without one; supplied client attribution never replaces the authenticated values. Create/update requests cannot supply `preflightDraft`: `preflight_draft_server_owned` refuses the write. Ordinary preparation replacement retains the stored draft.

## Review

`POST /api/v1/objectives/{id}/preflight-draft/decision` accepts:

```json
{
  "draftId": "EXACT_DRAFT_ID",
  "approve": false,
  "reason": "Need current target evidence",
  "questions": []
}
```

Rejection requires a nonempty reason and leaves recorded preflight unchanged. It is permitted after inputs drift so the operator can redraft. Approval uses `approve: true` and fourteen operator-reviewed `questions`: each contains `number`, `answer` (`Yes` or `No`) and a nonempty evidence/basis `note`. Question 13 requires a basis like every other answer; the server never invents it. Supplied answer actor/time fields are ignored and replaced with authenticated identity/server UTC. Existing review-retry evidence is retained. An approved answer that blocks normal admission still blocks it; approval is not force-dispatch.

Approval checks the exact pinned input digest, then compares every persisted objective column and preparation in one provider-native conditional update. A changed source, target, claim, Check ID or other objective input refuses with `draft_inputs_stale`. Nothing copies answers on that refusal. Concurrent decisions consume the pending proposal once. Repeated or mismatched decisions refuse as `preflight_draft_not_pending`. Reload and reject/redraft or re-review; there is no stale override.

Other named refusals are `preflight_draft_not_eligible`, `preflight_draft_pending`, `preflight_draft_not_found`, `preflight_draft_reason_required`, `preflight_draft_review_incomplete`, `preflight_draft_inputs_invalid`, `preflight_draft_operator_required` and `preflight_draft_invalid_json`. REST rejects Ask-scoped tokens at its existing authentication boundary with 401; service entry points also reject Ask context. REST returns 403 for forbidden authenticated actors, 404 for an inaccessible objective, 409 for state/validation refusal and 400 for malformed JSON.

## Sweep and audit

`POST /api/v1/objectives/preflight-drafts/sweep` is an explicit operator action, not a scheduler or timer. It drafts eligible rows lacking a pending proposal. Its response reports `drafted` in this sweep, persisted operator `approved` and `rejected` totals across scanned rows, and `failed` plus objective identities and failure reasons. Counts are not scheduler dispatch counts. Cancellation propagates. Failures do not become silent skips.

The atomic objective row stores decision identity/time, reason and cumulative counts together with the recorded answers. Normal objective snapshots retain that state. Events `objective.preflight_draft.drafted`, `.approved`, `.rejected` retain proposal actions; `.sweep` retains counts and named failures. No audit event grants dispatch authority. If a later event/snapshot write fails, the API reports failure; read the durable row before retrying, because a completed decision is not repeated.

## Verification and rollout

The registered Objective Service tests use the real HTTP/authentication/serialization/database path. Their test-owned wire projections compile without the feature and fail at the absent route before the implementation. They cover unchanged recorded answers, authenticated approval, owner-question basis refusal, source/target/claim/Check drift, rejection, mission/Ask refusal, concurrent decisions and persisted counts. Autonomous Objective Scheduler tests prove a draft remains blocked with `objective_preflight_incomplete` until operator approval.

Run the full Linux gate and the four-provider matrix on the final source. Deployment and live drafted-approved-admitted proof require the normal separate operator release. Source and focused tests alone do not satisfy that live criterion. Rollback restores prior binaries; stored draft JSON is separate from recorded answers and older readers ignore the added field. Do not approve or dispatch work during a rollback.

Stale-input approval refusals and invalid-input drafting failures persist audit-only counters without changing recorded answers. An audit-only failed record has state `Failed` and does not count as a proposal. Redrafting retains cumulative counters. The sweep returns current-attempt `failed` plus persisted `staleTotal` and `failedTotal`. Audit CAS retries are bounded; `preflight_draft_audit_conflict` refuses when the count cannot be stored.
