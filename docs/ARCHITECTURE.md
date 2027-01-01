# Architecture & reference

Deep detail moved out of [`README.md`](../README.md) so the front page stays skimmable.
The README is the *product* view (what KanbanFlow is, how the GitHub sync works, how to run it).
This file is the *engineering* view: entity model, write paths, current surface discovery,
baseline route/tool maps, and the capability requirements matrix.

Current REST and MCP totals were measured on the live `feat/kf-34-impact-plan-readiness` application on
December 18, 2026 UTC. Earlier static inventories are labeled as baselines. If a number here
disagrees with the code, the code wins — re-derive it with the commands below.

---

## Contents

- [User Guide](USER-GUIDE.md) — complete human and AI operational guide to every UI surface, File-Explorer subtasks, links, and exports
- [Project Plan & Task Authoring Guide](PROJECT-PLAN-AND-TASKS-GUIDE.md) — how project plans are designed and how to write tasks and subtasks properly
- [Task Readiness & Definition of Ready](TASK-READINESS.md) — `Impact`, `Plan`, explicit `StoryPoints`, `AC-1..N` / `PlanReference`, `ReadinessPolicy` gates, plan drift, and overrides
- [Request workflows](request-workflow.md) — integrated idea/brief/plan/task/result graph, shared services and MCP contracts
- [Idea and project workspaces](idea-workspaces.md) — persistent canvas, shared project plans, delivery and transport contracts

- [Runtime shape & network topology](#runtime-shape--network-topology)
- [Entity model](#entity-model)
- [The write path & audit boundary](#the-write-path--audit-boundary)
- [REST surface](#rest-surface)
- [MCP surface (146 native / 162 wrapper)](#mcp-surface-146-native--162-wrapper)
- [Project mail (KF-37, KF-43)](#project-mail-kf-37-kf-43)
- [People and companies (KF-39)](#people-and-companies-kf-39)
- [File viewer (KF-42)](#file-viewer-kf-42)
- [Project Files workspace (KF-41)](#project-files-workspace-kf-41)
- [Who owns what](#who-owns-what)
- [Running it locally](#running-it-locally)
  - [Keeping it running: the scheduled task](#keeping-it-running-the-scheduled-task)
  - [The adoption trial’s instrument](#the-adoption-trials-instrument)
- [Optional LLM + embedding configuration](#optional-llm--embedding-configuration)
- [Capability requirements matrix](#capability-requirements-matrix)
- [Known gaps](#known-gaps)

---

## Runtime shape & network topology

One project, one assembly, one SQLite file — **hosted live on Heystack** at `https://kanbanflow.heystack.studio` (running on TDesk behind Cloudflare Access, paired with `https://systemmap.heystack.studio`). Local loopback instances (`http://127.0.0.1:5123` or ephemeral E2E ports like `:5298`) are reserved strictly for local development and automated verification testing (`scripts/verify.ps1`, `scripts/ui-e2e.mjs`).

```mermaid
flowchart LR
    subgraph CLIENTS["Clients & Orchestrators"]
        H["Human Browser"]
        FL["Fleet Ops Dashboard"]
        A["AI Agents<br/>Claude · Antigravity · Codex"]
    end

    subgraph EDGE["Heystack Production & Local Testing"]
        CF["Heystack Cloudflare Access (Live)<br/>kanbanflow.heystack.studio (HTTPS 443 · TDesk)"]
        HOST["TDesk / Local Test Kestrel Host<br/>Live on TDesk · Local :5123 / :5298 Testing Only"]
    end

    subgraph SURFACES["App Surfaces (.NET 10 + Node Bridge)"]
        UI["Blazor Server UI<br/>79 .razor · 13 @page routes"]
        REST["REST Minimal API<br/>222 ops (217 app + 5 admin)<br/>/openapi/v1.json"]
        NATIVE["Native Streamable HTTP<br/>POST /mcp · 133 tools · 5 resources"]
        NODE["Node Stdio MCP Wrapper<br/>scripts/mcp-server.mjs (149 tools)"]
    end

    subgraph SERVICES["Core Domain Services"]
        TSVC["ITaskService + ClaimPolicy<br/>24h TTL · Assign/Claim · DoR + Plan Approval · DoD Gate"]
        QSVC["TaskQueryService + TaskReadinessEvaluator<br/>Fleet query_tasks &amp; active-work · Readiness eval"]
        ESVC["ProjectPlanExportService<br/>+ SystemMapLoader + PDF"]
        SSVC["ProjectSyncService + Hosted<br/>GitHub &amp; ADO Inbound Pull"]
        WSVC["Idea / Workspace / Workflow<br/>+ Hybrid Memory (FTS5 + RRF)"]
    end

    subgraph DATA["Persistence & Peer Systems"]
        EF["EF Core 10 AppDbContext<br/>DbPathResolver + SchemaPatcher"]
        SQLITE[("SQLite kanbanflow.db<br/>TDesk Live DB · Isolated Temp DBs for Tests")]
        SMS["System Map Studio (Heystack)<br/>systemmap.heystack.studio · :5130 TDesk Loopback"]
        GH["GitHub Issues &amp; PRs API"]
        ADO["Azure DevOps Work Items v7.1"]
        ZR["ZeroRouter Local AI (optional)<br/>localhost:5256/v1"]
    end

    H -->|"HTTPS + CF SSO"| CF
    H -->|"HTTP :5123"| HOST
    FL -->|"HTTPS + CF Service Token"| CF
    FL -->|"GET /api/tasks &amp; active-work"| HOST
    A -->|"HTTPS + CF Token -> /mcp"| CF
    A -->|"JSON-RPC stdio"| NODE
    A -->|"HTTP :5123 REST &amp; /mcp"| HOST
    CF -->|"Cloudflare Tunnel"| HOST

    HOST --> UI
    HOST --> REST
    HOST --> NATIVE
    NODE -->|"HTTP /api/*"| REST
    NODE -->|"HTTP POST /mcp (memory, workflows, file viewer)"| NATIVE

    UI --> TSVC
    UI --> WSVC
    UI --> ESVC
    UI --> EF

    REST --> TSVC
    REST --> QSVC
    REST --> ESVC
    REST --> SSVC
    REST --> WSVC
    REST --> EF

    NATIVE --> TSVC
    NATIVE --> QSVC
    NATIVE --> SSVC
    NATIVE --> WSVC
    NATIVE --> EF

    TSVC -->|"mutation + ActivityEvent"| EF
    QSVC --> EF
    ESVC --> EF
    SSVC --> EF
    WSVC --> EF
    EF --> SQLITE

    ESVC -->|"GET /api/systems &amp; bundle"| SMS
    SSVC -->|"read-only REST + portfolio-sync.mjs"| GH
    SSVC -->|"read-only WIQL + 200-batch"| ADO
    WSVC -.->|"fail-soft chat &amp; embeddings"| ZR
```

Note the two arrows into `AppDbContext` that bypass `ITaskService`. Those are real, not a
drawing shortcut — see [The write path & audit boundary](#the-write-path--audit-boundary).

Verify the shape yourself:

```powershell
(Get-ChildItem src/KanbanFlow/Components -Recurse -Filter '*.razor').Count
node scripts/workspace-surface-inventory.mjs http://127.0.0.1:5123
```

---

## Entity model

```mermaid
flowchart TD
    O["Organization (KF-44)<br/>Name · NameKey (unique, folds case and spacing) · Description"]
    O -->|"0..n projects · ON DELETE SET NULL"| P
    P["Project<br/>OrganizationId · Company (copy of the organization's name) · ReadinessPolicy · SystemMap* · Sync* · Velocity/Workday · Markdown docs"]
    P --> PTO["ProjectTimeOff<br/>StartDate · EndDate · HoursOff"]
    P --> R["Requirement<br/>P0 / P1 / P2 · Feature or Task link"]
    P --> PD["ProjectDocument<br/>nested Wiki folders &amp; pages (ParentDocumentId · IsFolder)"]
    P --> F["Feature"]
    F -->|"recursive: ParentFeatureId"| F
    T["TaskItem<br/>ExecutiveSummary · Impact · Plan · PlanUpdatedAt · PlanApprovedBy/At<br/>StoryPoints (null=Unest.) · SortOrder · CompletionOrder · Assignee · ClaimedBy/At"]
    F --> T
    T -->|"recursive: ParentTaskId (File-Explorer subtasks)"| T
    T --> TA["TaskAttachment<br/>local files (25 MB) &amp; validated http/https links"]
    T --> TDL["TaskDocumentLink<br/>inherited downward across subtask folders"]
    TDL --> PD
    T --> AC["AcceptanceCriterion<br/>AC-1..N · PlanReference · DoR &amp; DoD gate"]
    T --> S["Subtask (legacy)<br/>promotable to TaskItem"]
    S -->|"recursive: ParentSubtaskId"| S
    T --> C["TaskComment<br/>Note · Decision · Question · Blocked · Handoff · Verification (+ system)"]
    T --> D["TaskDependency<br/>DAG · cycle-protected"]
    T --> EXT["ExternalWorkItemLink &amp; ExternalWriteOperation<br/>GitHub / Azure DevOps identity &amp; push lease"]
    P -. "task, claim &amp; idea changes" .-> AE[["ActivityEvent<br/>append-only · survives entity deletion"]]
    I["Idea<br/>pre-project inbox · promote to Project"] -. "promote" .-> P
    I --> WR["WorkRequest<br/>BriefRevision · PlanVersion · PlannedTask · TaskEvidence · RequestResult"]
    WR --> T
    I -. "canvas state" .-> WS["IdeaWorkspaceState &amp; Receipt<br/>Components · Placements · Connectors · PlanRevisions · Publications"]
    P -. "linked workspace" .-> WS
    I -. "every change" .-> AE
    MN["MemoryNode / Observation / MemoryRelation<br/>bi-temporal graph · FTS5 + cosine vector recall"]
```

*(Note: `SchemaPatcher.EnsureReadinessSchema` adds `Projects.ReadinessPolicy DEFAULT 0 (Off)` on existing SQLite databases for backward compatibility, while newly created `Project` entities default to `ReadinessPolicy.Warn (1)`. Project Plan exports use `ProjectPlanExportOptions` / `ProjectPlanExportService` + `Project.SystemMapStudioUrl` / `SystemMapSlug` / `SystemMapSourcePath`; there is no `ProjectExportTemplate` table in `AppDbContext`.)*

Feature trees, recursive `TaskItem.ParentTaskId` subtask trees, wiki `ProjectDocument` folder trees, and the dependency graph are all cycle-protected (validated via `ProjectGraphDeleter` / cycle checks and removed leaf-first on deletion). Every text field is documentation an agent can retrieve, summarise, or rewrite. **`TaskFolderHierarchy`** resolves ancestor resources downward so subtasks inherit parent attachments, web links, and linked Wiki documents without copying rows; **`TaskFolderIcons`** classifies root task folders, subtask folders, leaf subtasks, wiki pages, links, and attachment filetypes consistently.

**Ideas** (`/api/ideas`, `/ideas`) are the pre-project inbox: capture raw, triage, then promote
one into a full project. `Promoted` is a **derived, terminal** status — only
`POST /api/ideas/{id}/promote` (MCP `promote_idea`) sets it, because only that path also
creates the linked project. `PATCH /api/ideas/{id}` and MCP `update_idea` therefore refuse to
move an idea *into* `Promoted` (#283) **or back out of it** (#285), returning 422 with a pointer
to the promote endpoint. Every other status transition is free, and a promoted idea's title,
body, plan, tags, and priority stay fully editable.

Idea edits in the UI, `PATCH /api/ideas/{id}`, and native and stdio `update_idea` share
one priority contract. Send the version from the original idea read as `expectedWorkflowVersion`.

| Priority input | Result |
| --- | --- |
| Omit `priority` or send `null`, with `clearPriority` omitted or false | Preserve the current priority |
| Send a priority such as `"High"` | Set that priority |
| Send `"clearPriority": true` with `priority` omitted or null, or select **None** in the editor | Clear the priority |
| Send a priority value with `"clearPriority": true` | REST 422 or an MCP validation error. The idea stays as it was. |

A clear that changes the stored value writes one `IdeaUpdated` event with a null after-value.
If the priority is already unset, repeating the clear leaves the version, timestamp,
and audit trail intact.

---

## The write path & audit boundary

The design intent is one write path: every mutation flows through `ITaskService` /
`IIdeaService`, which validates, applies the change, and records an `ActivityEvent` (plus a
typed `TaskComment`) in a single `SaveChanges`.

```mermaid
flowchart TD
    UI["Blazor UI"] --> SVC
    RST["REST endpoint"] --> SVC
    MCP["MCP tool (native / stdio)"] --> SVC["ITaskService / IIdeaService / IIdeaWorkspaceService / WorkspaceService"]
    SVC --> V{"validate<br/>enums · project boundary · ClaimPolicy (24h TTL) · DoR (InProgress) · DoD (Done)"}
    V -- invalid --> E["422 / 409 / 404<br/>{ message, readiness? }"]
    V -- ok --> M["apply mutation"]
    M --> EV["ActivityEvent<br/>before/after snapshot + TaskPlanApproved / TaskStartOverridden"]
    M --> CM["typed TaskComment<br/>StatusChange · Created · Verification · ..."]
    EV --> SAVE[("SaveChanges - single transaction")]
    CM --> SAVE
```

**That intent holds for tasks and ideas. It does not yet hold for every entity.** The honest
coverage table lives in the [README](../README.md#what-is-audited--and-what-is-not); the
mechanical evidence is:

```bash
# The whole REST layer has exactly ONE inline audit-event call site.
grep -n 'AddActivityEvent(' src/KanbanFlow/ApiEndpoints.cs
#   2247:  AddActivityEvent(..., "RequirementAssigned", ...)
#   2364:  private static void AddActivityEvent(...)   <- the helper itself
```

Everything else that reaches `AppDbContext` directly from an endpoint — features, subtasks,
acceptance criteria, dependencies, requirement create/update/delete, comment delete, and
project create/update — writes no `ActivityEvent`. That is issue
[#149](https://github.com/joelfuller2016/KanbanFlow-v2/issues/149).

Issue [#88](https://github.com/joelfuller2016/KanbanFlow-v2/issues/88) (route *UI* mutations
through the shared service layer) is **closed** — the Blazor components do call the services.
They also still hold an `AppDbContext` for reads and for the non-audited entity types, which is
why both arrows exist in the runtime diagram above:

```bash
grep -rln 'AppDbContext' src/KanbanFlow/Components/
grep -rln 'ITaskService\|IIdeaService' src/KanbanFlow/Components/
```

---

<a id="rest-surface-102-operations"></a>

## REST surface

The five additive workflow routes are documented with complete typed payloads in [the request workflow reference](request-workflow.md#mcp-and-rest-reference) and [workflows.http](../src/KanbanFlow/Requests/workflows.http). The original routes below remain available.

The route groups below describe the earlier base checkpoint. Measured on the `feat/kf-42-file-viewers` build (`node scripts/workspace-surface-inventory.mjs`), OpenAPI exposes **217** application operations and **5** admin operations (**222 total**, alongside `/openapi.json` redirect and `POST /mcp`).
Use an explicit disposable instance to reproduce the OpenAPI and both MCP counts:

```powershell
node scripts/workspace-surface-inventory.mjs http://127.0.0.1:5123
```

The [inventory script](../scripts/workspace-surface-inventory.mjs) counts actual HTTP methods
under `/api/` in `/openapi/v1.json`; `/api/admin/` is counted separately. It also performs
actual native and stdio `tools/list`, without calling a data-writing tool.

| Current feature family | Routes and complete contracts |
|---|---|
| Task Readiness & Plan Approval (`KF-34`) | `PATCH /api/tasks/{id}/impact` (`expectedSha256`), `PATCH /api/tasks/{id}/plan` (`expectedSha256`), `POST /api/tasks/{id}/plan/approve` (`ApprovePlanAsync`), `readiness` evaluation on `/api/tasks/{id}/context`, `/api/tasks`, & `/api/projects/{id}/next-tasks` (`?ready=&estimated=&planApproved=`), `ReadinessPolicy` on `/api/projects` & `PUT /api/projects/{id}`, `PlanReference` on `/api/tasks/{id}/acceptance-criteria` & `/api/acceptance-criteria/{id}`, HTTP `422` refusal with `readiness` payload on `GateStartTransitionAsync`. See [Task Readiness](TASK-READINESS.md). |
| Fleet Query, Assignment & Claims | `/api/tasks` (`GET` cross-project/per-project filterable query with `?q=`, `assignee`, `claimedBy`, `worker`, `status`, `priority`, `projectId`, `featureId`, `blocked`, `ready`, `estimated`, `planApproved`, `unassigned`/`claimed`/`activeWork`, external refs), `/api/tasks/active-work`, `/api/projects/{id}/active-work`, `/api/tasks/{id}/assignee` (`PATCH`, optional `claim`, `startWork`, `overrideReason`), `/api/tasks/{id}/claim` (`assignToActor`). |
| PC heartbeats, Azure VMs, GitHub read cache & worker leases | `POST /api/fleet/heartbeat`, `GET /api/fleet/heartbeats?projectId=`, `POST /api/fleet/assign`, `POST /api/fleet/work-preview`, `GET /api/fleet/work-preview/{key}`, `GET /api/github/{owner}/{repo}/reads\|pulls\|checks\|path-locks`, `POST /api/tasks/{id}/lease`, `/lease/heartbeat`, `/lease/failure`, `/lease/release`, `/lease/unblock`. See [Fleet worker contracts](#fleet-worker-contracts). |
| Fleet registry & live status | `GET /api/fleet/live` (machines, heartbeat/online status, lanes, claims, provider flags, project assignments, active card leases), `GET/PUT /api/fleet/assignments`, `POST /api/fleet/assignments`, `GET/PUT/DELETE /api/fleet/assignments/{id}`, `GET/PUT /api/fleet/machines/{machineId}/assignments`. The Blazor overview at `/fleet` reads the same live snapshot and lists assigned projects with links to `/project/{id}?view=fleet`. A machine may serve one or many projects with `maxLanes`, `priority`, `providers` (`Claude`/`Codex`) and `enabled`. `maxLanes` is counted per project on that machine; leases for other projects do not consume those slots. Lane ids remain unique across the machine, which still cannot exceed 32 active leases. Omitted providers default to both; an empty provider list is rejected. Bulk assignment writes commit in one transaction and each mutation writes an ActivityEvent. Heartbeats come from inventory observation timestamps, not assignment edits. Existing Project 51 station configs backfill into this registry. |
| Fleet shared memory, handoffs & leases | `GET/POST /api/projects/{projectId}/memory`, `DELETE /api/projects/{projectId}/memory/{noteId}`; `GET/POST /api/tasks/{taskId}/handoffs` (GitHub PR/issue URLs auto-link onto the card); `GET/POST/DELETE /api/tasks/{taskId}/lease`, `POST /api/tasks/{taskId}/lease/heartbeat`. Matching MCP tools: `list_project_memory`, `create_project_memory`, `delete_project_memory`, `list_task_handoffs`, `create_task_handoff`, `get_task_lease`, `acquire_task_lease`, `heartbeat_task_lease`, `release_task_lease`. A fresh lease held by another lane returns HTTP 409; missed heartbeats expire the lease; `rateLimited: true` on heartbeat releases it immediately. `POST /lease` and `POST /lease/heartbeat` also accept the worker-lease body `{ "actor", "logLines"? }` from the Fleet worker contracts. |
| Fleet CLI capabilities, squad routing & card activity | `POST /api/fleet/heartbeat` and `POST /api/fleet/machines/{machineId}/heartbeat` persist detected CLIs (`claude`, `codex`, `agy`) with version/status/available; omitted capability fields leave the last report unchanged. Assignments accept optional `roles` and `preferredCli`. Cards accept `assignedRole`, `requiredCapabilities` and `preferredCli` (null/`any`/empty keep existing cards claimable). `GET /api/fleet/assignments?role=&capability=` filters the registry. `GET /api/tasks/{taskId}/fleet-routing` returns eligibility; `GET /api/tasks/{taskId}/fleet-activity` returns active/past leases, handoffs, verifier comments and linked memory notes in one query bundle. Lease acquire refuses a machine that reported missing required CLIs or a mismatched squad role. |
| Projects, Organizations & Schedule | `/api/projects` (`GET` `?organizationId=` / `?company=`, `POST` with `organizationId` / `organizationName` / `company`, `repository*`, `systemMap*`, `readinessPolicy`, `cardTypes`), `/api/projects/{id}` (`PUT`, also `clearOrganization`), `/api/organizations` (`GET` with each organization's projects, `POST`), `/api/organizations/{id}` (`GET`/`PUT`; `DELETE` refused while it has projects), `/api/projects/{id}/velocity` (`GET`/`PATCH`), `/api/projects/{id}/time-off` (`GET`/`POST`/`DELETE`). |
| Task-as-Folder, Links & Subtasks | `/api/tasks/{id}/child-tasks`, `/api/tasks/{id}/move-in-folder` (`PATCH` 3-zone DnD / reparent), `/api/projects/{id}/promote-subtasks`, `/api/tasks/{id}/promote-subtasks`, `/api/tasks/{id}/attachments`, `/api/tasks/{id}/links` (`POST` http/https web link), `/api/attachments/{id}` (`GET` / `DELETE`, redirects on links), `/api/tasks/{id}/documents`, `/api/tasks/{id}/folder` (inherited ancestor tree). |
| Project Docs Wiki & Assets | `/api/projects/{id}/docs`, `/api/projects/{id}/docs/{docId}`, `/api/projects/{id}/docs/assets/{*relativePath}` (safe static docs/images under `LocalDocsRootPath`). |
| File viewer (KF-42) | `/api/file-viewer` (viewers, pinned libraries and licenses, size warning, LibreOffice), `/api/attachments/{id}/viewer`, `/api/attachments/{id}/pdf`, `/api/projects/{id}/docs/asset-viewer/{*relativePath}`, `/api/projects/{id}/docs/asset-pdf/{*relativePath}`. See [File viewer (KF-42)](#file-viewer-kf-42). |
| Executive Plan Export & Sync | `/api/projects/{id}/export-plan` (`format=html\|download-html\|pdf`, `order=completion\|board`, `detail=executive\|full`, `impact`, `plans`, `readinessSummary`, diagram toggles, System Map Studio integration), `/api/projects/{id}/export-plan/capabilities`, `/api/system-map-studio/systems`, `/api/projects/{id}/sync`. |
| Request workflows | Five operations under `/api/workflows`: request list/context, idea/task context and commands. See the [workflow reference](request-workflow.md#mcp-and-rest-reference) and executable [HTTP examples](../src/KanbanFlow/Requests/workflows.http). |
| Idea and project workspaces | `/api/workspaces` and `/api/workspace-capabilities`: catalog, full context/detail, changes, creation, canvas commands, plans and publication. See the [public surface](idea-workspaces.md#public-surface) and [write contracts](idea-workspaces.md#creation-and-write-surfaces). |

The route tables below retain the earlier base inventory. They are not an exhaustive list
of the 222 current operations. Use OpenAPI and the feature references above for that list.
For reference, `ApiEndpoints.cs` now defines 112 `.Map*` routes alongside `IdeaWorkspaceEndpoints*.cs` (11 route-mapping calls including the `MapMethods` table), `WorkflowEndpoints.cs` (5), and `AdminEndpoints.cs` (5):

```powershell
(Select-String -Path src/KanbanFlow/ApiEndpoints.cs -Pattern '\.Map(Get|Post|Put|Patch|Delete)\(').Count    # 112
(Select-String -Path src/KanbanFlow/AdminEndpoints.cs -Pattern '\.Map(Get|Post|Put|Patch|Delete)\(').Count  #   5
```

The machine-readable source of truth is the OpenAPI document at `/openapi/v1.json`
(`/openapi.json` 302s to it). The baseline route map follows.

### Projects

| Route | Methods |
|---|---|
| `/api/projects` | `GET` list · `POST` create — `GET` carries `progress`, `nextTask`, `lastActivityAt` and `activeClaims` per project (R-1.7, #281) |
| `/api/projects/{id}` | `GET` · `PUT` · `DELETE` — `GET` carries `progress` at project and per-feature level (R-1.7) |
| `/api/projects/{id}/context` | `GET` — full graph in one AI-shaped payload, incl. `progress` at project and per-feature level (R-1.7) |
| `/api/projects/{id}/board` | `GET` — tasks grouped by status |
| `/api/projects/{id}/next-tasks` | `GET` — ranked direction (`?actor=&limit=`) |
| `/api/projects/{id}/activity` | `GET` — audit log (`?limit=`, clamped to 500) |
| `/api/projects/{id}/features` | `GET` · `POST` |
| `/api/projects/{id}/tasks` | `GET` — flat list |
| `/api/projects/{id}/requirements` | `GET` · `POST` |

The organization routes are in the summary table above. The UI route `/organizations` (KF-45, linked
from Home) adds, renames and deletes organizations through the same `OrganizationService` as REST and
MCP, so each write is audited and the page refuses what they refuse: a duplicate name, and a delete while
a project belongs to the organization.

### Features & tasks

| Route | Methods |
|---|---|
| `/api/features/{id}` | `GET` · `PUT` · `DELETE` |
| `/api/features/{id}/tasks` | `GET` · `POST` |
| `/api/tasks/{id}` | `GET` · `PUT` · `DELETE` — `DELETE` takes an optional `?actor=` (omitted or blank records a `null` actor) |
| `/api/tasks/{id}/context` | `GET` — one-call agent bundle (criteria + subtasks + deps + comments + activity) |
| `/api/tasks/{id}/description` | `PATCH` — compare the SHA-256 of the stored UTF-8 description before an audited description-only write |
| `/api/tasks/{id}/status` | `PATCH` |
| `/api/tasks/{id}/feature` | `PATCH` — reassign to another feature |
| `/api/tasks/{id}/claim` | `POST` |
| `/api/tasks/{id}/release` | `POST` |
| `/api/tasks/{id}/lease` | `POST` — acquire a 10-minute worker lease |
| `/api/tasks/{id}/lease/heartbeat` | `POST` — renew the worker lease |
| `/api/tasks/{id}/lease/failure` | `POST` — store the last 30 worker log lines |
| `/api/tasks/{id}/lease/release` | `POST` — release the worker lease |
| `/api/tasks/{id}/lease/unblock` | `POST` — clear `workerBlocked` and reset `stallRetryCount` |
| `/api/fleet/heartbeat` | `POST` — PC worker telemetry |
| `/api/fleet/heartbeats` | `GET` — composed Fleet machines |
| `/api/github/{owner}/{repo}/reads` | `GET` — 60s cached open PRs, checks and path locks |
| `/api/tasks/{id}/activity` | `GET` |
| `/api/tasks/{id}/subtasks` | `GET` · `POST` |
| `/api/tasks/{id}/acceptance-criteria` | `GET` · `POST` |
| `/api/tasks/{id}/comments` | `GET` · `POST` |
| `/api/tasks/{id}/comment-imports/github` | `POST` imports a complete GitHub comment once per task and source ID. See [GitHub sync](GITHUB-SYNC.md#complete-content-and-legacy-recovery). |
| `/api/tasks/{id}/dependencies` | `GET` · `POST` |

### Leaf entities

| Route | Methods |
|---|---|
| `/api/subtasks/{id}` | `GET` · `PUT` · `DELETE` |
| `/api/acceptance-criteria/{id}` | `GET` · `PUT` · `DELETE` |
| `/api/requirements/{id}` | `GET` · `PUT` · `DELETE` |
| `/api/requirements/{id}/assign` | `PATCH` — link a feature or task |
| `/api/comments/{id}` | `DELETE` |
| `/api/task-dependencies/{id}` | `GET` · `DELETE` |

Subtask, acceptance criterion and requirement creation returns `201 Created` with a `Location`
that clients can fetch directly. Each item response matches its parent collection's item shape.

### Ideas

| Route | Methods |
|---|---|
| `/api/ideas` | `GET` (`?status=&tag=&q=&limit=&offset=`) · `POST` |
| `/api/ideas/{id}` | `GET` · `PATCH` · `DELETE` |
| `/api/ideas/{id}/promote` | `POST` — creates the linked project |
| `/api/ideas/{id}/activity` | `GET` |

### Memory (knowledge graph)

| Route | Methods |
|---|---|
| `/api/memory` | `POST` — remember |
| `/api/memory/search` | `GET` — recall; hybrid FTS + vector RRF, `k` must be greater than zero (422 otherwise) and is capped at 100 |

The UI route `/memory` reads the same store directly through `IMemoryService.ReadGraphAsync`; it
does not introduce a duplicate REST contract. The page defaults to Agent scope / `knowledge-graph`,
the native MCP tools' shared namespace, and projects explicit records into semantic lanes with a
bounded deterministic layout. Because MCP `entityType` is stored in `MemoryNode.Tags`, the projection
classifies both `MemoryType.Decision` and normalized tags. The page is a read-only view of deliberately
recorded summaries, observations, and relations. It does not request, infer, or reconstruct
model-hidden reasoning; capture clients must not write private scratchpads or secrets into the graph.
`ReadGraphAsync` caps the source at 900 nodes. The UI projection separately caps a rendered view at
80 nodes, 320 unique directed edges, and 50 observations per selected record; source and render
truncation are reported rather than silently presented as complete.

### GitHub external identity & write journal (#336)

| Route | Methods |
|---|---|
| `/api/external-work-item-links/github/by-node` | `GET` — global Active-link lookup by immutable issue node (`?externalNodeId=`) |
| `/api/projects/{id}/external-work-item-links` | `GET` — Active and Quarantined project rows |
| `/api/tasks/{id}/external-work-item-links/github` | `PUT` — verified idempotent registration/metadata transfer |
| `/api/tasks/{id}/external-work-item-quarantines/github` | `POST` — persist ambiguous legacy evidence |
| `/api/tasks/{id}/external-write-operations` | `POST` — prepare/freeze one outbound create |
| `/api/external-write-operations/{uuid}` | `GET` — read durable operation state |
| `/api/external-write-operations/{uuid}/resume` | `POST` — explicit lease/recovery step |
| `/api/external-write-operations/{uuid}/dispatch` | `POST` — persist pre-contact dispatch (manual retry requires fresh scan evidence) |
| `/api/external-write-operations/{uuid}/finalize` | `POST` — proof-finalize immutable issue result/link |
| `/api/external-write-operations/{uuid}/failure` | `POST` — persist fail-closed outcome |
| `/api/external-write-operations/{uuid}/authorize-ambiguous-retry` | `POST` — audited operator authorization after exhaustive raw zero-marker scan |

### Admin

| Route | Methods |
|---|---|
| `/api/admin/health` | `GET` — `{ status, app, startedAtUtc, checkedAtUtc, runtime, openApiUrl, db }` |
| `/api/admin/run-tests` | `POST` — `?suite=api\|ui\|service\|all` |
| `/api/admin/llm-ping` | `GET` — LLM connectivity self-test |
| `/api/admin/embed-ping` | `GET` — embedding connectivity self-test |
| `/api/admin/memory/reindex` | `POST` |

### Fleet worker contracts

PC workers talk to KanbanFlow instead of the Fleet daemon on port 8787 and instead of GitHub directly. Tokens and Azure credentials are never accepted in these payloads, logged, or returned.

**`POST /api/fleet/heartbeat`** — expected every 15–30 seconds. The same route also accepts the Phase 3 capability body `{ "machineId", "displayName"?, "capabilities"?, "roles"?, "preferredCli"? }`. A body with `machineName` records PC worker metrics; a body with `machineId` records CLI capabilities.

```json
{
  "machineName": "GamingPC",
  "cpuPercent": 41.5,
  "freeRamGiB": 18.2,
  "freeDiskGiB": 120,
  "claudeProcesses": 1,
  "codexProcesses": 0,
  "worktreeBranch": "cursor/work",
  "laneId": "slot-1",
  "cardId": 1839,
  "actor": "GamingPC-worker",
  "rateLimited": false,
  "engineStatus": "ok",
  "logLines": ["optional last worker lines"]
}
```

`machineName` is required for a PC worker body (1–64 letters, digits, `.`, `_`, `-`). When a caller sends `machineId` such as `pc:Dell` plus telemetry fields and omits `machineName`, Fleet derives the PC name by stripping the `pc:` prefix, or falls back to `displayName`, and still records `FleetPcHeartbeats`. Machine names are stored case-insensitively, so `GamingPC` and `gamingpc` update the same PC. If older case-variant rows already exist, Fleet keeps the newest `receivedAt`. A heartbeat newer than 90 seconds marks the PC online on `/project/{id}?view=fleet`. Heartbeats older than 90 seconds are ignored for live metrics so they cannot overwrite newer inventory or keep an offline PC counted as busy. Concurrent heartbeat writes wait on SQLite `busy_timeout` (5 seconds) and WAL, and transient `SQLITE_BUSY` / `SQLITE_LOCKED` errors are retried so they do not become HTTP 500. When `cardId` and `actor` are present, the same request also tries to renew that card's worker lease; telemetry still lands if the lease is missing or held elsewhere. `laneId` is optional and says which slot the heartbeat is about. Without it `worktreeBranch` can be the slot id. A Git branch there (with a slash, `main`, `master`, or a branch that a lane reported) names no lane, and the heartbeat then belongs to the only slot of the counted engine, when there is exactly one. A process count of zero stops the lanes of that engine only, and only when the count was sent. Response is the stored row plus `receivedAt` and optional `lease`.

**`POST /api/fleet/assign`** atomically reserves, claims or releases a card for a PC/bot. Body: `{ taskId, machineId, engine, laneId, actor, mode, prUrl, issueUrl, transfer }`. `prUrl` and `issueUrl` are validated before any lease or card mutation; a later failure restores the previous assignee, status, claim (with its time and worker lease), links and queue dispatch. Each part is taken back only while it is still as the attempt left it: a new lease goes, a renewed or moved one gets its last state from before, and what another caller claimed, renewed, released, requeued or finished meanwhile stays. `FleetTaskLeases.Revision` changes with every acquisition and renewal, so two writes of one time differ. If the lane has renewed the new lease itself, it is at work, and the assignment stays with it. A dispatch comes back only with the lease that it names. A milestone that cannot be recorded fails nothing. `machineId` may be `auto`, which picks the online PC assigned to the card's project that is eligible for the card's role and required CLIs and has the most free slots, and returns 422 if none are available. An explicit `machineId` must be assigned to the card's project and have remaining `MaxLanes` capacity; a same-machine reassignment does not count the card's current lease against that cap. When `laneId` is omitted, Fleet allocates the lowest unused `{prefix}-{engine}-N` lane on that PC. `mode` is `assign`, `claim` (also moves the card to In Progress), `release`, or `reassign` (transfers an existing lease to the new holder). Ordinary `assign`/`claim` still return 409 `{ message, holder }` when another lane holds the card. Success is `{ taskId, leaseId, machineId, engine, laneId, assignee, status, expiresAt }`.

**`POST /api/fleet/work-preview`** and **`POST /api/tasks/{taskId}/work-preview`** store the latest thumbnail per `(machineId, laneId)` from multipart or base64 PNG/WebP/JPEG (256 KiB cap), plus `kind` (`screenshot` | `terminal` | `diff` | `text`), `summaryText`, `terminalTail`, `diffSummary` and `capturedAt`. Every preview, claim, heartbeat with a card and heartbeat that says a lane stopped is also kept as a dated row in `FleetSlotEvents`. A preview captured before the stored one never replaces the stored output, but its card counts from its capture time, so the card of the stored output is the same in either delivery order. The response shows the stored preview. A capture time ahead of the hub clock counts as its arrival time. Omitting `taskId` keeps the last card sent unless a lease, heartbeat or claim gave the slot another one after that; JSON `null` or an empty form field clears it; any other value that is not a positive integer, or a repeated `taskId` (JSON names match in any casing), returns 422 and stores nothing. On the task-scoped route the URL id wins over the body, and a non-positive URL id returns 422. **`GET /api/fleet/work-preview/{key}`** serves the image when one is stored, otherwise the preview metadata. The board and the rack append `?v=` with the revision: the card and what began its run (the same card after a stop, or another lane name or project without a card, is another run too), a dot, and the count of writes to the slot. When either has changed since, that address returns 404 and never another card's image.

`FleetSlotId` is the one identity of a slot: machine kind (`pc:` or `vm:`), machine name and lane id, all without regard to case. A bare machine name means a PC. `FleetWorkPreviews` has a unique index on it, and case variants from older databases are merged at startup. `FleetSlotLedger` settles the card and lane name of each stored preview from the dated events, and `FleetLaneReportSet.Settle` decides the owner of each slot for the project boards, the rack, the compact table and the `/fleet` list. A view must read that result and not derive an owner itself. Both follow the statements in the order of the times they describe (`FleetSlotCard.At`). Statements with one time count in the order in which they arrived, in the store and in the views (`FleetSlotArrival`). `FleetWorkPreviews.EventId` names the event of the stored output, since two captures can have one time. `FleetSlotHistory` replays these statements for the store and for the views, and a stop ends the run at its own time. A heartbeat that names no lane is stored with the slot it meant when exactly one could be meant. Events older than 30 minutes are removed only when the replay of each stored output gives the same result without them, and the last statement of each slot from before then stays for a preview that arrives late. Every start replays the stored previews once, so a quiet machine gets the current reading too. A claim whose text names a machine without `pc:` or `vm:` is stored as inferred, and it is ignored when a PC and a VM of that name are both known, from the inventory, Azure discovery or the machine registry. The slot then has the card that the lane itself stated, in every view, in the revision and for `task:{id}`. When stored output moves to another card, or startup merges case variants, an `ActivityEvents` row in the same transaction gives the old and new card without the output. A move between projects gets one row in each project's history.

**`GET /api/fleet/heartbeats?projectId=`** returns composed machines from Fleet inventory, PC heartbeats and Azure VM discovery, plus `attention`, `vmWarning` and `vmReadFailed`. `/project/{id}?view=fleet` opens the Rooms-style Fleet board. The previous rack stays at `fleetLayout=rack`. The compact machine table stays at `fleetLayout=compact`. The guided five-step UI stays at `fleetLayout=guided` and behind **More**.

Azure VM discovery runs every 60 seconds with `az vm list -d --subscription <id> -o json`. On Windows the host launches that command through `cmd.exe /d /s /c` because `az.cmd` cannot start with `UseShellExecute=false`. Shipped `appsettings.json` leaves `Azure:SubscriptionId` empty. The subscription comes from a non-empty `Azure:SubscriptionId`, then `AZURE_SUBSCRIPTION_ID`, then `0f9f9e58-df30-420b-b802-3bc0493508ac`. Disable with `Azure:VmDiscoveryEnabled=false` or `KANBANFLOW_AZURE_DISCOVERY=off`. CLI or auth failure becomes a Fleet warning, sets `vmReadFailed`, and does not take the page down. Cached VMs stay visible while the warning is shown.

**GitHub read cache** (`GET /api/github/{owner}/{repo}/reads`, `/pulls`, `/checks?sha=`, `/path-locks`) refreshes at most every 60 seconds. Reads are limited to repositories listed in `GitHub:AllowedRepositories` / `KANBANFLOW_GITHUB_ALLOWED_REPOS`. Caller-editable project repository fields are not approval. Any other `{owner}/{repo}` returns **403** and does not call GitHub. Concurrent refreshes for the same repository share one in-flight fetch. At most two refreshes run at once across repositories, each refresh resolves the GitHub credential once, and each refresh stops at a request budget (default 400). Open pulls, check runs and pull files follow GitHub pagination until a short page, with a safety cap; hitting the cap or the request budget marks the snapshot incomplete. Each response includes `cache.cachedAt`, `cache.expiresAt`, `cache.stale`, `cache.ageSeconds` and `cache.error`. A failed or partial refresh returns the previous complete snapshot with `stale: true` and does not overwrite it. After a failed or incomplete refresh, that retained snapshot is served without calling GitHub again until a 60-second failure backoff expires, or `Retry-After` when GitHub rate-limits the request. Cache expiry and that backoff are measured from when the refresh finishes, so a slow fetch cannot store an already-expired snapshot or a cooldown that ends immediately. A rate-limit response on a check-run or files read stops the remaining component requests immediately and uses that same `Retry-After` delay. A non-rate-limit 401 or 403 stops the remaining component requests immediately. Other component errors stop the loop after three consecutive failures. File paths are kept in full, and pagination uses the raw GitHub page length so a skipped item cannot hide later pages. A GitHub 403 with `X-RateLimit-Remaining: 0`, `X-RateLimit-Reset`, or a rate-limit body is treated the same way even without `Retry-After`: the cache waits until the reset time, capped at one hour, or 60 seconds when GitHub sends no reset. A failure with no prior snapshot is negative-cached for the same backoff. Idle per-repository refresh gates are released after use. Error text never includes tokens. The server uses `GITHUB_TOKEN` or `gh auth token`.

**Worker leases** are separate from the existing 24-hour human/agent claim TTL.

| Route | Body | Result |
|---|---|---|
| `POST /api/tasks/{id}/lease` | `{ "actor", "logLines"? }` or `{ "machineId", "laneId", "provider"?, "ttlSeconds"? }` | Actor body claims a `Backlog`/`Todo`/`InProgress` card, moves Ready/Todo to `InProgress`, sets `leaseExpiresAt` 10 minutes ahead. The start transition and lease write re-check status in one transaction, so a card moved to Review or Done after the claim is not reopened or leased. Lane body acquires the Fleet coordination lease. |
| `POST /api/tasks/{id}/lease/heartbeat` | `{ "actor", "logLines"? }` or `{ "machineId", "laneId", "provider"?, "ttlSeconds"?, "rateLimited"? }` | Actor body renews `ClaimedAt` and `leaseExpiresAt` together for 10 minutes; expected every 30 seconds. Lane body renews or, with `rateLimited: true`, releases the Fleet coordination lease. |
| `POST /api/tasks/{id}/lease/failure` | `{ "actor", "logLines"? }` | Stores the last 30 log lines intact, even if the lease already expired |
| `POST /api/tasks/{id}/lease/release` | `{ "actor" }` | Releases the claim and clears `leaseExpiresAt` |
| `POST /api/tasks/{id}/lease/unblock` | `{ "actor" }` | Clears `workerBlocked` and resets `stallRetryCount` |

A background sweeper runs every 15 seconds. Recovery re-reads the lease inside a write transaction and clears the claim only while the same expired lease and holder are still present. An expired lease clears the claim, increments `stallRetryCount`, and returns the card to `Todo` while retries are at most 2. After more than 2 recoveries it sets `workerBlocked: true`, leaves the card in `Todo`, and writes a `Blocked` comment with the retained worker log. Task activity snapshots and generic change audits record whether a worker log is present, its line count, and a SHA-256 digest, never the log body. `isBlocked` is true while `workerBlocked` is true, and those cards are excluded from `next-tasks` and MCP `get_next_tasks`. Operators clear the block with `/lease/unblock` or MCP `unblock_worker_card`. Ordinary claim and release clear `leaseExpiresAt` so the sweeper cannot reclaim a later 24-hour claim. Moving a leased card out of `InProgress` also clears `leaseExpiresAt`. If an expired lease is still present on a card that is no longer `InProgress`, recovery clears only that expiry and does not increment `stallRetryCount` or set `workerBlocked`. Lease acquisition checks Definition of Ready before committing a claim and rolls the claim back if a later step fails, including when the request is cancelled after the claim commits. If that acquire took over a stale claim, rollback restores the previous holder, claim timestamp and lease expiry while the new worker still holds the card. The lease write re-checks that the same holder and claim timestamp are still present, so a newer claim is left alone. Conflicts return HTTP 409; validation failures return 422.

### Admin health payload

`status` is `ok`, `degraded` or `error`, and the endpoint returns **HTTP 200 in all three** —
a caller that cannot read the reason is worse off than one told nothing (#498). `db` carries
`{ path, exists, source, existedAtStartup, createdAtUtc, lastWriteUtc, sizeBytes,
shadowedPaths, projects, status, error, reasons, elapsedMs }`: the file that was actually
opened, the file's own facts as the app found them at boot, a real `COUNT(*)` read from it,
and every reason the top-level status is not `ok`.

**`db.status` is a different field from the top-level `status`, and it does not share its
vocabulary.** The top-level field grades the whole app; `db.status` answers exactly one question —
did the probe throw — so it stays `ok` through every one of the `degraded` reasons below, and only
a probe that actually threw moves it. A database that cannot be opened is reported by BOTH fields
at once, with different words: the top-level goes to `error`, `db.status` reports the probe outcome,
and `unreachable` appears in `db.reasons` either way.

**The one thing not to do is collapse them.** They are read separately — `scripts/smoke-api.ps1`
asserts `$health.db.status -eq "ok"`, while `scripts/register-kanbanflow-task.ps1` parses the
top-level field and has already been fixed once for matching the wrong one. The authoritative
values are the ones asserted in `AdminHealthEndpointTests`, which pins both fields in the same
case precisely so a later change cannot merge them.

The implemented database status contract is `ok` or `unreachable`, as required by the constraints
in [#498](https://github.com/joelfuller2016/KanbanFlow-v2/issues/498) and asserted in
`AdminHealthEndpointTests`. The issue's older implementation example uses `error` for this nested
field; that example does not describe the current endpoint. Top-level `error` remains unchanged.

`ok` means all of: the database opened, the read succeeded, the board is not empty, this
process did not CREATE the board it is serving, the board carries no trace of having been
copied into place just before the app started, and no second `kanbanflow.db` is shadowing the
one in use.

The reported reasons and their lifetimes (`unreachable` makes the top-level status `error`; the
others make it `degraded`):

| Reason | What it saw | How long it lasts |
|---|---|---|
| `unreachable` | the probe threw; `db.error` carries the SQLite message | until the database opens |
| `empty-board` | the read worked and returned zero projects | until a project exists |
| `created-at-startup` | the file was not on disk when the path was resolved | **this boot only** |
| `last-write-precedes-creation` | the startup snapshot records a last-write time before creation, consistent with a timestamp-preserving copy | until a restart captures a write at or after creation |
| `created-moments-before-startup` | the file came into existence within 15 minutes before this process started | until a restart more than 15 minutes after the file was created |
| `shadowed-by-another-database` | a second `kanbanflow.db` existed at one of the app's own anchors when the path was resolved | until a restart after that candidate is removed |

`DbPathResolution` is captured once before schema and seed work. Its existence-at-startup, file
facts and shadow list stay fixed for that process. Each request separately checks current file
existence and queries the current project count; those live checks do not refresh the startup
snapshot. The [September 8 review](reviews/2026-09-08-health-512.md) records a launcher, write and
restart check of this distinction.

**What these are worth, stated plainly, because a detector oversold is worse than none.** The
two file-fact reasons exist for the one case row counting cannot see: a launcher that
*successfully* restores the committed seed onto the wrong path, where the board exists and is
not empty. They are evidence, not proof:

- A write removes the copy signature from the file, but the running process retains its startup
  observation. On the next start the copy reason clears; the creation-window reason can still
  remain. An upgrade whose `Ensure*` patchers write at boot can remove the on-disk copy signal
  without a user edit. Because resolution precedes those patchers, that loss becomes visible at
  the following restart. Once both reasons are gone, neither identifies the wrong board.
- NTFS **file tunnelling** can preserve the original creation time when a file of the same
  name is deleted and recreated within roughly 15 seconds, hiding the copy.
- A user restoring their own board from a backup produces exactly this shape. That is a false
  positive, and it is why these are reported reasons carrying their evidence rather than
  errors or a refusal to start.
- A fresh install shows the same shape, and correctly: the launcher really does copy the seed in
  moments before the first start, so both reasons fire. Even with `-NoSeed`, where nothing is
  copied and the app makes the board itself, a restart inside 15 minutes still reports
  `created-moments-before-startup` — a board that new is not distinguishable from a restored one.
  Both are expected on a new deployment and both clear on the schedule in the table above.
- `last-write-precedes-creation` compares two stamps from a single `FileInfo` and so carries no
  clock slack, unlike its sibling — see `ClockSlack` in `AdminEndpoints.cs` for why slack here
  would suppress detections rather than false alarms. The residue is filesystem quantisation: per
  MS-FSA, FAT records creation at 10 ms but last write at **2 s**, so on a FAT volume an ordinary
  board could in principle read as written before it was created. Whether the rounding actually
  goes that way is unstated in the specification and untested here; NTFS, ReFS and exFAT record
  both stamps at equal granularity and are unaffected.

`shadowed-by-another-database` reads the application's **own** anchors — the launch directory,
the content root and the directory the binary sits in. It does not and cannot name a board at
the *launcher's* default location, because that path comes from a shell variable this process
would have to re-derive, and a second disagreeing implementation of that rule is the #354
defect itself.

So what the endpoint still cannot know is which database the operator *meant* — the launcher
pins `KANBANFLOW_DB_PATH` from its own computation, so the app faithfully opens whatever it is
handed. That half is finished by the caller, comparing `db.path` and the file facts against
what it expects. The sharpest of those comparisons is `db.sizeBytes` against the size of
`seed/kanbanflow.seed.db`: a restored copy is byte-identical to it. Read that direction only — a
match is consistent with the seed, not proof of it, because SQLite reuses freed pages instead of
growing the file, so a board that has been written to can still report the seed's size exactly.
The application cannot make the comparison itself — the seed is **not** in the publish output —
which is exactly why the size is reported rather than judged.

The probe opens the database **read-only**. `Microsoft.Data.Sqlite` defaults to
`Mode=ReadWriteCreate`, which invents an empty database when the file is absent — health would
convert the one condition it exists to detect into a condition that no longer holds, and hand
the next caller a board that was never real. `db.exists` is also read before the probe rather
than after, so the answer stays honest even if the mode ever regresses. Measured: with
`ReadWriteCreate` and an existing parent directory this reproduces on Windows.

Health takes a **shared read lock** where the pre-#498 endpoint took no locks at all. At
realistic polling intervals that is negligible, but it is not nothing: an external writer
committing at the same instant can fail on the lock. Stated because it was previously unstated.

The probe is bounded at a 2-second command timeout. SQLite runs here in rollback-journal
mode, so a competing writer blocks readers and the 30-second driver default would turn a
transient lock into a stalled health check — longer than `scripts/ui-e2e.mjs` waits before
declaring the app dead. Contention surfaces as `error` with the SQLite message in `db.error`,
in about two seconds, and clears itself. Measured uncontended against a seed-sized board:
`db.elapsedMs` 0.7–1.3 ms, full round trip 2–3 ms.

Plus `GET /openapi.json` in `Program.cs`, which 302s to `/openapi/v1.json`.

---

## MCP surface (146 native / 162 wrapper)

The current build exposes **146 native `[McpServerTool]` tools** (plus **5 `[McpServerResource]` URI templates** under `kanbanflow://`) via `POST /mcp` across `src/KanbanFlow/Mcp/`, and **162 Node stdio wrapper tools** in `scripts/mcp-server.mjs` (measured live with `tools/list`; the 32 project-mail tools, the 20 people-and-companies tools, the 3 file-viewer tools and the 13 Files workspace tools are in both). Both expose `query_tasks`, `get_active_work`, `assign_task`, `get_step_context`, `approve_task_plan`, `create_project`, `update_project`, `list_requests`, `get_request_context`, `get_task_workflow`, `workflow_command`, and the 24 Idea/Project Workspace tools. See the [readiness guide](TASK-READINESS.md), [workflow contract](request-workflow.md#mcp-and-rest-reference), and [workspace guide](idea-workspaces.md).

Two MCP servers ship, and while major gaps have closed, leaf-entity parity gaps remain (tracked in [#231](https://github.com/joelfuller2016/KanbanFlow-v2/issues/231)):

```bash
# Count native [McpServerTool] declarations across all classes in src/KanbanFlow/Mcp/:
grep -rc '\[McpServerTool(' src/KanbanFlow/Mcp/
```

```bash
# Ask the wrapper itself; the November 1 combined checkpoint returned 79.
printf '%s\n' \
  '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"c","version":"1"}}}' \
  '{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}' \
  | node scripts/mcp-server.mjs 2>/dev/null \
  | node -e 'let b="";process.stdin.on("data",d=>b+=d).on("end",()=>{for(const l of b.split("\n").filter(Boolean)){try{const m=JSON.parse(l);if(m.id===2)console.log(m.result.tools.length)}catch{}}})'
```

### Baseline native inventory (28) — `POST /mcp`, in-process, no HTTP hop

| Group | Tools |
|---|---|
| Projects (2) | `list_projects`, `get_project_context` |
| Tasks (8) | `get_task`, `get_next_tasks`, `create_task`, `update_task_status`, `delete_task`, `add_task_comment`, `claim_task`, `release_task` |
| Acceptance criteria (4) | `list_acceptance_criteria`, `create_acceptance_criterion`, `mark_acceptance_criterion_done`, `update_acceptance_criterion` |
| Ideas (5) | `create_idea`, `list_ideas`, `get_idea`, `update_idea`, `promote_idea` |
| Knowledge graph (9) | `create_entities`, `create_relations`, `add_observations`, `delete_entities`, `delete_observations`, `delete_relations`, `read_graph`, `search_nodes`, `open_nodes` |

### Baseline Node wrapper inventory (50) — `scripts/mcp-server.mjs`, stdio, forwards to REST

At this baseline, the wrapper included the native inventory **plus**: `get_project`, `list_project_tasks`, `get_project_board`,
`create_project`, `update_project`, `create_feature`, `update_feature`, `delete_feature`,
`update_task`, `reassign_task`, `get_step_context`, the five subtask tools, `delete_acceptance_criterion`,
the three dependency tools, and `list_project_activity` /
`list_task_activity`.

### Remaining native vs wrapper differences

Since the baseline above, native `/mcp` has gained `create_project`, `update_project`, `get_step_context`, `approve_task_plan`, the four acceptance-criteria tools (`McpAcceptanceCriteriaToolsTests`), `query_tasks`, `get_active_work`, `assign_task`, and all 24 Idea/Project Workspace tools. Feature updates, legacy subtasks, dependencies, and requirements still differ in places (`#231`): `scripts/portfolio-sync.mjs` uses REST (`POST /api/projects`).

**Closed in #438:** the native server also had no acceptance-criteria tools, which stopped being
cosmetic the moment #428 gated `Done` on unmet criteria. An agent on `/mcp` could be refused the
move and had nothing to satisfy the gate with — only `overrideReason`. The gate's escape hatch was
its *only* exit, so the audit trail filled with overrides meaning "the tool was missing" rather
than "a human judged this done anyway". Four tools now close it, and
`McpAcceptanceCriteriaToolsTests` asserts a task with criteria reaches `Done` through the tool
surface alone with **no** `TaskDoneOverridden` event.

### Still missing from both

| Tool | Why |
|---|---|
| `list_requirements` / `get_requirement` / `create_requirement` / `update_requirement` / `assign_requirement` / `delete_requirement` | Requirements are the last entity with no MCP CRUD at all |
| `search_project` (project-wide description/comment/requirement search) | Cross-project & per-project task search is now served by `GET /api/tasks` + MCP `query_tasks`; requirements/comments full-text search remains unimplemented (`R-1.5`) |

### Built-in MCP Documentation Section (Native + Wrapper Parity)

Both the native in-process `/mcp` endpoint (`KanbanMcpGuide.cs`) and the stdio Node wrapper (`scripts/mcp-server.mjs`) expose KanbanFlow's self-documenting handbook automatically so any AI client immediately learns how the app works, how project plans are designed, and how tasks and subtasks should be written:

- **Automatic `initialize` Onboarding (`ServerInstructions`)**: Delivered automatically on connection; covers startup orientation (`list_projects` -> `get_project_context`), attribution (`actor`), enum names (`WorkStatus`, `TaskPriority`, `CommentType`, `IdeaStatus`, `ReadinessPolicy`), `ExecutiveSummary`, readiness (`Impact`, `Plan`, `StoryPoints`, `AC-1..N`, DoR/DoD gates), File-Explorer subtasks (`parentTaskId`, `SortOrder` vs. `CompletionOrder`), Wiki outline/link rules, workspaces, workflows, and memory bounds.
- **Documentation Tool (`get_kanbanflow_guide(topic?)`)**: Queryable Markdown documentation covering `all`, `app`, `planning`, `tasks`, `rules`, `board`, `wiki`, `files`, `sync`, `workspaces`, `workflows`, `ideas`, and `memory`.
- **MCP Resources**:
  - `kanbanflow://docs/app` — Complete architectural and UI operational guide
  - `kanbanflow://docs/tasks` — Task, nested File-Explorer subtask, link, attachment, and DoD authoring rules
  - `kanbanflow://docs/planning` — End-to-end project plan design methodology and Executive/Full export rules
  - `kanbanflow://guide` and `kanbanflow://guide/{topic}` — Complete handbook or single-topic query

### Wiring the wrapper into Claude Code

```jsonc
// ~/.claude/.mcp.json (or your client's MCP config)
{
  "mcpServers": {
    "kanbanflow": {
      "command": "node",
      "args": ["C:/path/to/KanbanFlow-v2/scripts/mcp-server.mjs"],
      "env": {
        "KANBANFLOW_API_URL": "http://127.0.0.1:5123",
        "KANBANFLOW_MCP_TIMEOUT_MS": "10000"
      }
    }
  }
}
```

Start the web app on the matching URL **before** the agent connects.

#### A board behind Cloudflare Access

To point the wrapper at a hosted board that sits behind Cloudflare Access, such as
`https://kanbanflow.heystack.studio`, create a Cloudflare Access service token and add a Service
Auth policy that allows it to the board's Access application. Then set both of its values:

```jsonc
"env": {
  "KANBANFLOW_API_URL": "https://kanbanflow.heystack.studio",
  "KANBANFLOW_CF_ACCESS_CLIENT_ID": "<service token Client ID>",
  "KANBANFLOW_CF_ACCESS_CLIENT_SECRET": "<service token Client Secret>"
}
```

The wrapper sends them as the `CF-Access-Client-Id` and `CF-Access-Client-Secret` headers on every
request, to both `/api/*` and `/mcp` ([`scripts/cloudflare-access.mjs`](../scripts/cloudflare-access.mjs)).
Leave both unset for a local board. Setting only one is reported at startup, and no request is sent
until both are set. The token is sent only to an `https://` address or to this computer
(`localhost`, `127.x.x.x`, `[::1]`). With a token set and a plain `http://` address on another
machine, the wrapper reports that at startup and sends nothing.

With a token set, the wrapper never follows a redirect, because fetch would send the token on to
the address the redirect names. Without one it follows redirects as before, so a board behind an
ordinary redirecting proxy keeps working. When Cloudflare sends a request to its sign-in page, the
tool call fails with an error saying the token is missing or was not accepted, instead of
returning the page's HTML. The other answers Cloudflare gives in place of the board (a refused token,
a firewall block or security challenge, a board or tunnel that is off, a timeout) are explained the
same way. The board's own errors are unchanged.
Keep the secret in your local MCP client configuration and never commit it. The wrapper never logs
it.

---

## Project mail (KF-37, KF-43)

Projects read email accounts: Gmail, Microsoft 365 (and Outlook.com) and IMAP. Each email is kept once, as its own record, with the original source on disk.

- **Tables**
  - Additive: `MailSchema.EnsureTables`, the EF-generated DDL with `IF NOT EXISTS`. `MailSchemaTests` checks that the two still match.
  - `MailAccounts`: provider, address, own addresses, the protected sign-in (OAuth refresh token or IMAP password), the sync cursor, the last result, and `ProviderSettings` (KF-43: the IMAP host, port, SSL and username as JSON; never the password). `MailSchema.AddedColumns` adds that column to tables created before it.
  - `ProjectMailAccounts`: project binding with labels, start date, participant filter, all-mail switch and sync switch. Binding changes go through `SaveChangesWithAuditAsync` and appear in the project history; deleting a project removes its bindings through the tracker (`ProjectGraphDeleter`), so each removal is recorded too.
  - `MailMessages`: headers, bodies, kind and kind details, and the participants key. Unique Message-ID; content hash when there is none.
  - `MailMessageSources`: one row per account holding the email, with the provider ids, labels, web link and direction. A file import and a sync of the same email by one account are one source: the provider's copy takes over the file's source, with its id, thread, labels and link. Labels are stored as Gmail names them (a comma in a name becomes a space); binding label rules match them in any case.
  - `MailConversations` and `MailAttachments`.
- **One write path:** `MailImportService.ImportAsync` serves every provider's sync, file import and MCP import.
  - A file import connects a new mailbox address to the project as an import-only account with all its mail in the project (`EnsureBindingForImportAsync`). An address that is already a mail account is refused until it is connected under Email accounts with its own rules, so the import never brings a whole mailbox into a project.
  - It parses with MimeKit, dedupes by Message-ID across accounts, saves the original and attachments by content hash under `attachments/mail`, and sanitizes HTML with HtmlSanitizer. An attachment keeps its whole name (`MailStorage.AttachmentName`); only its file on disk gets the shortened safe name (`MailStorage.SafeFileName`): at most 120 characters and 150 bytes in UTF-8, cut between whole characters, so a name of non-Latin characters still fits the 255 bytes Linux allows with the write's temporary suffix.
  - A file sent inline with a name and no Content-ID (as Apple Mail sends one) is kept as an attachment.
  - `MailClassifier` sorts each email into email, meeting, shared file or notification.
  - It assigns the conversation by provider thread id, then In-Reply-To and References (in either arrival order), then subject plus a shared participant other than the owner. Linked conversations merge into the oldest.
- **Gmail**
  - `GmailSyncProvider` is ported from job-email-tracker's durable sync and uses only GET calls with `gmail.readonly`:
    - the first run lists `in:anywhere -in:drafts -in:spam` (plus `after:` from the earliest start date of the bindings that sync in the background, or of every binding when none does) and downloads what is missing in raw form;
    - later runs use `history.list` from the saved history id;
    - a 404 on history falls back to a full listing;
    - one email Gmail refuses (HTTP 400) or gives no content for, or one that cannot be read as an email, is counted in the summary and logged, and the run goes on; a sign-in, rate limit or outage stops the run;
    - the checkpoint moves only after every download was tried.
  - `GmailRequestPolicy` paces the calls and retries 429, 5xx and rate-limit 403s.
  - `MailSyncService` runs one sync per account at a time (`MailSyncLocks`, one per app) and picks the account's `IMailSyncProvider`: `GmailSyncProvider`, `MicrosoftSyncProvider` or `ImapSyncProvider`. Each returns its new cursor, saved only when the sync succeeded. `MailSyncHostedService` polls every connected account (`Mail:BackgroundEnabled`); push needs a public webhook.
    - Any failure of a sync, expected or not, is saved on the account with its whole message, so one account's error never stops the background pass.
- **Microsoft 365 (KF-43)**
  - `MicrosoftSyncProvider` reads Inbox and Sent Items (`inbox`, `sentitems`) with Graph delta queries (`/me/mailFolders/{folder}/messages/delta`, `$select` of id, conversation id, Message-ID, web link, received date, draft flag and categories) and keeps each folder's `@odata.deltaLink` in `SyncState`.
    - A 410 or a `syncStateNotFound`, `syncStateInvalid` or `resyncRequired` error lists the folder again.
    - It does not use `$filter`, which caps a delta at 5,000 messages; the binding start date is applied to each message instead, and a changed start date lists the folders again.
    - The original comes from `/me/messages/{id}/$value`; the web link is Graph's `webLink`, and the thread is Graph's `conversationId`.
    - Ids are immutable (`Prefer: IdType="ImmutableId"`), so a moved email keeps its id. Entries that left a folder (`@removed`) are ignored: sync never deletes.
    - A stored email listed again (moved, or recategorized) takes the labels of the folder it is in now and its current categories, and keeps the labels of the folders it was in.
    - The same email under a second id (a note to self in Inbox and Sent Items) is stored once, and each Outlook copy is a `MailMessageSources` row of it with its own labels (`IMailImportService.AddSourceCopyAsync`, nothing downloaded), so each copy's categories follow Outlook. An account's email count counts emails, not copies.
  - `MicrosoftGraphClient` makes only GET calls, and follows only links on `graph.microsoft.com`. `GraphRequestPolicy` paces them and honors `Retry-After` on 429 and 503.
  - Sign-in: `MicrosoftConnectionService` and `MicrosoftOAuthClient` run the identity platform's v2.0 authorization-code flow with PKCE (S256) over plain HTTP calls, like Google's.
    - Scopes: `Mail.Read`, `offline_access`, `User.Read`, and `openid profile email`.
    - It is configured by `KANBANFLOW_MICROSOFT_CLIENT_ID`, `KANBANFLOW_MICROSOFT_CLIENT_SECRET`, `KANBANFLOW_MICROSOFT_TENANT` (default `common`) and `KANBANFLOW_PUBLIC_URL`. The redirect must be HTTPS except on `localhost` and `127.0.0.1`.
    - The PKCE verifier travels in the protected `state`. The sign-in is kept only if it grants Mail.Read and one of the account's addresses (its address or an own address) is the ID token's `email` or `preferred_username`, or the mailbox's `mail`, `userPrincipalName` or an SMTP proxy address read from `/me`.
    - Microsoft rotates refresh tokens; the newest is saved unless the account was disconnected meanwhile.
- **IMAP (KF-43)**
  - `ImapSyncProvider` reads INBOX and the special-use Sent folder (else a usual name) newest first, after job-email-tracker's `ImapScanner`. Each folder's UIDVALIDITY and last UID are the cursor; a new UIDVALIDITY lists the folder again.
    - The provider message id is `{username}@{host}:{port}/{folder}/{uidvalidity}/{uid}` (the username escaped, the folder's full name), as IMAP promises a UID only within one named mailbox of one login on one server (RFC 3501, 2.3.1.1); changing the login or server never makes another mailbox's mail look already stored. An email the account already holds by Message-ID is not downloaded again, so the same email in INBOX and Sent, or a renumbered folder, is kept once.
    - The thread id ports `ImapScanner.ResolveThreadId`: the stored thread of the email replied to, else the first reference (the thread's root), else the email's own Message-ID.
  - `IImapMailClient` has only read calls. `MailKitImapMailClient` opens folders with `FolderAccess.ReadOnly` (EXAMINE) and downloads with `UID FETCH n (BODY.PEEK[])`, so no flag changes. SSL off means STARTTLS is required, except for a server on this machine. `ImapMailKitClientTests` checks the commands on the wire against a scripted IMAP server.
  - `ImapConnectionService` saves the host, port, SSL and username (`ImapProviderPreset` fills them for known domains) and the password. The password is protected under its own Data Protection purpose and never returned.
- **Google sign-in:** `GmailConnectionService` and `GoogleOAuthClient` handle it.
  - It is configured by `KANBANFLOW_GOOGLE_CLIENT_ID`, `KANBANFLOW_GOOGLE_CLIENT_SECRET` and `KANBANFLOW_PUBLIC_URL`.
  - The `state` value and the saved refresh token are protected by `MailCredentialProtector`, a dedicated Data Protection key ring in `mail-keys` beside the database, so app-wide keys are untouched.
  - The return URL must be a local path.
- **REST**
  - `GET /api/mail/settings`: whether Google and Microsoft sign-in are set up, the Microsoft tenant, and the IMAP presets
  - `GET|POST /api/mail/accounts`
  - `GET|PUT|DELETE /api/mail/accounts/{id}`, `POST /api/mail/accounts/{id}/disconnect` and `POST /api/mail/accounts/{id}/sync`
  - `GET /api/mail/accounts/{id}/connect/google` and `GET /api/mail/oauth/google/callback`
  - `GET /api/mail/accounts/{id}/connect/microsoft` and `GET /api/mail/oauth/microsoft/callback`
  - `PUT /api/mail/accounts/{id}/imap`: `host`, `port`, `useSsl`, `username` and `password`; omitted values stay, and the response never holds the password
  - `GET|POST /api/projects/{id}/mail/accounts` and `PUT|DELETE /api/projects/{id}/mail/accounts/{bindingId}`
  - `POST /api/projects/{id}/mail/import`: multipart `accountAddress` plus `.eml`/`.mbox` files, at most 200 MB
  - `GET /api/projects/{id}/mail/messages`: filters `limit`, `cursor`, `conversationId`, `kind`, `direction`, `accountId`, `q`, `from` and `to`
  - `GET /api/projects/{id}/mail/conversations`
  - `GET /api/mail/messages/{id}` and `/raw`
  - `GET /api/mail/messages/{id}/attachments/{attachmentId}`: always downloaded
  - `GET /api/mail/conversations/{id}?projectId=`
  - Times are UTC, as everywhere in the API.
- **The two lists (KF-38).** `MailProjectScope` builds both as SQL predicates.
  - **All mail:** an email in a bound account, on or after that binding's start date.
  - **Project:** All mail, minus Rejected links on the email or its conversation, among emails that match a binding rule (all-mail, labels or participants), have a Verified or Suggested `MailLinks` row on them or their conversation, or reply in a conversation that has a Verified email.
  - `MailLinks` holds project, message or conversation, optional feature or task, state (Suggested/Verified/Rejected), source (User/Rule/Thread/Ai/Tie), confidence and evidence. Changes go through `SaveChangesWithAuditAsync` and show in the project and task history.
  - Conversation merges move their links to the surviving conversation.
  - The latest decision wins between an email and its conversation (`MailLinkService.OverrideRejectionsAsync`). Linking one email of a conversation rejected as a whole replaces that rejection with one on each of its other emails; linking a whole conversation removes the rejections of its emails.
  - Deleting a project removes its links through the tracker (`ProjectGraphDeleter`), so each removal is in the history.
  - Each item's `link` gives its state, source and task ids.
- **Communication view:** `ProjectCommunicationView.razor` (`?view=comms`, `&email={id}`) and `TaskMailSection.razor` in the task panel.
  - Bodies render in a sandboxed `srcdoc` iframe with `default-src 'none'` and `img-src 'self' data:`, so remote images are blocked.
  - Inline images come from `GET /api/mail/messages/{id}/attachments/{attachmentId}/inline`: raster types only, `nosniff`.
- **More REST (KF-38)**
  - `GET /api/projects/{id}/mail/messages` gains `scope`, `linkState`, `participant`, `waitingOnReply`, `hasAttachments` and `taskId`.
  - `GET /api/projects/{id}/mail/conversations` gains `scope`.
  - `GET /api/projects/{id}/mail/timeline` and `GET /api/projects/{id}/mail/participants`
  - `GET|POST /api/projects/{id}/mail/links`, `POST /api/projects/{id}/mail/links/reject` and `DELETE /api/projects/{id}/mail/links/{linkId}`
  - `GET /api/tasks/{taskId}/mail?limit=&cursor=`: the task's emails, newest first, as a page with `total` and `nextCursor` (MCP `list_task_mail` likewise)
- **AI reading (KF-40):** `MailAiService` uses `ILlmClient`; the result is checked against a schema with one repair retry.
  - `MailInsights` keeps one row per email or conversation: status, prompt version, model, input hash, the normalized JSON result, the summary, the error, attempts and the next attempt.
  - `MailAiPrompts` holds versioned instructions; version 1 is `MailAiService.DefaultPrompt`.
  - `MailAccounts.AiReadingEnabled` is added to existing databases by `MailSchema.AddedColumns`.
  - **What gets read:**
    - `MailAiHostedService` reads 10 waiting emails every 30 seconds, newest first.
    - Notifications and switched-off accounts are skipped.
    - The text sent for an email starts with a `Mailbox owner:` line for each AI-on account that holds it (`MailAiService.BuildInput`): its address, its own addresses, and whether that owner sent the email. `needsReply` and `nextStep` are about those owners.
    - Mail from the last 30 days is read again when the instructions version changes.
    - A reply that fails its check waits 10, then 20 minutes; after the third failure the email waits for new instructions or **Read again**. An email the provider refuses (HTTP 400, 413 or 422, such as a prompt over the model's context) counts the same way, and the pass goes on to the next email. A provider that cannot serve requests (unreachable, timed out, rate limited, a 5xx, or refusing the key or the model; `LlmResult.ProviderUnavailable`) uses up no attempt: the email is due again at once, and the job pauses five minutes.
    - A read of an email only AI-off accounts hold is refused, by hand too; only the projects of AI-on accounts are offered (`MailAiService.CandidatesAsync`). Switching an account off, or deleting it, clears and re-queues the summaries of the conversations its mail is in (or leaves), and the readings of their emails, which had those summaries as context. An answer whose input changed while the model wrote it (an account switched off, an email came, the projects offered or an owner's addresses changed) is dropped, checked in the transaction that would save it: a reading is not stored and suggests nothing, and a summary is due again from the input as it now is.
    - An email that cannot be read when its turn comes (its account switched off since the pass chose it, or it was removed) counts as failed, and the pass goes on. A re-read that fails keeps the reading before it, which the reader shows under the error and summaries still use.
    - Removing a link AI suggested records it on the email's reading (`MailInsights.DismissedSuggestions`, added by `MailSchema.AddedColumns`), so a later reading never suggests it again.
    - Each email a pass reads queues its conversation's summary right away (`PostponeSummariesAsync`), so a pass that stops early leaves it due. Summaries and errors are stored whole; a conversation summary over 2000 characters fails the check and is asked for again.
    - Conversation summaries a pass could not write because the provider went down wait for the next pass. A summary's attempts start again when its input changes (a new email, or a new reading of one).
  - **Suggestions:** those of `Mail:AiSuggestThreshold` (0.6) or more become `MailLinks` rows with Suggested state and source `Ai` (actor `KanbanFlow AI`), through `IMailLinkService.SuggestLinkAsync`, which checks for a person's decision in the same transaction as the write. Skipped targets:
    - a user link, a verified link or a rejection on the same target;
    - project suggestions for mail a rule already verified.
  - **Config:** `Mail:AiReadingEnabled` turns it off: then no email reaches the model, by hand, in a summary or in the background, and the reader says so.
  - **REST:**
    - `GET /api/mail/ai/settings`, `GET|PUT /api/mail/ai/prompt` and `POST /api/mail/ai/run`
    - `GET|POST /api/mail/messages/{id}/insight` and `GET|POST /api/mail/conversations/{id}/insight`
    - `PUT /api/mail/accounts/{id}` takes `aiReadingEnabled`.
- **MCP:** `MailMcpTools` holds 32 tools, all in the stdio wrapper too. `scripts/mail-tools.mjs` mirrors the native schemas, and the wrapper forwards those calls to `POST /mcp`. Connecting Gmail or Microsoft 365 stays a browser sign-in; `get_mail_account` returns `connectGooglePath` and `connectMicrosoftPath`. `set_mail_account_imap` saves IMAP settings and the password.

## People and companies (KF-39)

Every sender and recipient of stored mail is matched to a person and, by work domain, to a company.

- **Tables**
  - Additive: `MailDirectorySchema.EnsureTables`, the EF-generated DDL with `IF NOT EXISTS`, run after `MailSchema`. `MailDirectorySchemaTests` checks that the two still match.
  - `Companies`: name, aliases and domains, each kept as text plus a `|key|` column for matching in SQL. A domain belongs to one company (checked by the service) and covers its subdomains.
  - `People`: name, title, aliases and company. `PersonAddresses`: one row per address, unique, with where its owner came from (`Mail`, or `User` after a merge, split or edit).
  - `MessageParticipants`: each email's From, To, Cc and Bcc (from the stored participants key, as sent mail keeps its Bcc header), with the person. For a notice sent for someone, the row keeps the notification address with the person behind it (`Name`, `Via`); `IsAutomated` marks no-reply and notification addresses.
  - `ProjectTies`: a person or a company tied to a project (a check constraint allows exactly one). Deleting a project removes its ties through the tracker (`ProjectGraphDeleter`), so each removal is recorded.
  - `Status` is `Suggested` (made by sync) or `Confirmed`. `NameSetByUser`, `TitleSetByUser` and `CompanySetByUser` mark values a person saved; `NameMadeFromAddress` marks a placeholder name.
- **Matching:** `MailDirectoryMatcher`, ported from video-review's `match_roster` (an id only when exactly one candidate fits) and job-email-tracker's domain-to-company rule.
  - It runs after each email `MailImportService` stores (a failure is logged and never fails the import) and on demand as the backfill `MatchStoredMailAsync`, in batches of 100 emails per write transaction. Both are idempotent. An email whose match did not finish at import (addresses and no participants yet) is matched after the next background sync pass (`MatchUnmatchedMailAsync`, 100 at a time). For each email matched for the first time, the backfill and that retry also suggest it to the projects its people are tied to and take the people a stored AI reading found. A second write conflict in a row is reported as a busy directory (409), to try again.
  - An exact address is its person; a new address is a new suggested person. A work domain is the company holding it or its nearest parent; a new one is a new suggested company named from the domain. `MailDirectoryRules.FreeMailDomains` never becomes a company.
  - A notice ("Name (via App)", a share notice, a calendar notice from a notification address) resolves to the person behind it: a calendar organizer's address names them outright; an actor address that KF-37 found by display name decides only when no other person has that name; otherwise, and when nobody has that address yet, the one person with the name or alias. When nobody or several fit, the row stays unassigned and shows as suggested new, and is resolved when exactly one person fits: by a create, a rename or a merge (`MailDirectoryStore.ResolveNoticesAsync`; a rename or a removed alias also tries the names it gives up), or by the backfill. A split takes a calendar notice whose organizer is a moved address, whether the notice stores that address in its own field or only as the organizer text. A header display name longer than a name may be (200 characters) is not used, never shortened; the address names the person instead.
  - Sync fills only blanks: a placeholder name and a missing company. It never changes a saved value, a status, a company's name or domains, or an address's owner, so merges and splits stay. AI suggestions (KF-40) must follow the same flags.
- **Service:** `MailDirectoryService` lists, gets, creates, updates, merges and splits people and companies, builds timelines (newest first, cursor paged, with each email's projects by the Project list's rule, `MailProjectScope.ProjectMail`), project directories, ties, participants and suggestions. A person's edits, merges, splits and ties go through `SaveChangesWithAuditAsync` (`Person`, `Company`, `PersonAddress` and `ProjectTie` are audit candidates), and so do the companies those operations create for a new work domain and the people a company's new domains fill in; ties carry their project. Sync writes use a plain save, like synced mail.
- **Project Company:** `Project.Company` stays free text. `MatchProjectCompanyAsync` reads it and matches one company by name or alias (`Matched`, `Ambiguous`, `NotFound` or `None`); the column is never written.
- **Connected to KF-38 and KF-40:**
  - **Filters:** `MailMessageQuery.PersonId` and `CompanyId` (REST `personId`, `companyId`; MCP `list_project_mail`) keep the emails a person, or any of a company's people, sent or received. The Communication view offers them as **Person** and **Company** from `GetProjectDirectoryAsync`, and its reader lists each email's people from `ListParticipantsAsync`, linked to their pages.
  - **Ties:** after `MatchImportedMessageAsync` matches a new email, `SuggestForTiedProjectsAsync` adds a Suggested `MailLinks` row with source `Tie` (actor `KanbanFlow`) for each project that has one of its people, or a person's company, tied, when the project's accounts hold the email. It adds nothing when a binding rule already puts the email in the project or any link is already on the email or its conversation there; that check and the write share one transaction. Mail stored before the tie is not suggested.
  - **AI reading:** after a successful read, `MailAiService` passes the model's people to `ApplyAiFindingsAsync`. An address found in the email itself becomes a person by the header rules, named only with a name the email states (else as the header rules name it), and a blank title, or a blank company when exactly one company has the model's name for it, is filled when the email's own text states it; `TitleSetByUser`, `CompanySetByUser` and the other saved values are never changed.
- **REST**
  - `GET|POST /api/people` (filters `q`, `status`, `companyId`, `projectId`, `limit`, `cursor`), `GET|PUT /api/people/{id}`, `POST /api/people/{id}/merge`, `POST /api/people/{id}/split`, `GET /api/people/{id}/timeline`
  - `GET|POST /api/companies`, `GET|PUT /api/companies/{id}`, `POST /api/companies/{id}/merge`, `POST /api/companies/{id}/split`, `GET /api/companies/{id}/timeline`
  - `GET /api/projects/{id}/directory`, `POST /api/projects/{id}/ties`, `DELETE /api/projects/{id}/ties/{tieId}`
  - `GET /api/mail/messages/{id}/participants`, `GET /api/mail/participants?messageIds=1,2`, `POST /api/mail/directory/match` (optional `messageId`), `GET /api/mail/directory/suggestions`
  - Errors use the `{ message }` body: 404 for a missing record, 422 for invalid input, 409 while a stored-mail match is already running.
- **MCP:** `MailDirectoryMcpTools` holds 20 tools, all in the stdio wrapper too (`scripts/directory-tools.mjs`, forwarded to `POST /mcp`). The guide topic is `people`.
- **UI:** `/people`, `/people/{id}`, `/companies` and `/companies/{id}`, with the shared `DirectoryTimeline`, `DirectoryProjects`, `DirectoryTabs` and `DirectoryMatchButton` components; one People entry in the navbar.

## File viewer (KF-42)

One viewer opens task attachments, task folder files and uploaded docs assets inside KanbanFlow.
Its libraries are served from `src/KanbanFlow/wwwroot/lib` (no CDN at run time) and pinned in
`libman.json`, except the prebuilt PDF.js viewer, which comes from its release zip; versions and
licenses are in [`THIRD-PARTY-NOTICES.md`](../THIRD-PARTY-NOTICES.md).

```mermaid
flowchart LR
    BTN["View button<br/>TaskDetailPanel · ProjectDocsWiki"] --> FV["FileViewer.razor<br/>dialog"]
    FV -->|"DescribeAsync"| SVC["IFileViewerService"]
    SVC --> RES["IFileSourceResolver<br/>TaskAttachment · DocAsset<br/>(KF-38/KF-41 add more)"]
    SVC --> CAT["FileViewerCatalog<br/>extension, then MIME"]
    SVC --> CONV["LibreOfficePdfConverter<br/>soffice --headless --convert-to pdf"]
    FV -->|"Markdown: RenderMarkdownAsync<br/>(MarkdownRenderer + sanitizer)"| SVC
    FV -->|"small options only"| JS["FileViewer.razor.js"]
    JS -->|"fetch, same origin"| BYTES["/api/attachments/{id}<br/>/api/projects/{id}/docs/assets/..."]
    JS --> LIBS["wwwroot/lib<br/>PDF.js · docx-preview · SheetJS<br/>viewer.js · highlight.js · DOMPurify"]
    REST["FileViewerEndpoints"] --> SVC
    MCP["FileViewerMcpTools"] --> SVC
```

- **Picking a viewer.** `FileViewerCatalog.Classify` looks at the extension first and the MIME type
  only when the name has no usable extension, so a wrong MIME type from an upload never changes
  the viewer. Unknown types, HTML, SVG and email keep the download link.
- **File bytes never cross JS interop.** The component passes the module a few short strings
  (the viewer, URLs, the library paths); the module `fetch`es the bytes from the same-origin routes
  that already serve attachments and docs assets. Blazor's JS-to-.NET messages stay small.
- **An element Blazor does not manage.** The module renders into `file-viewer-host`, a `div`
  the component never writes children into, and `dispose(host)` tears it down before the dialog
  changes file or closes.
- **Isolation.** PDF.js runs its prebuilt viewer in a same-origin iframe, configured on its
  `webviewerloaded` event: no preferences, built-in English strings (no locale files), no PDF
  scripting, no history entries, links in a new tab. docx-preview renders into an iframe sandboxed
  without `allow-scripts`, with alt-chunks (embedded HTML) off and only `http`, `https` and `mailto`
  links kept. SheetJS and highlight.js output is sanitized with DOMPurify. Markdown renders on the
  server through `MarkdownRenderer.RenderToSafeHtml`, the task description sanitizer.
- **Size warning.** Files over `FileViewer:LargeFileWarningBytes` (10 MB) ask before loading. Text
  over 1 MB shows without highlighting; sheets page 500 rows at a time.
- **PowerPoint.** `LibreOfficePdfConverter` finds `soffice` from `FileViewer:SofficePath`, then
  `PATH`, then the usual install folders. Each conversion copies the input to a private temporary
  folder as `input.ext`, uses a fresh LibreOffice profile, passes arguments as a list without a
  shell, runs one at a time, and stops after `FileViewer:ConversionTimeoutSeconds` (120). PDFs are
  cached by the SHA-256 of the input under `attachments/viewer-cache/pdf` (at most 200). A PDF is copied
  into the cache as `.tmp-*` and then moved into place; a copy that fails to move is deleted, and pruning
  removes `.tmp-*` copies older than 10 minutes that a stopped conversion left. A LibreOffice that cannot
  start, or a file the conversion cannot read or write, is a failed conversion, and a file that went away is
  missing. Without `soffice` the descriptor says `conversionAvailable: false` and the viewer offers a download.
- **Errors in the viewer.** An error that none of the viewer's exceptions describe is shown in the
  dialog and logged, so it never ends the Blazor circuit.
- **Dialog.** The viewer uses `KanbanFlow.initDialog` with `documentKeydown`, `capture` and
  `stopPropagation`, so inside the task panel (itself a document-level dialog) Escape and Tab reach
  the viewer first and never close or trap the panel. Escape inside the PDF.js frame is forwarded
  unless PDF.js used it.
- **Extension points.** A new file source is one more `IFileSourceResolver` registration.
  - `MailAttachmentFileSourceResolver` (KF-38) opens email attachments from the Communication view: the bytes come from the attachment's download route, or its `/inline` route for raster images, and it has no `OpenUrl`, because outside content never opens as a page on this origin. Routes: `GET /api/mail/attachments/{id}/viewer` and `/pdf`; MCP takes `mailAttachmentId`.
  - `ProjectFileSourceResolver` (KF-41) opens the Files workspace's files from their content route; a Google Doc, Sheet or Slides file, or an Office file in SharePoint or OneDrive, returns `ProviderPdfUrl` (`/content?format=pdf`, a same-origin PDF export), which makes the viewer `Pdf`. A resolver that returns `ProviderPreviewUrl` instead makes it `ExternalPreview` (an iframe on the provider's own origin).
- **Access.** The routes follow the app's open-access design (#169/#170) like the rest of `/api`;
  the ticket's "authenticated endpoint" is the same-origin route with no separate login.

| Surface | Routes and tools |
|---|---|
| REST | `GET /api/file-viewer`, `GET /api/attachments/{id}/viewer`, `GET /api/attachments/{id}/pdf`, `GET /api/projects/{id}/docs/asset-viewer/{*relativePath}`, `GET /api/projects/{id}/docs/asset-pdf/{*relativePath}`. Errors are `{ message }`: 404 missing (also a file removed after it was found), 422 invalid or no PDF form, 500 a file the server could not read, 502 conversion failed (LibreOffice did not start, did not produce a PDF or ran too long, or its files could not be read or written), 503 LibreOffice not installed. A PDF's `pdfUrl` from `convert_file_to_pdf` is its source's inline `/pdf` route. MCP tools return the same messages as errors. |
| Native MCP | `get_file_viewer_capabilities`, `get_file_viewer(attachmentId \| projectId + assetPath)`, `convert_file_to_pdf` in `FileViewerMcpTools`. |
| Stdio MCP | The same three tools, forwarded to native `/mcp` (`scripts/file-viewer-tools.mjs`). |
| Tests | `tests/KanbanFlow.Tests/Files/*` (catalog, vendoring and notices guards, service, converter with a stand-in `soffice`, REST and native MCP on Kestrel, component rendering), `scripts/file-viewer-tools.test.mjs`, `scripts/file-viewer-module.test.mjs`, and the UI scenario `scripts/file-viewer.browser.mjs`. |

---

## Project Files workspace (KF-41)

Each project gathers the files in its mail and tasks and keeps file locations. `ProjectFilesView.razor` (`?view=files`) is the UI; `ProjectFileService` does the work.

- **Tables** (additive, `ProjectFileSchema.EnsureTables`, the EF DDL with `IF NOT EXISTS`):
  - `ProjectFileLocations`: project, kind (`HostFolder`, `GoogleDrive`, `SharePoint`, `OneDrive`), name, root reference (a folder name, a Drive folder id, or `driveId/itemId`), web URL, account, the protected sign-in, and the default flag.
  - `ProjectFiles`: project, title, type, size, source kind (`MailAttachment`, `GoogleLink`, `MicrosoftLink`, `WebLink`, `Upload`) and reference (unique per project), source URL, the email and person that shared it, the saved copy's location and reference with its own name, type and size (`StoredName`, `StoredMimeType`, `StoredSize`, added to older tables by `ProjectFileSchema.AddedColumns`), and access (`Unknown`, `Available`, `NoAccess`, `Missing`) with when it was last checked.
- **History:**
  - A file a person adds, uploads, copies or loses with a location goes through `SaveChangesWithAuditAsync` (`ProjectFile` is an audit candidate). Deleting a project removes its files through the tracker and records each location's removal (`ProjectGraphDeleter`).
  - Gathering and checks only list what the mail and the providers hold, and use a plain save, as mail sync does for people.
  - Locations hold a sign-in, so, like mail accounts, they are not candidates: `FileLocationAudit` adds `ProjectFileLocationCreated`, `Updated`, `Connected` and `Deleted` events with the settings and never the sign-in, in the same save.
  - Task links go through `ITaskResourceService`.
- **Gathering** reads the Project list's mail oldest first, so a file shared twice keeps its first email and sharer. It also reads the Google or Microsoft links on the project's tasks.
  - Attachments are keyed by their SHA-256, so the same file under two names is one entry.
  - `FileLinkFinder` keys Google links by file id. It keys Microsoft links by URL without the fragment and without the view and tracking parameters (`MicrosoftViewParameters`, `wd*`, `utm_*`). The rest of the query can name the file (onedrive.live.com `?cid=&id=`, `Doc.aspx?sourcedoc=`), so it stays, sorted.
  - Two gatherings, or a gathering and a person adding the same link, can both find a file not yet listed. The unique index refuses the later save; that call reads the list again and counts the file as already listed.
  - A share notice's title names its own link. Link text that only says where to click (`FileLinkFinder.ClickWords`) is not a title.
  - New cloud links are checked when a location for their provider is connected (at most 25 per run).
- **Host folders** (`ProjectFileStorage`) live under `attachments/workspaces/{projectId}/{folder}`. Every path is resolved inside its folder, and a taken name gets ` (2)`. Copies and uploads are capped at 100 MB (task attachments stay at 25 MB). An upload keeps its whole name as its title; the stored copy gets `MailStorage.SafeFileName`. When the record of a copy fails to save, a copy written to a host folder is removed (`SaveOrDiscardCopyAsync`); one in the cloud stays, as nothing is deleted there.
- **Google Drive** (`GoogleDriveClient`, REST over the KF-37 `GoogleOAuthClient`):
  - Scope `https://www.googleapis.com/auth/drive`, so shared files and folders can be read and copies saved.
  - Calls: `about`, `files.get`, `files.list` children, `alt=media`, `files.export` (Docs to `.docx`, Sheets to `.xlsx`, Slides to `.pptx`, Drawings and `format=pdf` to PDF), and upload: multipart up to 5 MB, a resumable session above it. Only a Google Doc, Sheet, Slides or drawing (or a PDF) has a PDF form; any other file in Drive is refused as PDF.
  - A 401 refreshes the token once; 429, a 403 whose reason is a rate limit (`rateLimitExceeded`, `userRateLimitExceeded`) and 5xx are retried. A rate limit that lasts is reported as one, not as no access.
- **Drive and SharePoint calls** use their own HttpClient (`ProjectFileService.HttpClientName`) with a 10-minute timeout, so a copy of up to 100 MB fits; a timeout comes back as 504 (REST) or a tool error saying so (MCP).
- **SharePoint and OneDrive** (`MicrosoftDriveClient` over the KF-43 `MicrosoftOAuthClient`):
  - Delegated `Files.ReadWrite.All`, with PKCE. The code exchange and every refresh name these file scopes (`MicrosoftDriveClient.Scopes`), not the mail scopes.
  - Calls:
    - `/me/drive/root` and `/shares/{u!base64url}/driveItem` resolve the folder when the location connects; the drive type picks SharePoint or OneDrive.
    - `children`, `/content` (and `?format=pdf` for Office types), and `PUT .../content` with `conflictBehavior=rename` (simple upload, up to 250 MB).
    - `/preview`.
  - Only `graph.microsoft.com` is called with the token. Rotated refresh tokens are saved unless the location was reconnected meanwhile.
- **Sign-in round trips** reuse `MailCredentialProtector` with their own state purpose (`KanbanFlow.Files.OAuthState.v1`). The callbacks are `/api/files/oauth/google/callback` and `/api/files/oauth/microsoft/callback`, and they return to `?view=files&files=connected` or `&filesError=`.
- **Accounts:** a cloud file is checked and read through each connected location of its provider in turn, the default first, until one account reaches it. When none does, the most telling failure is kept: refused over not found, either over a lapsed sign-in. A check whose every sign-in lapsed records **No access** with the reason, so **Check all** and gathering go on. Only a refusal (403, 401) is **No access**; a provider that cannot be reached, does not answer in time or limits requests leaves the file **Unknown** with the reason, and the other files are still checked. A file is a PDF by its type, or by its name only when its type is unknown, so a Google Doc titled `Report.pdf` is exported to PDF.
- **Content** (`GET /api/projects/{id}/files/{fileId}/content`): the saved copy comes first, with its own name and type; then the source. Only PDFs and raster images are served as themselves, with `nosniff`. Everything else downloads, and `?format=pdf` returns a saved PDF copy, or the provider's PDF form. A cloud copy that is gone, no longer shared, behind a lapsed sign-in or not reachable now falls back to the source, except for an upload, whose copy is the file. The viewer reads an email attachment's own file only when no saved copy gives the content, so viewing and downloading show the same file; a cloud failure while it opens a file shows as a message. A server-folder name that a kept record still names is not taken again by an upload or a copy.
- **REST:**
  - `/api/projects/{id}/files/locations`: GET and POST; PUT and DELETE by id; `/browse`, `/connect/google` and `/connect/microsoft`.
  - `/api/projects/{id}/files`: GET; `/gather`, `/refresh`, `/links` and `/upload` (multipart, 100 MB).
  - Per file: `/copy` (`locationId`, `format`), `/tasks` (`taskId`), `/refresh`, `/content`, `/viewer` and `/pdf`.
- **MCP:** `ProjectFileMcpTools` holds 13 tools, mirrored in `scripts/project-file-tools.mjs` and forwarded by the stdio wrapper; the `files` guide topic covers them. `upload_project_file` takes base64 up to 20 MB.

---

## Who owns what

The board is not a mirror of GitHub, and reading it as one is the failure mode this section
exists to prevent. **GitHub stays the system of record for issues and PRs** — there is no
board→GitHub write path, and `README.md` records that absence as deliberate. What the board
owns is the execution state GitHub structurally cannot hold:

| Owned by GitHub | Owned by the board |
|---|---|
| Issues, PRs, review threads, labels, milestones | **Claims** — who is on it, right now |
| The permanent public record | **Dependencies** and next-task ranking |
| Anything another human reads | **Acceptance criteria**, `Impact`, `Plan`, `Plan Approval`, `StoryPoints`, `ReadinessPolicy`, and DoR / DoD gates |
| | **Ordering** within a column |
| | The **memory graph** |

Every board-owned row is something an issue tracker cannot represent, which is the whole
argument for this layer: mirroring GitHub would add nothing. An agent that consults the board
*instead of* GitHub for issue state is acting on a read replica — file issues with `gh`, always.

Both agent skills (`.claude/skills/kanban-portfolio`, `.claude/skills/kanban-project-ops`)
restate this table, because a session that never opens this file still has to get it right.

---

## Running it locally (Development & Testing)

Heystack (`https://kanbanflow.heystack.studio` and `https://systemmap.heystack.studio`) holds all authoritative project boards and system maps. Local loopback launches (`scripts/start-kanbanflow.ps1`, `scripts/verify.ps1`, `scripts/ui-e2e.mjs`) are for isolated development and verification testing against disposable databases and ports so live user data stays untouched.

### The database lives outside the repo

`DbPathResolver` defaults the database to a path next to the binary — under `src/`, where
`*.db` is gitignored. That combination is a data-loss trap: `git clean -xdf` deletes ignored
files without prompting, so a routine clean silently destroys a real board. **`KANBANFLOW_DB_PATH`
takes precedence over that default (#354), so pin it somewhere outside the working tree.**
`scripts/start-kanbanflow.ps1` defaults it to `~/.kanbanflow/kanbanflow.db`.

### The seed is the committed starting point

`seed/kanbanflow.seed.db` is a tracked SQLite file holding a populated board — this repo's own
project, its milestones as features, and its open issues as tasks. It is the one `.db` escaped
from `.gitignore`; every other SQLite file, including the live database restored from it, stays
ignored.

```powershell
pwsh -File scripts/start-kanbanflow.ps1     # restores the seed if no live DB exists, then serves
npm run seed:snapshot                       # refresh the seed from the live DB
npm run seed:check                          # integrity-check the tracked seed, write nothing
```

The restore is guarded on the live database being **absent**, so the seed can never overwrite
working data — a start with a live DB present touches nothing and says so.

Refreshing uses SQLite's `VACUUM INTO` against the running app rather than a file copy. This is
not a stylistic preference — though the reason is not the one this section used to give. **The app
does not run in WAL mode.** Nothing in `src/` sets `journal_mode` and the committed seed reports
`delete`; that is the same fact the health probe's 2-second bound rests on above, and WAL is
tracked separately in [#209](https://github.com/joelfuller2016/KanbanFlow-v2/issues/209) rather
than enabled here.

The sidecar argument survives with the right sidecar. In rollback-journal mode a write goes into
`kanbanflow.db` **in place** while the original pages are held in `kanbanflow.db-journal`, so a
copy taken mid-transaction mixes pre- and post-write pages — silently, with no error, and no
symptom until someone restores it. Stopping the app first does not fix it either: a forced kill
leaves a hot journal behind, and a bare `.db` copy carries nothing to roll it back with.
`VACUUM INTO` runs inside a read transaction, so it sees only committed state and writes one
compact file with no sidecars. The app stays up throughout — at the cost of a shared read lock,
so a commit landing mid-snapshot waits on it rather than tearing the copy.

`scripts/snapshot-seed.mjs` needs `node:sqlite` (Node ≥ 22.5). The package floor stays at 18
because nothing at runtime needs it — only this maintainer tool does, and it says so if the
Node version is too old.

### Keeping it running: the scheduled task

An agent's tool call cannot start the app, so a board that is down is a board that does not exist.
`scripts/register-kanbanflow-task.ps1` registers the Windows scheduled task that keeps it up, and
is the only supported way to create it — a task made by hand at a console is machine state nobody
can review, reproduce on another box, or restore after a mistake, which is exactly the state #477
found.

```powershell
# ONE elevated run is required for reboot survival - see below
pwsh -File scripts/register-kanbanflow-task.ps1 -RequireStartupTrigger   # elevated: the real thing
powershell.exe -ExecutionPolicy Bypass -File scripts/register-kanbanflow-task.ps1   # unelevated: exits 3
pwsh -File scripts/register-kanbanflow-task.ps1 -WhatIf                             # dry run
pwsh -File scripts/register-kanbanflow-task.ps1 -Unregister                         # remove
```

Three triggers, and each covers a case the others cannot:

| Trigger | Job |
|---|---|
| **AtStartup** | The only one that survives an **unattended** reboot. Needs elevation to register. |
| **AtLogOn** | Covers a reboot that ends at a logon. |
| **Once + `PT5M`** | Keepalive. Revives the app within the configured interval after any exit, crash included (`-KeepaliveMinutes`, default 5). |

**Reboot survival requires one elevated run, and this is not a preference.** Windows refuses both
the boot trigger and the `S4U` principal to a non-elevated shell — measured three ways, all
`Access is denied`: `AtStartup`, `S4U`, and `Password`. An unelevated run therefore attempts the
correct definition, is refused, falls back to a logon-only task, quotes the refusal, prints the
elevated command, and **exits 3** — a distinct code, so a script reading the exit status is never
told a logon-only task succeeded. `-RequireStartupTrigger` turns that fallback into a hard failure
(exit 2) with the previous definition restored. Once the good definition exists, a later unelevated
run **refuses to downgrade it**: it restores the stronger task and fails rather than replacing it.

| Exit | Meaning |
|---|---|
| `0` | Registered as intended. |
| `2` | Failed; any previous definition was restored, or its absence is stated explicitly. |
| `3` | Registered, but **logon-only** — it will not survive an unattended reboot. |

With `-MultipleInstances IgnoreNew`, a repeat that finds the app already running is refused by Task
Scheduler with **`0x800710E0`** — "the operator or administrator has refused the request." That code
in the task history is the design working, **not a fault**; it is what makes a five-minute repeat free
while the app is healthy.

`RestartCount`/`RestartInterval` are set but **do not fire**: measured with these exact settings, a
task whose action exits non-zero ran once in 175 s (`LastTaskResult=0x00000001`). The keepalive is
the real crash-recovery path, so a crash costs up to `KeepaliveMinutes`, not a minute.

`-ExecutionTimeLimit PT0S` is not decoration either. The Task Scheduler default stops a task after
three days, and a server killed mid-week presents as "the board stopped answering" with nothing in
the app's own logs to explain it.

**The database path is resolved at registration time and pinned into the action as `-DbPath`.**
Without that, the launcher resolves it through `$HOME`, which differs between pwsh and Windows
PowerShell and is not guaranteed under an `S4U` logon — and when the path misses, the launcher
restores the committed seed and serves a board nobody asked for. `/api/admin/health` used to answer
`status: ok` through all of that, because it never opened the database.

Since [#498](https://github.com/joelfuller2016/KanbanFlow-v2/issues/498) it does. Measured through
the launcher itself, against a wrong root:

```text
pwsh -File scripts/start-kanbanflow.ps1 -DbPath "$env:TEMP\kf-wrongroot\kanbanflow.db" -Url http://127.0.0.1:5311

{"status":"degraded", ...,
 "db":{"path":"...\\kf-wrongroot\\kanbanflow.db","existedAtStartup":true,
       "createdAtUtc":"2026-09-07T21:30:30.5074753Z",
       "lastWriteUtc":"2026-09-07T20:07:00.3297704Z","sizeBytes":1282048,
       "projects":1,"reasons":["last-write-precedes-creation","created-moments-before-startup"]}}
```

Note what carries that verdict, because it is not the obvious thing. The launcher `Copy-Item`s the
seed into place **before** the app starts, so the file is already there when the path is resolved:
`existedAtStartup` is `true`, and the seed holds a real project, so counting rows reports a healthy
`projects: 1`. `created-at-startup` does not fire either. What fires is the file's own history — a
board last written an hour before it was created, at exactly the committed seed's 1,282,048 bytes.

`existedAtStartup` alone answers this scenario `ok`. It is also true from the second boot onward
even where it does fire, so it cannot carry a criterion evaluated after reboots *plural*. The file
facts are re-read from the file at every boot, so both reasons survive restarts — but they expire on
separate clocks, and the table above is the precise statement. `last-write-precedes-creation` clears
when a restart captures a post-creation write. `created-moments-before-startup` is untouched by
writes and ends at the first start more than 15 minutes after the file was created — so it can still
be firing on a board that has been written to, and it is gone from a board that has not.

The script is idempotent (`-Force` replaces), verifies afterwards that the triggers actually landed,
and **refuses to register the real task from a git worktree** (it asks `git rev-parse --git-dir`
rather than matching a path, so a junction or `subst` drive cannot slip past). A non-default
`-TaskName` is not a sandbox on its own — the action would still target the production port and
database — so it additionally requires `-HealthUrl` and `-DbPath`.

### The adoption trial's instrument

Issue #477 commits to adopting or reverting this whole integration on four measured signals. Three of them
are invisible to the audit trail: `get_next_tasks` is a read and emits no `ActivityEvent`, and a
caller's working directory was never recorded anywhere at all.

`scripts/usage-log.mjs` closes that gap. Every `tools/call` through the stdio wrapper appends one
JSONL row — tool, timestamp, per-process session id, caller cwd, outcome, duration — to
`~/.kanbanflow/mcp-usage.jsonl` (outside the repo, for the same `git clean -xdf` reason as the
database). Set `KANBANFLOW_USAGE_LOG` to move it, or to `off` to disable it.

Two properties are deliberate and tested:

- **Arguments go through an allowlist** (`projectId`, `taskId`, `actor`, plus the target status and
  a boolean DoD-override flag) — never the whole argument object. Task descriptions, comment bodies
  and search queries are arguments somewhere in this wrapper, and none belong in a usage log. An
  allowlist means a tool added later cannot leak a new field by default.
- **A logging failure can never break a tool call.** An instrument that can break the thing it
  measures is worse than no instrument, so every filesystem call is individually swallowed.

```powershell
npm run trial:report                      # render §11's table from the log + the audit trail
npm run trial:report -- --since 2026-08-30
npm run trial:report -- --json
```

Repository identity probes require **Git 2.39 or newer**, which follows ordinary includes when
reading protected configuration. Each report runner lazily pins one absolute native executable from
its captured `PATH`, ignoring empty, relative and Windows drive-dependent fields while preserving
quoted absolute fields. Version checks still run before every Git identity operation. A private
Node helper performs PATH lookup and exceptional missing-directory checks within the same remaining
deadline, with forced termination and bounded input/output.
The helper uses the running Node executable and its installation directory; logged directories cannot
select its executable or cwd. Only the selected PATH or the one directory being classified is sent
on stdin. Node preload variables are excluded from this helper alone; parent and Git settings remain intact.
If a check finds an older or unrecognizable version, it produces one diagnostic and leaves signal 4
**UNMEASURED**, including with an explicit repository root. If incompatibility is found later,
earlier clone confirmations and their folding notes are discarded. A missing or non-directory
logged working path is instead left unconfirmed outside without disabling Git for later candidates.
A version probe that times out, is killed or lacks permission stays local to an outside candidate.
Any failed or incomplete read at a main repository boundary, including an explicit `--repo-root`,
leaves signal 4 unmeasured. A reference's root history and entire remote fingerprint must both be
available before candidate comparisons begin; a partial reference cannot establish a match or veto.
Missing executables, nonzero version exits and unsupported versions remain global failures.
Spent per-call deadlines follow the same reference/candidate availability scope, including before launch.
Remote drive syntax follows the host platform: single-letter SCP forms are network
remotes on POSIX, and ambiguous Windows drive forms cannot prove a clone fingerprint. Every operation's
five-second monotonic deadline includes that check, a protected configuration read and the identity
command. Remote URL reads also inspect bounded NUL-framed URL and rewrite configuration within
that same deadline: embedded LF and empty configured or effective URL values make the fingerprint inconclusive,
including its reference root history. URL payload whitespace is preserved; only Git's final output
record terminator is removed. Ordinary repository-local rewrites still come from Git's `get-url`.
Native Git text is decoded as strict UTF-8 while preserving a valid BOM; malformed bytes cannot
coalesce into another URL or protected `safe.directory` path through replacement decoding.
Later operations get the same bound and reread protected configuration without repository
context, so `gitdir`/`onbranch` conditional includes cannot grant ownership trust. Config-location
variables use exact uppercase names on POSIX and case-insensitive names on Windows. The report does
not install Git or change global settings. Git child output is capped at 256 KiB. Reference and
candidate fingerprints scan at most 16 remote names, 64 URL entries per remote across
fetch and push reads together, and 256 URL entries across the entire fingerprint; duplicates count. Exceeding
a bound rejects the whole fingerprint and is disclosed in the report, rather than trusting a
truncated prefix. Other servers retain their transport, account and exact
repository path; generic SSH comparison preserves the login and effective
command path (including `.git` and relative, absolute or tilde forms); GitHub's documented `git`
account clone URLs retain their hosted HTTPS aliases. Paths printed in reports are reversible
quoted literals, and report JSON escapes control characters that could alter its presentation.
Comparisons retain meaningful spaces in remote names and URL payloads.

The report takes each signal from whichever source can actually answer it — the log for who called
what from where, the board's `ActivityEvent` rows for what changed — and it says what it could not
measure rather than scoring it as a pass. Two refusals matter most: it will not treat "unprompted"
as measured, because nothing here knows whether the user asked; and it will not read zero collisions
as a pass when fewer than two sessions ever wrote, because that measures absence of *use*, not
absence of collision.

---

## Optional LLM + embedding configuration

Both are **fail-soft**: when the endpoint is unreachable nothing crashes and no request 500s —
calls return a typed error result, and the ping endpoints answer HTTP 200 with `ok: false`.

### Chat (`ILlmClient`, #218)

| Variable | Default | Purpose |
|---|---|---|
| `ZEROROUTER_URL` (or `KANBANFLOW_LLM_URL`) | `http://localhost:5256/v1` | OpenAI-compatible base URL — must include `/v1` |
| `KANBANFLOW_LLM_MODEL` | `gpt-4o-mini` | Model id |
| `ZEROROUTER_API_KEY` (or `KANBANFLOW_LLM_KEY`) | `zerorouter` | Placeholder credential for local ZeroRouter — deliberately never masked (see note) |
| `KANBANFLOW_LLM_TIMEOUT_MS` | `30000` | Per-attempt timeout |

> **On `ZEROROUTER_API_KEY` and masking.** The default is a **placeholder**, not a secret:
> ZeroRouter runs open on the local network and the OpenAI client merely requires a non-empty
> credential. Per the open-access charter this value is never masked in any UI, log, or response,
> and no auth or rate limiting is added — that is a deliberate product decision for a
> localhost-only tool, not an oversight ([`LlmOptions.cs`](../src/KanbanFlow/Services/LlmOptions.cs)).
>
> **That policy is scoped to the placeholder.** If you repoint `ZEROROUTER_URL` at a hosted
> provider and set a real API key, you inherit a no-masking policy that was chosen for a value
> with nothing to protect. KanbanFlow will not redact it for you. Either keep the local-ZeroRouter
> topology this project assumes, or treat that deployment as out of scope for the open-access
> charter and handle the credential accordingly.

```bash
curl http://127.0.0.1:5123/api/admin/llm-ping
# -> { ok, model, url, latencyMs, reply?, error? }
```

### Embeddings (`IEmbeddingService`, #219)

Identical text is embedded once (content-hash cache); batches are deduped and chunked. After a
provider-level failure (unreachable, timed out, or a 5xx), embedding calls that miss the cache fail
soft without calling the provider until a failure cooldown ends, so a down ZeroRouter costs one slow
call per window instead of one per memory search (#549). Cache hits are checked first and still
succeed. `embed-ping` always calls the provider, and a success ends the cooldown at once. Reuses the
URL / key / timeout above and adds:

| Variable | Default | Purpose |
|---|---|---|
| `KANBANFLOW_EMBED_MODEL` | `text-embedding-3-small` | Embedding model id |
| `KANBANFLOW_EMBED_DIMENSIONS` | *(provider-native)* | Requested output dimensionality; only sent when set |
| `KANBANFLOW_EMBED_BATCH_SIZE` | `256` | Max texts per provider call |
| `KANBANFLOW_EMBED_COOLDOWN_MS` | `30000` | Failure cooldown after the provider is unreachable, times out or returns a 5xx; `0` disables it |

```bash
curl http://127.0.0.1:5123/api/admin/embed-ping
# -> { ok, model, url, dimensions, latencyMs, error? }
```

---

## Capability requirements matrix

Requirements are organised by **capability**, not by entity. Every capability should be
reachable from both REST and MCP.

The rows retain the earlier legacy-domain capability audit. Current REST/MCP totals in
R-2.1 and R-2.2 include workflows and idea workspaces; the other statuses were not all
re-audited during the November 1 integration. Current feature contracts and their observed
verification are in the [request workflow](request-workflow.md) and
[workspace guide](idea-workspaces.md#verification-boundaries).

### C-1. Read everything

| # | Requirement | Status |
|---|---|---|
| R-1.1 | List and get every entity: project, feature, task, subtask, acceptance criterion, requirement, dependency, comment, activity event. | ⚠️ **REST:** comments and activity events are read through parent collections. **MCP:** neither server exposes requirements (#231). |
| R-1.2 | `GET /api/projects/{id}/context` returns the whole graph in one denormalised AI payload. | ✅ needs paging caps for large projects |
| R-1.3 | Activity queryable per project and per task, time-ordered, with `before`/`after` snapshots. | ✅ for tasks + ideas; ❌ other entities emit nothing (#149) |
| R-1.4 | List endpoints support `?limit=&offset=`. | ❌ only activity clamps `limit` (500); ideas take both; the rest are unbounded |
| R-1.5 | `GET /api/projects/{id}/search?q=` across descriptions, comments, requirements. | ❌ not implemented |
| R-1.7 | Completion computed **once, server-side** and served as a `progress` object (`completed`, `inProgress`, `blocked`, `total`, `percentComplete`) at project *and* feature level on `GET /api/projects/{id}` and `GET /api/projects/{id}/context`, and at project level on `GET /api/projects`, so no surface recomputes it. Feature progress is recursive (own tasks + all descendant features'); `blocked` counts *unfinished* tasks with an open blocker, matching `next-tasks.blockedTaskCount`; `percentComplete` is a number rounded to one decimal, `0.0` and never `NaN` when `total` is 0. | ⚠️ shared `Services/ProjectProgressCalculator` serves all three REST endpoints (#125, #281) and the Home card reads the list one through `Services/ProjectSummaryService` (#281); the `ProjectOutline` header (#111), MCP `get_project_context` and MCP `list_projects` still recompute or omit it |

### C-2. Write everything

| # | Requirement | Status |
|---|---|---|
| R-2.1 | Full REST CRUD for every entity. | ⚠️ 147 operations (142 app + 5 admin). `TaskComment` supports create, list, and delete. `ActivityEvent` is read-only by design (append-only, R-7.3). |
| R-2.2 | Every REST capability has at least one MCP tool. | ⚠️ native 74, wrapper 90 — `get_step_context`, `approve_task_plan`, `query_tasks`, `get_active_work`, `assign_task`, acceptance criteria, and workspaces are now on both; legacy subtasks, dependencies, and requirements (#231) remain partial |
| R-2.3 | UI mutations go through the same service layer as REST. | ✅ #88 closed; components call `ITaskService`/`IIdeaService` |
| R-2.4 | All entity mutations produce an `ActivityEvent`. | ❌ tasks + ideas only (#149) |
| R-2.5 | Project-boundary integrity across features, tasks, requirements. | ✅ #82 and #83 both closed — `CrossProjectReassignmentException` (`TaskService.cs:166`) plus 422 on cross-project requirement links |
| R-2.6 | Cycle protection on feature trees, subtask trees, dependency graphs. | ✅ |
| R-2.7 | Enum validation rejects undefined values (`Status: "99"` → 422). | ✅ #89 closed — `Enum.TryParse` + `Enum.IsDefined` pairs throughout `ApiEndpoints.cs` |

### C-3. Direct agents to the next step

| # | Requirement | Status |
|---|---|---|
| R-3.1 | `GET /api/projects/{id}/next-tasks?actor=&limit=` — priority-sorted, dependency-aware. | ✅ supports optional `ready`, `estimated`, and `planApproved` readiness filters |
| R-3.2 | Each recommendation carries a human-readable `reason`. | ✅ shared `TaskRanking.RankNextTasks`, used by REST, MCP and the Home project card (#281) alike |
| R-3.3 | Tasks blocked by incomplete dependencies are excluded. | ✅ |
| R-3.4 | A step-context endpoint returns everything needed to act on one task. | ✅ `GET /api/tasks/{id}/context` (MCP `get_step_context`) |
| R-3.5 | `next-tasks` de-prioritises tasks claimed by other actors. | ✅ |
| R-3.6 | The ranking algorithm is documented so its output is predictable. | ❌ lives only in source — `TaskRanking.RankNextTasks`/`BuildReason` plus `BuildBlockedTaskReason` in `ApiEndpoints.cs` ([#366](https://github.com/joelfuller2016/KanbanFlow-v2/issues/366)) |

### C-4. Add and update documentation

| # | Requirement | Status |
|---|---|---|
| R-4.1 | `name`, `description`, `goals`, `readme` are first-class project doc fields. | ✅ schema; both native (`/mcp` `create_project` / `update_project`) and stdio wrapper update them |
| R-4.2 | Markdown rendered server-side via Markdig with HTML sanitisation. | ✅ `MarkdownRenderer` / `<MarkdownContent>` |
| R-4.3 | Typed comments: `Note`, `Decision`, `Question`, `Blocked`, `Handoff`, `Verification` + system types. | ✅ `AllowedUserCommentTypes` enforces the user/system split |
| R-4.4 | Acceptance criteria are first-class checklist items. | ✅ |
| R-4.5 | Activity records both a structured `BeforeJson`/`AfterJson` snapshot and a readable `Message`. | ✅ |
| R-4.6 | Adding a `Decision` or `Handoff` comment is one MCP call. | ✅ `add_task_comment` |

### C-5. Be self-describing

| # | Requirement | Status |
|---|---|---|
| R-5.1 | OpenAPI document covering every endpoint. | ✅ `/openapi/v1.json`; `/openapi.json` 302s to it |
| R-5.2 | Response types are records, not anonymous shapes. | ❌ ~25 anonymous shapes inline in `ApiEndpoints.cs` |
| R-5.3 | Each MCP tool has a rich description. | ✅ native tool descriptions are detailed; wrapper's are terser |
| R-5.4 | `docs/requirements.md` lists every endpoint, regenerated from OpenAPI. | ⚠️ hand-maintained; drifts |
| R-5.5 | Uniform error shape `{ message, errors?, details? }`. | ⚠️ mostly; some endpoints add ad-hoc fields |

### C-6. Be operationally simple

| # | Requirement | Status |
|---|---|---|
| R-6.1 | Zero setup: `dotnet run` produces a working app with seed data. | ✅ |
| R-6.2 | Single SQLite file; portable; no Docker. | ✅ |
| R-6.3 | A smoke suite runs in under 60 seconds. | ✅ `smoke-api.ps1` |
| R-6.4 | Schema evolves via EF Core migrations. | ❌ `EnsureCreated()` + `SchemaPatcher` (#86) |
| R-6.5 | A cross-platform Node smoke script for the API. | ❌ PowerShell only |
| R-6.6 | CI runs build + test on every PR. | GitHub Actions job `build-and-test` (`.github/workflows/ci.yml`). Local `scripts/verify.ps1` remains the pre-push gate. See [`CONTRIBUTING.md`](../CONTRIBUTING.md). |

### C-7. Be honest about the audit trail

| # | Requirement | Status |
|---|---|---|
| R-7.1 | The audit log is the single source of truth for "what changed when". | ⚠️ true for tasks + ideas; not yet a whole-graph guarantee (#149) |
| R-7.2 | UI and API mutations produce identical activity events. | ✅ for the entities the service layer owns (#88 closed) |
| R-7.3 | The audit log survives entity deletion. | ✅ `ActivityEvent` deliberately ignores the project FK (#85) |

---

## Known gaps

Ranked by how much they hurt an agent consuming this system.

| Gap | Issue | Effect on agents |
|---|---|---|
| Audit covers only tasks + ideas | [#149](https://github.com/joelfuller2016/KanbanFlow-v2/issues/149) | A feature rename or a deleted acceptance criterion leaves no trace; agents reading history see a partial past |
| Native/wrapper MCP divergence | [#231](https://github.com/joelfuller2016/KanbanFlow-v2/issues/231) | Narrowed (`create_project`, `update_project`, `get_step_context`, `approve_task_plan`, `query_tasks`, `get_active_work`, `assign_task`, acceptance criteria, and workspaces now exist on both); feature updates, legacy subtasks, dependencies, `reassign_task`, and requirements remain partial |
| REST edge re-declares service-layer policy | [#302](https://github.com/joelfuller2016/KanbanFlow-v2/issues/302) | Comment-type policy, dead `isBlocked` fields, and actor/author collapse differ between surfaces |
| Repo link metadata & compatibility markers on `Project` | [#237](https://github.com/joelfuller2016/KanbanFlow-v2/issues/237) | Mitigated: `Project` now exposes explicit `RepositoryName` & `RepositoryUrl` columns (`KF-17`), while GitHub sync retains the immutable `<!-- github-node: R_… -->` marker as its primary identity key and `<!-- github: owner/repo -->` as compatibility metadata |
| Unbounded list endpoints | R-1.4 | A several-hundred-task board returns everything, every time (`GET /api/tasks` now paginates via `limit` & `offset`) |
| No comment/requirement full-text search endpoint | R-1.5 | Cross-project & per-project task search is served by `GET /api/tasks?q=` and MCP `query_tasks`; full-text search across requirements/comments remains unimplemented |
| Anonymous response shapes | R-5.2 | The OpenAPI document under-describes responses |
| `EnsureCreated()` + hand-rolled patchers | [#86](https://github.com/joelfuller2016/KanbanFlow-v2/issues/86) | Schema changes are additive (`SchemaPatcher`); no migration history |

---

## Related docs

- [`README.md`](../README.md) — product view, GitHub sync, runbook
- [`docs/TASK-READINESS.md`](TASK-READINESS.md) — Impact, Effort, Plan-to-Criteria linkage, `ReadinessPolicy` gates & overrides
- [`docs/USER-GUIDE.md`](USER-GUIDE.md) — UI, Company portfolio grouping, File-Explorer subtasks, Wiki & exports
- [`docs/PROJECT-PLAN-AND-TASKS-GUIDE.md`](PROJECT-PLAN-AND-TASKS-GUIDE.md) — plan design & task/subtask authoring templates
- [`docs/GITHUB-SYNC.md`](GITHUB-SYNC.md) — full sync semantics
- [`docs/BACKLOG.md`](BACKLOG.md) — the generated log book
- [`docs/requirements.md`](requirements.md) — original v1 requirements, partly superseded here
- [`docs/native-mcp-notes.md`](native-mcp-notes.md) — native MCP implementation notes
- [`CONTRIBUTING.md`](../CONTRIBUTING.md) — local gate, GitHub Actions `build-and-test`, and Linux test exclusions
- [`docs/ci-without-actions.md`](ci-without-actions.md) — local and scheduled verify / PR / master-health scripts
- [`docs/ai-briefing-schema.md`](ai-briefing-schema.md) — the agent briefing payload shape
- [`docs/issue-quality-checklist.md`](issue-quality-checklist.md) — what a well-formed issue contains
- [`docs/test-cases/`](test-cases/) — feature-level test contracts and commit-pinned execution evidence
- [`.claude/skills/kanban-portfolio/reference/mapping.md`](../.claude/skills/kanban-portfolio/reference/mapping.md) — GitHub → board mapping, in full
