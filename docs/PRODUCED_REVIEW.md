# Independent review of a produced review stage

This operator action creates a new report-only review chain. It does not restart, cancel, rewrite or complete the original stage. Original reports, status history, attempt charges, recovery counters and owner holds stay unchanged. A new review does not accept the original campaign or release any original hold.

## Eligibility and authority

Use `POST /api/v1/missions/{id}/produced-review`. Only a currently active, exact-owner global administrator without mission or Ask scope can preview or apply. The service revalidates that authority through the existing operator owner. No MCP tool, captain permission, model pin or Verification-mode grant is added.

The supported boundary is native, retained, linear pipeline work. The original voyage must be terminal. The selected Linter, TestEngineer or PortingReferenceAnalyst has produced a retained report and exact source commit; its immediate predecessor must retain the same commit, so a completion commit is not guessed to be the original input. Every original mission must have the same owner/vessel and intact linear dependency order, with no process, launch provisioning, attached captain or completion in flight. Original owner holds may remain set; this action never clears them.

Prepare a distinct, unused Research objective through the normal operator planning/preflight process. Its vessel, `startFromRef`, preparation source and target anchors name the exact source commit. Its existing active pipeline preserves every original role and order, including the revising Worker before the final Judge. The route does not create a pipeline, omit roles, inherit a stored stage skip, force preflight or choose a captain. Current routing and permissions remain in force. Every new stage uses existing Research mode, not Implementation or Verification. Independence means a new mission/attempt and full new review, not a promise of a different provider or model.

The exact Git object must exist in the owned vessel's native repository. There is no main/default-branch fallback. Retained original launch instructions for the selected review must exist. The shared Research replay instruction owner captures them with its existing path, open-file and byte bounds. A truncated prior report is refused rather than relabelled complete.

Original content-based prestaged inputs are copied with their exact content and destination, read-only, to every new stage through normal staging. All original stages' content inputs are included. Conflicting content for one destination refuses. Path-based inputs without pinned content refuse as `produced_review_path_input_requires_pinned_content`; the action does not read an arbitrary path or guess that its current bytes match the old input. Standard prestaged-file validation remains required.

## Preview and apply

Choose one request ID and keep it for retries:

```json
{
  "dryRun": true,
  "requestId": "01234567-89ab-cdef-0123-456789abcdef",
  "sourceCommit": "EXACT_LOWERCASE_GIT_OBJECT_ID",
  "reviewObjectiveId": "REVIEW_OBJECTIVE_ID",
  "pipelineId": "EXISTING_PIPELINE_ID"
}
```

The preview returns original mission/voyage IDs, source, review objective, pipeline, all roles, original report/instruction/content digests, authenticated actor, server time and a `fingerprint`. It starts no voyage. The normal dispatch preflight must pass even for the preview.

Apply with the same fields, `dryRun: false` and `expectedFingerprint` copied from that preview. Omitted `dryRun` defaults to true. Approval is explicit; no timer or scheduler applies this action automatically.

The input fingerprint binds the original full mission inventory and reports, original voyage, vessel, distinct review objective, current pipeline, retained instructions, content inputs, routing and configuration. Changed inputs require a new preview. The new chain's brief contains safe secret-redacted original reports/instructions and their separately named original-byte digests. Redacted display text is not claimed to have the original bytes. Capture bounds and the normal prompt budget refuse overflow; nothing silently drops required input.

The new Judge receives the pinned source and original report hashes in its own brief and the newly produced stage reports through the normal full dependency chain. Original evidence is historical input, not an accepted verdict or current instruction to release a hold.

## Pre-process pipeline and admission binding

The service uses the existing `VoyageDispatchService` alias stage-creation owner. An internal, non-wire-bindable expected-pipeline fingerprint is compared with the resolved pipeline snapshot before a voyage or initial queued mission is created. Every role is then created from that same captured snapshot. A changed resolution refuses as `produced_review_pipeline_inputs_changed` before the initial queued-assignment owner is entered. Bound requests cannot fall back to a different non-alias owner. The post-creation inventory check is additional defense, not launch authority.

Normal objective admission, required preflight, capacity/routing checks, role requirements, command permissions and global dispatch hold apply. There is no special readiness override. The selected review objective must not already link prior work. The original objective is not linked or accepted by this action.

## Idempotency and uncertain outcomes

A unique durable `mission.produced_review.intent` is recorded before standard dispatch. A successful action records `mission.produced_review.committed` with the new voyage ID. Both are kept by automatic expiry. The exact repeated successful request returns its existing receipt without another voyage or charge. A different request for the same original stage refuses; this bounded route creates one independent review per original stage.

An intent without a committed receipt is uncertain, including an interrupted dispatch or a later admission refusal. The action fails closed and never blindly retries. Inspect the intent, the prepared objective's normal dispatch-attempt records and actual voyage/mission state through existing operator evidence and reconciliation owners. Do not delete the intent, reset counters, rewrite original statuses, fabricate a receipt or use cancellation as an eligibility trick. This route does not grant a new uncertain-outcome recovery action. Existing platform recovery needs its own exact proof and owner scope.

## Refusals and proof

Named refusals cover an active original voyage, attached captain or completion, unproved source input, missing/truncated reports or instructions, unsupported routing, conflicting/unpinned content, changed roles, missing prepared objective, failed normal preflight, changed preview, changed pipeline resolution, duplicate or uncertain intent and invalid receipt. Authentication/scope returns 401/403, an inaccessible original record returns 404, malformed requests return 400, and state/admission refusals return 409.

The registered Voyage Dispatch Service wire tests use baseline production models and test-owned JSON projections. They exercise preview/apply, unchanged original history and holds, complete Research role creation, source/report hashes in Judge input, rejection of stale/active/missing-role/unprepared inputs, mission/Ask refusal, concurrent idempotency, and pipeline-resolution refusal before any queued assignment. Data Expiry Service tests retain the one-shot intent and receipt while deleting an ordinary expired event.

Run the focused owners, full Linux gate and independent review before source acceptance. Deployment and any actual vessel/campaign review require the normal separate operator admission. No live review is authorized by this document or by a source-test result.
