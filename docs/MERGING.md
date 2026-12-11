---
topic: "Merge Queue And Landing"
summary: "How Armada serializes merges, lands mission work, and recovers a diverged checkout."
read_when: "Landing work, choosing a landing mode, or diagnosing a merge or sync failure."
applies_to: orchestrator
tier: leaf
---
# Merge Queue

## Overview

Armada includes a built-in merge queue that serializes branch merges into a target branch, running optional tests before landing each one. Entries targeting the same vessel and target branch are processed **sequentially** to avoid conflicts, while different vessel+target-branch groups are processed **in parallel** for throughput. This design ensures correctness within a group (each merge sees the result of the previous one) while maximizing overall processing speed across independent repositories and branches.

The merge queue is managed through MCP tools (`armada_enqueue_merge`, `armada_process_merge_queue`, `armada_enumerate` with entityType 'merge_queue', etc.) and operates on the bare repository clones that Armada maintains for each vessel.

### One active entry per branch

A branch has at most one unfinished entry (any status other than `Landed`, `Failed` or `Cancelled`) per vessel and target branch. Every stage of a pipeline commits to the same branch, and an entry merges the branch tip, so a second entry could only land the same work again or be cancelled as already landed. An enqueue for a branch that already has an active entry, from any entry point (the landing handler, the landing drain, `armada_enqueue_merge`, REST or WebSocket), attaches to that entry and returns it instead of creating a row. While the entry is still `Queued` and the attaching mission is a later stage of the entry's mission (it reaches it through `DependsOnMissionId`), the entry is retargeted to the attaching mission, whose work is the branch tip. Each attach writes a `merge_queue.enqueue_attached` event on the entry that names the attaching mission, the entry's mission and the previous one. The landing drain skips an earlier stage whose branch entry already belongs to a later stage.

When an entry lands, or is cancelled because its work already landed, the entry's mission and each earlier stage on the same branch that still reads `WorkProduced` become `Complete`, so the landing drain does not enqueue that work again.

---

## Status State Machine

```
Queued --> Testing --> Landed
  |          |
  v          v
Cancelled  Failed
```

- **Queued** -- waiting to be picked up by a processing run.
- **Testing** -- merged into a temporary integration branch; tests are running.
- **Landed** -- tests passed and the merge was pushed to the target branch.
- **Failed** -- merge conflict or test failure.
- **Cancelled** -- removed from the queue. The entry's test output names the reason: `Cancelled by operator`, the work already landed (the branch or its mission commit is already in the target), or a recovery action (`recovery_rebased`, `recovery_redispatched`).

Terminal states: `Landed`, `Failed`, `Cancelled`.

---

## Processing Flow

1. **Acquire global lock** -- only one queue processing run can happen at a time across *all* vessels and target branches. There is a single lock on the entire `MergeQueueService` instance, not one lock per vessel. If already processing, the call returns immediately (no-op). This means that if you call `armada_process_merge_queue` while a previous run is still working through entries, the second call is silently dropped. Within a single processing run, however, independent vessel+target-branch groups are processed in parallel (see step 3).

2. **Fetch queued entries** -- all entries with status `Queued` are loaded, ordered by priority (lower number = higher priority) then by creation time.

3. **Group by vessel + target branch** -- entries targeting the same vessel and branch form a group. Groups are processed **in parallel** using `Task.WhenAll`. Each group is wrapped in error isolation (`ProcessGroupSafeAsync`) so that one group's failure does not affect other groups. Entries *within* each group remain strictly sequential: each entry is merged, tested, and landed before the next entry in the same group begins. Each entry gets its own temporary worktree path, so the integration worktrees do not collide. Note, however, that different groups may still resolve to the same underlying bare repository when they target different branches on the same vessel.

4. **For each entry in a group** (sequential within the group):
   1. Mark the entry as `Testing`.
   2. Fetch latest refs from the remote (`git fetch`).
   3. Create a temporary worktree from the current target branch.
   4. Merge the entry's branch into the worktree (`git merge`). A branch that strictly
      descends from the target lands as a fast-forward, with no merge commit.
   5. If every unresolved path is `CHANGELOG.md` or a `.md` file under `docs/`,
      all three regular-file index stages exist, and neither side deletes or replaces
      a base line, keep both sides with the target additions before mission additions.
      Stage the results and complete the merge commit. `AutoResolveAddOnlyMarkdown`
      defaults to `true` on each vessel; `false` disables this resolution. Any edit,
      deletion, binary file, add/add, symlink or other path leaves the merge unresolved.
      The entry and linked mission log name every auto-resolved path; the event type
      is `landing.markdown_auto_resolved`. Native and Harbor landings use the same
      policy. A Harbor runner must acknowledge it before the candidate can proceed.
      For other conflicts, read the conflicted files before `git merge --abort`,
      classify the failure with those files and diff size, mark the entry `Failed`,
      and move on. Required validation and Checks still run on the merged candidate.
   6. Read the landing evidence: the vessel record, every changed path
      (`git diff --name-only --no-renames -z`, so a rename reports both names and no
      name arrives C-quoted), and the unified diff. If any read fails, mark the entry
      `Failed` with a `landing_evidence_unavailable: <part>: <error>` reason; nothing
      is tested, landed or pushed. An empty change is a verified empty read, never a
      substitute for a failed one. Direct landing reads its evidence through the same
      collector.
   7. Run the dock-boundary scan (protected paths, secrets, private identifiers) on
      that evidence. A finding marks the entry `Failed`. A protected-path finding on
      an entry with no mission is recorded as `Merge entry with no mission modified
      protected path`, which names no captain; an operator lands such a change with a
      direct landing.
   8. Validate the integration candidate (see [Integration Validation](#integration-validation)).
      A refused candidate marks the entry `Failed` with the named reason.
   9. Run the configured merge-queue test command, if one is set. It is an extra
      gate after the integration validation, not a substitute for it. If tests fail,
      mark `Failed`.
   10. Before publishing, confirm that the latest evidence for the entry allows
       publication and names exactly the integration commit, and that neither
       `origin/<target>` nor the local target holds work the commit does not contain.
       Otherwise the entry goes back to `Rebasing`: the candidate is rebuilt on the
       current target and validated again, at most `MaxLandingRetries` times, after
       which the entry fails with `target_branch_drift_retry_exhausted`.
   11. Push the integration branch to update the target (`git push origin integration:target`).
       The push is never forced, so git refuses it when the target moved after step 10.
   12. Mark the entry `Landed`.
   13. Clean up the temporary worktree.

Because each entry is landed immediately, the next entry in the same group always merges against the up-to-date target branch. This eliminates the cascade failures that occur with batch-style merge queues.

A `landing.markdown_auto_resolved` event records an integration merge, not a
published landing or a passing Check. A later validation failure still stops
publication. Each retry can record another integration merge; those events do
not count as additional landings. Legacy synchronization merges union a sole `CHANGELOG.md` conflict and leave all other content conflicts unresolved. Landing code supplies the vessel policy explicitly.

## Captured work commit

A definite Git result that the saved mission commit
is not an ancestor of the source branch refuses landing with
`captured_commit_not_in_candidate`. Direct landing checks before candidate
validation and checks the concrete merged object again before publication.
The lifecycle and queue paths check before branch or pull-request publication;
the queue checks its integration candidate before landing. The target, source
branch and saved commit remain intact. An unavailable ancestry read is unknown
and does not count as a definite mismatch. Regenerated candidates preserve both authored histories; declaring generated
paths does not disable this guard. Their reviewed source/target/candidate
binding below is an additional publication requirement.

## Declared generated artifacts

A vessel can declare `GeneratedArtifacts` with exact repository-relative `Paths`
and a `RegenerateCommand`. An absent declaration keeps the ordinary merge path.
A fast-forward needs no regeneration. On diverged inputs with different declared
artifacts, landing combines the authored histories and runs the generator on the
landing base. Declared generated bytes are never text-merged. A conflict on an
undeclared file fails and names the file.

The command runs in an owned native worktree under the existing host command
lease and merge-queue command timeout. It may change only declared paths. Invalid
paths, symlinks or gitlinks in a declared path, a dirty input tree, a changed HEAD,
an undeclared write and a failed command each refuse preparation with a named
reason. The command runs twice, each time from the same merged tree. When the
declared bytes of the two runs differ, preparation refuses with
`generated_nondeterministic_output: <paths>` before any candidate exists, so
nothing is bound for review or published and the Judge keeps its verdict. A
Harbor-owned landing with a declaration refuses with
`generated_artifacts_harbor_unsupported`; ordinary Harbor landings are unchanged.
Native pull-request publication with a declaration or candidate binding refuses
with `generated_artifacts_pull_request_unsupported`. A held, unapproved or changed
candidate reports its specific review refusal first. Ordinary pull requests
without a policy or binding are unchanged.

If regenerated bytes differ from the reviewed source, the same Judge mission
returns to `Pending` at the frozen candidate. Its prior output is preserved.
The branch, dependency chain, required stages, `RecoveryAttempts` and
`LandingRetryCount` stay intact. The mission's server-owned
`GeneratedArtifactReview` binds the earlier source, landing base, candidate and
preparation attempt. The Judge brief names these inputs. Assignment verifies the
candidate branch and predecessor ancestry before launch.

A new Judge PASS and the required workflow Checks at exactly the candidate must
approve the binding before a dependent stage or publication can proceed. An old
commit's Check cannot approve it. A documented Check exclusion cannot replace
these required Checks. The ordinary integration gate still runs before the
landing target moves. A queue entry waiting for this review stays queued with a
named reason; the landing drain does not enqueue unapproved work. A rejected or
cancelled candidate Judge ends the queue entry with
`generated_candidate_review_rejected`. A hard re-preparation failure also ends
the entry by name; only a busy branch or an operator hold waits for another pass.

Publication checks the current target and source again. A changed target needs
another preparation and review with a fresh, unapproved binding. Preparations are
bounded by `1 + MaxLandingRetries`; their count is separate from recovery and
landing retry counters. When the preparation bound is spent, the queue fails with
`generated_candidate_drift_limit` instead of waiting for a review that cannot start.
A live stage on the retained branch reports `generated_candidate_branch_in_use`;
the normal handoff or queue pass retries after that stage finishes, without an
operator hold. Other preparation failures still require review. An operator hold
is never cleared by preparation or publication. Direct landing, landing retry
and the merge queue use the same preparation and review rules. An already-produced
terminal stage resumes through the supported landing retry after the same Judge
approves the candidate. A pipeline without a Judge keeps ordinary fast-forward
landing; it refuses only when the generated candidate needs a new Judge review.

### Terminal landing continuation

Assignment cancels a `Pending` mission of a `Failed` voyage, and a `Failed`
predecessor holds its dependants. So a passed Judge whose landing failed after
its voyage ended cannot rerun at a regenerated candidate on its own. A global
administrator can grant one continuation for that Judge: MCP
`armada_continue_terminal_landing` or REST
`POST /api/v1/missions/{id}/terminal-landing-continuation`, each naming the
operator.

The grant needs all of these, and otherwise refuses with a named
`terminal_continuation_*` reason and changes nothing: the mission is a Judge in
`LandingFailed` with a recorded PASS, not held and with no process; it has no
earlier grant; its voyage is `Failed` (a `Cancelled` voyage is refused); no
dispatch hold covers its vessel; the vessel declares generated artifacts and is
not Harbor-owned; the Judge's branch tip is its commit. Each predecessor is
delivered, or is `Failed` with the terminal-voyage reconciliation reason
`terminal_voyage_work_unlanded` and a commit contained in the Judge's commit.
Any other predecessor refuses with `terminal_continuation_upstream_failure:<id>`.

The grant stores the operator, the voyage and each named predecessor's status
and commit in the Judge's `GeneratedArtifactReview` binding, then runs the
ordinary preparation. The Judge returns to `Pending` at the candidate with its
output, facts and counters kept. Assignment admits that Judge past the
terminal-voyage cancellation and past the named predecessors once per prepared
candidate, and records the admission. A predecessor whose status or commit
changed after the grant holds the Judge with
`terminal_continuation_predecessor_changed`; a candidate already admitted and
launched holds it with `terminal_continuation_replayed`. Approval, publication
and drift follow the rules above: a new Judge PASS and the required Checks at the
exact candidate, and a moved target prepares again. The voyage and its
predecessors keep their `Failed` status as history. The grant writes
`mission.terminal_continuation_granted`, and the landing writes
`mission.terminal_continuation_landed`.

## Integration Validation

A branch's own Checks measure the branch. Two branches that each pass alone can
still break the target once both are merged. Both landing paths therefore
measure the merged commit itself before the target moves: the direct landing in
its integration worktree, and the merge queue in its integration branch. They
use one shared validator.

1. The validator builds the candidate: the source branch tip, the target commit
   the merge was built on, and the merged (integration) commit.
2. It resolves the vessel's workflow profile. The required checks are the
   profile's `BuildCommand` and `UnitTestCommand`.
3. For each required check, it reuses a full native Armada Check only at exactly
   the integration commit, with exit code zero, the current profile identity,
   and an exact trimmed command. A versioned `check.execution_context` receipt
   binds that Check to its captured profile, declared environment, resolved
   execution budget, repository source and native runtime. The receipt stores
   an opaque SHA-256 fingerprint, never environment values. Missing, malformed
   or mismatched receipts require a fresh Check. Imported, deployment, gate-
   satisfied and Harbor-owned results do not supply native reuse proof.
   Harbor checks run through their configured route; native history cannot
   substitute for a current Harbor binding.
   Otherwise the normal Check service runs in an isolated checkout of the
   integration commit under the host-wide command slot. A fast-forward of a
   tip with matching independent execution evidence runs no second gate.
4. It records a `landing.integration_validation` event for the mission (direct
   landing) or the merge entry (queue). The payload names the outcome, the
   reason, the source, target-base and integration commits, and the linked
   Check IDs. The Checks link no mission and no voyage, so they never decide a
   branch-review gate.

| Outcome | Publishes | Meaning |
|---|---|---|
| `Passed` | yes | Every required check passed at the integration commit. |
| `NotRequired` | yes | The vessel is listed in `integrationValidation.noChecksRequiredVesselIds`. |
| `Disabled` | yes | `integrationValidation.enabled` is `false`. |
| `CommandMissing` | no | The profile has no `BuildCommand` and no `UnitTestCommand`, or no profile resolves. Reason `integration_validation_command_missing`. |
| `Failed` | no | A required check did not pass. Reason `integration_validation_failed`. |
| `Unavailable` | no | The profile or a check could not run, or a check was interrupted by a signal on both the run and its re-run. Reason `integration_validation_unavailable` or `integration_validation_interrupted`. |

A required check that the OS terminates by a signal (`128 + signal`; `143` is
SIGTERM) with no failing test named did not finish on its own -- a stray kill
from another process sharing the host, not the merged tree. The validator
re-runs that check once; a genuine break fails again, an interruption clears.
When it is still interrupted, the candidate is `Unavailable` with the reason
`integration_validation_interrupted`, not `Failed`: an interruption is an
environment fault, so publication is refused without a false code-failure
rescue.

A refusal leaves the target branch, its remote and the source branch unchanged.
A direct landing records the reason as the mission's failure reason. The queue
marks the entry `Failed`; only a `Failed` outcome is a code failure that starts
recovery.

When the target moves while a direct landing validates its candidate, the
candidate is stale. It is not published. The landing treats the move as
target-branch drift: the bounded retry rebuilds the merge on the new tip and
validates the new candidate. The compare-and-swap that advances the target
refuses a move that happens after that check. Evidence always names one
integration commit, so evidence for one candidate never decides another, also
after a restart.

### Stale integration worktree recovery (direct landing)

The direct landing's integration worktree lives at a deterministic per-mission
path. An attempt that does not run its own cleanup -- for example a Check that
is still running when the admiral restarts and is canceled with no verdict --
leaves that worktree on disk. Left in place it makes the next `git worktree add`
refuse with an `already exists` path and fails the landing.

Before it creates the integration worktree, the landing recovers a leftover it
owns: it prunes worktree registrations whose directories are gone, and when the
path is still a registered worktree of the landing repository it removes it and
rebuilds. The integration path is exclusive to one mission's landing and that
landing is serialized, so a registered worktree there is a finished or
interrupted attempt of the same landing and is safe to rebuild. The first
landing after a restart therefore recovers and lands; it does not fail the
voyage and wait for a second attempt to clear the path.

The recovery removes only a path the landing owns. A path at the integration
location that is NOT a registered worktree of the landing repository is foreign:
it is preserved, the landing refuses and names it in the failure reason, and the
target does not move. Cleanup after an attempt likewise removes only a worktree
that attempt created, so a preserved path is never deleted on the way out.

---

## Thread Safety

- A single `_ProcessLock` object gate-keeps entry to `ProcessQueueAsync`. The lock is checked-and-set inside a `lock` block. If `_Processing` is already `true`, the call returns immediately.
- Within a processing run, each vessel+target-branch group runs as an independent `Task`. Groups execute in parallel via `Task.WhenAll`. Each group task is wrapped in a `try-catch` (`ProcessGroupSafeAsync`) for error isolation, so a failure in one group does not cancel or affect other groups. Worktree paths under `_merge-queue/` are unique per entry, and groups update different merge-entry rows. Different groups can still point at the same bare repository if they target different branches on the same vessel.
- Within a single group, entries are processed strictly one at a time. There is no concurrency within a group.
- The lock is released in a `finally` block, so even if `Task.WhenAll` throws, the next call to `ProcessQueueAsync` will be able to proceed.

---

## Failure Scenarios

| Scenario | Behavior |
|---|---|
| **Merge conflict** | Entry marked `Failed` with message. The conflicted files, read before the merge is aborted, are stored on the entry and passed to the failure classifier. Worktree cleaned up. Next entry in the same group continues. |
| **Merge conflict on a parallel slice** | A version 4 plan slice (it declares owned paths) that produced work gets one rework round for a content conflict that names at least one file. The entry is closed as `Cancelled` with `landing_conflict_rework: <n> conflicted file(s) with <target>`, the slice returns to `Pending` on its own branch with a `Landing Conflict Rework` section that lists the conflicted files, and a `mission.landing_conflict_rework` event records the entry, target and files. The recovery handler does not run for that entry. A second conflict on the same slice, an evaluation mission, and a failure that is not a content conflict take the ordinary `Failed` path and recovery. |
| **Test failure** | Entry marked `Failed` with exit code and truncated output. Worktree cleaned up. Next entry continues. A test failure after the merge is surfaced to the operator (`test_failure_before_merge`); it is never routed to a rebase or redispatch captain, because the recorded test context carries no git exit code. When the definition-of-done failure classifier reads the test output as host trouble (a restore error, a missing SDK or command, a dead container runtime, a crashed test host), the entry is classified `InfraTestFailure` and surfaced to the operator (`infra_test_failure`) instead of routed to a recovery captain, because a captain on the same host would fail the same way. |
| **Landing evidence unavailable** | Entry marked `Failed` with `landing_evidence_unavailable: vessel_unreadable`, `vessel_not_found`, `changed_files_unreadable`, or `diff_unreadable` and the underlying error. Nothing is pushed. |
| **Test timeout** | The test command and its whole process tree are stopped after `MergeQueueTestTimeoutSeconds`; the entry is marked `Failed` with `merge_queue_test_timeout`. Both output streams drain concurrently, so a command that fills one stream while holding the other open cannot hold the host test lock. The command owns its process group, so the stop also reaches a background child it left behind. Each stream keeps 1 MiB, its beginning and its end, with a marker naming what was dropped. |
| **Push failure** | Entry marked `Failed` with error message, and the linked mission becomes `LandingFailed`. A landing that did not reach origin also records a `merge_queue.origin_push_failed` event and opens one High incident per vessel and target branch. Both name the branch, the git error, and the bare target, origin target, and integration heads. The usual cause is a bare target and origin that have diverged; see "Reconcile a bare target that diverged from origin" below. |
| **Failure after the push advanced the target** | The queue rolls the target back to its pre-land head with `git push --force-with-lease=refs/heads/<target>:<inspected-head>`. If another writer moved the target after the rollback inspected it, the push is refused and that writer's commit stays. The `merge_queue.failed_target_advanced` event records `rolled_back`, `partial_rollback: ...`, or `rollback_failed: ...`. |
| **Merge-queue handoff lost** | A mission that finished on a `MergeQueue` vessel needs a durable merge entry. When the enqueue throws or returns no entry and the mission has no active entry, the mission becomes `LandingFailed` with the failure reason `merge_queue_handoff_lost: <cause>` and a `mission.landing_failed` event. A landing handler that throws before any entry exists records `landing_handoff_failed: <cause>` the same way. `retry_landing` is the recovery. When an active entry exists the mission stays `WorkProduced` and the queue lands it. |
| **Vessel not found** | All entries in the group are marked `Failed` with a message indicating the vessel could not be resolved. |
| **Integration setup failure** | An error while preparing the integration worktree (fetch, worktree creation) marks the entry `Failed` with `integration_setup_failed: <error>`, the mission becomes `LandingFailed`, and recovery runs. |
| **Unexpected exception** | Entry marked `Failed` with error message. Best-effort worktree cleanup. Processing continues to the next entry. Group-level exceptions are caught by `ProcessGroupSafeAsync` and logged as warnings. |

### Known Operator Notes

These are observed behaviors that the entry status alone does not make obvious.

- **`enqueue_merge` consumes the source branch into a
  `refs/heads/armada/merge-queue/<id>` ref.** A later
  `process_merge_entry` that reports
  `Branch ... was not found ... as a local branch or as origin/...` may mean
  the landing actually succeeded (only the original name resolution failed)
  OR that it genuinely failed and the branch is gone. Verify the target
  branch contains the commit (`git merge-base --is-ancestor <sha> <target>`
  in the vessel bare repo) before re-enqueueing; restore the branch from the
  mission commit hash if it is gone.
- **Processing the same vessel+target concurrently fails.** Two parallel
  `process_merge_entry` calls against one target collide on the push and
  both can report a non-fast-forward rejection even though either alone
  would succeed. Operators landing multiple branches must process them one
  at a time and wait for a terminal state before the next.
- **A landing can drop sibling commits from the target.** When enqueued
  branches are based on an older base, landing can rebuild the target from
  that base lineage and lose commits that sat at the previous target tip.
  After a batch of landings, diff the pre-batch target tip against the
  post-batch history and cherry-pick back any dropped commit.
- **Reconcile a bare target that diverged from origin.** The merge queue cuts
  its integration branch from the bare target, so when origin holds commits
  the bare lacks (for example after an operator landed something directly),
  every push is rejected as non-fast-forward. Compare the two in the vessel
  bare repo: `git fetch origin`, then `git rev-list --left-right --count
  refs/heads/<target>...refs/remotes/origin/<target>`. When origin only is
  ahead, fast-forward the bare (`git update-ref refs/heads/<target>
  refs/remotes/origin/<target>`). When the bare only is ahead, push the landed
  commits to origin with a fast-forward. When both are ahead, merge origin into
  the bare target in a scratch worktree and push the merge. Never reset the
  bare target to origin while it holds landed commits: those commits are then
  reachable only from mission and preserved refs. Retry the failed landing
  afterwards.
- **A direct landing pushes before it moves the bare target.** The merged
  commit is validated first (see [Integration Validation](#integration-validation)).
  Outside `LocalMerge`, the merged commit is then pushed to origin and the bare target
  advances only after the push succeeds, so a refused push leaves the bare
  unchanged. When target-branch drift exhausts the landing retries, the
  landing records `landing.origin_push_failed` and opens one High incident per
  vessel and target with the bare and origin heads.
- **The landing drain also covers a produced mission with no voyage.** A `WorkProduced` mission with a branch and no voyage, on a vessel that lands through the merge queue, is enqueued once it has been `WorkProduced` for five minutes and has no active merge entry, no completion or landing retry running, and no operator review hold. Voyage missions keep the Judge-pass rule described above.
- **A landing retry does not need the mission's dock.** A failed landing's
  dock is reclaimed. `retry_landing` reads the change from a temporary
  detached worktree at the mission branch tip and removes it afterwards.
- **A voyage is not Complete while a retried landing of its work runs.** The
  retry holds its mission in `WorkProduced` while it lands, and every completion
  writer keeps the voyage open for that time (reason `landing_retry_in_flight`).
  The terminal-voyage reconciler and the landing-drain sweep leave the mission
  alone too. When the retry ends it decides the voyage: a landed retry completes
  it, and a failed retry returns the mission to `LandingFailed` and the voyage
  ends `Failed`.
- **A voyage is not given a terminal status while a merge entry for one of its
  missions is still landing.** A Judge PASS puts its work on the merge queue,
  which builds and verifies an integration candidate after the release returns,
  so the work is still being landed while its entry is non-terminal. Every
  completion writer keeps the voyage open for that time (reason
  `merge_in_flight`), so a voyage is never terminalized mid-landing. This matters
  most for a reopened voyage whose earlier stages were reconciled `Failed` by a
  prior terminal pass: without the hold the completion rule would re-fail the
  voyage on those stages and cascade an unlanded outcome onto the stage that is
  in fact landing. When the entry reaches a terminal status the landing decides
  the voyage.
- **`retry_check_run` / `run_check` build the bare repo's target ref, not
  the working checkout.** After a direct push to `origin`, sync the bare
  repo (`git fetch origin` then `git update-ref refs/heads/<target>
  refs/remotes/origin/<target>`) or Checks keep testing stale code.

---

## Best Practices

- **One branch per entry.** Each merge queue entry corresponds to a single feature branch being merged into a target branch.
- **Keep test commands fast.** Tests run synchronously per entry, blocking subsequent entries in the same group. Long tests slow down the entire group's queue throughput.
- **Use priorities.** Lower priority numbers are processed first within a group. Use this to land critical fixes ahead of routine changes.
- **Monitor terminal entries.** Use `armada_enumerate` with entityType 'merge_queue' and status 'Failed' to check for entries that may need attention.
- **Clean up regularly.** Use `armada_delete_merge` or `armada_purge_merge_queue` to remove terminal entries and their associated git branches.

---

## Commands Reference

| Tool | Description |
|---|---|
| `armada_enqueue_merge` | Add an entry to the merge queue. |
| `armada_process_merge_queue` | Trigger a processing run (no-op if already running). |
| `armada_process_merge_entry` | Process a single entry by ID. |
| `armada_get_merge_entry` | Get a single entry by ID. |
| `armada_cancel_merge` | Cancel an active entry; a finished entry keeps its outcome and is refused. |
| `armada_record_merge_delivery` | Record operator delivery proof on a `Failed` entry the sweep cannot prove. |
| `armada_delete_merge` | Delete a terminal entry and clean up its branches. |
| `armada_purge_merge_queue` | Bulk delete all terminal entries, with optional vessel/status filters. |

---

## Landing Mode

When a mission's agent exits successfully, Armada sets the mission to `WorkProduced` and then applies the **landing mode** to determine how to integrate the work. The landing mode is resolved in priority order:

1. **Voyage-level** `LandingMode` (if the mission belongs to a voyage with a non-null `LandingMode`)
2. **Vessel-level** `LandingMode` (on the target vessel)
3. **Global** `LandingMode` (in `ArmadaSettings`)
4. **Legacy booleans** (`AutoPush`, `AutoCreatePullRequests`, `AutoMergePullRequests`) if all of the above are null

| Landing Mode | Behavior |
|---|---|
| `LocalMerge` | Merge the branch into the vessel's configured working directory without pushing. The vessel must have both `WorkingDirectory` and `LocalPath` configured. Mission transitions to `Complete` on success or `LandingFailed` on failure. If those vessel paths are not configured, the mission remains at `WorkProduced`. A mission with an empty diff snapshot or a branch that is missing from the bare repository lands as a no-op only when no commit is on record past its start commit, or the recorded commit is already on the target branch. Otherwise the landing fails as `landing_source_unavailable`, naming the recorded and start commits, and the branch is kept for retry. |
| `PullRequest` | Create a pull request. Mission transitions to `PullRequestOpen`. Armada polls for merge confirmation; once merged, transitions to `Complete`. |
| `MergeQueue` | Enqueue the branch into Armada's merge queue for serialized testing and landing. |
| `None` | No automated landing. The mission stays at `WorkProduced` for manual handling. |

**Working-directory sync (`LocalMerge`).** After a `LocalMerge` lands on the bare
repository, Armada fast-forwards the vessel's configured working checkout to the
landed tip. The pre-sync check guards on **tracked** changes only
(`IGitService.HasUncommittedTrackedChangesAsync`): untracked files, such as a
captain scratch directory left in the checkout, do not block the sync, because a
fast-forward preserves them and `MergeBranchLocalAsync` (which the sync calls)
tolerates them too. A checkout with uncommitted **tracked** changes, or on the
wrong branch, is left untouched and the mission records
`working_directory_sync_failed` for the operator to reconcile by hand — the work
is still on the target branch.

**Diverged working checkout (`LocalMerge`).** The working checkout and the
landing repository are separate clones. When the checkout holds commits that
the landing repository's target branch does not, the fast-forward cannot run
and those commits exist in one place only. Armada never resets the checkout and
never pushes to a remote. Instead it:

1. Counts the checkout-only commits (`git rev-list --count <target-tip>..HEAD`
   in the checkout).
2. Pushes the checkout `HEAD` to `recover/working-checkout-<12-char-sha>` in the
   landing repository (the vessel `LocalPath`), without force.
3. Emits one `landing.working_checkout_diverged` event and opens one incident
   for the vessel. The incident names the recover branch, the full SHA, the
   commit count and the operator steps. A later landing that finds the same
   recover branch with the incident still open adds neither again.

The mission reason names the recover branch. To repair: review
`git log <target>..recover/working-checkout-<sha>` in the landing repository,
land that branch through the merge queue, fast-forward the checkout
(`git fetch <LocalPath> <target>` then `git merge --ff-only FETCH_HEAD`),
confirm both `rev-list --count` directions read 0, then close the incident and
delete the recover branch. If the checkout cannot be read, counted or pushed,
nothing is pushed and the incident reason says which step failed.

---

## Branch Cleanup Policy

After a mission's work has landed, Armada can automatically clean up the mission branch. The policy is resolved from the vessel level (falling back to global settings):

A branch counts as landed only when its tip is contained in the bare repository's target branch and, when the bare tracks `origin/<target>`, in that too. A merge only the bare holds, such as a rejected push or a `LocalMerge` landing not yet pushed, keeps its branches; the sweep summary reports them as `unpushed`.

| Policy | Behavior |
|---|---|
| `LocalOnly` | Delete the local branch only (default) |
| `LocalAndRemote` | Delete both local and remote branches |
| `None` | Leave branches in place |


New bare clones enable `core.logAllRefUpdates`. Platform deletion records
`git.ref_deleted`, naming the ref, repository, remote (when used), and caller.
Cleanup accepts only `armada/`, `armada-landing/`, `refs/armada-preserved/`,
`refs/armada/docks/`, and `refs/armada/missions/`; user and `recover/` refs
are refused as `ref_delete_unmanaged`. Existing reachability, age, active-owner
and expected-SHA checks still apply before cleanup.

A `reference-transaction` hook also records committed deletions made through
raw Git. It writes an atomic record under the common repository's
`armada-ref-audit` directory. Health maintenance imports up to 200 records per
repository per cycle into `git.ref_deleted` events, with a stable event ID so a
restart cannot duplicate an imported record. The payload names the source,
previous SHA, ref, working directory, OS user ID and Git process ID. Provisioned
worktrees carry mission and captain context outside tracked files; the collector
links it only when the stored mission belongs to that vessel and captain.
Commands without verified mission context retain OS attribution explicitly.
API deletion and Git transaction events are separate witnesses of the same
operation; consumers can distinguish the transaction source in the payload.
Git can report an unknown old tip, so the hook captures it during preparation
and publishes the record only after commit; an aborted transaction is discarded.
If the logical ref is still present at that point, as when packing removes loose
storage or a concurrent writer recreates the ref, the event is
`git.ref_removal_observed` instead of a confirmed deletion. Both retain caller
and prior-tip evidence. A preparation-time journal failure refuses the Git
transaction rather than allowing an unrecorded deletion.

Installation honors `core.hooksPath` and preserves an existing operator-owned
`reference-transaction` hook. A conflict or collection failure is logged as
`ref_audit_unavailable`; it must be resolved before claiming audit coverage.
Malformed records are retained with a `.rejected` suffix and a named warning.
The hook needs Git's shell and standard shell utilities. It is observability,
not an isolation boundary: disabling or removing it bypasses capture, and direct
filesystem edits are outside Git transactions. Reflogs alone are incomplete
because Git can remove a deleted ref's log. Preserve a recovery bundle and full
commit SHA before an operator retires a parked ref.

---

## Configuration

- **`LandingMode`** (in `ArmadaSettings`) -- global landing policy. Can be overridden per-vessel (`Vessel.LandingMode`) or per-voyage (`Voyage.LandingMode`).
- **`BranchCleanupPolicy`** (in `ArmadaSettings`) -- global branch cleanup policy. Can be overridden per-vessel (`Vessel.BranchCleanupPolicy`).
- **`IntegrationValidation`** (in `ArmadaSettings`) -- policy for the shared integration validation. `enabled` (default `true`) runs it on every landing; `false` turns it off and records the `Disabled` outcome. `noChecksRequiredVesselIds` (default empty) lists vessels that require no integration checks; they record `NotRequired` and land. Any other vessel without a `BuildCommand` or `UnitTestCommand` in its workflow profile is refused with `integration_validation_command_missing`.
- **`MergeQueueTestCommand`** (in `ArmadaSettings`) -- extra test command the queue runs in the integration worktree after the integration validation, for entries that don't specify their own. Can be overridden per entry via the `testCommand` parameter on `armada_enqueue_merge`. When neither is set, the integration validation is the only test gate.
- **`MergeQueueTestTimeoutSeconds`** (in `ArmadaSettings`, default `3600`, clamped to 1-86400) -- longest time a merge-queue test command may run before the queue stops it with its process tree and fails the entry.
- **`DocksDirectory`** -- parent directory for temporary merge worktrees. Worktrees are created under `_merge-queue/` within this directory.
- **`ReposDirectory`** -- fallback repository path when a vessel's `LocalPath` is not set.

## Landing proposals

A landing can fail for a reason that later clears, and the work then reaches the
default branch by another path. The mission stays `LandingFailed` until someone
notices. The landing sweep notices and asks an operator to decide; it never
completes a mission.

Each health-loop cycle reads one bounded page of `LandingFailed` missions, oldest
first, and the next cycle reads the next page, wrapping after the last. Each vessel
is fetched once per cycle, and a vessel whose repository cannot be fetched is
skipped. The git reads use the same routing as every other git read, so a Harbor
vessel is read on its Harbor; the trailer search below has no Harbor operation, so
a Harbor vessel is proven by ancestry only.

A mission has proof when either holds on `origin/<default branch>`:

- its recorded commit is an ancestor of the branch, or
- a commit on the branch carries the exact `Armada-Mission-Id: <mission id>`
  trailer, searched from one day before the mission was created.

A mission has no proof, whatever the branch holds, when its failure is a landing
refusal (`landing_evidence_unavailable`, a dock-boundary finding or a protected-path
change), or when its recorded commit is the commit its stage started from.

When a mission has proof, the sweep records one `mission.landing_reconcile_proposed`
event and the Needs You inbox shows one `landing_reconcile` item in place of the
plain `landing_failed` item. The item carries the evidence and the failure reason.
Confirming it is a status transition to `Complete` on any surface (REST, MCP or
WebSocket): the proof is read again after a fresh fetch, the manual completion
gates run, and only then is the mission written `Complete`. The confirmation
records `mission.landing_reconciled`, applies voyage completion, and closes the
mission's active incidents. `LandingFailed` has no other route to `Complete`;
`retry_landing` stays the way to land work that is not on the branch.

The same sweep reads the same proof for `Failed` merge entries, against the entry's
target branch, and stores it on the entry as `DeliveryEvidence`; it records
`merge.delivery_proven` once. The entry keeps its `Failed` outcome and history. The
inbox lists such an entry as an `Info` item of kind `merge_failed_delivered` that
carries the evidence. An entry with no proof, or whose ancestry cannot be read, stays
a `Critical` `merge_failed` item.

The sweep reads proof only for an entry whose mission it can still land. Two kinds of
`Failed` entry are left to an operator: an entry with no mission, and an entry whose
mission is `Cancelled` and whose branch no longer resolves in the vessel repository.
For either, a global administrator names the commit on the target branch with MCP
`armada_record_merge_delivery` or REST
`POST /api/v1/merge-queue/{id}/delivery-evidence`. The record reads the proof before
it stores anything. After a fetch, the commit must be on `origin/<target branch>`, and
it is compared with the entry's work, which always comes from the record and never
from the request: the mission's recorded commit, or for an entry with no mission the
tip of its branch when the branch still resolves. The proof kind is one of:

- `CommitAncestry` (the default): the commit is that work. An entry with no mission
  whose branch is gone has no work to compare, so the commit alone is recorded.
- `PatchId`: the commit carries the same `git patch-id --stable` as the work, read
  against each commit's first parent. This proves a cherry-pick or a rebase of the
  same change. The work must exist.

The stored `DeliveryEvidence` names the proof kind, the commit, the work it was
compared with (`SourceCommit`), the mission when there is one, and the recorder,
taken from the authenticated caller (principal name, else credential, else user)
and never from the request, plus an optional incident. A caller that signs in with
the server API key records the label `API Key`, so every API-key operator records
the same name. The entry keeps its `Failed` outcome, the mission is not changed, the
record writes `merge.delivery_recorded` once, and the inbox lists the entry as
`merge_failed_delivered` with "Recorded by" and the recorder's name. A refusal names
its reason and leaves the entry unchanged:

| Reason | When |
|---|---|
| `merge_entry_not_found` | No such entry in the caller's scope. |
| `merge_entry_not_failed` | The entry is not `Failed`. |
| `merge_delivery_already_recorded` | The entry already carries delivery proof. |
| `merge_entry_mission_bound` | The entry's mission is not found or not `Cancelled`, or its branch still resolves; the sweep reads its proof. |
| `merge_repository_unavailable` | No vessel, no vessel repository, the fetch failed, or the entry's branch or its tip cannot be read. A failed read never counts as a branch that is gone. |
| `merge_delivery_no_caller_identity` | The caller carries no principal, credential or user name. |
| `merge_commit_not_on_target` | No commit was given, or it is not proven on `origin/<target branch>`. |
| `merge_proof_kind_unsupported` | The proof kind is neither `CommitAncestry` nor `PatchId`. |
| `merge_branch_tip_differs` | For `CommitAncestry`: the entry's work (its branch tip or its mission's commit) is a different commit. |
| `merge_source_commit_unavailable` | The mission recorded no commit, the branch of an entry with no mission does not resolve for `PatchId`, or the work's patch cannot be read. |
| `merge_patch_id_mismatch` | For `PatchId`: the commit's patch-id differs from the work's, or cannot be read. |
