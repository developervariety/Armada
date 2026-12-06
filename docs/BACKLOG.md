# Armada Backlog Guide

`Backlog` is the user-facing workflow for future work in Armada. Internally the persisted record is still `Objective`, so objective IDs, event history, and compatibility routes remain intact while the product language shifts to backlog-first usage.

## What A Backlog Item Is

A backlog item can represent:

- a feature
- a bug
- a refactor
- a research task
- a chore
- an initiative

Each backlog item can carry:

- title and description
- kind, category, priority, rank, backlog state, and effort
- owner, target version, and due date
- parent and blocking backlog links
- acceptance criteria, non-goals, rollout constraints, and evidence links
- linked fleets, vessels, refinement sessions, planning sessions, voyages, missions, checks, releases, deployments, and incidents

Armada keeps that current state in normalized database tables and still emits `objective.snapshot` events for audit and timeline continuity.

Once per admiral process, before the first objective read, Armada restores objective rows from the latest `objective.snapshot` of each objective that is newer than its row. A snapshot that names a suggested pipeline that no longer exists is restored without it, and Armada records `objective.snapshot_pipeline_dropped` naming the pipeline. A snapshot that cannot be restored is skipped and recorded as `objective.snapshot_restore_skipped` with the reason; every other objective still loads. Deleting a pipeline first clears it from every objective that suggests it, open or closed, through the normal objective update, so each objective gets a new snapshot.

A stored backlog item whose list or document field holds malformed JSON, or whose kind, status, priority, backlog state or effort holds a value Armada does not define, cannot be read. Reading that item returns an error that names the item ID and the stored field, and an update of it fails, so the stored value stays for repair instead of being replaced with an empty list or a default. Lists leave the item out, and the Admiral logs a warning that counts the skipped items and names each item and field. The other items still list, and the objective scheduler never dispatches the skipped item. Empty stored fields read as empty lists.

## Dashboard Workflow

The React dashboard is the primary user-facing backlog surface.

1. Open `http://localhost:7890/dashboard`
2. Go to `Backlog`
3. Create or open a backlog item
4. Set the backlog metadata you know now
5. Start refinement if you want model help before repository-aware planning
6. Start planning when you are ready to choose the vessel, captain, pipeline, and playbooks
7. Dispatch implementation or draft a release from the same detail view

Backlog detail keeps the same item linked through:

- refinement transcripts
- planning sessions
- dispatched voyages and missions
- releases
- deployments
- incidents
- `Activity > History`

## Refinement Vs Planning

Refinement and planning are intentionally different workflows.

Refinement:

- requires an explicit captain selection
- does not provision a dock or worktree by default
- can run without a vessel
- is meant for shaping the implementation intent
- stores a transcript, summary, and apply-back path

Planning:

- is repository-aware
- requires a vessel
- uses the selected captain against repository context
- can summarize into a dispatch draft or dispatch directly
- links the resulting planning session and downstream voyage back to the same backlog item

## REST API

Backlog uses the same underlying `Objective` model as the legacy objective routes.

Primary backlog routes:

- `GET /api/v1/backlog`
- `POST /api/v1/backlog`
- `POST /api/v1/backlog/enumerate`
- `GET /api/v1/backlog/{id}`
- `PUT /api/v1/backlog/{id}`
- `DELETE /api/v1/backlog/{id}`
- `POST /api/v1/backlog/reorder`

Compatibility objective routes:

- `GET /api/v1/objectives`
- `POST /api/v1/objectives`
- `POST /api/v1/objectives/enumerate`
- `GET /api/v1/objectives/{id}`
- `PUT /api/v1/objectives/{id}`
- `DELETE /api/v1/objectives/{id}`
- `POST /api/v1/objectives/reorder`
- `POST /api/v1/objectives/import/github`

The list routes and `list_objectives` take a `search` term that matches the
objective id (a full id or any prefix of it, such as the abbreviation
`obj_mabc1234`) as well as the title, description and other text fields. The
largest page is 500 rows; a larger `pageSize` is served at 500 and reported
with `RequestedPageSize` and `MaxPageSize` in the response (`REST_API.md`,
"Page Size Limit"). The GET-by-id routes accept an abbreviated id
(`REST_API.md`, "Record IDs").

Create, update and delete on both route families, and the matching MCP tools,
run through one set of objective service methods. A missing title, an unknown
enum value, or a linked record outside the caller's scope returns `400`; an
objective the caller cannot read returns `404`. An update changes only the
supplied fields, and an empty string clears a clearable text field
(`Description`, `Category`, `Owner`, `TargetVersion`, `ParentObjectiveId`,
`RefinementSummary`, `SuggestedPipelineId`, `StartFromRef`).

A GitHub import maps a closed issue to `Completed`, a merged pull request to
`Released`, and a closed unmerged pull request to `Cancelled`. On a refresh of
an existing objective, an imported `Released`, `Completed` or `Cancelled`
status is applied. Any other imported status is applied only when it is higher
than the current status. A `Completed` or `Cancelled` objective keeps its
status on refresh. An explicit `StatusOverride` on the import request sets any
status.

Refinement routes:

- `GET /api/v1/backlog/{id}/refinement-sessions`
- `POST /api/v1/backlog/{id}/refinement-sessions`
- `GET /api/v1/objectives/{id}/refinement-sessions`
- `POST /api/v1/objectives/{id}/refinement-sessions`
- `GET /api/v1/objective-refinement-sessions/{id}`
- `POST /api/v1/objective-refinement-sessions/{id}/messages`
- `POST /api/v1/objective-refinement-sessions/{id}/summarize`
- `POST /api/v1/objective-refinement-sessions/{id}/apply`
- `POST /api/v1/objective-refinement-sessions/{id}/stop`
- `DELETE /api/v1/objective-refinement-sessions/{id}`

One session runs one turn at a time. The turn claims the session before it writes the transcript, and it releases that claim when the write fails before the turn starts. The session is published Active after the turn releases its own claim, so the next message, summary, or apply can start as soon as Active is stored. A finishing turn releases only that claim. A stop that has set Stopping or Stopped keeps that status when the turn finishes, and the captain stays Idle.

Route permissions follow the normal Armada rules:

- reads are available to authenticated callers in scope
- backlog/objective mutations require tenant admin or global admin, except the separately bound [preflight draft routes](PREFLIGHT_DRAFTS.md), which accept authenticated non-mission operators under existing record ownership
- refinement-session mutations also require tenant admin or global admin

See [REST_API.md](./REST_API.md) for the full route reference.

## Helm CLI

Helm ships first-class backlog CRUD and reorder coverage.

```bash
armada backlog list
armada backlog show obj_abc123
armada backlog create --title "Stabilize release rollout" --priority P1 --backlog-state Inbox
armada backlog update obj_abc123 --kind Feature --target-version 0.9.0
armada backlog reorder obj_abc123 --rank 10
armada backlog delete obj_abc123
```

Helm does not currently expose interactive refinement chat. Use the dashboard, REST API, or MCP when you need the transcript workflow.

## MCP

MCP exposes backlog management and workflow handoff directly.

Core backlog tools:

- `list_backlog`
- `get_backlog_item`
- `create_backlog_item`
- `update_objective`
- `reorder_backlog_items`
- `delete_backlog_item`

Refinement tools:

- `list_backlog_refinement_sessions`
- `create_backlog_refinement_session`
- `get_backlog_refinement_session`
- `send_backlog_refinement_message`
- `summarize_backlog_refinement_session`
- `apply_backlog_refinement_summary`
- `stop_backlog_refinement_session`
- `delete_backlog_refinement_session` (the MCP form of `DELETE /api/v1/objective-refinement-sessions/{id}`)

Planning handoff tools:

- `create_backlog_planning_session`
- `get_backlog_planning_session`
- `dispatch_backlog_planning_session`

See [MCP_API.md](./MCP_API.md) for tool details.

## History And Lineage

The same backlog item remains the system-of-record link through:

- refinement
- planning
- dispatch
- release
- deployment
- incident
- history

`Activity > History` and `GET /api/v1/history` can filter by `objectiveId` to reconstruct the delivery story of one backlog item. Timeline entries for backlog refinement sessions link back to `/backlog/{objectiveId}` so the transcript and downstream delivery context remain discoverable from one place. A timeline source the configured database provider does not store (planning sessions on MySQL and SQL Server) is left out of the response, named in its `UnavailableSources` list, and logged by the Admiral. Missions, check runs, deployments, events and request history are read newest first, at most 2000 records from each, and missions are read without their description, diff snapshot and agent output; a mission entry's description is its failure reason. A source with more records is named in `TruncatedSources`, and only its newest records are in the page and in `TotalRecords`; narrow the window with `fromUtc`/`toUtc` or an entity filter to reach older records. With an `objectiveId` or `missionId` filter, the named missions are read by identifier, so the story is complete however many newer missions exist.
