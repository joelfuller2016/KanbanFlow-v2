# KanbanFlow User Guide — How the Application Works in Detail

KanbanFlow is a SQLite-backed visual project hub, documentation wiki, visual idea workspace, request-workflow manager, and AI knowledge-graph server running live on Heystack (`https://kanbanflow.heystack.studio`) with isolated local instances (`http://127.0.0.1:5123`) reserved for development and testing.

Every feature in KanbanFlow reads and writes one shared SQLite graph through four unified surfaces:

| Surface | Address / Entrypoint | Designed For |
|---|---|---|
| **Web UI (Blazor Server)** | `https://kanbanflow.heystack.studio` (or local `http://127.0.0.1:5123`) | Portfolio company grouping, interactive board, readiness indicators, file-explorer subtasks, documentation wiki, visual canvas workspaces, memory graph, and VP plan exports |
| **REST Minimal API** | `/api/*` and `/openapi/v1.json` | Fleet queries, readiness enforcement, automation scripts, portfolio sync, and HTTP integrations |
| **Native HTTP MCP** | `POST /mcp` | Direct in-process Model Context Protocol clients with zero HTTP hop |
| **Stdio Node MCP Wrapper** | `node scripts/mcp-server.mjs` | Local CLI/IDE MCP hosts communicating over JSON-RPC stdio |

---

## Contents

1. [Navigation, Portfolio Home & UI Routes](#1-navigation-portfolio-home--ui-routes)
2. [Project Workspace & Collapsible 3-Pane Layout](#2-project-workspace--collapsible-3-pane-layout)
3. [Kanban Board Visual Language & Filtering](#3-kanban-board-visual-language--filtering)
4. [Execution Completion Order vs. Board Sort Order](#4-execution-completion-order-vs-board-sort-order)
5. [Task Detail Panel & File-Explorer Subtasks / Folder Tree](#5-task-detail-panel--file-explorer-subtasks--folder-tree)
6. [Readiness, Acceptance Criteria, Assignment, Active Work & Audit Trail](#6-readiness-acceptance-criteria-assignment-active-work--audit-trail)
7. [Project Documentation Wiki](#7-project-documentation-wiki)
8. [Executive & Technical Project Plan Export](#8-executive--technical-project-plan-export)
9. [Ideas, Visual Workspaces, Request Workflows, External Sync & Memory](#9-ideas-visual-workspaces-request-workflows-external-sync--memory)
10. [Built-in MCP Documentation Section](#10-built-in-mcp-documentation-section)
11. [Project Mail: Email Accounts, Sync & Import](#11-project-mail-email-accounts-sync--import)
12. [The Communication View](#12-the-communication-view)
13. [AI Reading of Mail](#13-ai-reading-of-mail)
14. [People & Companies: the Directory from the Mail](#14-people--companies-the-directory-from-the-mail)
15. [Opening Files Inside KanbanFlow (File Viewer)](#15-opening-files-inside-kanbanflow-file-viewer)
16. [The Files Workspace](#16-the-files-workspace)

---

## 1. Navigation, Portfolio Home & UI Routes

| Route | Component | Purpose |
|---|---|---|
| `/` | `Home.razor` | Company-grouped portfolio home with uniform project cards, inline quick-configuration overlays, completion %, active claims, next recommended task, and project creation |
| **`/project/{id}`** | `ProjectView.razor` | Main project workspace defaulting to `?view=board`, displaying the top **Velocity & Timeline Ribbon** across all tabs |
| `/fleet` | `FleetOverview.razor` + `FleetOverviewPanel.razor` | Cross-project Fleet overview of live PCs, online/offline counts, assigned projects, and links to each project's Fleet view |
| `/project/{id}?view=fleet` | `ProjectView.razor` + `FleetBoardDashboard.razor` | Rooms-style Fleet board of flowing work tiles, org chart, and live bot previews |
| `/project/{id}?view=timeline` | `ProjectView.razor` + `ProjectTimelineView.razor` | Story Points sizing matrix (min 3), measured vs. target developer velocity controls, SVG burndown/forecast & daily velocity charts, and sequential phase windows |
| `/project/{id}?view=calendar` | `ProjectView.razor` + `ProjectCalendarView.razor` | Hybrid **Gantt Calendar** split screen and **Month Grid** showing tasks, automatic US Federal Holiday blocking, full/partial Time Off entries, and adjustable Working Hours per day |
| `/project/{id}?view=docs&doc={docId}` | `ProjectView.razor` + `ProjectDocsWiki.razor` | Project Documentation Wiki with nested folders, outline docs, and safe local asset rendering |
| `/ideas` | `IdeaGallery.razor` | Visual gallery of pre-project ideas and interactive whiteboard canvases |
| `/ideas/board` | `Ideas.razor` | Status-column Kanban board for triaging ideas before promoting them into Projects |
| `/ideas/workspace/{Kind}/{SourceId}` | `IdeaWorkspace.razor` | Persistent visual canvas (`Idea` or `Project`) with components, placements, connectors, checkpoints, and plan publication |
| `/memory` | `MemoryMap.razor` | Read-only Decision & Memory Map visualizing the knowledge graph (`900` source cap; UI renders up to `80` nodes / `320` edges) |
| `/people` | `People.razor` | Everyone in the stored mail, with suggestions waiting for review and **Match stored mail** (KF-39) |
| `/people/{id}` | `PersonProfile.razor` | One person: confirm, rename, merge, split, project ties, and a timeline of their mail |
| `/companies` | `Companies.razor` | The companies of the work domains in the mail, and companies that projects name but the directory lacks |
| `/companies/{id}` | `CompanyProfile.razor` | One company: confirm, rename, domains, merge, split, its people, project ties, and a timeline of their mail |
| **`/settings`** | `Settings.razor` | Runtime database diagnostics, LLM/embedding self-tests, and in-app test runner |

### Portfolio Home (`/`): Company Grouping, Uniform Cards & Quick Configure

- **Company Grouping & Filter Pills (`KF-23`)**: Assign `Project.Company` (up to 120 chars) to organize boards by organization (`Home.razor`, `ProjectCompanyHelper`):
  - Toggle between **`Grouped by company`** (collapsible alphabetical sections with project counts and `completed/total` rollup; **`Unassigned`** placed last) and **`All projects`**.
  - Filter with pill chips (**`All`**, each normalized company with count, and **`Unassigned`**) persisted in `localStorage` and combined cleanly with the search box.
- **Uniform Fixed-Height Project Cards (`KF-24`)**: Cards render in a uniform `auto-fill` grid with aligned headers, repository links, progress bars, recommended `Next` task pills, activity recency, active worker claim chips, and footer **Open** buttons.
- **Inline Quick-Configuration Overlay (`KF-25`)**: Click the gear icon on any card to configure **`Company`**, **`Repository`** (`RepositoryName` / `RepositoryUrl`), **`Velocity (SP/d)`**, **`Weekends`**, and **`Exclude US holidays`** directly on the card without leaving the portfolio grid (click **`More…`** to jump to the full **Edit Project** dialog for README, Goals, **Definition of Ready Policy**, System Map Studio, or Sync settings).

---

## 2. Project Workspace & Collapsible 3-Pane Layout

Opening `/project/{id}` presents a collapsible desktop-first workspace so the active board or documentation canvas retains maximum screen width:

- **Primary Left Rail (`NavMenu`)**: Quick links to Home (`/`), Fleet (`/fleet`), Ideas (`/ideas`), Memory Map (`/memory`), People (`/people`, with a tab for Companies), and Settings (`/settings`).
- **Collapsible Sticky Project Outline (`ProjectOutline`)**:
  - **Sticky collapsible header**: Toggle control hides or restores the upper toolbar (`Phases | Tasks | Steps` toggles, Back/Forward outline history, `Order | Board` sequence switch, `Add Feature / Task`, and `Export`) while the scrollable outline stays pinned on the left.
  - **Hierarchy Level Toggles (`Phases`, `Tasks`, `Steps`)**:
    - Toggle **Phases** to expand or collapse all workstreams/phases to top level.
    - Toggle **Tasks** to focus cleanly on phases vs. milestone cards.
    - Toggle **Steps** to expand or collapse nested subtasks beneath tasks.
  - **Hierarchy Hover Feedback**: Hovering any Phase, Task, or Step in the outline highlights the entire parent chain in the outline without duplicate hover cards, increases the shadow and border thickness on the matching board card, and hovering a step inside a task popup highlights both the card and that step.
  - Clicking **`‹‹`** collapses the entire outline pane; state persists in `localStorage`.
- **Collapsible Secondary Header Menu**: Top controls (view switch `Board | Timeline | Calendar | Docs`, board filter bar, `Subtasks (N)` toggle, Project Settings, External Sync, Export Plan, Requirements, Requests, and AI Tools) tuck cleanly into a toggleable secondary drawer (`project-header-menu`) so the Kanban columns remain front and center.
- **Top Project Repository Banner**: When `RepositoryName` / `RepositoryUrl` (or external sync repository settings) are set, a clean clickable repository strip renders across the top of the project page alongside **Project Settings** and Home project cards (`ProjectRepositoryHelper`).
- **Always-Visible Top Velocity & Timeline Ribbon**: Displays dynamic Story Points completed vs. total, remaining points, active developer velocity (`pts/day` and active working hours/day, showing `Measured`, `Planned`, or `Baseline`), estimated workdays remaining, projected finish date, and 1-click jumps to **`Calendar →`** (`?view=calendar`) and **`Timeline & Velocity →`** (`?view=timeline`) directly above the main workspace.

---

## 3. Kanban Board Visual Language & Filtering

The Kanban board maps directly to the five persisted `WorkStatus` columns: **`Backlog` → `Todo` → `InProgress` → `Review` → `Done`**.

### Card Visual Rules

Every card (`KanbanCard`) uses a strict visual code so managers and engineers can read status, phase ownership, execution sequence, and severity at a glance:

| Visual Element | Meaning | Color / Placement Rule |
|---|---|---|
| **Left / Outer Border Color** | Parent **Phase / Feature** | Deterministically assigned per Phase across both Outline and Board |
| **Top-Left Pill (`#1`, `#2`, …)** | Global **Execution Step Rank** | Derived from `CompletionOrder` and dependency topological order across top-level tasks |
| **Top-Right Pill** | **Severity / Priority** | Strict color discipline: **`Critical` = Red ONLY**, **`High` = Yellow**, **`Medium` = Blue**, **`Low` = Gray**; all other badges remain neutral |
| **Bottom Card Story Points Pill (`X pts` / `Unest.`)** | **Story Points Estimate** | Neutral pill showing explicit `X pts` (rolled up automatically from nested subtasks when present, zero double-counting) or **`Unest.`** when unestimated (velocity forecasts use a `3`-pt baseline) |
| **Type Pill (`Bug`, `Task`, ...)** | **Card type** | Neutral pill in front of the phase name; hidden when the card has no type. Choose it with the **Card type** dropdown in the add dialog, the edit dialog or the task panel's **Details** |
| **Readiness Pill (`Ready` / `Needs Approval` / `X/4 Ready`)** | **Definition of Ready** | Shown on `Backlog` and `Todo` cards when the project's `ReadinessPolicy` is `Warn`, `Enforce`, or `EnforceWithApproval` (hover tooltip lists missing checks) |
| **Neutral Subtask Parent Pill (`↳ Parent Name`)** | Parent task context | Shown when **`Subtasks (N)`** toggle is enabled to inspect nested child tasks on the board |

> **Definition-of-Ready Drag Alert:** Under `Enforce` or `EnforceWithApproval`, dragging an unready card into `InProgress` from any other column cancels the move and shows a red alert banner at the top of the board with an **`Open Task`** button so you can fill missing fields or enter an audited override reason.

### URL-Persisted Filtering & Default Board Declutter

- **Default Subtask Declutter**: Nested child tasks (`ParentTaskId != null`) live inside their parent task's File-Explorer folder and are hidden off the main board by default. Click the header **`Subtasks (N)`** toggle (or append `?showSubtasks=true`) to display all nested tasks directly on the columns. A nested card stays visible when that toggle is off only while it is active Fleet work: Queued, Building, Review, QA, Deploy, or a live lease. Done nested cards stay hidden.
- **Persistent Filter Query String**: Text search (`q`), `priority`, `assignee`, `claimedBy`, `hideDone`, and `showSubtasks` combine with AND semantics and persist in the URL (`?q=&priority=&assignee=&claimedBy=&hideDone=&showSubtasks=true`) so filtered views survive reloads and can be shared as links.
- **Filter-Safe Drag-and-Drop**: Dragging a card onto a column resolves placement against the next *visible* task's persisted ID (`beforeTaskId`), never a rendered DOM array index—so reordering while filtered never corrupts hidden cards' positions.

---

## 4. Execution Completion Order vs. Board Sort Order

KanbanFlow separates **when work should happen** from **where a card sits on a column**:

| Field | Scope | Controlled By | Drives |
|---|---|---|---|
| **`CompletionOrder`** | Whole project execution sequence | `Order` toggle in Outline, `Completion order` numeric field in Task Details, dependency-aware topological fallback | **Outline `Order` view** and **Project Plan Exports** (`order=completion`). Kanban cards show the real card id (`#3617`) in the top-left pill, matching Fleet. |
| **`SortOrder`** | Position within one column or folder | Board card drag-and-drop, Outline `Board` drag-and-drop, File-Explorer drag-and-drop | Vertical card order inside Kanban columns and sibling order inside a parent task folder |

Dragging in **Outline `Order` mode** calls `MoveInOutlineByCompletionOrderAsync`, updating only `CompletionOrder` without disturbing carefully arranged Kanban column positions. Dragging in **Outline `Board` mode** calls `MoveInOutlineAsync`, updating `SortOrder` (and `FeatureId` when moving across phases).

---

## 5. Task Detail Panel & File-Explorer Subtasks / Folder Tree

Clicking any card or outline item opens the half-page / full-page slide-over panel (`TaskDetailPanel`):

- **Breadcrumbs**: When viewing any nested subtask, a folder breadcrumb trail at the top (`📂 Phase Name › Root Task › Subtask › Current Subtask`) lets you jump up to any ancestor in one click.
- **Stretchable Task Panel & Description Borders**: Drag the left edge of the drawer wider/narrower (`task-detail-resize-handle`) or drag the bottom border of the description box taller/shorter (`task-detail-description-resize-handle`) for long specifications (preferences persist in `localStorage`; double-click either handle to reset).
- **Collapsible Summary Bar & Compact Readiness Strip**: Keeps Status, Severity, Phase, Assignee, Active Worker claim pill, Story Points (`X pts`, `X pts · rollup`, or `Unestimated`), Blockers, GitHub link, `Completion order`, and **`Details`** tucked into a compact header bar. Directly below sits a 1-line **Readiness Strip** (`task-detail-readiness-strip`) with clickable check pills (`Impact`, `Plan`, `Effort`, `Acceptance Criteria`, and `Plan Approval` under `EnforceWithApproval`) that jump directly to any missing item.
- **Short Summary (`ExecutiveSummary`, <= 1000 chars)**: Plain-English 1–2 sentence non-technical summary exported ahead of `### Overview` on leadership Project Plan reports.
- **Impact (`<= 2000` chars)**: Explicit statement of who benefits, blast radius, affected systems/users, risk if delayed, and rollback impact (also configurable via **Add Task** -> **Readiness** and **Edit Task**).
- **Description (`### Overview` + `### Technical Details & Workflow`)**: Inline click-to-edit Markdown with split preview and optional `Show full description` expansion for long specs.
- **Paired Plan & Acceptance Criteria Workspace (`Plan`, `AC-1..N`, `PlanReference`)**:
  - **Left pane (`Plan`)**: Markdown execution and verification plan editor with clickable `AC-1`, `AC-2`, … reference chips, `Save Plan`, `Plan updated` timestamp, `Approve Plan` button / `Approved · <Actor>` badge, and advisory **Plan drift detected** alert when completed criteria or `Verification` comments predate the latest plan edit or when `Plan` cites an unknown `AC-N`.
  - **Right pane (`Acceptance criteria`)**: Ordered checklist automatically numbered `AC-1..AC-N`, with hover cross-highlighting back to `Plan`, optional `Re-verify` drift badges, and per-criterion `Plan ref` inputs (`<= 64` chars, e.g., `Step 2`). See [`docs/TASK-READINESS.md`](TASK-READINESS.md) for full readiness rules.
- **Explicit Story Points & Quick-Picks**: Leaf tasks allow `Clear` -> `Unestimated` (in both **Add Task** and **Task Details**) or `3, 5, 8, 13, 21` Fibonacci quick-picks and custom `3..1000` values; parent tasks with child tasks show an automatic rollup pill (`Rolled up from nested subtasks`) without double-counting.
- **Collapsible `Comments & History` (Section & Per-Item)**: Collapse or expand the entire **`Comments & History`** disclosure (`task-comments-toggle`), collapse or expand any individual comment/history entry into a single-line summary preview (`activity-entry-toggle`), or click **`Collapse all`** / **`Expand all`** over the timeline.

### The Always-On Phase-to-Subtasks `Subtasks & Folder` Explorer

Inside **`Subtasks & Folder`**, every task opens onto its **entire Phase hierarchy** &mdash; rooted at the parent **Phase / Feature** folder, flowing down through all sibling top-level tasks and every nested subtask, file attachment, web link, and linked Wiki document so you can orient yourself and click directly to any sibling task, parent task, or nested subtask without leaving the panel:

```text
📚 Phase 2: Staging Cutover [3/8]                                    [+ Task] [Expand all]
 │
 ├── 📂 M-01: Provision Staging Environment [Current] [In Progress] [High]
 │    │   [+ File] [+ Link] [+ Doc]
 │    ├── 📁 Validate network & DNS routes                        [In Progress] [High]  [+] [📎] [🔗] [×]
 │    │    ├── 📁 Confirm TLS certificate chain                     [Done] [Medium]       [+] [📎] [🔗] [×]
 │    │    └── [LINK] Portal Certificate Authority Guide   [LINK]                       [Open link] [×]
 │    ├── 📁 Deploy database schema migration package             [To Do] [High]        [+] [📎] [🔗] [×]
 │    │    └── [PDF] migration-checklist-v2.pdf            [PDF]  184.2 KB       [View] [Open] [Download] [×]
 │    ├── [DOC] Staging Architecture Runbook               [DOC]  Runbook               [Open] [×]
 │    └── [XLSX] environment-settings-matrix.xlsx          [XLSX] 42.6 KB              [View] [Download] [×]
 └── 📁 M-02: Run Post-Deploy Smoke Checks                          [To Do] [Medium]      [+] [📎] [🔗] [×]
```

#### Crisp Color-Coded Icon Legend

- **Phase Root Folder (`--kf-phase-accent` phase border + stacked folder icon, `PHASE`)**: Top-level header for the active task's Phase/Feature (`data-testid="task-folder-phase"`), displaying parent Feature path (if nested), Phase completion count, **`+ Task`** top-level creation, and **`Expand all` / `Collapse all`**.
- **Active Open Task Row (`is-current-task` + `Current` badge)**: Highlighted with a crisp blue accent border so you always know where the open drawer sits inside the Phase flow, with inline **`+ File`**, **`+ Link`**, and **`+ Doc`** controls tucked right below it.
- **Top-Level Task Folder (`#d97706` amber folder)**: Open/closed golden folder representing each top-level task inside the Phase—clicking its title navigates the drawer straight to that task while preserving your expanded explorer view.
- **Subtask Folder (`#2563eb` blue, or `#16a34a` green when `Done`)**: Closed or open folder icon when a subtask contains child tasks, attachments, links, or docs.
- **Leaf Subtask**: Clean subtask folder icon for actionable terminal steps that do not yet hold nested contents.
- **Documentation Page (`#6366f1` indigo + `DOC` badge)**: Linked page in the Project Documentation Wiki—clicking **Open** jumps straight to `/project/{id}?view=docs&doc={docId}`.
- **Web Link (`#0284c7` sky blue chain + `LINK` badge)**: Validated `http://` / `https://` reference attached to any task or subtask folder—opens cleanly in a new tab (`target="_blank"`).
- **Attachment Filetypes (distinct icon + uppercase extension badge)**:
  - **PDF** (`#dc2626` red, `PDF`)
  - **Spreadsheets** (`#16a34a` green, `XLSX` / `XLS` / `CSV` / `ODS`)
  - **Word Documents** (`#2563eb` blue, `DOCX` / `DOC` / `RTF`)
  - **Presentations** (`#ea580c` orange, `PPTX` / `PPT` / `KEY`)
  - **Images** (`#0d9488` teal, `PNG` / `JPG` / `WEBP` — includes compact inline thumbnail preview)
  - **Video & Audio** (`#9333ea` purple `MP4`/`WEBM`, `#db2777` pink `MP3`/`WAV`)
  - **Code & Data** (`#475569` slate, `CS` / `SQL` / `JSON` / `YAML` / `HTML` / `PS1` / `SH`)
  - **Markdown & Text** (`#64748b` slate, `MD` / `TXT` / `LOG`)
  - **Archives** (`#b45309` brown, `ZIP` / `7Z` / `TAR` / `GZ`)
  - **Generic Files** (`#6b7280` neutral gray)

#### 3-Zone File-Manager Drag-and-Drop

Grab any subtask row (using the `⋮⋮` drag handle or anywhere on the row title) and drop it to reorganize your hierarchy like a file manager:

| Drop Zone on Target Row | Visual Indicator | Resulting Action (`PATCH /api/tasks/{id}/move-in-folder`) |
|---|---|---|
| **Top 25% of target row** | Blue top insertion line | Places the dragged subtask immediately **before** the target sibling at the same nesting level |
| **Middle 50% of target row** | Blue highlight ring around folder | **Nests** the dragged subtask **inside** the target subtask folder (and auto-expands it) |
| **Bottom 25% of target row** | Blue bottom insertion line | Places the dragged subtask immediately **after** the target sibling at the same nesting level |
| **Phase Root Folder Header** | Dashed blue highlight box | Promotes any nested subtask directly back to a **top-level task inside the Phase** (`parentTaskId: null`) |

> Cycle protection runs in both the browser and the server transaction (`ProjectGraphDeleter.ValidateParentTaskAsync`), preventing a folder from ever being dropped inside itself or one of its own descendants.

#### Ancestor Folder Inheritance & Legacy Checklist Upgrade

- **Automatic Inheritance**: Files, web links, and linked Wiki documents attached to any parent or grandparent task automatically appear at the top of child subtasks under **Inherited from parent task folders** (`GET /api/tasks/{id}/folder`), labeled by their owning parent folder so teams never duplicate shared reference materials.
- **Direct Folder Actions**: Every subtask row has inline **`+`** (add nested sub-subtask), **`📎`** (upload files up to 25 MB directly into that subtask), **`🔗`** (attach a web link directly into that subtask), and **`×`** (leaf-first delete) buttons alongside its 1-click completion checkbox.
- **Legacy Checklist Upgrade**: Tasks carrying older `Subtask` rows show **`Upgrade N checklist items`**, which atomically converts them into full multi-level `TaskItem` folders via `POST /api/tasks/{id}/promote-subtasks` (`POST /api/projects/{id}/promote-subtasks` converts an entire project at once).

---

## 6. Readiness, Acceptance Criteria, Assignment, Active Work & Audit Trail

- **Card types (`Project.CardTypes`)**: Each project defines the choices in its cards' **Card type** dropdown under **Project Settings → Card types**, one per line, in dropdown order (up to 30 names of 40 characters). A project that has not defined any offers `Task`, `Bug`, `Enhancement` and `Chore`; clearing the box returns to those. A card keeps a type that is removed from the list until someone changes it. REST and MCP use `cardTypes` on projects and `cardType` on tasks, and refuse a type that is not on the project's list.
- **Definition of Ready (`Project.ReadinessPolicy`)**: Configurable per project as `Off` (default on migrated pre-existing SQLite databases), `Warn` (default on newly created projects), `Enforce`, or `EnforceWithApproval`. Under enforced policies, moving a task into `InProgress` from any other status across the board, detail panel, REST, or MCP requires `Impact`, `Plan`, explicit `StoryPoints >= 3` (or sized child tree), and `>= 1` `AcceptanceCriterion` (plus `PlanApprovedAt >= PlanUpdatedAt` under `EnforceWithApproval`) or an audited `overrideReason` (`[Readiness Override]` Verification comment + `TaskStartOverridden` activity event). See [Task Readiness Guide](TASK-READINESS.md).
- **Acceptance Criteria (Definition-of-Done Gate)**: Numbered `AC-1..N` checklist items that guard start readiness (`>= 1`) and completion (`Done` refuses unmet criteria unless overridden with an audited `overrideReason` recorded as a `Verification` comment and `TaskDoneOverridden` audit event).
- **Task Assignment & Active Worker Leases (`KF-22`: `Assignee` + `ClaimedBy`)**:
  - `Assignee` tracks durable task ownership; `ClaimedBy` / `ClaimedAt` (`claim_task` / `release_task`, 24-hour TTL by default) tracks who (person or AI agent) is actively working right now. Claiming an unassigned task automatically populates `Assignee` while leaving pre-existing assignees untouched unless `assignToActor: true` is passed.
  - **`Assign & Start Work`** (in `TaskDetailPanel`, `PATCH /api/tasks/{id}/assignee`, and MCP `assign_task`) atomically sets assignee, acquires a claim (`claim: true`), and moves `Backlog`/`Todo` to `InProgress` (`startWork: true`) subject to the Definition-of-Ready gate.
- **Fleet overview (`/fleet`)**: Lists every known PC and VM across projects, with online/offline counts and links to each assigned project's `/project/{id}?view=fleet` page. Organization names appear on those project links when the project has one. The same open board access as the rest of the UI applies.
- **Fleet dashboard (`/project/{id}?view=fleet`)**: Opens on the Rooms-style board: Queued, Building, Review, QA, Deploy and Done columns of flowing tiles, a Goal / Memory / Working here sidebar, an Org chart toggle for PC → bots → work, and a live preview strip. The Fleet board shows only cards in the pipeline: queue items, plus cards with an active lease, dispatch, or running lane. Every other project card stays on the Kanban board. Queued holds build-stage queue items in queue order, with drag or Up/Down reorder and Remove on the tile. Building holds dispatched or leased build work, including running lanes whose cards were not queued. Unlinked PR lanes stay in Building with **Link to card**. Review, QA and Deploy follow the queue stage and the handoff pipeline. A leased or dispatched card with an open PR or InReview status still maps to Review when the queue stage is not set. Done shows cards completed in the last 24 hours. **Needs you** is a red flag on the tile (blocked, decision needed, or QA failed) and a filter chip, not a column. The banner reads **Bots only work queued cards · N queued · N building · N idle bots**, plus the build-paused note when the review cap applies. **Assign work**, Reassign and Unassign stay on the board. **More** holds the guided five-step setup, compact machine table, Fleet rack, GSD team map, and Requests & plans. The previous rack stays at `?view=fleet&fleetLayout=rack`. Compact stays at `?view=fleet&fleetLayout=compact`; guided stays at `fleetLayout=guided`. PC workers POST `/api/fleet/heartbeat` every 15–30 seconds so CLI worktrees show up even when they were not started by the Fleet daemon. A body with `machineId` such as `pc:Dell` and telemetry still records the PC when `machineName` is omitted. Machine names are matched case-insensitively. Azure VMs refresh every 60 seconds from the configured subscription; a missing Azure CLI or sign-in becomes a warning. Assign a Ready card with **Assign** or `POST /api/fleet/assign`. Explicit PC assignment is refused when that computer is not assigned to the project or has no free `MaxLanes` slot. `MaxLanes` is counted per project: leases on the same machine for other projects do not consume this project's slots. Lane ids stay unique across the whole machine, and a machine still cannot exceed the hard cap of 32 active leases. **Reassign** transfers the current lease to the newly chosen PC and engine. Work cards stay **Working** while lease heartbeats remain fresh, even after several minutes of runtime. If a reserved card's 120-second Fleet lease expires before the worker renews it, the card stays on its PC tile (or Needs attention) as **Waiting** or **Stale** with **Reassign** and **Unassign**. Linked pull requests show `unknown` when the GitHub cache is stale or incomplete. The board then shows one line, `GitHub status unavailable: <reason>`, above the columns. The reason is the cache error, a rate limit, or `GitHub reads are limited to repositories on the server allowlist` when `GitHub:AllowedRepositories` / `KANBANFLOW_GITHUB_ALLOWED_REPOS` does not include that repository. A private repository that GitHub answers with 404 usually means the server token cannot read it. The banner then names `GITHUB_TOKEN` or `gh auth login` and says that token needs repo read access to that `owner/repo`. Token values are never printed. The Fleet board asks GitHub only for pull requests on pipeline cards and running lanes, and reuses cached responses with ETags. The review cap counts queue items in the review or QA stages, plus leased cards that still have an open PR. Old InReview cards with no PR do not count. Queue reads and the review-cap count use the cached pull status only and refresh GitHub in the background, so a cold cache does not block the board. When GitHub status is unavailable, the banner shows `Cap estimate: GitHub unavailable`. Preview thumbnails reload when a worker overwrites the same lane screenshot. A preview box with no image shows the last `terminalTail` lines, otherwise the heartbeat `engineStatus`, otherwise a line such as `Claude running · no card reported · 4s`. The live strip, org chart, and side panels use dark thin scrollbars, and the live strip reserves room so its scrollbar stays off the captions. The org chart opens fitted to the panel width and centered, with each PC's bots in a compact three-column grid; **Fit width**, **−**, and **+** stay pinned above the chart and change the zoom. Later board refreshes keep the org chart scroll position. Preview text wraps at word boundaries; a long unbroken token stays intact and scrolls sideways inside the preview. Preview and heartbeat text is rendered as text, and HTML tags are stripped before a tile title is derived. The header agent and working counts use the same running bots listed under **Working here**, including heartbeat lanes. A lane is idle when it is not one of those running bots. The banner **N queued** count is the Queued column total. Until the live snapshot arrives, the Fleet board shows a loading skeleton instead of zero counts or **Waiting for queue**. The Goal line keeps a URL intact and takes the first sentence or line.
- **Fleet lane rows**: In **Working here**, each PC lists one row per lane: status, lane name, engine, card stage, PR, card and running time. The hub builds a row from the lane's latest `POST /api/fleet/work-preview`. Make the first line of `terminalTail` `<lane> | project <id> | <engine> | PR #<pr> | <branch> | card #<id>`, or end it with `no linked card`, and set `summaryText` to `p<id> <lane> PR #<pr>`. The project part is optional in both, and `PR #<pr>` may be left out when the project is given. A lane appears only on its own project's board. That is the project of its card, else the project it names, else the project of a lease on its slot, else that of a heartbeat card or card assignment for its slot, else the project its PC is enabled for when there is exactly one. A lane with none of these appears on no project board; `/fleet` lists every reporting or running lane once, under the project whose board shows it, or under **No known project**. It combines what the lane's lease, heartbeat, preview and PC inventory know. The engine comes from the first line, or from a live lease, never from the slot name. A lane without a card shows **No card**; if a long tail lost its first line, it shows **Card unknown**. A lease or claim that starts after the report takes over the row, even for the same card, so a reused slot never mixes two runs. A lease counts from its start until it is released or expires, and afterwards gives the slot no card, unless the lane itself named that card. Renewing a lease does not start new work. When a lane says that it stopped after its lease was last renewed, its row and output go, and the lease only keeps the card reserved. Of two leases on one slot only the newest runs there. The other card stays reserved: its tile carries the **Needs you** flag in every column and can be reassigned, on the board and in the rack. The rack shows it on the slot of its lease, or under **Needs attention** while that PC is offline, and does not count it as a slot. A lease that disagrees with the card, project or engine in a newer report is ignored. Running lanes on the same card keep their own rows, each marked **shared card**. The PR is a link only when the lane's current card or its own output gives the URL. The lane's own address comes first: the one in its output, else the one the PC inventory gives for the same slot and number. So a card's link to the same number in another repository never replaces it. A card's link counts when the lane gives only the number, or gives several repositories and the link is one of them. Several repositories without such a link give no link. A row turns amber after 3 minutes without a report, unless a renewed lease or the PC inventory still shows the lane running, and leaves after 10. Older senders without that line still get a row from their lease, inventory lane or PC heartbeat. When a report is late, the PR of its running inventory lane replaces the reported one. A preview whose `capturedAt` is more than 5 minutes ahead of the hub clock is refused with HTTP 422, and the stored preview stays. A preview captured before the stored one never replaces the stored text or image. If it sent a card, that card counts from its own capture time, so previews that arrive late or out of order give the same result. If a sender's clock ran ahead, its previews count from their arrival, and correcting the clock takes effect at once. A preview without `taskId` keeps the last card sent unless a lease, heartbeat or claim gave the slot another card after that, or the text names another card. The lease or heartbeat may use the slot id or the lane's name, and the hub keeps that name while later previews leave it out. Upper and lower case make no difference in machine and lane ids. A PC and a VM of one name are two machines, also when only one of them is online, and a card assigned to that name without `pc:` or `vm:` counts for neither. The PC inventory's PR is shown only when the inventory was taken after the slot got its present card. After `taskId` was sent as null, or after a first line with `no linked card`, an older heartbeat or lease does not bring a card back. A newer heartbeat with a card starts new work, and output from before it goes. A heartbeat that has no card and counts no running process ends the work of the lane it names, or of every lane of the PC when it names none. Only engines whose count was sent are stopped, so leave out a count that was not measured. The same card after such a stop is a new run. A heartbeat with a card but no lane name counts for the only lane that runs on the PC. A first line that names another project than `summaryText` gives only the lane's name. Each slot belongs to one project: that of its report, else its newest lease, else the card of a heartbeat that names the slot, else the newer of its latest card assignment and a preview from the last 10 minutes, else the project its PC is enabled for when there is exactly one. A lane with none of these is on no project board, and neither is an agent process that a PC of several projects only counts. A counted process gets a row once a card is assigned to its slot, for example `codex-1`. A lane uses up a process only of its own engine, as its report or lease states it. A lease, or a card claimed later, replaces a heartbeat for other work on the same slot. A card named only in heartbeat or preview text counts if it exists. A card id that does not exist places nothing on a PC of several projects. Other boards leave out that slot's text, PR, card and worker, also when they only see a process count, and the rack and compact layouts follow the same rules. Heartbeats, previews and claims are compared by the time they describe. A newer heartbeat can take the slot, but it never takes over output captured for another project's card. Of two cards in the same project, the row shows the card, PR and text of the newer one. A heartbeat older than the stored card does not clear it, and a PC heartbeat never clears the card of a VM with the same name. If one lane name fits two slots, the heartbeat or lease card decides which is meant, then the card assignment, then the only slot left. If nothing decides, the lease shows its own worker without output, and neither slot gets its card. Work that takes over a slot under the lane's name still takes that slot. A worker never shows output from another machine. A plain preview that names a card in its text appears only on that card's project, unless its `taskId` matches the slot's current work. For these rows the engine reads **Unknown** unless a lease names it.
- **Fleet runner card and preview reporting**: A running lane shows its card only when the runner reports the card. Send `POST /api/fleet/heartbeat` with `cardId` set to the KanbanFlow task id, `laneId` set to the lane id (for example `T00-claude-1`), `worktreeBranch` to its Git branch, and `engineStatus` for the preview fallback. A runner that sends no `laneId` can put the lane id in `worktreeBranch` instead. Use the same lane id in every call. To take the card, call `POST /api/fleet/assign` with `mode` `claim`, plus `taskId`, `machineId`, `engine`, `laneId`, and `actor`. To fill the preview image or terminal text, call `POST /api/fleet/work-preview` with the same `machineId` and `laneId`, and include `terminalTail` when there is no screenshot. Both endpoints read the body as UTF-8 and keep the submitted text. The Fleet board repairs common mojibake such as `ΓÇô` or `â€“` back to an en dash when it shows that text. A lane that is running without those fields stays on a **Working · card unknown** tile with the setup hint **Runner isn't reporting its card. See setup**, which opens the guided Fleet setup at `?view=fleet&fleetLayout=guided`. When a running lane has no current lease or assignment, the board reads `card #NNNN` from the latest heartbeat `engineStatus` or preview text, including a runner line such as `nightclaude7444d | claude | PR #7444 | fix/... | card #3552`, and links the last named card that belongs to the project. A current lease, heartbeat `cardId`, or assignment still wins over an older preview card. When a running lane has no Project 10 card but its heartbeat or preview names a pull request or branch, the board draws a Building tile titled `PR #7473 · <branch>` (or the branch alone), shows that lane preview, and offers **Link to card**, which opens Assign and claims the chosen Ready card onto that same lane. When two or more lanes report the same card, the board keeps one tile with stacked lane chips and a tab for each lane preview, and the org chart shows that card under every reporting bot.
- **Fleet computers and multi-project assignment**: Open a project's **Fleet** view to see each known PC or VM, its online status, active lanes, and project chips. Use **Assign projects** to attach that computer to one or more projects, set a lane cap and priority, choose Claude and/or Codex, and enable or disable the assignment. The same registry is available to GSD through `GET /api/fleet/live` and `GET/PUT /api/fleet/assignments`. Existing Project 51 station settings are copied into this registry on upgrade.
- **Worker leases**: `POST /api/tasks/{id}/lease` with `{ "actor", "logLines"? }` grants a 10-minute lease on a Ready/Todo card. The start transition and lease write re-check the card status in the same transaction, so a card moved to Review or Done after the claim is not reopened or leased. Workers renew with `/lease/heartbeat` every 30 seconds. Expired leases return the card to Todo for up to two retries, then set `workerBlocked` and attach the retained worker log. `/lease/failure` keeps the last 30 log lines intact. Task activity records whether a worker log is present, its line count, and a SHA-256 digest, not the log body. Recovery re-checks the lease inside a write transaction so a newer claim is left alone. Worker-blocked cards stay out of `next-tasks` and MCP `get_next_tasks` until an operator clears the block with **Clear worker block**, `POST /api/tasks/{id}/lease/unblock`, or MCP `unblock_worker_card`. Existing 24-hour claims are unchanged unless a worker lease is active. Ordinary claim and release clear `leaseExpiresAt`. Moving a leased card to Review or Done also clears `leaseExpiresAt`, and stall recovery does not treat finished work as a missed heartbeat.
- **Fleet shared memory, lane handoffs and card leases**: Claude, Codex and GSD lanes share project notes through `GET/POST /api/projects/{projectId}/memory` and MCP `list_project_memory` / `create_project_memory`. Before taking over a card, read `GET /api/tasks/{taskId}/handoffs` (or `list_task_handoffs`); writing a handoff can attach GitHub PR and issue URLs to the card. Acquire a timed lease with `POST /api/tasks/{taskId}/lease` and a `{ "machineId", "laneId" }` body, renew it with `/lease/heartbeat`, and release it with `DELETE`. Another lane's fresh lease returns HTTP 409. Missed heartbeats expire the lease; a heartbeat with `rateLimited: true` releases it immediately so another lane can fail over. Active leases appear on `GET /api/fleet/live`. The same POST routes also accept the worker-lease `{ "actor" }` body.
- **Cached GitHub reads**: PC workers should call `/api/github/{owner}/{repo}/reads` (or `/pulls`, `/checks`, `/path-locks`) instead of GitHub. KanbanFlow caches those reads for 60 seconds, follows GitHub pagination for pulls, checks and files, coalesces concurrent refreshes, and reports `cache.stale` when a refresh fails, returns a partial snapshot, or hits the pagination safety cap. Single-PR reads used by the Fleet board send `If-None-Match` and keep the cached body on HTTP 304. After a failed or incomplete refresh, the retained snapshot is served without retrying GitHub until a 60-second backoff expires. Cache expiry and that backoff start when the refresh finishes. A GitHub rate-limit response, including a 403 without `Retry-After`, stops the remaining reads and waits for `Retry-After`, `X-RateLimit-Reset`, or 60 seconds. A non-rate-limit permission error stops the remaining component reads immediately, and three consecutive component errors also stop the loop. Path locks keep the full file path, and pagination follows the raw GitHub page length. Only repositories listed in `GitHub:AllowedRepositories` or `KANBANFLOW_GITHUB_ALLOWED_REPOS` can be read; any other repository returns 403. Reads use `GITHUB_TOKEN` when it is set, otherwise `gh auth token`. A private repository returns GitHub 404 when that credential is missing or lacks repo read access. The Fleet board banner says which setting to fix and never prints the token.
- **Orchestrating the fleet**: Bots only work cards the owner queues. They do not pull from the whole project backlog. On the Kanban board, select one card or many (Shift-click for a range) and use **Queue N for Fleet**, choose **Queue for Fleet** on a card menu, or click the **Queue for Fleet** button in the bottom-right corner of a card. A card queued for **build** needs a brief first: goal, files to touch, test, and done-when. Open the card and use **Fleet brief & handoff**, or fill the prompt that appears when **Queue for Fleet** finds a missing brief. Queued cards show **Queued #n** on that button; clicking it again offers **Remove from queue**. The bottom-left chip shows Fleet status: **Queued #n**, **Dispatched · bot**, **Building · bot**, **Review**, **QA**, **Awaiting deploy**, or **Done**. Clicking the chip opens `/project/{id}?view=fleet&card={cardId}`, which scrolls to, highlights, and focuses that card's tile, or the Queued tile when the card is only queued. The board loads queue, lease and heartbeat status for the project in one call. The Queued column replaces the old sidebar Queue panel. Queued tiles show the card number, linked to the card, beside the queue position. The Goal line strips HTML comments and tags before it takes the first sentence or line, so a leading `<!-- kanbanflow-sync -->` marker does not become the goal, and a URL such as `https://github.com/owner/repo` stays intact. The Queued badge tooltip shows the current queue or lease state, not the last status note. A card with no Fleet milestones still shows the summary header `No bot updates yet · 0 of 0 done`. Opening Fleet on a large project leaves the outline collapsed and draws the board from local queue data first, then fills pull-request status. Idle lanes say **Waiting for queue**. If no PC is assigned, the Fleet banner reads **No PC assigned to this project**. Each project defaults to queue-only mode: `POST /api/fleet/assign` with `mode` `claim` rejects a card that is not queued unless the owner assigns it explicitly (`ownerAssigned: true`, or `mode` `assign`). Turn queue-only off with `PUT /api/projects/{projectId}/fleet-queue/settings` `{ "queueOnly": false }`. Queue items carry `stage` (`build|review|qa|deploy`, default `build`), `role` (`dev|reviewer|qa|deployer`, default `dev`), and optional `handoffId`. A queued card then walks **Build → Review → QA → Deploy → Done**. When a stage completes, the card is enqueued at the top of the next role's queue. Each project also has `maxInReview` (default 20). The cap counts fleet pipeline items in the review or QA stages, plus leased cards that still have an open PR. It does not count every InReview card on the project. When that count is at or above the cap, the Fleet Queue banner reads **Build paused: N in review (limit 20). Bots pick up review/QA first.** Change the cap with `PUT /api/projects/{projectId}/fleet-queue/settings` `{ "maxInReview": 20 }`. Set the project default repository and branch with `{ "repositoryName": "owner/name", "defaultBranch": "master" }`. That write is audited. If those settings are empty, Fleet resolves the default from the project's repository URL or GitHub sync identity. Startup does not seed a repository by project id. A card whose code lives in another repo can set `PUT /api/tasks/{taskId}/repository` `{ "repository": "owner/name" }`, or include a `repo:owner/name` token in the description.
- **Fleet handoff pipeline**: Before a lane can release a pipeline card or advance its stage, it POSTs a handoff packet: PR URL, branch, worktree path, `machineId`, summary, tests run with results, what's left, risks, how to verify, and an optional https Drive notes link. Without that packet and a PR link, the card cannot move to Review, including by `PUT /api/tasks/{id}` with `status: Review`. The packet is expandable on the card and on the Fleet tile. Review requires a recorded Codex or other review; a `changes` verdict sends the card back to Build with the notes. QA runs on **TEST** only: a failure returns the card to Build with findings, a pass advances. Deploy requires the owner's **Approve deploy** button on the card. Bots cannot self-approve, and the approval is audited. A pipeline card cannot be marked Done, including by status PATCH, `PUT /api/tasks/{id}`, or a board drag, until review is approved, QA has passed on TEST, and the owner has approved deploy; the move is blocked with that reason and cleanup is not emitted. `POST /api/fleet/cards/{id}/advance` checks those Done gates and any unchecked acceptance criteria before it releases the deploy lease, so a rejected completion leaves the dispatch in place. `next` prefers the machine named on the packet while that machine is online, not disk-low, still assigned to the project, and able to run the card. If that machine is no longer eligible, any eligible machine may take the card. A heartbeat with `freeDiskGiB` under 5, or `diskLow: true`, marks the machine disk-low: it stops receiving new cards, and the Fleet board flags it. On Done, `GET /api/fleet/cleanup?machineId=` lists worktrees and branches that machine should remove. The board and card chips read one project snapshot from `GET /api/fleet/pipeline?projectId=`: each pipeline card with `stage` (`build|review|qa|deploy|done`), queue `status`, `lane`, `prUrl`, `needsOwner` when the card is blocked, QA failed, or deploy approval is pending, and `lastStatus` for the chip tooltip. The card shows a summary header (stage, status, Completed x of y, last update, PR and packet links) and a Fleet activity timeline of milestones only: queued, claimed, PR opened, pushed commits (collapsed after 3), handoff packet, review result, QA pass/fail, deploy approved or deployed, requeued or lease expired, and cleanup done. Routine 45s heartbeats are not logged. Bot text is stored and rendered as plain text.
- **Fleet runner contract (`POST /api/fleet/next`)**: A runner asks for the next queued card instead of claiming from the backlog. Send `machineId`, `laneId`, and `engine`. Optional `role` defaults to `dev`, so a QA bot must send `"role":"qa"` to receive QA items. Optional `stage` and `projectId` narrow the match. The call atomically takes the top matching queued card that the requesting machine can run, using the same capability and squad-role checks as lease acquire, and claims it through the existing assign path. HTTP 204 means nothing matched; the bot stays idle. Every 204 includes header `X-Fleet-Queue-Reason` with `machine-not-assigned`, `queue-empty`, `build-capped`, `engine-mismatch`, `role-mismatch`, `disk-low`, or `no-match`. A 200 response includes the claim plus `title`, `description`, `brief` (null until a Fleet card brief exists), `stage`, `role`, `handoffId`, `repository` (`owner/name`), and `defaultBranch`. When the pipeline review/QA backlog is at the cap, `next` skips `stage=build` items and still hands out review, QA, and deploy items. Queue `target.engine` accepts `claude`, `codex`, `agy`, or `gsd`, matching `/api/fleet/next`. Fetch the brief and latest packet with `GET /api/fleet/cards/{id}/brief` instead of cloning the board. At each milestone, post one status check-in with `POST /api/fleet/cards/{id}/update`. Required fields are `laneId` and `note` (plain text, up to 500 characters). `actor` is optional and defaults to `laneId`. `checklist`, `commits`, `prUrl`, and `machineId` are optional. A checklist tick names an existing done-when item by `index` or `text`. A lane may post one update per minute; HTTP 429 means wait. The exact JSON contract is in `docs/fleet-api.md`. Read the card timeline with `GET /api/fleet/cards/{id}/activity`. After removing worktrees, `POST /api/fleet/cleanup?machineId=` marks cleanup done. When the lease is released, including `DELETE /api/tasks/{id}/lease?machineId=&laneId=`, the outgoing lane's task claim is cleared. A pipeline card advances only when the current stage has a completed handoff packet and the later stage gates pass. A release without that packet, or with `reason=failed` or `reason=rollback`, returns the queue item to queued for retry and restores the card's previous board status. A card that was already In Progress when it was queued returns to Todo, so the Kanban column and the fleet chip both show it as queued. The same requeue and status restore happen when the lease expires. Release validation failures return JSON 4xx, never 405. A `packet: true` post to `/api/tasks/{taskId}/handoffs` uses the same pipeline packet path as `/api/fleet/cards/{id}/handoff`. If a claim fails readiness or a dependency check and rolls back, the card returns to the queue at its original position. If the lease expires without completing, the card returns to the top of the queue and the expired lane's task claim is cleared so another lane can take it. A newer holder's claim is left in place. When the owner moves a dispatched card to another lane, the queue item stays dispatched and points at the new lane and lease. Reconciliation also retires a still-queued build item whose card has already reached Review or Done.

```bash
# Save the build brief, then queue the card
curl -s -X PUT "$KANBANFLOW_API_URL/api/fleet/cards/1816/brief" \
  -H "Content-Type: application/json" \
  -d '{"goal":"Ship the card","filesToTouch":"src/KanbanFlow/Services/","testPlan":"dotnet test","doneWhen":"Gate is green","actor":"owner"}'
curl -s -X POST "$KANBANFLOW_API_URL/api/projects/10/fleet-queue" \
  -H "Content-Type: application/json" \
  -d '{"taskIds":[1816,1817],"queuedBy":"owner","target":{"engine":"codex"}}'

# Runner: fetch brief + packet, take the next matching card, or wait on 204
curl -s "$KANBANFLOW_API_URL/api/fleet/cards/1816/brief"
curl -s -D - -X POST "$KANBANFLOW_API_URL/api/fleet/next" \
  -H "Content-Type: application/json" \
  -d '{"machineId":"pc:Dell","laneId":"De-codex-1","engine":"codex"}'

# Post the required handoff packet, then release or advance
curl -s -X POST "$KANBANFLOW_API_URL/api/fleet/cards/1816/handoff" \
  -H "Content-Type: application/json" \
  -d '{"machineId":"pc:Dell","agentName":"De-codex-1","summary":"Implemented the card","branch":"cursor/card-1816","prUrl":"https://github.com/joelfuller2016/KanbanFlow-v2/pull/718","worktreePath":"/work/card-1816","testsRun":"dotnet test: passed","whatsLeft":"Review","risks":"None known","howToVerify":"Open the PR and run scripts/verify.ps1","stage":"build"}'
curl -s -X POST "$KANBANFLOW_API_URL/api/fleet/cards/1816/advance" \
  -H "Content-Type: application/json" \
  -d '{"actor":"runner"}'

# Record review or QA, then advance. QA environment must be TEST.
curl -s -X POST "$KANBANFLOW_API_URL/api/fleet/cards/1816/review" \
  -H "Content-Type: application/json" \
  -d '{"reviewer":"codex","verdict":"approved","notes":"Looks good","actor":"codex"}'
curl -s -X POST "$KANBANFLOW_API_URL/api/fleet/cards/1816/qa" \
  -H "Content-Type: application/json" \
  -d '{"environment":"TEST","passed":true,"findings":"Passed on TEST","actor":"qa"}'

# Owner deploy approval. Bots cannot self-approve.
curl -s -X POST "$KANBANFLOW_API_URL/api/fleet/cards/1816/approve-deploy" \
  -H "Content-Type: application/json" \
  -d '{"actor":"owner","ownerApproved":true}'

# QA runner: only QA items
curl -s -D - -X POST "$KANBANFLOW_API_URL/api/fleet/next" \
  -H "Content-Type: application/json" \
  -d '{"machineId":"pc:Dell","laneId":"De-codex-2","engine":"codex","role":"qa"}'

# Disk-low heartbeat: under 5 GB free stops new cards for that machine
curl -s -X POST "$KANBANFLOW_API_URL/api/fleet/heartbeat" \
  -H "Content-Type: application/json" \
  -d '{"machineName":"Dell","cpuPercent":10,"freeRamGiB":8,"freeDiskGiB":1.2}'

# Milestone check-in: short status, optional checklist ticks, commits, and PR
curl -s -X POST "$KANBANFLOW_API_URL/api/fleet/cards/1816/update" \
  -H "Content-Type: application/json" \
  -d '{"laneId":"De-codex-1","machineId":"pc:Dell","actor":"De-codex-1","note":"Packet posted; waiting on review","checklist":[{"index":0,"done":true}],"commits":[{"sha":"abcdef1","message":"Add pipeline query"}],"prUrl":"https://github.com/joelfuller2016/KanbanFlow-v2/pull/718"}'
curl -s "$KANBANFLOW_API_URL/api/fleet/cards/1816/activity"

# Project pipeline snapshot for the board and card chips
curl -s "$KANBANFLOW_API_URL/api/fleet/pipeline?projectId=10"

# After Done, list worktrees and branches this machine should remove, then acknowledge cleanup
curl -s "$KANBANFLOW_API_URL/api/fleet/cleanup?machineId=pc:Dell"
curl -s -X POST "$KANBANFLOW_API_URL/api/fleet/cleanup?machineId=pc:Dell"

# When Review is at maxInReview, build next returns 204 with reason build-capped
curl -s -D - -X PUT "$KANBANFLOW_API_URL/api/projects/10/fleet-queue/settings" \
  -H "Content-Type: application/json" \
  -d '{"maxInReview":20}'
```

- **Fleet CLI badges, squad routing and card activity**: Each Fleet computer card shows Claude, Codex and Antigravity/agy badges after a runner reports capabilities on `POST /api/fleet/heartbeat`. Until that first capability heartbeat, the card shows a single muted `CLIs: awaiting heartbeat` indicator. Reachability is not treated as an installed CLI. **Assign projects** can set a squad role and preferred CLI. Open a card to set **Squad role**, **Preferred CLI** and **Required CLIs**, then expand **Agent Activity & Handoffs** to see leases, lane handoffs, verification comments and linked memory notes.
- **Cross-Project Query & Fleet Active Work (`GET /api/tasks`, `/api/tasks/active-work`, AI Tools)**:
  - Open **Menu -> AI tools -> Active Work** (or call REST `GET /api/tasks`, `GET /api/tasks/active-work`, and MCP `query_tasks` / `get_active_work`) to inspect workload across one project or the whole portfolio by `worker`, `assignee`, `claimedBy`, `status`, `priority`, `isBlocked`, `ready`, `estimated`, `planApproved`, or `q`, including `unclaimedInProgress`, `staleClaims`, `unreadyCount`, and `unestimatedCount`.
- **Dependencies (Cycle-Guarded DAG)**: Link prerequisite tasks (`DependsOnTaskItemId`). Incomplete prerequisites flag the dependent task as **Blocked** (`Blocked` pill), exclude it from `get_next_tasks`, and surface blockers automatically in the Executive Plan Export.
- **Typed Comments & Complete Audit History (`ActivityTimeline`)**: Every comment carries a semantic type (`Note`, `Decision`, `Question`, `Blocked`, `Handoff`, `Verification`), and every task mutation records an append-only `ActivityEvent` (`TaskCreated`, `TaskStatusChanged`, `TaskPlanApproved`, `TaskStartOverridden`, `TaskDoneOverridden`, `TaskUpdated`, `TaskCommentAdded`, `TaskDeleted`) that survives deletion. Both the entire **Comments & History** section and each individual timeline entry can be collapsed into single-line summaries for compact reading.

---

## 7. Project Documentation Wiki

Switch any project to **`Docs`** (`?view=docs`) to manage structured project documentation inside KanbanFlow:

- **Arbitrary Folder & Page Hierarchy**: Create folders (`isFolder: true`), nested subfolders, pages (`isFolder: false`), and child sub-pages via `parentDocumentId`. Moving or deleting a folder handles subtree validation and leaf-first cleanup automatically.
- **Pinned Pages & Outline Standard**: Pin key architecture overviews or runbooks to the top of the tree; write docs in bold-bullet outline format so both humans and AI assistants can scan quickly.
- **Internal Cross-Links & Same-Page Anchors**:
  - Cross-page links: `/project/{projectId}?view=docs&doc={docId}` (optionally `#heading-slug`).
  - Same-page section jumps: `#heading-slug`.
- **Safe Local Asset Serving (`LocalDocsRootPath`)**: Configure a project's local documentation folder to reference local images, PDFs, or HTML diagrams safely via `/api/projects/{projectId}/docs/assets/{urlEncodedRelativePath}` (path traversal and executable/database extensions are blocked).
- **Direct Linking from Task Folders**: Any Wiki page can be linked (or created on the spot) directly inside a task or subtask folder (`+ Doc`), automatically inherited downward by child subtasks.

---

## 8. Executive & Technical Project Plan Export

Open **Export** from the Project Outline or secondary menu (or call `GET /api/projects/{id}/export-plan`) to generate shareable management and engineering deliverables:

| Export Option | Values | Behavior |
|---|---|---|
| **`format`** | `html` · `download-html` · `pdf` | Interactive print-ready preview in browser, downloadable standalone HTML, or headless Chromium PDF |
| **`detail`** | `executive` · `full` | **Executive** renders non-technical `ExecutiveSummary` lines (falling back to `### Overview`); **Full** appends `### Technical Details & Workflow`, implementation `Plan`, nested subtasks, and numbered `AC-N` acceptance criteria |
| **`order`** | `completion` · `board` | Follows execution step sequence (`#1, #2, …`) or Kanban column order |
| **Report & Readiness Sections** | `summary`, `phaseRollup`, `blockers`, `tasks`, `plainSummaries`, **`impact`**, **`plans`**, **`readinessSummary`** | Includes executive summary header, percent-complete + dynamic Story Points, **Readiness & Planning Coverage** summary, task **Impact & Value** & Readiness/Effort status (`executive` + `full`), implementation plans (`full` or `plans=true`), inline SVG **Delivery Pace & Projected Timeline** chart (`report-velocity-forecast`), phase rollup table, and active blockers / priority next steps |
| **System Map Studio & Diagrams (`KF-20`)** | `systemMap`, `mainDiagram`, `dbMigration`, `legends` | Resolves interactive architecture bundles from configured **System Map Studio** URL + slug (`https://systemmap.heystack.studio` / `GET /api/system-map-studio/systems`), custom path/URL, uploaded asset, or linked docs folder, embedding architecture & migration diagrams with plain-English numbered node legends |

---

## 9. Ideas, Visual Workspaces, Request Workflows, External Sync & Memory

- **Idea Inbox & Promotion (`/ideas`, `/ideas/board`)**: Capture rough concepts (`New` → `Triaging` → `Promoted`), organize sketches, and atomically promote mature ideas into full Projects (`Title → Name`, `Body → Description`, `Plan → Goals`).
- **Visual Idea & Project Workspaces (`/ideas/workspace/{Kind}/{SourceId}`)**: Collaborate on a spatial whiteboard of components, placements, connectors, discussion threads, and saved checkpoints; turn approved workspace designs into real board phases and tasks via `propose_workspace_plan` → `accept_workspace_plan` → `preview_workspace_publication` → `publish_workspace_plan`. See [docs/idea-workspaces.md](idea-workspaces.md).
- **Request Workflows**: Connect original stakeholder requests to revised briefs, versioned delivery plans, live Kanban tasks, verification evidence, and final conclusions via `workflow_command` (`/api/workflows`). See [docs/request-workflow.md](request-workflow.md).
- **External Work Tracker Sync (`sync_project`)**: Pull work items, milestones/features, comments, inline images, and attachments into KanbanFlow from GitHub or Azure DevOps (`SyncProvider` in Project Settings). Sync respects board-owned structures (dependencies, acceptance criteria, subtasks, claims, memory) and never pushes unlinked local tasks outbound unintentionally. See [docs/GITHUB-SYNC.md](GITHUB-SYNC.md).
- **Knowledge-Graph Memory (`/memory`)**: Hybrid FTS5 keyword + semantic vector cosine + recency + usefulness store (`create_entities`, `create_relations`, `add_observations`, `search_nodes`, `open_nodes`, `read_graph`) visualized in a read-only relationship map. See [docs/MEMORY_OWNERSHIP.md](MEMORY_OWNERSHIP.md).

---

## 10. Built-in MCP Documentation Section

KanbanFlow ships its documentation directly inside the MCP protocol across **both** the native in-process HTTP server (`POST /mcp`) and the stdio Node wrapper (`scripts/mcp-server.mjs`):

| Mechanism | Target / Call | What It Returns |
|---|---|---|
| **Auto Onboarding** | `initialize` | Delivers `ServerInstructions` covering startup calls, `query_tasks` / `get_active_work`, attribution rules, `ExecutiveSummary` + readiness (`Impact`, `Plan`, `StoryPoints`, `AC-1..N`, `ReadinessPolicy`), Task-as-Folder authoring, Wiki links, and workspace/workflow guardrails |
| **Browse Docs Resources** | `resources/list` / `resources/read` | Exposes **`kanbanflow://docs/app`** (this User Guide summary), **`kanbanflow://docs/tasks`** (task, readiness, & File-Explorer subtask rules), **`kanbanflow://docs/planning`** (project plan design blueprint), **`kanbanflow://guide`**, and **`kanbanflow://guide/{topic}`** |
| **Query Documentation Tool** | `get_kanbanflow_guide(topic?)` | Returns structured Markdown for `all`, `app`, `planning`, `tasks`, `rules`, `board`, `wiki`, `files`, `sync`, `mail`, `people`, `workspaces`, `workflows`, `ideas`, or `memory` (see also [`docs/TASK-READINESS.md`](TASK-READINESS.md)) |

---

## 11. Project Mail: Email Accounts, Sync & Import

A project keeps its own copy of its email (KF-37, KF-43). Open **Project Settings** and use the **Email accounts** panel. Gmail, Microsoft 365 (and Outlook.com) and IMAP accounts all feed the same records, conversations and filters.

- **Accounts and projects**
  - A project can read several email accounts, and one account can serve several projects.
  - Add an account by its mailbox address. Choose **Gmail or Google Workspace**, **Microsoft 365 or Outlook.com**, or **Other mail server (IMAP)** to sync it, or **Import only** for mail you bring in as files.
  - **Your other addresses** are the owner's aliases. Mail sent from any of them counts as sent (Outbound).
  - An address that is already an account keeps that account's provider, and the form says so. An **Import only** account can start syncing later: use **Connect Google**, **Connect Microsoft** or **Connect IMAP** on its row, and its imported mail stays. An account that already holds mail synced from one provider is not switched to another: remove it and add it again instead.
- **Which mail belongs to the project.** Each account's binding to the project has optional filters:
  - **Start date:** only mail sent on or after it. Sync downloads nothing older, Sync now included, even when the binding's background sync is off.
  - **Labels or folders:** only mail carrying one of them.
  - **Only mail with these addresses or @domains:** for an account several projects share, such as a personal mailbox. A bare domain such as `example.edu` is saved as `@example.edu`.
  - **Every email in this account belongs to this project:** for an account kept for one project.
- **Connecting Gmail**
  - Select **Connect Google** and sign in with that mailbox. KanbanFlow asks only for read access (`gmail.readonly`).
  - The server needs a Google OAuth client: set `KANBANFLOW_GOOGLE_CLIENT_ID` and `KANBANFLOW_GOOGLE_CLIENT_SECRET`, and `KANBANFLOW_PUBLIC_URL` when KanbanFlow is reached through another name, then restart. Without them the panel says sign-in is not set up, and import still works.
  - Use a published OAuth client: a client left in Testing gets sign-ins that expire after 7 days. A Google Workspace domain may have to allow the app before its users can connect.
  - When Google later refuses the saved sign-in (revoked or expired), the sync result says so: select **Reconnect Google** and sign in again.
- **Connecting Microsoft 365 or Outlook.com**
  - Select **Connect Microsoft** and sign in with that mailbox. KanbanFlow asks for read access to mail (`Mail.Read`) and `offline_access`, which keeps the sign-in between visits, plus `openid profile email` and `User.Read`, which only name the mailbox you signed in with. The sign-in is kept only if that mailbox is the account's: its address, user name or one of its aliases matches the account's address or one of its own addresses.
  - The server needs an app registration in Microsoft Entra. Set `KANBANFLOW_MICROSOFT_CLIENT_ID` and `KANBANFLOW_MICROSOFT_CLIENT_SECRET`, and `KANBANFLOW_MICROSOFT_TENANT` if needed (default `common`: work, school and personal accounts; or `organizations`, `consumers`, or one tenant's id or domain), then restart.
  - Register `<KanbanFlow address>/api/mail/oauth/microsoft/callback` as a **Web** redirect URI. Microsoft accepts it only over HTTPS, except on `localhost` and `127.0.0.1`, so set `KANBANFLOW_PUBLIC_URL` to the `https://` address people open. Otherwise **Connect Microsoft** says what to set.
  - An organization may have to allow the app before its users can connect.
  - When Microsoft later refuses the saved sign-in (revoked or expired), the sync result says so: select **Reconnect Microsoft** and sign in again.
- **Connecting another mail server (IMAP)**
  - Choose **Other mail server (IMAP)**. Under **Connect IMAP** (later **IMAP settings**), enter the server, port, SSL, username and the password or app password. The **Mail provider** list fills the server for Gmail, Yahoo Mail, AOL, iCloud and Proton Mail Bridge; most of them need an app password.
  - The password is encrypted on the server and never shown again. Leave the field blank to keep the saved one.
  - With SSL off, the connection must switch to TLS (STARTTLS), unless the server runs on the same machine, such as a mail bridge.
  - Outlook.com and Microsoft 365 no longer accept passwords over IMAP: use **Microsoft 365 or Outlook.com** for them.
- **Sync**
  - **Sync now** downloads the mailbox and downloads only what is missing.
    - One email the provider refuses or gives no content for, or that cannot be read, is counted in the sync result as could not be read and skipped. The sync goes on past it. A refused sign-in, a timeout, a lost connection or an outage still stops the sync, and the next one tries again.
    - Gmail: the first sync lists all mail except drafts and spam; later syncs read Gmail's change history.
    - Microsoft 365 and IMAP: sync reads the Inbox and the Sent folder. Mail kept only in other folders, such as an archive, is not read. Later syncs read only what changed: Microsoft Graph's delta of each folder, or the IMAP messages with a higher UID. If the server renumbers a folder (a new UIDVALIDITY), the folder is listed again and nothing is stored twice.
  - The background schedule checks connected accounts every 15 minutes, and again after 15 seconds while new mail keeps arriving. Set `Mail:BackgroundEnabled=false` to turn it off.
  - Sync only reads. Nothing in the mailbox is marked read, moved, labeled or sent. IMAP folders are opened read-only and messages are fetched with `BODY.PEEK`, so no flag changes.
  - A sync that fails, for any reason, shows its whole error on the account, and the other accounts keep syncing.
- **Import:** choose the mailbox the files came from, then one or more `.eml` or `.mbox` files. Importing the same email again adds nothing.
- **What is kept**
  - Each email is its own record: sender, recipients, date, subject, text and cleaned HTML body, attachments under their full names, and the original source.
  - An email held by two accounts is stored once, and so is an email Outlook keeps twice in one mailbox, such as a note to self in Inbox and Sent Items.
  - Emails are grouped into conversations by the provider's thread (Gmail's thread, Outlook's conversation, or for IMAP the reply chain), then by reply headers, then by subject plus a shared participant other than you.
  - Inbox and sent mail carry the labels `INBOX` and `SENT` with every provider, so one label filter works for all of them. Microsoft 365 mail also carries its folder name and Outlook categories, and IMAP mail its folder name.
  - Each email is classified as an email, a meeting invite (with its time, organizer, guests and meeting link), a shared-file notice (with the file and the person who shared it), or a notification.
- **Where it lives:** originals and attachments are stored in `attachments/mail` beside the database. Account sign-ins and IMAP passwords are encrypted with a key ring in `mail-keys` beside the database.
- **Removing:** **Remove** unbinds an account from the project, and its stored mail stays. Disconnecting an account (REST or MCP) forgets its sign-in or IMAP password and keeps its mail and IMAP server settings. Deleting the account itself (REST or MCP) removes the mail only that account held.

---

## 12. The Communication View

Select **Comms** in the project's left rail, or the **Communication** tab (`?view=comms`). Open one email directly with `?view=comms&email={id}` (KF-38).

- **Two lists**
  - **Project** is the project's mail. An email belongs to the project when one of these holds, unless it was marked **Not this project**:
    - an account binding's rule says so: every email in the account, or the binding's labels or participant filter match;
    - it, or its conversation, is linked to the project;
    - it replies in a conversation that has a linked email. These show as suggested.
  - **All mail** is every email in the project's accounts, with each email's state in the project: in the project, suggested, not linked, or not this project.
- **Messages, Conversations and Timeline**
  - **Messages** is a Gmail-like list with a reading pane.
  - **Conversations** shows one row per thread.
  - **Timeline** shows each conversation as a span over the project's dates, with received mail in blue and sent mail in orange. Select a point to read that email.
- **Reading an email**
  - The pane shows the sender, recipients, date and kind, and the people behind them with their companies, linked to their People pages. Meeting invites show the time, organizer, guests and join link; shared files show the file and who shared it.
  - The body opens in a sandboxed frame that blocks remote images and scripts. Toggles switch to plain text and show or hide quoted text.
  - Attachments download, and links open the email in Gmail or download the original `.eml`.
- **Conversation timeline:** for a conversation, a strip of dots runs across the top, spaced by the time between emails. Select a dot, or use **Older** and **Newer** or the arrow keys, to step back through it. Keys typed in the linking controls, such as a task's first letter in the task list, stay there. An email opened from a link that is outside both lists shows without the strip. A chat-style history below shows received mail on the left and sent mail on the right.
- **Linking**
  - **Add to project** or **Verify** links the email. With **Apply to the whole conversation** switched on, the link covers the conversation and its later replies.
  - **Link to task** links it to one of the project's tasks.
  - **Demote to suggested** and **Not this project** do what they say. **Not this project** on a whole conversation also removes the links its emails had in the project.
  - **Undo** reverses a rejection for this email only. With **Apply to the whole conversation** switched on, it reverses it for the whole conversation.
  - The latest choice wins between an email and its conversation. Linking one email of a conversation marked **Not this project** brings back only that email; the rest stays marked. Linking a whole conversation clears the mark on any of its emails.
  - A suggestion from AI, a rule, the thread or a tie never brings back mail marked **Not this project**. Only verifying it, or linking it yourself, does.
  - Every change is saved to the project's and the task's history.
- **Filters:** kind, sent or received, account, link state (in All mail; **not this project** lists the marked mail from either list), waiting on a reply, with attachments, people (the addresses that appear most in the newest 2,000 emails), **Person** and **Company** from People & Companies (section 14), and search over the subject, sender and text.
- **In the task panel:** the **Communication** section lists the task's linked emails, newest first, with their number. **Show more** loads older ones. Each one opens in this view.

---

## 13. AI Reading of Mail

KanbanFlow reads each new email with the configured AI model (KF-40), through the LLM connection described in `docs/ARCHITECTURE.md`. Notifications are skipped.

- **What it gives you**
  - In the reader, **AI reading** shows:
    - a short summary
    - whether the email needs a reply, and the next step
    - requests: who asks whom for what, by when
    - decisions and dates
  - The reply and the next step are for the mailbox's owner: the model is told the address and **Your other addresses** (section 11) of each account with AI reading on that holds the email, and whether that owner sent it.
  - A conversation gets a running summary above its timeline.
- **Suggestions**
  - The model suggests which of the projects that hold the email it belongs to, and which open tasks it is about, each with a confidence and the evidence. Under **In this project**, the reader shows a suggestion's reason and how sure the model is, for example "The AI is 99% sure."
  - Suggestions of 0.6 or more (`Mail:AiSuggestThreshold`) become **Suggested (AI)** links, which you verify, demote or reject like any other.
  - AI never touches an email or conversation you already linked, verified or marked **Not this project**, and it does not suggest mail that a rule already puts in the project.
- **Reading again**
  - **Read again** reads one email now.
  - Each email is read once per version of the instructions.
  - **AI reading instructions** (at the bottom of the Communication view's filters) edits the instructions. Saving makes a new version, and mail from the last 30 days is read again with it.
- **Switching it off**
  - **AI reading: on/off** on an account in Project Settings keeps that account's mail away from the model, **Read again** included: for mail only such accounts hold, the reader says AI reading is off. The account's projects are no longer offered to the model, and conversation summaries that may hold its mail are written again without it.
  - `Mail:AiReadingEnabled=false` turns off the background reading.
- **When the model is unreachable,** an email shows **AI reading did not finish** with the reason. The background job pauses five minutes and tries again, for as long as the model stays unreachable; an outage uses up none of an email's tries. A reply that does not fit is tried three times, waiting 10 and then 20 minutes.
  - Conversation summaries it could not write wait for the next pass, and a new email in a conversation gives its summary three more tries.

---

## 14. People & Companies: the Directory from the Mail

KanbanFlow builds a directory of people and companies from the stored mail (KF-39). Select **People** in the top bar; the **Companies** tab is beside it.

- **How mail is matched.** Each email's senders and recipients are matched as the email is stored, whether it came from a Gmail, Microsoft 365 or IMAP sync or an `.eml`/`.mbox` import.
  - **An address is a person.** A new address becomes a new person, marked **Suggested** until someone confirms them. A person can have several addresses.
  - **A work domain is a company.** A new work domain becomes a suggested company, named from the domain (`example.edu` becomes "Example"; when that name is taken, the domain itself names it). A domain also covers its subdomains, so `cs.example.edu` belongs to the company of `example.edu`.
  - **Free mail is never a company.** An address at gmail.com, outlook.com, yahoo.com or another free-mail domain is a person with no company.
  - **Notices show the person behind them.** A Google Drive share sent as "Name (via Google Drive)", a Google Docs comment, or a calendar notice from a notification address is matched to the person who shared, commented or organized, not to the notification address. No-reply addresses with nobody behind them are shown as automated, never as people.
  - **Nothing is guessed.** A notice is matched to a person only when exactly one person has that name (or alias). When nobody or several people fit, it shows as **Suggested new**: add the person, or merge or rename the people who share the name; the notice is matched as soon as one person fits.
- **Reviewing.** The People and Companies pages list everyone, with a **Suggested** badge on entries sync made. Open one to review it:
  - **Confirm** marks it as checked. Saving any change confirms it too.
  - **Rename** and the other fields (title or role, company, other names; for a company, its domains) are kept: later syncs and AI runs never overwrite a value a person saved. Sync only fills blanks, such as a name made from an address until the first email with a display name arrives, or a missing company.
  - **Merge** combines duplicates: search for the other person or company and select **Merge here**. Their addresses (or domains), emails and project ties move over, and their name is kept as another name. A merge stays through every later sync.
  - **Split** separates what does not belong: tick the addresses (or domains) and select **Split off**. A new person or company takes them, with their emails, and the split stays through later syncs. People on a subdomain the original company keeps (`cs.example.edu` when `example.edu` is split off) stay with it, as their new mail does.
- **Timelines.** Each person and company page has a timeline of all their emails, newest first, across every account and project. Select an email to read it, then step with **Newer** and **Older** or the arrow keys. A company's timeline holds the mail of all its people.
- **Projects.** Each page lists the projects the person or company appears in: through their mail, through a tie, or (for a company) because the project's **Company** field names it.
  - **Tie to** a project to count a person or company as part of it even before any mail. Ties are recorded in the project's history.
  - New mail with a tied person, or one of a tied company's people, shows in the project as **Suggested (contact)** when the project's accounts hold it. It is not suggested when a rule already puts it in the project, or when someone already linked it or marked it **Not this project**. Mail stored before the tie is left as it is.
  - A project's free-text **Company** is matched to a directory company by name or other name, without changing the project. A name no single company fits shows under **Suggested new** on the Companies page, with **Add company**.
- **AI reading (section 13)** adds a person for an address it finds in an email's own text, and fills a blank title, or a blank company when exactly one company has the name it found, each only when the email itself states it. It never changes a value someone saved.
- **Match stored mail** (on both pages) matches all stored mail again, for mail stored before this feature or after changing names. It is safe to repeat: a second run changes nothing, and it never touches a value a person saved.
- **REST and MCP.** Everything above is available as `/api/people`, `/api/companies`, `/api/projects/{id}/directory` and the MCP tools in `get_kanbanflow_guide("people")`.

---

## 15. Opening Files Inside KanbanFlow (File Viewer)

One viewer opens files without leaving KanbanFlow. Every library it uses is served by KanbanFlow
itself (`wwwroot/lib`), so it works on a private network with no outside service, and each library
loads only when a file that needs it is opened.

### Where files open

- **Task attachments and the task folder**: in **`Subtasks & Folder`**, every file the viewer can
  open has a **`View`** action next to its size, on the open task, on child folders, and under
  **Inherited from parent task folders**. The existing **`Open`** (new browser tab) and
  **`Download`** links stay as they were.
- **Docs assets**: in **`Docs`**, every uploaded asset the viewer can open has a **`View`** button
  in **Uploaded Documentation Assets**.
- **Email attachments**: in the Communication view (section 12), an attachment the viewer can open
  has **`View`** beside it. An email attachment never opens as a page of KanbanFlow, so it has no
  **`Open in new tab`**; **`Download`** stays.
- **The Files workspace** (section 16): **`View`** on a file the viewer can open. A Google Doc,
  Sheet or Slides file, or an Office file in SharePoint or OneDrive, opens as its provider's PDF.
- The viewer is a dialog. **`Download`** and, for types a browser shows safely, **`Open in new tab`**
  sit in its header. **Escape** or the close button returns you to where you were, with the focus
  back on the **`View`** button. Escape inside the PDF viewer closes the dialog too, unless it was
  closing the PDF viewer's own find bar.

### What opens in what

| Files | Viewer | Notes |
|---|---|---|
| PDF | PDF.js 6.5.438, the prebuilt viewer | Search, zoom, page thumbnails and print. JavaScript inside PDFs is turned off. |
| Word `.docx` | docx-preview 0.4.1 | Keeps the page layout. The document is shown in a frame that cannot run scripts; web and mail links open in a new tab, and other links are removed. Older `.doc` files download. |
| Excel `.xlsx`, `.xlsm`, `.xlsb`, `.xls`, OpenDocument `.ods`, `.csv`, `.tsv` | SheetJS Community Edition 0.20.3 | One tab per sheet and 500 rows per page. The table HTML is sanitized with DOMPurify. |
| Markdown `.md` | Markdig 1.8.0, on the server | The same renderer and sanitizer as task descriptions, so a Markdown attachment renders instead of showing as plain text. |
| Images `.png`, `.jpg`, `.gif`, `.webp`, `.bmp` | viewer.js 1.15.2 | Zoom, one-to-one, rotate and flip. SVG keeps downloading, since it can carry scripts. |
| Text and code | highlight.js 11.13.0 | Colours C#, JavaScript, TypeScript, Python, SQL, JSON, YAML, XML, CSS, SCSS, PowerShell, shell, INI, diff and Dockerfiles. Other text shows plain. Files over 1 MB show without colour. |
| Video `.mp4`, `.webm`, `.mov` | The browser's player | |
| PowerPoint `.pptx`, `.ppt`, `.ppsx`, `.pps` and OpenDocument `.odp` | LibreOffice on the server, then PDF.js | Shown as PDF only when LibreOffice (`soffice`) is installed where KanbanFlow runs. Otherwise the viewer says so and offers a download. |
| Anything else (archives, HTML, email, executables) | None | Keeps the download link, as before. |

### Large files

Before a file over **10 MB** loads in the browser, the viewer shows its size and asks:
**`Load anyway`** or **`Download instead`**. Downloads never ask.

### Settings (environment variables)

| Setting | Default | Meaning |
|---|---|---|
| `FileViewer__SofficePath` | found on `PATH` and in the usual install folders | Path to LibreOffice's `soffice`. Any value that is not a file, such as `off`, turns PowerPoint conversion off. |
| `FileViewer__LargeFileWarningBytes` | `10485760` (10 MB) | Files larger than this ask before they load. |
| `FileViewer__ConversionTimeoutSeconds` | `120` | How long one conversion may run (5 to 1800). |

Converted PDFs are cached under the attachment folder (`attachments/viewer-cache/pdf`) by the
file's content, so a presentation converts once. Google Drive and SharePoint previews come with the
Files workspace (KF-41).

### REST and MCP

- `GET /api/file-viewer` and `get_file_viewer_capabilities`: the viewers, every library with its
  version and license, the size warning and whether LibreOffice is installed.
- `GET /api/attachments/{id}/viewer`, `GET /api/projects/{id}/docs/asset-viewer/{path}` and
  `get_file_viewer`: which viewer opens a file, and the URLs the browser loads.
- `GET /api/attachments/{id}/pdf`, `GET /api/projects/{id}/docs/asset-pdf/{path}` and
  `convert_file_to_pdf`: a PDF or presentation in PDF form. Its `pdfUrl` opens the PDF in the browser,
  an email attachment's too.

The libraries, their versions and licenses are listed in
[`THIRD-PARTY-NOTICES.md`](../THIRD-PARTY-NOTICES.md).

---

## 16. The Files Workspace

Select **Files** in the project's left rail, or the **Files** tab (`?view=files`), to see every file in the project's mail and tasks in one list, and the places where the project keeps its files (KF-41).

- **Locations**: under **Add a location**, choose a kind.
  - **Folder on the KanbanFlow server:** it sits with the other stored files, beside the database, under `attachments/workspaces/{project}`.
  - **Google Drive folder:** paste the folder's link, or leave it empty for My Drive. Then select **Connect Google** and sign in. The location then reads and saves files as that account.
  - **SharePoint or OneDrive folder:** paste the folder's sharing link, or leave it empty for your own OneDrive. Then select **Connect Microsoft**. SharePoint or OneDrive is found from the folder.
  - The first location is the **Default**, the place copies and uploads go. **Make default** moves that role.
  - **Browse** lists a location's folders and files.
  - **Remove** forgets a location; copies saved there stay where they are. An upload copied there from another location points at its first copy again; an upload kept only there leaves the list.
- **Gather from mail** collects every attachment, and every link to a Google Doc, Sheet, Slides file, Drive file or folder, SharePoint or OneDrive item, from the project's mail. It also collects those links from the project's tasks.
  - A file shared twice is listed once, with the email and person that first shared it.
  - Running it again adds only what is new.
  - A link's text names the file, unless it only says where to click ("here", "this link"); then the file is listed as **Shared file** until **Check** reads its real name.
- **Each file** shows where it came from: the email (a link to it in the Communication view), who shared it and when. It also shows where its copy is saved, and its **Access**:
  - **Available:** KanbanFlow can open it.
  - **No access:** no connected account can open it, or every connected location's sign-in was refused (connect the location again). With several Google or Microsoft locations connected, each account is tried, the default first, and **Access** names the one that can open it.
  - **Missing:** it was deleted.
  - **Not checked:** no location is connected for its provider yet.
- **Actions**
  - **View** opens it in the file viewer (section 15). **Source** opens it at its provider, and **Download** saves it.
  - **Check** looks up a Google or Microsoft file again through a connected location. **Check all** does every file.
  - Under **More**:
    - **Save copy** saves the file into a location. Google Docs, Sheets and Slides are exported to Word, Excel or PowerPoint, or to PDF. An Office file in SharePoint or OneDrive can be saved as PDF. Any other file, an upload included, is copied as it is. The copy keeps its own name and type, so a Google Doc saved as PDF opens and downloads as that PDF.
    - **Add to a task's folder** puts the file in a task's **Subtasks & Folder**: a cloud file as a link, any other file as a stored attachment.
  - **Upload** puts a new file into the default location, at most 100 MB. The file keeps the name you gave it; only its stored copy gets a name safe on disk.
  - **Add a link** adds a link by hand.
- **History**: adding a link, uploading, saving a copy and each change to a location (added, renamed, made the default, connected, removed) go into the project's history with who made them. A location's sign-in is never written there. Gathering and **Check** only list what the mail and the providers already hold, so they add no history entries.
- **Setting up the sign-ins**
  - Google uses the same variables as Gmail (section 11). Its app needs the Drive API, and the redirect `{KANBANFLOW_PUBLIC_URL}/api/files/oauth/google/callback`.
  - Microsoft uses the same variables as Microsoft 365 mail. Its app needs the delegated `Files.ReadWrite.All` permission, and the redirect `{KANBANFLOW_PUBLIC_URL}/api/files/oauth/microsoft/callback`.
  - Each location keeps its own sign-in, encrypted like the mail accounts' sign-ins.
