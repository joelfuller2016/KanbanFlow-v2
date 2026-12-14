# Designing a Project Plan & Filling Out Tasks and Subtasks

This guide explains **how a real project plan is designed in KanbanFlow** and **exactly how to fill out projects, phases, tasks, nested subtasks, attachments, web links, and verification checks** so both executive leadership and hands-on engineers get maximum clarity from one shared board.

---

## Contents

- [Part 1 — How a Project Plan Is Designed](#part-1--how-a-project-plan-is-designed)
- [Part 2 — How to Fill Out Projects, Tasks & Subtasks Correctly](#part-2--how-to-fill-out-projects-tasks--subtasks-correctly)
- [Part 3 — Complete Worked Templates & API / MCP Examples](#part-3--complete-worked-templates--api--mcp-examples)

---

## Part 1 — How a Project Plan Is Designed

### Core Design Principle: Two Audiences, One Graph

A well-designed KanbanFlow project separates **executive visibility** from **implementation depth** without duplicating data:

- **Top level (`Project` → `Feature` Phases → top-level Milestones `#1..#N`)**: Written in plain English so a director or VP can open the Outline or run an **Executive Export** (`detail=executive`) and immediately understand *why the project exists, how far each phase has progressed (%), what is blocked, and what is happening next*.
- **Nested depth (`ParentTaskId` File-Explorer Subtask Tree → Inherited Docs, Links & Files → `### Technical Details & Workflow`)**: Holds exact commands, server/service names, runbooks, scripts, web links, configuration spreadsheets, and multi-level steps for developers and AI agents—staying tucked inside parent task folders so the management Kanban board stays clean.

---

### The 7-Step Project Plan Design Blueprint

#### Step 1: Write the Project Charter (`Project`)

Before adding tasks, fill out the four core Project fields (`PUT /api/projects/{id}`):

- **`Name`**: Clear initiative title (e.g., `Customer Portal Modernization`).
- **`Description`**: Short plain-English executive problem statement and intended business outcome (3–5 sentences).
- **`Goals`**: Bullet list of measurable completion outcomes leadership can verify at project close.
- **`Readme` & `LocalDocsRootPath`**: Environment matrix, repository locations, and optional local documentation root for Wiki asset diagrams (`/api/projects/{id}/docs/assets/...`).

#### Step 2: Partition Into Delivery Phases (`Feature` Tree)

Create top-level `Feature` records representing **logical delivery phases or workstreams** ordered sequentially via `SortOrder`:

- Example phased backbone:
  1. `Phase 1: Discovery, Access & Readiness` (`SortOrder: 1`)
  2. `Phase 2: Core Infrastructure & Data Layer` (`SortOrder: 2`)
  3. `Phase 3: Application Integration & Automation` (`SortOrder: 3`)
  4. `Phase 4: Validation, UAT & Production Cutover` (`SortOrder: 4`)
- KanbanFlow automatically assigns each Phase a distinct accent color reflected in **Outline headings** and **Kanban card borders**.
- Sub-features (`ParentFeatureId`) are supported for large initiatives where a Phase splits into sub-tracks (for example, `Network Security` and `Database Provisioning` under `Phase 2`).

#### Step 3: Define Trackable Top-Level Milestones (`ParentTaskId == null`)

Every top-level task on the board should correspond to a **trackable milestone deliverable** that belongs in a weekly status update:

- Aim for **3–8 top-level tasks per phase** rather than turning 80 tiny checklist steps into top-level cards.
- Use consistent short ID prefixes when cross-referencing tasks in status reports, comments, or dependency notes (for example `M-01:`, `P1-02:`, `T-03:`).
- Set **`CompletionOrder`** (`1, 2, 3, …`) explicitly—or drag rows in Outline **`Order`** mode—so `#1..#N` pills reflect the true end-to-end delivery roadmap even when multiple cards sit in `InProgress` or `Backlog` simultaneously.

#### Step 4: Wire the Dependency DAG (`TaskDependency`)

Add prerequisite edges (`POST /api/tasks/{id}/dependencies` / `create_dependency`) only for **true hard blockers** (B literally cannot finish or deploy until A completes):

- Avoid creating linear chains between independent tasks that could proceed in parallel—artificial dependencies starve `get_next_tasks` and inflate false blockers in management reports.
- When prerequisites are accurate:
  - Downstream tasks automatically display **`Blocked (N)`** until upstream items reach `Done`.
  - **`get_next_tasks`** prioritizes high-leverage unblocked work automatically.
  - **Executive Plan Exports** highlight genuine schedule risks accurately.

#### Step 5: Decompose Execution Inside the File-Explorer Subtask Tree (`ParentTaskId != null`)

Whenever a milestone requires multiple concrete steps, sub-deliverables, or separate owners, break it down into **nested child tasks (`POST /api/tasks/{parentId}/child-tasks`)** inside its **Subtasks & Folder** tree:

- **Default clean board**: Child tasks stay hidden off the main board columns by default (visible in the parent folder and on demand via the header **`Subtasks (N)`** toggle).
- **Unlimited nesting (`0..N` levels)**: Nest subtasks as deeply as the real work dictates—and reorganize freely using **3-zone drag-and-drop** (before/after sibling, nest inside folder, or drop on root header to promote).
- **Rule of thumb for depth**:
  - **Level 0 (Top-level Task)**: Management milestone (`M-04: Configure Automated Staging Pipeline`).
  - **Level 1 (Subtask Folder)**: Distinct component/work-step (`Create staging environment permissions & variables`, `Deploy database schema stage`).
  - **Level 2+ (Sub-subtask)**: Granular verification or multi-owner step inside a complex folder (`Verify service principal read permissions`, `Run smoke validation query`).

#### Step 6: Organize Knowledge & Shared Files Using Ancestor Inheritance

Keep long specs, runbooks, and files out of tiny text boxes:

- **Shared Specs & Diagrams → Project Wiki (`?view=docs`)**: Organize architecture notes, environment inventories, and runbooks in nested Wiki folders (`isFolder: true`).
- **Task-Specific Proof & Quick References → Task/Subtask Folder**:
  - Attach shared reference files (`+ File`), URLs (`+ Link` for dashboards, external docs, ticket portals), and Wiki pages (`+ Doc`) onto the **highest milestone folder** where every child step needs them—every descendant automatically inherits them under *Inherited from parent task folders*.
  - Upload step-specific artifacts (migration logs, verification screenshots, test result exports) directly into the specific **child subtask folder** that produced them.

#### Step 7: Add Verification Gates & Validate With an Executive Export

Before handing a plan to stakeholders or execution teams:

1. Attach clear binary **Acceptance Criteria** to every top-level milestone so no card closes (`Done`) accidentally before proof is verified.
2. Run **Export → HTML Print Preview** (`detail=executive`, `order=completion`) and verify:
   - Every milestone displays a crisp, human-readable non-technical summary (no raw SQL or CLI flags leaking into executive overview lines).
   - Completion percentages, dynamic Story Points, measured/planned velocity (`pts/day`), projected completion date, phase target windows, and active blockers make immediate sense to non-technical VPs without static progress bars.
   - If the project includes architecture diagrams in the export (`systemMap=true`), verify every component legend explains *what each node does* in plain language.

---

## Part 2 — How to Fill Out Projects, Tasks & Subtasks Correctly

### 1. The Mandatory Two-Part Description Structure

KanbanFlow's `ReportDescriptionParser` automatically parses Markdown task descriptions to extract executive summaries for **board card previews**, **outline tooltips**, and **Executive VP Plan Exports**. Always structure task (and major subtask) descriptions with these exact two headings:

```markdown
### Overview
Plain-English explanation written for a non-technical stakeholder (2–4 sentences or crisp bullets).
State WHAT problem this work solves, WHAT outcome will exist when finished, and WHY it matters.
Avoid raw CLI commands, JSON snippets, table/column names, or internal port numbers here.

### Technical Details & Workflow
Exact engineering specification for implementers and AI assistants:
- **Target Systems / Files:** `ServiceName`, `src/Path/File.cs`, `Environment / Tier`
- **Configuration / Settings:** Concrete settings, schema changes, or parameters
- **Execution Workflow:**
  1. Step-by-step ordered commands or actions
  2. Edge cases and rollback steps
- **Verification Proof:** How completion is tested and what output confirms success
```

#### Good vs. Bad Comparison

| Anti-Pattern ("Bad") | Recommended ("Good") |
|---|---|
| *No `### Overview` heading; starts directly with:* `"Run dotnet ef migrations and patch SchemaPatcher.cs line 42 on SQLite then curl /api/tasks/12/folder and check HTTP 200."` | **`### Overview`**<br>*"Organizes task files, web links, and nested steps into a familiar folder tree so teams can upload references once and find everything cleanly inside the subtask view."*<br><br>**`### Technical Details & Workflow`**<br>*Lists exact service classes, REST routes, drag-and-drop behavior, and validation test commands.* |
| **Vague Overview:** `"Update backend and UI for folders."` | **Specific Plain-English Overview:** Explains the exact operational gap, user impact, and deliverable clearly in human terms. |

---

### 2. Field-by-Field Authoring Rules

#### Title Conventions
- Start with a concrete action verb (`Provision`, `Configure`, `Verify`, `Implement`, `Document`, `Migrate`).
- Optionally lead with a stable short code (`M-01:`, `T-04:`, `P2-01:`) when tracking milestones in management meetings.
- Keep titles under ~90 characters so they remain scannable in the Outline, File-Explorer tree, and Kanban cards.

#### Status Lifecycle (`WorkStatus`)
| Status | When to Use |
|---|---|
| `Backlog` | Scoped and prioritized in the plan, not yet scheduled for active sprint/window |
| `Todo` | Ready to start with prerequisites clear (`GetNextTasks` candidate) |
| `InProgress` | Actively claimed and being executed right now |
| `Review` | Implementation complete; awaiting PR review, UAT sign-off, or final verification |
| `Done` | Completed and all Acceptance Criteria verified (enforced by Definition-of-Done gate) |

#### Priority / Severity Discipline (`TaskPriority`)
KanbanFlow enforces a strict visual severity palette on cards and explorer badges so red truly means stop-everything urgency:

| Priority | Badge Color | Criteria for Assigning |
|---|---|---|
| **`Critical`** | **Red ONLY** | Active production/environment outage, security/data exposure, or hard launch/cutover blocker |
| **`High`** | **Yellow** | Critical-path milestone required to keep the current phase on schedule |
| **`Medium`** | **Blue** | Standard planned project deliverable within normal sprint cadence |
| **`Low`** | **Gray** | Nice-to-have improvement, optional cleanup, or future enhancement |

#### Owner vs. Active Worker (`Assignee` vs. `ClaimedBy`)
- **`Assignee`**: Durable accountable owner/team responsible for the milestone (`"Alex Rivera"`, `"Platform Team"`).
- **`ClaimedBy` / `ClaimedAt`** (`claim_task` / `release_task`): Active, expiring execution lock indicating *who is touching this card right now*. Always release the claim when handing off, blocked, or finished.

#### `CompletionOrder` vs. `SortOrder`
- Set **`CompletionOrder`** when defining project roadmap order across phases (`#1, #2, #3, …`).
- Let **`SortOrder`** manage visual column placement (dragged on the Board) and sibling order inside a parent task folder (dragged in the File-Explorer tree).

#### Story Points (`min 3`) & Dynamic Velocity Forecasting
- **Enforced Minimum & Fibonacci Scale**: Every task or subtask carries at least **`3` Story Points** (`3, 5, 8, 13, 21` quick-picks or custom `3..1000`; unset leaf tasks default to baseline `3` pts).
  - **`3 pts`**: Focused single-component update, targeted configuration check, or small standalone task.
  - **`5 pts`**: Standard multi-step feature/integration task, script + tests, or environment provisioning milestone.
  - **`8 pts`**: Complex cross-service integration, multi-dependency cutover step, or involved validation workflow.
  - **`13+ pts`**: Large leaf deliverable spanning multiple tiers (prefer splitting into child subtasks sized `3–8 pts` each).
- **Zero Double-Counting Rollup**: Always size **leaf subtasks** rather than manually inflating parent cards; when child subtasks exist, KanbanFlow automatically rolls their sum up to parent milestones (`IsRolledUpFromChildren`) on board cards, in the task detail drawer, in the **`Timeline`** tab, and in plan exports.
- **Measured vs. Planned Velocity & Schedule Calendar (`GET` / `PATCH /api/projects/{id}/velocity`, `/api/projects/{id}/time-off`)**:
  - KanbanFlow dynamically computes **Measured Velocity** (`pts/day`) from task `CompletedAt` timestamps, alongside a **7-day trailing average**, **active-day average**, **daily velocity bar chart**, and **projected finish forecast curve**.
  - Set `TargetVelocityPointsPerDay` (`>= 0.25`), `WorkingHoursPerDay` (`1..16`, scaling daily throughput from the 8h standard baseline), `WorkdayStartTime` (`HH:mm`), `IncludeWeekendsInForecast`, and `ExcludeUsHolidaysInForecast` (automatically blocking all 11 observed US Federal Holidays via `UsHolidayCalendar`) in **`Timeline`** (`?view=timeline`) or **`Calendar`** (`?view=calendar`).
  - Add personal **Time Off** entries (full days or partial hours off via `?view=calendar` or `POST /api/projects/{id}/time-off`)—Gantt bars split cleanly around blocked holidays/weekends/PTO and projected delivery dates auto-adjust across the entire app and VP plan exports.

---

### 3. Nested Subtask vs. Acceptance Criterion vs. Legacy Checklist

Choose the right primitive instead of overloading one with everything:

| Use This Primitive… | When the Item Is… | Key Capabilities |
|---|---|---|
| **Nested Child Task** (`ParentTaskId`, unlimited depth `0..N`) | An actionable deliverable, sub-workstream, or step needing execution tracking | Own status, severity, owner, `### Overview` + technical notes, comments, uploaded files, web links, wiki docs, child sub-subtasks, 1-click done checkbox, and drag-and-drop reorder/nesting in **Subtasks & Folder** |
| **Acceptance Criterion** (`AcceptanceCriterion`) | A binary pass/fail **Definition-of-Done condition** verifying quality | Blocks transitioning the parent task to `Done` until checked off (or overridden with an audited `overrideReason`) |
| **Legacy Checklist (`Subtask` table)** | Deprecated legacy rows from older tasks | Click **`Upgrade N checklist items`** (`POST /api/tasks/{id}/promote-subtasks`) to convert into full nested child tasks |

---

### 4. File-Explorer Folder, Attachment, Link & Wiki Doc Rules

- **Attach shared files/links at the lowest common parent folder**: Put a project deployment checklist or architecture diagram URL on the milestone task—not duplicated onto 5 child subtasks—so every descendant inherits it automatically.
- **Keep external tools & dashboards one click away with `+ Link`**: Use `POST /api/tasks/{id}/links` (or `+ Link` in the folder toolbar / subtask action bar) with a clear descriptive label (`"Staging Health Dashboard"`, `"Pipeline Run #42 Architecture Spec"`) and valid `http://` or `https://` URL.
- **Put detailed prose in Wiki Docs (`+ Doc`), not 800-line task comments**: Create or link a Wiki doc from the task folder when a runbook or specification exceeds ~1–2 screens or will be referenced across multiple tasks.
- **Respect file size limits**: Local uploads support up to **25 MB** per file; store larger binaries externally and attach via `+ Link`.

---

### 5. Comment Types & Human Attribution (`actor`)

- Always pass the responsible human owner's name in **`actor`** on API/MCP mutations when acting on their behalf.
- Choose the exact `CommentType` so the `ActivityTimeline` remains filterable:
  - **`Note`**: Progress checkpoint, discovery summary, or non-blocking context update.
  - **`Decision`**: Agreed architectural/scope choice (include rationale so future contributors don't re-litigate it).
  - **`Question`**: Open clarification needed from stakeholder or reviewer before proceeding.
  - **`Blocked`**: Concrete impediment stopping progress—name what is blocked, why, and who can unblock it.
  - **`Handoff`**: Structured end-of-session summary (KanbanFlow pins the **Latest Handoff** banner prominently at the top of Comments).
  - **`Verification`**: Recorded test/check evidence (`test counts`, `build exit code`, `screenshots/endpoint checks`) prior to marking `Done`.

---

## Part 3 — Complete Worked Templates & API / MCP Examples

### Worked Example Hierarchy (Generic SaaS Portal Project)

```text
Project: "Customer Portal Modernization"
└── Feature (Phase 2): "Core API & Data Readiness" (SortOrder: 2)
    └── Task M-04 (Top-Level Milestone, CompletionOrder: 4, High, Todo)
        │   Title: "M-04: Configure Staging Database & Backup Verification"
        ├── [DOC]  "Staging Database Runbook" (linked Wiki page — inherited by all children)
        ├── [LINK] "Cloud Console Database Metrics" (https://portal.example.com/metrics — inherited)
        ├── Subtask Folder L1: "Provision isolated staging database & connection secrets"
        │    ├── [PDF] staging-network-topology.pdf (uploaded to L1)
        │    └── Subtask Folder L2: "Rotate staging read/write credentials in secret store"
        └── Subtask Folder L1: "Execute automated backup & point-in-time restore drill"
             └── [XLSX] recovery-timing-results.xlsx (uploaded proof on L1)
```

### Template Task Description (Copy & Adapt)

```markdown
### Overview
Sets up an isolated staging database with verified automated backups so the engineering team and QA testers can validate upcoming release changes safely without risking production data.

### Technical Details & Workflow
- **Target Resources:** Staging database instance `db-staging-app`, secret store `kv-staging-core`
- **Configuration Rules:**
  - Read/write application identity uses scoped connection secret `DbConnectionString--Staging`
  - Nightly automated snapshot retention set to `14 days`
- **Workflow Steps:**
  1. Provision isolated staging schema and verify private endpoint connectivity.
  2. Store rotated credentials in `kv-staging-core` and update application configuration reference.
  3. Execute full restore test into temporary validation schema and record recovery time results.
- **Done Criteria:** Health check passes cleanly, restore drill completes under target RTO, and results sheet is attached inside the folder.
```

### Equivalent API / MCP Calls to Build the Tree

1. **Create Phase & Top-Level Milestone (`create_feature` → `create_task`):**
   - `POST /api/projects/{projectId}/features`: `{ "name": "Phase 2: Core API & Data Readiness", "sortOrder": 2 }`
   - `POST /api/features/{featureId}/tasks`: `{ "name": "M-04: Configure Staging Database & Backup Verification", "priority": "High", "status": "Todo", "completionOrder": 4, "description": "### Overview\n...\n\n### Technical Details & Workflow\n...", "actor": "Alex Rivera" }`
2. **Create Multi-Level Subtask Folders (`create_task(..., parentTaskId)` or `POST /api/tasks/{parentId}/child-tasks`):**
   - Level 1: `POST /api/tasks/{m04Id}/child-tasks` → `{ "name": "Provision isolated staging database & connection secrets", "priority": "High", "actor": "Alex Rivera" }`
   - Level 2: `POST /api/tasks/{l1Id}/child-tasks` → `{ "name": "Rotate staging read/write credentials in secret store", "priority": "Medium", "actor": "Alex Rivera" }`
3. **Attach Shared Links, Docs & Files onto the Folder:**
   - Web Link: `POST /api/tasks/{m04Id}/links` → `{ "url": "https://portal.example.com/metrics", "title": "Cloud Console Database Metrics", "actor": "Alex Rivera" }`
   - Wiki Doc: `POST /api/tasks/{m04Id}/documents` → `{ "title": "Staging Database Runbook", "category": "Runbook", "content": "...", "actor": "Alex Rivera" }`
   - File Upload: `POST /api/tasks/{l1Id}/attachments` (`multipart/form-data` `file` + `actor`)
4. **Reorganize Any Subtask Later (`PATCH /api/tasks/{id}/move-in-folder` or drag-and-drop in UI):**
   - `{ "parentTaskId": targetParentId, "beforeTaskId": 0, "actor": "Alex Rivera" }`
5. **Add Acceptance Criteria & Dependencies:**
   - `create_acceptance_criterion(taskId: m04Id, text: "Backup restore drill verified cleanly and timing sheet uploaded.")`
   - `create_dependency(taskItemId: downstreamTaskId, dependsOnTaskItemId: m04Id)`
6. **Preview Executive Plan Export for Management:**
   - Open `GET /api/projects/{projectId}/export-plan?format=html&order=completion&detail=executive` (or click **Export** in the Project Outline).
