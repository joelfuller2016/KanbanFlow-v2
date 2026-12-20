# Task Readiness & Definition of Ready

KanbanFlow pairs human reviewers and AI contributors around one shared readiness contract so every task makes its **value and blast radius** (`Impact`), **delivery cost** (`Effort`), **execution strategy** (`Plan`), and **verification checklist** (`AC-1..N` `AcceptanceCriteria`) explicit before work moves into `InProgress`.

One pure evaluator — [`TaskReadinessEvaluator`](../src/KanbanFlow/Services/TaskReadinessEvaluator.cs) — drives the Blazor UI, Minimal REST API, native and stdio MCP servers, Fleet queries, Executive Plan exports, and the transactional start-work gate in [`TaskService`](../src/KanbanFlow/Services/TaskService.cs).

---

## Contents

1. [The Four Readiness Pillars](#1-the-four-readiness-pillars)
2. [Project Readiness Policies & Upgrade Defaults](#2-project-readiness-policies--upgrade-defaults)
3. [Subtask Inheritance, Effort Rollups & Plan Drift](#3-subtask-inheritance-effort-rollups--plan-drift)
4. [Definition-of-Ready Gate, Plan Approval & Audited Overrides](#4-definition-of-ready-gate-plan-approval--audited-overrides)
5. [REST API, MCP Tools, Fleet Queries, Workflows & Exports](#5-rest-api-mcp-tools-fleet-queries-workflows--exports)
6. [UI Walkthrough & End-to-End Worked Example](#6-ui-walkthrough--end-to-end-worked-example)

---

## 1. The Four Readiness Pillars

| Check Key | Field / Model | Rules & Bounds | External Sync Behavior |
|---|---|---|---|
| `impact` | `TaskItem.Impact` | Non-whitespace summary (`<= 2000` chars) explaining who benefits, affected systems/users, risk if delayed, and rollback impact | **Board-owned** — never overwritten by GitHub or Azure DevOps sync (`ProjectSyncService`) |
| `plan` | `TaskItem.Plan` | Non-whitespace Markdown execution and verification plan mapping steps to `AC-1..N`; updates `PlanUpdatedAt` on every create, edit, or clear | **Board-owned** — preserved across external tracker syncs |
| `effort` | `TaskItem.StoryPoints` | Integer in `3..1000` (Fibonacci quick-picks `3, 5, 8, 13, 21`). Omitted values stay `null` (**`Unestimated`**) and fail `effort` | **Board-owned** — velocity forecasts still baseline unestimated leaves at `3` pts so schedules remain computable |
| `acceptance_criteria` | `TaskItem.AcceptanceCriteria` | At least **`1`** criterion (`Text <= 1000` chars). Deterministic 1-based codes `AC-1..AC-N` ordered by `(SortOrder, Id)`, with optional `PlanReference` (`<= 64` chars) | **Board-owned** — doubles as Definition of Ready (`>= 1`) and Definition of Done (all completed before `Done`) |
| `plan_approval` | `PlanApprovedBy` / `PlanApprovedAt` | Added **only** under `ReadinessPolicy.EnforceWithApproval`: current non-empty effective `Plan` must be approved after its latest update | **Board-owned** — recorded via `TaskPlanApproved` audit event |

> **Separation from `ExecutiveSummary`:** Keep `ExecutiveSummary` (*Short Summary*, `<= 1000` chars) focused on 1–2 non-technical leadership sentences for status reports, `Impact` focused on blast radius and value, and `Plan` focused on step-by-step engineering execution and verification.

---

## 2. Project Readiness Policies & Upgrade Defaults

Each project configures `Project.ReadinessPolicy` (`enum ReadinessPolicy`, persisted as a raw integer):

| Policy | Enum Value | Evaluation Shown? | Blocks Start (any move into `InProgress`)? | Requires Plan Approval? |
|---|---|---|---|---|
| **`Off`** | `0` | In API/MCP telemetry (`policy: "Off"`); board cards hide readiness pills | No | No |
| **`Warn`** | `1` | Yes — board cards and `TaskDetailPanel` readiness strip highlight missing checks | No (advisory warnings only) | No |
| **`Enforce`** | `2` | Yes | **Yes** — requires `impact`, `plan`, `effort`, and `acceptance_criteria` (or `overrideReason`) | No |
| **`EnforceWithApproval`** | `3` | Yes | **Yes** — also requires `plan_approval` on the effective plan (or `overrideReason`) | **Yes** |

### Migration Safety vs. New Projects

- **Pre-existing SQLite databases:** [`SchemaPatcher.EnsureReadinessSchema`](../src/KanbanFlow/Data/SchemaPatcher.cs) adds `Projects.ReadinessPolicy INTEGER NOT NULL DEFAULT 0` (`Off`) alongside `Tasks.Impact`, `Tasks.Plan`, `Tasks.PlanUpdatedAt`, `Tasks.PlanApprovedBy`, `Tasks.PlanApprovedAt`, and `AcceptanceCriteria.PlanReference`. Existing boards never break unexpectedly on upgrade.
- **Newly created projects:** `Project.ReadinessPolicy` defaults to `ReadinessPolicy.Warn` (`1`) in CLR, REST `POST /api/projects`, and MCP `create_project` unless another policy is explicitly chosen.
- **Story points on older tasks:** before this change, a task created without story points was given `3` automatically, so older tasks hold an explicit `3` that nobody chose. The upgrade cannot tell those apart from a deliberate `3`, so it leaves them as they are: they pass `effort` and count as estimated. Re-estimate them, or clear them to make them `Unestimated`, where it matters.

---

## 3. Subtask Inheritance, Effort Rollups & Plan Drift

### Parent-Child Hierarchy Rules

| Readiness Element | Inherited by Child Subtasks? | Parent Rollup Rule |
|---|---|---|
| **`Impact`** (`impact`) | **Yes** — resolves from own non-whitespace `Impact` or nearest non-empty ancestor task (`InheritedFromParent: true`) | — |
| **`Plan`** (`plan`) | **Yes** — resolves from own non-whitespace `Plan` or nearest non-empty ancestor task (`InheritedFromParent: true`) | — |
| **`Plan Approval`** (`plan_approval`) | **Yes** — if child has no own `Plan`, approval is evaluated against the inherited plan ancestor (`planSource.PlanApprovedAt >= planSource.PlanUpdatedAt`) | Editing a child's own `Plan` clears only that child's approval |
| **`Effort`** (`effort`) | **No** (`InheritedFromParent: false`) — every leaf subtask must carry its own `StoryPoints >= 3` | A parent task passes `effort` either via its own `StoryPoints >= 3` **or** when it has child tasks and **all** child tasks recursively pass `HasEstimatedEffort` |
| **`Acceptance Criteria`** (`acceptance_criteria`) | **No** — every task or subtask starting work needs `>= 1` own criterion | — |

All ancestor/descendant traversals use visited-set cycle protection so malformed or circular trees never loop.

### Advisory Plan Drift (`PlanDriftResult`)

`TaskReadinessEvaluator.EvaluatePlanDrift` exposes advisory signals inside `readiness.planDrift` without blocking transitions:

- **`isStale`**: `true` when either:
  - any completed acceptance criterion has `UpdatedAt < PlanUpdatedAt` (`staleCompletedCriterionIds`), or
  - any `CommentType.Verification` comment has `CreatedAt < PlanUpdatedAt` (`verificationBeforePlanUpdate`). The system's own override audit records (`[Readiness Override] ...` and `Definition of Done overridden: ...`) are excluded: they record a bypass, not verified work.
- **`invalidCriterionRefs`**: any `\bAC-(\d+)\b` token inside `TaskItem.Plan` outside `1..criteriaCount` (for example referencing `AC-4` when only `AC-1..AC-3` exist).

In `TaskDetailPanel`, drifted criteria show a `Re-verify` badge and an amber **Plan drift detected** alert above the Plan editor.

---

## 4. Definition-of-Ready Gate, Plan Approval & Audited Overrides

### When the Gate Fires

`TaskService.GateStartTransitionAsync` runs inside the service layer's `BEGIN IMMEDIATE` transaction before reading policy, criteria, story points, hierarchy, and comments. It fires on every transition into `WorkStatus.InProgress` from another status (`Backlog`, `Todo`, `Review` or `Done`) when the project's policy is `Enforce` or `EnforceWithApproval`, so a task cannot skip the check by passing through `Review` or `Done` first. Saving a task that is already `InProgress`, moving `InProgress -> Review`, or starting under `Off` / `Warn` never blocks.

All state-changing entry points share this single gate:

- Board card drag (`MoveOnBoardAsync`)
- Task detail status dropdown / `PATCH /api/tasks/{id}/status` / `PUT /api/tasks/{id}` / MCP `update_task_status` / MCP `update_task`
- Task creation directly into `InProgress` (`POST /api/features/{id}/tasks`, `POST /api/tasks/{id}/child-tasks`, MCP `create_task`, and GitHub issue projection via `POST /api/features/{id}/external-work-item-projections/github` / MCP `project_github_issue`, which also accept `overrideReason`)
- Assign + start work (`Assign & Start Work` button, `PATCH /api/tasks/{id}/assignee` with `startWork: true`, MCP `assign_task(..., startWork: true)`)
- Request workflow transitions (`workflow_command` `set_task_state`)

### Plan Approval & Automatic Invalidation

Calling `ApprovePlanAsync` (`POST /api/tasks/{id}/plan/approve` or MCP `approve_task_plan`) requires a non-empty `Plan`, stamps `PlanApprovedBy` (up to 100 chars) and `PlanApprovedAt`, and emits a `TaskPlanApproved` activity event.

To keep human sign-off honest, `TaskService` automatically clears `PlanApprovedBy` and `PlanApprovedAt` (and records an audit snapshot change) whenever readiness inputs change:

- **Invalidates approval:** editing or clearing `Impact`, `Plan`, or `StoryPoints`; adding an acceptance criterion; deleting an acceptance criterion; updating a criterion's `Text`, `SortOrder`, or `PlanReference`.
- **Preserves approval:** ticking or reopening a criterion's `Completed` checkbox alone, adding comments, claiming/releasing, or editing non-readiness metadata such as `SortOrder`.
- **Inherited plans:** a subtask with no plan of its own is approved through the task that owns its plan. Editing the subtask's own `Impact`, `StoryPoints` or criteria does not revoke that approval; edits to the owning task's readiness inputs do.

### HTTP 422 Refusal Contract & Audited Bypass (`overrideReason`)

When the gate blocks a transition without an override reason, REST endpoints return **`422 Unprocessable Entity`**:

```json
{
  "message": "Cannot start task #42 ('Migrate session store') until readiness requirements are met (missing: impact, effort, plan_approval). Provide overrideReason to bypass.",
  "taskId": 42,
  "policy": "EnforceWithApproval",
  "unmetCount": 3,
  "missing": ["impact", "effort", "plan_approval"],
  "readiness": {
    "policy": "EnforceWithApproval",
    "isReady": false,
    "isApproved": false,
    "needsApproval": true,
    "unmetCount": 3,
    "missing": ["impact", "effort", "plan_approval"],
    "checks": [ ... ],
    "planDrift": { "isStale": false, "staleCompletedCriterionIds": [], "verificationBeforePlanUpdate": false, "invalidCriterionRefs": [] }
  }
}
```

Supplying a non-blank `overrideReason` (`<= 1000` chars) bypasses the refusal atomically and records:

1. A `TaskComment` of type **`Verification`**: `[Readiness Override] Started work despite unmet readiness (...): <reason>`.
2. An **`ActivityEvent`** of type **`TaskStartOverridden`** containing policy, unmet count, missing check keys, and reason.

> **Board drag UX:** Dropping an unready card onto the `InProgress` column shows an actionable alert banner with an **Open Task** button (`ProjectView.razor`) so you can fill missing fields or enter an audited override inside `TaskDetailPanel`.

---

## 5. REST API, MCP Tools, Fleet Queries, Workflows & Exports

### Optimistic Write & Approval Endpoints

| Surface | Contract | Behavior |
|---|---|---|
| `PATCH /api/tasks/{id}/impact` | `{ expectedSha256, impact, actor? }` | Updates `Impact` only if current UTF-8 SHA-256 matches (`204 No Content`, `409 Conflict` if stale, `422` on length/hash validation); invalidates plan approval if changed |
| `PATCH /api/tasks/{id}/plan` | `{ expectedSha256, plan, actor? }` | Updates `Plan` + `PlanUpdatedAt` only if current UTF-8 SHA-256 matches (`204` / `409` / `422`); invalidates prior plan approval |
| `POST /api/tasks/{id}/plan/approve` | `{ actor? }` | Approves current non-empty `Plan` (`200 OK` returning `{ id, planUpdatedAt, planApprovedBy, planApprovedAt, readiness }`) |
| `GET /api/tasks/{id}/context` | Path `{id}` | Returns `impact`, `plan`, `planUpdatedAt`, `planApprovedBy`, `planApprovedAt`, `readiness`, and numbered `acceptanceCriteria` (`code`, `planReference`) |

### Readiness Filters & Fleet Telemetry

- **`GET /api/tasks` & MCP `query_tasks`**: accepts optional boolean filters **`ready`**, **`estimated`**, and **`planApproved`** alongside assignee, claim, worker, status, priority, blocker, and search parameters. Each returned item embeds `readiness`, and `summary` includes **`unreadyCount`** and **`unestimatedCount`**.
- **`GET /api/projects/{id}/next-tasks` & MCP `get_next_tasks`**: accepts optional **`ready`**, **`estimated`**, and **`planApproved`** filters and includes `storyPoints` and `readiness` per candidate so agents can pick pre-vetted ready work cleanly.
- **MCP Tool Parity (`POST /mcp` & `scripts/mcp-server.mjs`)**: both native and stdio MCP servers expose `approve_task_plan`, `get_step_context`, `create_task`/`update_task` (`impact`, `plan`, `storyPoints`, `overrideReason`), `create_acceptance_criterion`/`update_acceptance_criterion` (`planReference`), `assign_task` (`overrideReason`), `update_task_status` (`overrideReason`), `query_tasks`, `get_next_tasks`, and `project.readinessPolicy` on `create_project` / `update_project`.

### Request Workflows & Project Plan Exports

- **Request Workflows (`RequestPlanEditor` & `WorkspaceService.Plans`):** `TaskDraft` preserves optional `Impact`, `Plan`, and `StoryPoints` across `save_plan` and `publish_plan` into created/updated board tasks (falling back to `### Files & Scope` from `FileReferences` when `draft.Plan` is empty). Once published, these fields are board-owned: republishing a revised draft replaces one only while the board still holds the value the previous publication wrote (or none), and recreated acceptance criteria keep the `PlanReference` of the previous criterion with the same text.
- **Executive & Full Plan Exports (`GET /api/projects/{id}/export-plan` & `ExportPlanModal`):**
  - Renders a project-level **Readiness & Planning Coverage** summary (`readinessSummary=true` by default whenever readiness policy is active or tasks carry readiness metadata).
  - Includes task **Impact & Value** (`impact=true` by default) in executive and full reports, **`Implementation Plan`** (`plans=true` defaults `false` in `detail=executive`, `true` in `detail=full`), per-task `Readiness` + `Effort` line, and `[PlanReference]` tags beside **`AC-N`** criteria.

---

## 6. UI Walkthrough & End-to-End Worked Example

### Where Readiness Appears in the UI

- **Project Portfolio & Settings (`Home.razor`, `EditItemModal.razor`):** Configure **Definition of Ready Policy** (`Off`, `Warn`, `Enforce`, `Enforce + Approval`) in **New Project**, **Edit Project**, or Project Settings.
- **Board Cards (`KanbanCard.razor`):** Tasks in `Backlog` or `Todo` under a non-`Off` policy show a pill (`Ready`, `Needs Approval`, or `X/4 Ready` with hover tooltip listing missing checks); leaf tasks without an estimate display `Unest.` alongside priority/rank pills.
- **Add Task Modal (`AddItemModal.razor`):** Optional **Story Points** quick-picks + custom numeric input (empty = `Unestimated`) plus collapsible **Readiness (Impact & Plan, optional)** inputs.
- **Task Detail Drawer (`TaskDetailPanel.razor`):**
  - **Compact 1-Line Readiness Strip** under the summary chips: overall badge plus clickable check pills (`Impact`, `Plan`, `Effort`, `Acceptance Criteria`, `Plan Approval`) that scroll/focus directly to the relevant input.
  - **Impact** input (`<= 2000` chars) with parent-inheritance badge when inherited.
  - **Paired Plan & Criteria Workspace**: Markdown Plan editor on the left (with clickable `AC-1`, `AC-2`, … reference chips, `Save Plan`, `Approve Plan` / `Approved` badge, `Plan updated` timestamp, and advisory **Plan drift detected** alert) paired side by side with numbered **`AC-1..N`** criteria (with inline `Plan ref` inputs and hover cross-highlighting) on the right.
  - **Inline DoR Override Prompt**: Clicking `Assign & Start Work` or changing Status to `InProgress` when unready opens an inline yellow warning listing missing requirements and an optional **Reason to start anyway** -> **Start anyway** override box.

### Worked MCP Sequence (Author -> Approve -> Start Work)

```text
1. Configure policy on project:
   update_project(projectId: 7, readinessPolicy: "EnforceWithApproval")

2. Author task with Impact, Effort, and AC-referenced Plan:
   create_task(
     featureId: 37,
     name: "Add optimistic Plan PATCH endpoint",
     priority: "High",
     storyPoints: 5,
     executiveSummary: "Prevents concurrent edits from overwriting saved task implementation plans.",
     impact: "AI agents and engineers editing concurrently on Team Board no longer clobber each other's plans; zero DB schema risk.",
     plan: "1. Add TaskService.UpdatePlanIfCurrentAsync checking UTF-8 SHA-256. (AC-1)\n2. Map PATCH /api/tasks/{id}/plan returning 204 or 409 Conflict. (AC-2)\n3. Add endpoint tests for match, stale hash, and approval invalidation. (AC-3)",
     actor: "Joel Fuller"
   )

3. Add numbered Acceptance Criteria with PlanReference:
   create_acceptance_criterion(taskId: 901, text: "UpdatePlanIfCurrentAsync validates 64-hex SHA-256 and clears PlanApprovedAt.", planReference: "Step 1")
   create_acceptance_criterion(taskId: 901, text: "PATCH /api/tasks/{id}/plan returns 204 on match and 409 on stale hash.", planReference: "Step 2")
   create_acceptance_criterion(taskId: 901, text: "Endpoint tests pass with 0 warnings in isolated Release build.", planReference: "Step 3")

4. Approve Plan and begin execution atomically:
   approve_task_plan(taskId: 901, actor: "Joel Fuller")
   assign_task(taskId: 901, assignee: "Joel Fuller", claim: true, startWork: true, actor: "Joel Fuller")
```

For full field-by-field task authoring templates (including `Short Summary` and `### Overview` + `### Technical Details & Workflow`), see [Project Plan & Tasks Guide](PROJECT-PLAN-AND-TASKS-GUIDE.md) and the [User Guide](USER-GUIDE.md).
