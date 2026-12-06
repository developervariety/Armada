# Declared native profile resource admission

## Policy and scope

A workflow profile can opt in to a platform-owned admission protocol. Ordinary profiles keep their current opaque command wall-time policy. This does not parse shell text, unwrap an existing `flock`, trust stdout, pause a running stopwatch, refill a budget or change a configured execution limit. No live profile or setting is changed by adding this capability.

```json
{
  "ResourceAdmission": {
    "Version": 1,
    "ResourceKeys": ["shared-suite", "shared-cache"],
    "WaitTimeoutSeconds": 300
  }
}
```

Version1 accepts1-8 unique stable abstract keys and a separate admission bound of1-1800seconds. Keys use ASCII letters, digits, dots, underscores, colons or hyphens, beginning with a letter or digit; max96characters. Paths and shell fragments are not accepted. Acquisition sorts keys in ordinal order regardless of request order. Keys share resources within one tenant, across its cooperating profiles. Migration155 persists the nullable typed declaration on SQLite, PostgreSQL, MySQL and SQL Server through the same shared row owner. Missing declaration means no new lock behavior. Older editors that omit the new field preserve it; explicit operator JSON null removes it.

The owner policy is explicit: replace an opaque inner resource wait with the declared platform protocol only after normal preparation/admission. Do not make a command acquire the platform lock again. If an unchanged command still waits on its own inner lock, that wait remains execution wall time. Its stdout cannot authenticate admission or earn more time. Existing host-load/exhausted-budget diagnostics and shared cumulative retry limits remain in force.

## Native authority and order

Supported execution is local Linux DoD profile commands. The server uses a private shared durable `DataDirectory/profile-admission` root. All cooperating Admirals must use the same actual native filesystem namespace. A copied root UUID is not a substitute for a shared filesystem. A durable per-resource root binding refuses unrelated physical namespaces. Non-Linux declarations and Harbor-owned remote commands fail with named `profile_admission_*_unsupported` reasons; server locks are not claimed to fence remote execution.

The order is unchanged host slot/queue first, then sorted declared resources, then process execution. Resource names and filenames are stable tenant/key SHA256 digests. Native `open` uses no-follow, close-on-exec and nonblocking flags; native exclusive `flock` is the physical authority. Supported coordination-lease rows supply a dedicated attempt identity and renewable ownership evidence, not independent authority. A TTL expiring never unlocks the native descriptor or proves a process stopped.

Only after all physical locks and durable identities are bound does the server create private durable active markers and start the native execution stopwatch. Renewal loss cancels the bounded command while physical locks stay held. Cancellation or an admission deadline before execution starts releases partial resources in reverse order. The command's original configured timeout and remaining cumulative family budget are unchanged.

Physical descriptors remain pinned through bounded process and descendant termination. Proven cleanup removes only this attempt's active markers and releases only this holder's coordination rows, in reverse resource order. Unknown cleanup keeps descriptors/markers quarantined. After a server/process crash a retained active marker causes named refusal, not automatic TTL takeover or deletion. An operator must prove all prior processes/descendants stopped and reconcile retained ownership before any separate repair; no automatic stale-marker reaper is provided. Existing bounded-runner containment limits remain; this is not a universal kernel sandbox for hostile programs.

Native Check and merge-queue host-slot behavior remains unchanged. This declaration is a DoD admission contract, not a promise to intercept unrelated captain shells or migrate native Check commands. Such paths retain their established explicit wall-time policy. Any matching Check admission extension needs its own owner scope and proof.

## Timing and evidence

The native host queue wait, configured admission wait, command execution duration and attempt count are reported separately in the gate capture and durable `workflow_profile.resource_admission` events. A grant event records admission, not a successful test result. Cancellation, admission timeout and refused admission record zero execution/attempts, not a fabricated pass. The existing execution ledger only adds actual native execution; retry budgets are never reset. Host-sharing marks are sampled again after admission so a different command running only during admission is not called execution overlap.

Registered native budget-owner controls use a real held flock and real marker command. The held wait exceeds the existing native budget seam, then a short admitted command must pass; over-budget execution still fails and stops its child. Other controls cover bounded admission timeout, cancellation, reversed declarations, unrelated roots and retained crash markers. The existing host-slot exclusion and cumulative retry controls remain unchanged and run with the same suite. Shared provider-owner controls cover create/read/update/removal of the declaration. Run the native behavior controls, four-provider persistence tests and full Linux gate before enabling a resource declaration.
