using System.ComponentModel;
using System.Text;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace KanbanFlow.Mcp;

/// <summary>
/// Built-in MCP server instructions and structured topic guide delivered on <c>initialize</c>,
/// exposed via <c>kanbanflow://guide</c> and <c>kanbanflow://docs/*</c> resources, and queryable
/// via <c>get_kanbanflow_guide</c>.
/// </summary>
public static class KanbanMcpGuide
{
    public static readonly IReadOnlyList<string> AvailableTopics =
        ["all", "app", "planning", "tasks", "rules", "board", "wiki", "files", "sync", "mail", "people", "workspaces", "workflows", "ideas", "memory"];

    /// <summary>
    /// Sent automatically in the MCP <c>initialize</c> response so any newly connected AI client
    /// understands KanbanFlow's startup workflow, domain model, guardrails, and features immediately.
    /// </summary>
    public const string ServerInstructions = """
        KanbanFlow is a shared human + AI visual project board, documentation wiki, idea workspace, workflow manager, and knowledge-graph memory server backed by SQLite + EF Core.

        1. STARTUP ORIENTATION (READ FIRST)
        - Call `list_projects` first to discover projects, counts, and IDs.
        - Organizations: every project can belong to one organization (company). `list_organizations` lists them with their projects; `create_project` and `update_project` take `organizationId` or `organizationName` (`clearOrganization` removes it); `create_organization`, `update_organization` and `delete_organization` manage them.
        - Call `get_project_context(projectId)` before planning or making board edits: it loads project docs summary, ordered features, tasks, and the first 200 current memory nodes (loop `memoryCursor: memoryNextCursor` while `memoryTruncated` is true).
        - Query & Fleet coordination: use `query_tasks(...)` to filter tasks across ALL projects or one project by `assignee`, `claimedBy`, `worker`, `status`, `priority`, `externalNumber`, `isBlocked`, `ready`, `estimated`, `planApproved`, or `q`, and use `get_active_work(projectId?, worker?)` to see who (person or AI session) is actively working on or assigned to every task.
        - Use `get_next_tasks(projectId, actor?, limit?, ready?, estimated?, planApproved?)`, `get_step_context(taskId)`, `list_project_docs(projectId)`, `list_workspaces`, `list_requests`, and `list_ideas` for deeper domain views.
        - Built-in Documentation Section: call `get_kanbanflow_guide(topic?)` for `app`, `planning`, `tasks`, `rules`, `board`, `wiki`, `files`, `sync`, `mail`, `people`, `workspaces`, `workflows`, `ideas`, or `memory`, OR read MCP resources `kanbanflow://docs/app`, `kanbanflow://docs/tasks`, `kanbanflow://docs/planning`, `kanbanflow://guide`, and `kanbanflow://guide/{topic}`.

        2. ATTRIBUTION, ENUMS & OPERATING RULES
        - Always pass `actor` on every mutation and comment (use the human owner's name, e.g. `"Alex Rivera"`, when acting on their behalf — never label actions as AI).
        - Treat KanbanFlow as authoritative project state; do not mirror project decisions into external files or separate memory stores.
        - All update tools apply partial updates cleanly: omitted fields stay untouched; whitespace/empty optional text clears nullable fields.
        - Valid enum strings (case-insensitive):
          * Status (`WorkStatus`): `Backlog`, `Todo`, `InProgress`, `Review`, `Done`
          * Priority (`TaskPriority`): `Low`, `Medium`, `High`, `Critical` (card severity palette: `Critical`=Red only, `High`=Yellow, `Medium`=Blue, `Low`=Gray)
          * Comment type (`CommentType`): `Note`, `Decision`, `Question`, `Blocked`, `Handoff`, `Verification`, `Comment`
          * Idea status (`IdeaStatus`): `New`, `Triaging`, `Promoted`, `Archived`, `Rejected`
          * Readiness policy (`ReadinessPolicy`): `Off`, `Warn`, `Enforce`, `EnforceWithApproval` (new projects default to `Warn`; existing migrated boards default to `Off`)

        3. BOARD, TASKS, READINESS (IMPACT, EFFORT, PLAN, CRITERIA) & ACTIVITY
        - Hierarchy: `Project -> Feature (Phase, nestable) -> Task -> Unlimited-depth Child Tasks (parentTaskId) / File-Explorer Attachments, Web Links & Linked Docs / AcceptanceCriteria / Comments / Dependencies`.
        - Task readiness & authoring standard:
          * `executiveSummary` (1–2 plain-English non-technical sentences, <= 1000 chars) for leadership Project Plan exports, and `description` with `### Overview` + `### Technical Details & Workflow`.
          * `impact` (<= 2000 chars, board-owned): who benefits, blast radius, affected systems/DBs, risk, and why now (never overwritten by external sync).
          * `plan` (Markdown, board-owned): ordered steps, files/modules, edge cases, and verification steps mapped to `AC-1..N` (`planUpdatedAt` + `readiness.planDrift` detect stale criteria/verifications after plan edits).
          * `storyPoints` (`3..1000`, `null` = Unestimated): explicitly estimate leaf tasks; omitted `storyPoints` persists as `null` (unestimated tasks fail Readiness unless sized, or parent has all children sized).
          * Acceptance Criteria (`AC-1..N` computed order + optional `planReference` <= 64 chars): binary Definition-of-Ready (>= 1) and Definition-of-Done checklist.
        - Definition-of-Ready & Definition-of-Done gates:
          * Under `Enforce` / `EnforceWithApproval`, starting work (any move into `InProgress` from `Backlog`, `Todo`, `Review` or `Done`, via `update_task_status`, `update_task`, `assign_task(..., startWork: true)`, `workflow_command`, or board drag) requires Impact, Plan, Effort, and >= 1 Acceptance Criterion (plus `approve_task_plan` / `POST /api/tasks/{id}/plan/approve` under `EnforceWithApproval`) or an explicit audited `overrideReason`.
          * Moving to `Done` requires completing all acceptance criteria (`list_acceptance_criteria` -> `mark_acceptance_criterion_done`) or supplying an explicit `overrideReason` (`update_task_status`).
        - Ordering separation: `completionOrder` sequences the Outline `Order` mode, card `#step` badges, and Executive Plan Exports independently of Kanban column `sortOrder`.
        - File-Explorer subtasks (`parentTaskId`): nested child tasks stay hidden off main board columns unless `Subtasks` (`?showSubtasks=true`) is toggled, support 3-zone drag-and-drop reorder/nesting (`PATCH /api/tasks/{id}/move-in-folder`), and inherit parent attachments (`<= 25 MB`), validated `http`/`https` links (`/api/tasks/{id}/links`), and linked Wiki docs downward. Subtasks inherit `impact`, `plan`, and ancestor plan approval while requiring their own `storyPoints` and acceptance criteria.
        - Claiming, assignment & audit: coordinate active work with `assign_task` (supports `claim: true, startWork: true, overrideReason?`), `claim_task` (automatically assigns unassigned tasks while preserving existing assignees unless `assignToActor: true`), and `release_task`; log progress or blockers with `add_task_comment`, attach GitHub issues atomically with `project_github_issue`, and inspect retained history (including deleted items) via `list_project_activity` / `list_task_activity`.
        - Fleet shared memory, handoffs & leases: `list_project_memory` / `create_project_memory` / `delete_project_memory` keep one project-scoped notebook for every Claude, Codex and GSD lane; `list_task_handoffs` / `create_task_handoff` record what a lane learned and link GitHub PR/issue URLs onto the card; `acquire_task_lease` / `heartbeat_task_lease` / `release_task_lease` hold a timed exclusive lock (heartbeat `rateLimited: true` releases it for failover). `GET /api/fleet/live` includes active leases.
        - Fleet CLI capabilities & squad routing: `report_fleet_capabilities` (or `POST /api/fleet/heartbeat`) stores detected `claude` / `codex` / `agy` CLIs on a machine. Cards carry optional `assignedRole` (`frontend`/`backend`/`qa`/`infra`/`any`), `requiredCapabilities` and `preferredCli`. `get_task_fleet_routing` lists eligible machines; `get_task_fleet_activity` returns leases, handoffs, verifier rounds and linked memory notes.

        4. PROJECT WIKI DOCUMENTATION (HIERARCHY, OUTLINE FORMAT & ASSETS)
        - Manage wiki nodes via `list_project_docs`, `get_project_doc`, `create_project_doc`, `update_project_doc`, and `delete_project_doc`.
        - Folders (`isFolder: true`), nested sub-folders, pages (`isFolder: false`), and child sub-pages use `parentDocumentId` (`clearParent: true` returns to root; self/descendant cycles are rejected; deleting any folder/page removes its whole subtree leaf-first).
        - Format documentation in outline style: top-level bold bullet points (`- **Topic**`) with indented explanations underneath (`  - Explanation...`).
        - Link targets must resolve cleanly inside KanbanFlow: internal pages use `/project/{projectId}?view=docs&doc={docId}`, same-page sections use GitHub-style `#heading-slug`, and local images/HTML/PDFs under a project's configured `LocalDocsRootPath` use `/api/projects/{projectId}/docs/assets/{encodedRelPath}` (never leave raw relative paths or `file:///` links).
        - File viewer: task attachments, email attachments, workspace files and uploaded docs assets open inside KanbanFlow (PDF, Word, spreadsheets and CSV, Markdown, images, text and code; presentations as PDF when LibreOffice is installed). Use `get_file_viewer(attachmentId | mailAttachmentId | projectId + assetPath)`, `convert_file_to_pdf` (a workspace file's own `contentUrl` comes from `get_project_file`), and `get_file_viewer_capabilities` (see `get_kanbanflow_guide("files")`).
        - Files workspace: each project gathers its mail's attachments and file links and keeps file locations (server folders, Google Drive, SharePoint, OneDrive) with `gather_project_files`, `list_project_files`, `add_file_location`, `save_project_file_copy`, `upload_project_file` and `link_project_file_to_task` (see `get_kanbanflow_guide("files")`).

        5. EXTERNAL SYNC (AZURE DEVOPS / GITHUB)
        - `sync_project(projectId, actor?)` pulls work items, attachments, images, and history according to Project Settings. Sync is read-only inbound unless outbound sync is explicitly implemented and requested; local tasks without an external link are never touched or pushed outbound.
        - Project mail: bind email accounts with `add_project_mail_account`, read with `list_project_mail` (`scope` project or all) / `get_mail_message` / `list_project_conversations`, link email to tasks with `link_project_mail`, and sync a connected Gmail, Microsoft 365 or IMAP account with `sync_mail_account` (read-only; see `get_kanbanflow_guide("mail")`).
        - People and companies: every sender and recipient is matched to a person (`list_people`, `get_person_timeline`) and, by work domain, a company (`list_companies`, `get_company_timeline`); merge, split and confirm them, and tie them to projects (see `get_kanbanflow_guide("people")`).

        6. IDEA INBOX, VISUAL WORKSPACES, REQUEST WORKFLOWS & MEMORY
        - Ideas: capture and triage via `create_idea`, `list_ideas` (`1..500`), `get_idea`, `update_idea`, and `promote_idea`.
        - Visual Workspaces: ALWAYS call `get_workspace_capabilities` before creating/editing components, placements, or connectors (unknown arguments are rejected). Supply `operationId`, `expectedRevision`, and `actor` on mutations; paginate with `nextCursor`; turn accepted plans into real board tasks via `propose_workspace_plan` -> `accept_workspace_plan` -> `preview_workspace_publication` -> `publish_workspace_plan`.
        - Request Workflows: discover with `list_requests`, `get_request_context`, and `get_task_workflow`; mutate via `workflow_command` passing `actor`, a unique idempotency `key`, and `requestId` + `expectedVersion` after the initial four creation operations.
        - Knowledge-Graph Memory: `read_graph` returns up to 900 current entities; prefer `search_nodes` (hybrid BM25 + semantic, `k` `1..100`) or `open_nodes` for targeted retrieval, and mutate with `create_entities`, `create_relations` (active voice), `add_observations`, and `delete_*`.
        """;

    private static readonly IReadOnlyDictionary<string, string> TopicSections =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["app"] = """
                ## How KanbanFlow Works in Detail (App Architecture & UI Surfaces)
                - **Runtime & Storage**
                  - Single-file SQLite database (`KANBANFLOW_DB_PATH`) served at `http://127.0.0.1:5123` by a .NET 10 Blazor Interactive Server application, co-hosted Minimal REST API (`/api/*`, OpenAPI at `/openapi/v1.json`), native HTTP MCP endpoint (`POST /mcp`), and stdio Node MCP wrapper (`scripts/mcp-server.mjs`).
                - **Web UI Routes**
                  - `/` (`Home.razor`) -> Portfolio dashboard showing projects, completion %, active claims, next recommended task, and project creation.
                  - `/project/{id}` (`ProjectView.razor`) -> Workspace defaulting to `?view=board`, `?view=timeline` for Story Points sizing, developer velocity & burndown SVG charts, `?view=calendar` (`ProjectCalendarView.razor`) for the hybrid **Gantt Calendar** + **Month Grid** with US Federal Holidays, Time Off auto-adjustment & Working Hours, or `?view=docs&doc={docId}` for the nested Documentation Wiki, plus URL-persisted filters (`?q=&priority=&assignee=&claimedBy=&hideDone=&showSubtasks=true`) and an always-visible top Velocity & Timeline ribbon.
                  - `/ideas`, `/ideas/board`, `/ideas/workspace/{Kind}/{SourceId}` -> Pre-project idea inbox, gallery, persistent whiteboard canvas, checkpoints, and plan publication.
                  - `/memory` -> Read-only Decision & Memory Map over hybrid FTS5 + semantic vector knowledge graph (`900` source cap; `80` rendered nodes / `320` edges).
                  - `/settings` -> DB health diagnostics, LLM/embedding checks, and in-app test runner.
                - **Project Workspace Layout & Board Controls**
                  - **Collapsible 3-Pane Shell**: Left nav rail + Sticky collapsible **Project Outline** (`Phases | Tasks | Steps` collapse-level buttons, `Order | Board` sequence toggle) + Collapsible Secondary Header Menu + Main Board / Docs surface.
                  - **Visual Rules**: Card borders match parent Phase accent color; top-left pill shows global `#step` rank; top-right pill strictly enforces severity palette (`Critical`=Red only, `High`=Yellow, `Medium`=Blue, `Low`=Gray). Nested subtasks (`ParentTaskId != null`) stay hidden off the board by default until `Subtasks (N)` (`?showSubtasks=true`) is toggled.
                  - **Outline-to-Board Feedback**: Hovering an outline item highlights its Phase/Task/Step hierarchy chain without duplicate cards and boosts shadow + border weight on the matching board card.
                  - **Task-as-Folder Explorer**: Each task detail drawer (`TaskDetailPanel`) supports stretchable left-border panel width and bottom description-border height (persisted in `localStorage`, double-click to reset), collapsible whole-section and per-item `Comments & History` timeline summaries, and an always-on Phase-to-Subtasks File-Explorer hierarchy rooted at the parent Phase/Feature (`task-folder-phase`, with active `Current` highlight, 1-click intra-phase navigation across sibling tasks/subtasks, unlimited-depth child subtasks, 3-zone drag-and-drop reorder/nesting/Phase-promotion, distinct SVG icons by node/filetype/web-link, ancestor resource inheritance, inline attachments `<= 25 MB` via `/api/tasks/{id}/attachments`, `http`/`https` web links `/api/tasks/{id}/links`, and linked Wiki docs `/api/tasks/{id}/documents`).
                  - **Executive & Technical Plan Export**: `GET /api/projects/{id}/export-plan` (`format=html|download-html|pdf`, `detail=executive|full`, `order=completion|board`, plus dynamic Story Points KPIs, inline SVG delivery forecast chart, Phase Target Windows without static bars, and optional `systemMap`, `mainDiagram`, `dbMigration`, and `legends`).
                  - **Dynamic Velocity, Schedule & Forecast API**: `GET /api/projects/{id}/velocity`, `PATCH /api/projects/{id}/velocity`, and `GET`/`POST`/`DELETE /api/projects/{id}/time-off` compute real-time Story Points (`min 3` per leaf task, parent rollup without double counting), measured completion pace (`pts/day` from `CompletedAt`), working-hours capacity scaling (`1..16h/d`), all 11 US Federal Holidays with observed rules (`UsHolidayCalendar`), full/partial Time Off auto-adjustments, forecast curves, and per-task Gantt segments.
                """,

            ["planning"] = """
                ## How a Project Plan Is Designed in KanbanFlow
                - **Core Principle (One Graph, Two Audiences)**
                  - Top-level Phases (`Feature`), Milestones (`ParentTaskId == null`), and each item's `executiveSummary` field (with `### Overview` as fallback) are written in clear plain English for executives; `### Technical Details & Workflow`, nested File-Explorer subtasks (`ParentTaskId != null`), attachments, links, and Wiki pages hold deep engineering steps without cluttering management boards.
                - **7-Step Plan Design Blueprint**
                  - **1. Project Charter (`Project`)**: Populate plain-English `Description` (problem + business outcome), measurable `Goals`, `Readme` (architecture/repos orientation), optional `RepositoryName` / `RepositoryUrl` (shown at the top of the project page), and optional `LocalDocsRootPath` for Wiki visual assets.
                  - **2. Delivery Phases (`Feature` tree)**: Group work into ordered delivery stages (or parallel functional tracks) via `Feature.SortOrder`; KanbanFlow assigns deterministic Phase accent colors across Outline headings and card borders.
                  - **3. Top-Level Milestones (`ParentTaskId == null`)**: Keep 3–8 trackable deliverables per Phase instead of 50 micro-cards; optionally prefix names (`M-01:`, `T-02:`) and sequence `CompletionOrder` (`#1..#N`) independently of board `SortOrder`.
                  - **4. Dependency DAG (`create_dependency`)**: Wire only true hard prerequisites (`B depends on A`) so `Blocked` badges, `get_next_tasks` prioritization, and Export blocker callouts stay accurate without stifling parallel work.
                  - **5. Unlimited-Depth Subtask Breakdown (`parentTaskId`)**: Decompose complex milestones into child tasks and sub-subtasks inside the File-Explorer tree (level 1 = work step/component, level 2+ = sub-deliverable or verification check); reorder or re-nest anytime via drag-and-drop or `PATCH /api/tasks/{id}/move-in-folder`.
                  - **6. Shared Context & Folder Inheritance**: Place specs/runbooks in nested Wiki folders (`isFolder: true`); attach shared files, web links, and docs at the highest milestone parent where they apply so child/grandchild subtasks inherit them automatically.
                  - **7. Verification Gates & Executive Export**: Guard milestones with Impact, Plan, explicit Effort (`storyPoints`), and crisp binary Acceptance Criteria (`AC-1..N` + `planReference`), configure `readinessPolicy` (`ReadinessPolicy`: `Off` | `Warn` | `Enforce` | `EnforceWithApproval`) per project, and verify stakeholders can read `GET /api/projects/{id}/export-plan?format=html&order=completion&detail=executive` cleanly (plain-English summaries, Impact, Readiness summary, % complete without static bars, phase rollups, blockers, and optional numbered diagram legends; pass `detail=full` or `plans=true` to include implementation plans).
                """,

            ["tasks"] = """
                ## How to Fill Out Projects, Tasks & Subtasks Correctly
                - **Title, Executive Summary & Two-Part Description**
                  - Start titles with an action verb (plus optional tracking code like `T-01:` / `M-04:`).
                  - Populate `executiveSummary` (<= 1000 chars) with 1–2 short, non-technical sentences explaining **what** work happens and **why** it matters to stakeholders — `ProjectPlanReportBuilder` exports this directly to leadership reports and child bullet summaries ahead of `### Overview`.
                  - Format task and major subtask descriptions with two explicit headings parsed by `ReportDescriptionParser`:
                    * `### Overview` -> 2–4 plain-English non-technical sentences used as fallback when `executiveSummary` is omitted.
                    * `### Technical Details & Workflow` -> Concrete targets (files, services, endpoints), settings/configs, ordered execution steps, edge cases, and verification proof commands.
                - **Severity / Priority Rules**
                  - `Critical` (**Red pill ONLY**): active outage, security exposure, or hard cutover/release blocker.
                  - `High` (**Yellow pill**): critical-path milestone or blocker for current delivery phase.
                  - `Medium` (**Blue pill**): standard planned deliverable.
                  - `Low` (**Gray pill**): optional improvement or future cleanup.
                - **Impact, Plan, Acceptance Criteria & Definition of Ready**
                  - **`impact` (`<= 2000` chars)**: Board-owned statement of who benefits, blast radius, affected systems/DBs, risk if delayed, and rollback impact (never overwritten by external sync).
                  - **`plan` (Markdown)**: Ordered implementation and verification steps referencing `AC-1..N`; updates `PlanUpdatedAt`, triggers advisory `PlanDrift` warnings when completed criteria or `Verification` comments predate the latest plan edit, and supports optimistic updates via `PATCH /api/tasks/{id}/impact` and `PATCH /api/tasks/{id}/plan` (`expectedSha256`).
                  - **Plan Approval (`approve_task_plan` / `POST /api/tasks/{id}/plan/approve`)**: Required before starting work under `ReadinessPolicy.EnforceWithApproval`; automatically invalidated on `Impact`, `Plan`, `StoryPoints`, or structural AC edits (not on `Completed` toggles).
                  - **Full Nested Subtask (`create_task(..., parentTaskId)` / `POST /api/tasks/{id}/child-tasks`)**: Any concrete work step or sub-deliverable needing status, priority, description, files, web links, wiki docs, comments, or nested children. Subtasks inherit `Impact`, `Plan`, and parent approval while requiring their own `StoryPoints` and `AcceptanceCriteria`.
                  - **Acceptance Criterion (`create_acceptance_criterion` / `update_acceptance_criterion`)**: Binary condition with computed `AC-1..N` code and optional `planReference` (`<= 64` chars). Satisfies Definition of Ready (`>= 1`) and blocks moving to `Done` until checked off or explicitly overridden.
                  - **Legacy Checklist (`Subtask` rows)**: Upgrade existing legacy checklist items into full nested tasks via `POST /api/tasks/{id}/promote-subtasks` or `POST /api/projects/{id}/promote-subtasks`.
                - **File-Explorer Folder Resources, Ordering, Claims & Comments**
                  - Upload files via `POST /api/tasks/{id}/attachments` (`<= 25 MB`), attach validated `http`/`https` links via `POST /api/tasks/{id}/links`, and link Wiki pages via `POST /api/tasks/{id}/documents`; attach shared items on the parent folder so descendants inherit automatically via `GET /api/tasks/{id}/folder`.
                  - **Story Points & Velocity Estimation (`storyPoints`, min `3`, `null` = Unestimated)**: Assign developer Fibonacci estimates (`3, 5, 8, 13, 21`, or `3..1000`) to leaf tasks and leaf subtasks; omitted `storyPoints` persists as `null` (Unestimated) and fails Readiness until estimated, while velocity forecasts still baseline unestimated leaves at `3` pts. When child subtasks exist, parents roll up children dynamically without double-counting. Pass `storyPoints` (or `clearStoryPoints: true` on `update_task`) so Readiness, Timeline velocity graphs, and exports stay accurate.
                  - Keep `Assignee` as durable owner and use `assign_task(..., claim: true, startWork: true)` / `claim_task` / `release_task` when actively working on a task (claiming an unassigned task automatically assigns the actor without overwriting existing assignees unless `assignToActor: true`); query status across workers via `query_tasks` or `get_active_work`, set `completionOrder` for roadmap sequence vs. `sortOrder` for board/folder order, and log updates with `Note`, `Decision`, `Question`, `Blocked`, `Handoff`, or `Verification` comments.
                """,

            ["rules"] = """
                ## Core Operating Rules & Conventions
                - **Human Attribution (`actor`)**
                  - Pass the human owner's name (for example `"Alex Rivera"`) in `actor` whenever editing tasks, status, comments, wiki docs, workflows, workspaces, or sync; never attribute client/board notes as AI when working as the user's assistant.
                - **Authoritative State**
                  - KanbanFlow is the source of truth for board tasks, acceptance criteria, project memory, workflows, and wiki docs. Always read `get_project_context` before making assumptions.
                - **Exact Enum Names (Case-Insensitive)**
                  - `WorkStatus`: `Backlog`, `Todo`, `InProgress`, `Review`, `Done`
                  - `TaskPriority`: `Low`, `Medium`, `High`, `Critical`
                  - `CommentType`: `Note`, `Decision`, `Question`, `Blocked`, `Handoff`, `Verification`, `Comment`
                  - `IdeaStatus`: `New`, `Triaging`, `Promoted`, `Archived`, `Rejected`
                  - `ReadinessPolicy`: `Off`, `Warn`, `Enforce`, `EnforceWithApproval`
                - **Partial Updates & Idempotency**
                  - `update_task`, `update_project_doc`, `update_idea` (pass `clearPriority: true` to clear priority back to unset), `update_acceptance_criterion`, and `update_workspace_component` keep omitted/null fields unchanged.
                  - Workspace commands require a caller-supplied unique `operationId` plus `expectedRevision`; workflow commands require `actor`, unique `key`, and `requestId` + `expectedVersion` once initialized.
                """,

            ["board"] = """
                ## Board, Tasks, File-Explorer Subtasks, Acceptance Criteria & Activity
                - **Orientation, Cross-Project Filtering & Fleet Workload**
                  - `list_projects` -> lists projects with feature/task counts and their organization (`organizationId`, `organizationName`).
                  - `list_organizations` (`GET /api/organizations`) -> every organization with its projects; `list_projects(organizationId?)` filters by one. `create_organization`, `update_organization` (a rename renames it on every project) and `delete_organization` (refused while it has projects).
                  - `get_project_context(projectId, memoryCursor?)` -> loads project README/goals, ordered docs summary, features, tasks, and up to 200 current memory nodes per page (`memoryTruncated` / `memoryNextCursor`).
                  - `query_tasks(...)` (`GET /api/tasks`) -> cross-project or scoped task filter across `projectId`/`projectIds`, `featureId`, `assignee`, `claimedBy`, `worker`, `status`, `priority`, `unassignedOnly`, `claimedOnly`, `activeWorkOnly`, `isBlocked`, `ready`, `estimated`, `planApproved`, `externalNumber`/`externalProvider`/`externalRepo`, and free-text `q`, with status/priority/worker/readiness summary counts.
                  - `get_active_work(projectId?, worker?, exactMatch?, includeDone?)` (`GET /api/tasks/active-work` & `GET /api/projects/{id}/active-work`) -> Fleet-ready active-worker summary grouped by worker with status breakdowns, `unclaimedInProgress`, and `staleClaims`.
                  - `get_next_tasks(projectId, actor?, limit?, ready?, estimated?, planApproved?)` -> recommends `1..50` open unblocked tasks ranked for pickup (excludes Done and dependency-blocked tasks) with `storyPoints` and `readiness`.
                - **Task & Folder Hierarchy Lifecycle**
                  - `get_task(taskId)` & `get_step_context(taskId)` -> return full description, `executiveSummary`, `impact`, `plan`, `planUpdatedAt`, `planApprovedBy`, `planApprovedAt`, `readiness` (with `planDrift`), status, priority, assignee, claim state, numbered acceptance criteria (`AC-1..N` + `planReference`), subtasks, dependencies, comments, `completionOrder`, and `parentTaskId`.
                  - `create_task(featureId, name, ..., completionOrder?, parentTaskId?, storyPoints?, executiveSummary?, impact?, plan?, overrideReason?, cardType?)` / `update_task(taskId, update, actor?)` (supports `impact`/`clearImpact`, `plan`/`clearPlan`, `executiveSummary`/`clearExecutiveSummary`, `storyPoints`/`clearStoryPoints`, `overrideReason`) / `delete_task(taskId, actor?)` -> audited task mutations; pass `parentTaskId` for arbitrary-depth nested subtasks (`POST /api/tasks/{id}/child-tasks`, `PATCH /api/tasks/{id}/move-in-folder`, `POST /api/projects/{id}/promote-subtasks`).
                  - Optimistic updates & plan approval: `PATCH /api/tasks/{id}/impact`, `PATCH /api/tasks/{id}/plan`, `POST /api/tasks/{id}/plan/approve` (`approve_task_plan`).
                  - Velocity & Schedule REST endpoints: `GET /api/projects/{id}/velocity`, `PATCH /api/projects/{id}/velocity` (`targetVelocityPointsPerDay`, `clearTargetVelocity`, `includeWeekendsInForecast`, `workingHoursPerDay`, `workdayStartTime`, `excludeUsHolidaysInForecast`), and `GET`/`POST`/`DELETE /api/projects/{id}/time-off`.
                  - Task-as-Folder resources on REST: `/api/tasks/{id}/attachments`, `/api/tasks/{id}/links`, `/api/tasks/{id}/documents`, and `/api/tasks/{id}/folder`.
                  - `project_github_issue(...)` -> idempotently creates a linked board task with canonical GitHub marker and audit record.
                - **Definition of Ready, Definition of Done & Acceptance Criteria**
                  - `list_acceptance_criteria(taskId)` -> lists completion criteria in display order with `AC-N` codes and `planReference`.
                  - `create_acceptance_criterion(taskId, text, sortOrder?, completed?, planReference?)` -> text <= 1000 chars, rank >= 0, `planReference` <= 64 chars.
                  - `update_acceptance_criterion(acId, text?, completed?, sortOrder?, planReference?, clearPlanReference?)` & `mark_acceptance_criterion_done(acId, completed?)`.
                  - `approve_task_plan(taskId, actor?)` -> approves a non-empty plan revision for `ReadinessPolicy.EnforceWithApproval`.
                  - `update_task_status(taskId, status, actor?, overrideReason?)` enforces Definition of Ready when moving into `InProgress` from any other status under `Enforce`/`EnforceWithApproval`, and Definition of Done when moving -> `Done` unless an audited `overrideReason` is provided.
                - **Assignments, Claims, Comments & Retained Activity**
                  - `assign_task(taskId, assignee?, actor?, claim?, startWork?, overrideReason?)` (`PATCH /api/tasks/{id}/assignee`) -> assigns/unassigns a worker and optionally claims + starts `InProgress` work atomically.
                  - `claim_task(taskId, actor, assignToActor?)` / `release_task(taskId, actor)` -> time-bounded exclusive worker lease that also assigns unassigned tasks by default (preserving pre-existing assignees unless `assignToActor: true`).
                  - `add_task_comment(taskId, text, type?, author?, actor?)` -> posts an attributed comment (`Note` by default).
                  - `list_project_activity(projectId)` / `list_task_activity(taskId)` -> reads retained audit events (including deleted items).
                """,

            ["wiki"] = """
                ## Project Wiki Documentation & Visual Assets
                - **Wiki Tools**
                  - `list_project_docs(projectId)` -> lists folders and pages with `id`, `title`, `category`, `isPinned`, `sortOrder`, `parentDocumentId`, `isFolder`, `updatedBy`, `updatedAt`.
                  - `get_project_doc(projectId, docId)` -> reads complete Markdown body and metadata.
                  - `create_project_doc(projectId, title, category?, content?, isPinned?, actor?, parentDocumentId?, isFolder?)` -> creates root or nested page/folder.
                  - `update_project_doc(projectId, docId, ..., parentDocumentId?, clearParent?, isFolder?)` -> partial update; pass `clearParent: true` (or `parentDocumentId: 0`) to move back to root; self/descendant cycles fail validation.
                  - `delete_project_doc(projectId, docId, actor?)` -> leaf-first subtree delete removing the target node and all nested folders/sub-pages inside it.
                - **Outline Formatting Standard**
                  - Write wiki documentation in scannable outline format: top-level bold bullet points (`- **Topic** *(short metadata)*`) followed by indented explanation sub-bullets (`  - Explanation details...`). Keep fenced code blocks and headings verbatim.
                - **Links, Heading Anchors & Local Assets**
                  - Internal wiki pages: `/project/{projectId}?view=docs&doc={docId}` (optionally `#heading-slug`).
                  - Same-page table-of-contents anchors: GitHub-style `#heading-slug` (e.g., `## 1. Scope` -> `#1-scope`).
                  - Local files/images under a project's configured `LocalDocsRootPath`: `/api/projects/{projectId}/docs/assets/{urlEncodedRelativePath}`. Path traversal (`..`) and non-allow-listed binary executables/databases are blocked.
                """,

            ["files"] = """
                ## File Viewer (Attachments, Task Folders & Docs Assets)
                - **Viewers:** PDF in the prebuilt PDF.js viewer, Word `.docx` (docx-preview), Excel/OpenDocument/CSV (SheetJS, sanitized with DOMPurify), Markdown (Markdig with the description sanitizer), images (viewer.js), text and code (highlight.js) and video. Presentations (`.pptx`, `.ppt`, `.ppsx`, `.pps`, `.odp`) show as PDF only when LibreOffice (`soffice`) is installed on the server; otherwise they offer a download, like every type without a viewer.
                - **Tools:** `get_file_viewer_capabilities` -> viewers, extensions, every library with its pinned version and license, the large-file warning size and whether LibreOffice is available. `get_file_viewer(attachmentId)`, `get_file_viewer(mailAttachmentId)` (an email attachment) or `get_file_viewer(projectId, assetPath)` -> `viewer`, `language`, `largeFile`, `contentUrl`, `downloadUrl`, `pdfUrl`. `convert_file_to_pdf` -> the cached PDF form (`pdfUrl`) of a PDF or presentation.
                - **REST:** `GET /api/file-viewer`, `GET /api/attachments/{id}/viewer`, `GET /api/attachments/{id}/pdf`, `GET /api/projects/{id}/docs/asset-viewer/{path}`, `GET /api/projects/{id}/docs/asset-pdf/{path}`, `GET /api/mail/attachments/{id}/viewer` and `/pdf`. The bytes come from the same-origin `/api/attachments/{id}` and `/api/projects/{id}/docs/assets/{path}` routes.
                ## Project Files Workspace (KF-41)
                - **Locations:** `list_file_locations(projectId)`, `add_file_location(projectId, kind, name, folder?, makeDefault?)` with kind `HostFolder` (a folder on the KanbanFlow server), `GoogleDrive` (a folder link or id; My Drive when empty) or `SharePoint`/`OneDrive` (a folder sharing link; the person's OneDrive when empty), `update_file_location` (rename a cloud location, `makeDefault`), `remove_file_location` (copies saved there stay), `browse_file_location(projectId, locationId, folder?)`. Cloud locations need a browser sign-in: each carries `connectUrl`.
                - **Files:** `gather_project_files(projectId)` collects every attachment and Google or Microsoft file link in the project's mail and the Google or Microsoft links on its tasks (oldest first; a file shared twice is listed once; repeat safely). `list_project_files(projectId, source?, query?)`, `get_project_file`, `add_project_file_link(projectId, url, title?)`, `refresh_project_files(projectId, fileId?)` (access: Available, NoAccess, Missing, Unknown).
                - **Actions:** `save_project_file_copy(projectId, fileId, locationId?, format?)` (Google Docs, Sheets and Slides export to Office, or PDF with `format: pdf`; Office files in SharePoint or OneDrive can be saved as PDF), `upload_project_file(projectId, fileName, contentBase64, contentType?, locationId?)` (at most 20 MB over MCP), `link_project_file_to_task(projectId, fileId, taskId)` (a cloud file as a link, others as a stored attachment of at most 25 MB). Workspace files open in the viewer through `GET /api/projects/{id}/files/{fileId}/viewer`.
                - **REST:** `/api/projects/{id}/files/locations` (GET, POST; PUT and DELETE by id; `/browse`; `/connect/google` and `/connect/microsoft`), `/api/projects/{id}/files` (GET; `/gather`, `/refresh`, `/links`, `/upload`), and per file `/copy`, `/tasks`, `/refresh`, `/content` (`?format=pdf`, `?download=true`), `/viewer` and `/pdf`.
                """,

            ["sync"] = """
                ## External Work Tracker Synchronization (`sync_project`)
                - **Command:** `sync_project(projectId, actor?)` triggers inbound sync using the project's saved settings (`SyncProvider`, `SyncOrganization`, `SyncProject`, `SyncAssigneeFilter`, `SyncDirection`).
                - **Local Safety Guarantee:** Pulls work items assigned/filtered for the project together with descriptions, attachments, images, and revision history into KanbanFlow. Locally created tasks without an external work item link are untouched and nothing is pushed outbound to Azure DevOps unless outbound sync is explicitly enabled and requested.
                """,

            ["mail"] = """
                ## Project Mail (Email Accounts, Sync & Import)
                - **Accounts:** `list_mail_accounts`, `get_mail_account(accountId)`, `create_mail_account` (provider `Gmail`, `Microsoft365`, `Imap` or `ImportOnly`), `update_mail_account`, `disconnect_mail_account`, `delete_mail_account`. Connecting Gmail or Microsoft 365 is a browser sign-in: give a person `connectGooglePath` or `connectMicrosoftPath` from `get_mail_account`. An IMAP account is connected with `set_mail_account_imap(accountId, host?, port?, useSsl?, username?, password?)`: host, port and SSL default to the preset for the address's domain, and the password is stored encrypted and never returned.
                - **Project bindings:** `list_project_mail_accounts(projectId)`, `add_project_mail_account(projectId, mailAccountId | address, labels?, startDate?, participantFilter?, allMailBelongsToProject?, syncEnabled?)`, `update_project_mail_account`, `remove_project_mail_account`. A project's mail is each bound account's mail on or after `startDate`, carrying one of `labels` when set, and involving one of `participantFilter` (addresses or `@domains`) when set.
                - **Sync & import:** `sync_mail_account(accountId)` reads a connected account, read-only: nothing is marked read, moved, labeled or sent. Gmail lists all mail, then reads its history; Microsoft 365 reads Inbox and Sent Items with Graph delta queries; IMAP reads INBOX and the Sent folder by UID. `import_project_mail_message(projectId, accountAddress, rawEmail)` stores one email from its RFC 822 source; humans import `.eml`/`.mbox` files in Project Settings.
                - **Two lists:** `scope=project` (default) is the project's mail; `scope=all` is every email in the project's accounts. An email belongs to the project by a binding rule (every email, or matching labels or participants), a verified or suggested link on it or its conversation, or as a reply in a conversation with a verified email, unless it was marked not this project.
                - **Reading:** `list_project_mail(projectId, scope?, limit?, cursor?, conversationId?, kind?, direction?, accountId?, query?, sentFrom?, sentTo?, linkState?, participant?, waitingOnReply?, hasAttachments?, taskId?, personId?, companyId?)` (newest first; follow `nextCursor`; each item carries `link.state` Verified/Suggested/None/Rejected and its source), `list_project_conversations(projectId, scope?)`, `get_mail_message(messageId, projectId?)`, `get_mail_conversation(conversationId, projectId?, scope?)`, `get_project_mail_timeline(projectId, scope?)`, `list_project_mail_participants(projectId, scope?)`, `list_task_mail(taskId, limit?, cursor?)` (with the total; follow `nextCursor`), `get_mail_message_source(messageId)` (up to 5 MB).
                - **Linking:** `link_project_mail(projectId, messageId | conversationId, taskId?, featureId?, state?, source?, confidence?, evidence?)` (Verified by default; a conversation link covers later replies), `list_project_mail_links`, `remove_project_mail_link`, `reject_project_mail(projectId, messageId | conversationId)` for not this project. Every link change is audited.
                - **AI reading:** each new email (not notifications) is read once per instructions version through KanbanFlow's LLM client into a schema-checked result: summary, kind, importance, needsReply, nextStep, people, companies, requests (who asked whom for what, by when), decisions, dates, files, and project and task suggestions with confidence and evidence. Suggestions above the threshold become suggested links (source `Ai`); a person's own link or rejection is never overwritten. Read with `get_mail_insight(messageId)`, `get_conversation_insight(conversationId)`; run with `read_mail_with_ai(messageId)`, `summarize_conversation_with_ai(conversationId)`, `run_mail_ai(max?)`; instructions with `get_mail_ai_prompt` and `update_mail_ai_prompt(text)` (a new version); switch an account off with `update_mail_account(accountId, aiReadingEnabled: false)`.
                - **Model:** each email is its own record, stored once even when several accounts hold it. Kinds are `Email`, `Meeting`, `FileShare` and `Notification`; direction is `Outbound` when the sender is one of the account's own addresses. Inbox and sent mail carry the labels `INBOX` and `SENT` with every provider, plus the folder name or Outlook categories.
                """,

            ["people"] = """
                ## People & Companies (Directory from the Mail)
                - **Matching:** every sender and recipient of stored mail is matched as each email arrives. An exact address is a person; a work domain is a company (a domain covers its subdomains); free-mail domains such as gmail.com, outlook.com and yahoo.com never become a company. A notice sent for someone, such as "Name (via Google Sheets)" or a calendar notice, resolves to the person behind it, not the notification address. A match is made only when exactly one candidate fits; otherwise the person or company shows as `Suggested` (made by sync, waiting for review) or, for a notice, `SuggestedNew`.
                - **People:** `list_people(query?, status?, companyId?, projectId?, limit?, cursor?)`, `get_person(personId)`, `create_person(name, title?, companyId?, aliases?, addresses?)`, `update_person(personId, name?, title?, companyId?, clearCompany?, aliases?, status?)`, `merge_people(personId, mergePersonIds)`, `split_person(personId, addresses, name?, title?)`, `get_person_timeline(personId, projectId?, accountId?, limit?, cursor?)`.
                - **Companies:** `list_companies(query?, status?, projectId?, limit?, cursor?)`, `get_company(companyId)`, `create_company(name, aliases?, domains?)`, `update_company(companyId, name?, aliases?, domains?, status?)`, `merge_companies(companyId, mergeCompanyIds)`, `split_company(companyId, domains, name?)`, `get_company_timeline(companyId, ...)`.
                - **Never overwrite:** saving a change confirms the entry and marks the value as saved (`nameSetByUser`, `titleSetByUser`, `companySetByUser`); later syncs and AI runs never overwrite it, and merges and splits stay through later syncs. To confirm without changes, call `update_person` or `update_company` with only `status: "Confirmed"`.
                - **Projects:** `get_project_directory(projectId)` lists the people and companies in a project's mail, its ties, and its free-text Company matched to one company by name or alias (the project's text is never changed). `tie_to_project(projectId, personId | companyId)` and `untie_from_project(projectId, tieId)` manage ties.
                - **Mail:** `list_mail_participants(messageIds)` gives each email's senders and recipients with their person and company. `match_mail_directory(messageId?)` matches stored mail on demand; it is idempotent. `get_directory_suggestions()` lists what waits for review.
                """,

            ["workspaces"] = """
                ## Idea & Project Workspaces (Visual Canvas, Discovery & Plan Publishing)
                - **Discover First:** Call `get_workspace_capabilities` at the start of any workspace session to inspect exact component types, placement shapes, connector rules, supported `workspace_command` operations, and cursor paging bounds. Unknown tool arguments are rejected by `IdeaWorkspaceMcpArgumentValidation`.
                - **Inspect & Resume:**
                  - `list_workspaces(kind?, status?, q?, cursor?, limit?)` -> list idea/project workspaces (`limit` `1..500`).
                  - `get_workspace_context(workspaceId)` -> restores original brief/plan, active revision, saved checkpoints, plan items, and linked project/Kanban tasks.
                  - `list_workspace_components`, `get_workspace_component`, `get_workspace_changes(workspaceId, cursor?, afterActivityId?, limit?)` -> follow `nextCursor` when paging.
                - **Edit & Coordinate Safely:**
                  - Always supply `operationId` (unique idempotency key), `expectedRevision` (concurrency check), and `actor` on mutations.
                  - Granular commands: `create_workspace`, `create_workspace_component`, `update_workspace_component`, `remove_workspace_component`, `add_workspace_placement`, `remove_component_placement`, `move_workspace_components`, `add_workspace_connector`, `remove_workspace_connector`, `add_workspace_comment`, `save_workspace_checkpoint`, or general `workspace_command`.
                - **Publish to Board:**
                  - `propose_workspace_plan` -> `accept_workspace_plan` -> `link_workspace_project` or `create_workspace_project` -> `preview_workspace_publication` -> `publish_workspace_plan`.
                """,

            ["workflows"] = """
                ## Request Workflows (End-to-End Brief, Plan & Delivery Tracking)
                - **Read & Link Inspection:**
                  - `list_requests(projectId?)` -> list tracked request workflows.
                  - `get_request_context(requestId)` -> inspect original request, revised brief, plan versions, repositories/files, task links, reported evidence (`current=false` marks stale/historical evidence), and conclusions.
                  - `get_task_workflow(taskId)` -> resolve a real Kanban task back to its parent request, plan item, repository context, and evidence.
                - **Mutate via `workflow_command`:**
                  - Always pass `actor` and a unique idempotency `key`. For every operation after the initial four (`capture`, `adopt_idea`, `create_project`, `register_repository`), also pass `requestId` and `expectedVersion` from `get_request_context` (refresh and retry with the new key only on new edits; retry identical payload + same key after lost responses).
                  - Supported `input.operation` values: `capture`, `adopt_idea`, `create_project`, `register_repository`, `attach_project`, `save_brief`, `save_plan`, `publish_plan`, `add_message`, `set_task_state`, `report_result`, `accept_result`, `conclude`, `archive`.
                  - Task drafts require stable GUID IDs (`dependencies` reference draft IDs), and evidence reports record caller observations rather than proof of execution.
                """,

            ["ideas"] = """
                ## Idea Inbox
                - `create_idea(title, body?, plan?, tags?, priority?, actor?)` -> captures a new idea.
                - `list_ideas(status?, tag?, query?, limit?)` -> lists ideas newest first (`limit` `1..500`).
                - `get_idea(ideaId)` -> inspects complete details and `promotedProjectId`.
                - `update_idea(ideaId, ..., priority?, clearPriority?)` -> partial update (`New`, `Triaging`, `Archived`, `Rejected`; pass `clearPriority: true` to clear priority back to unset; use `promote_idea` instead of setting `Promoted` manually).
                - `promote_idea(ideaId, actor?)` -> creates a new project (`Title -> Name`, `Body -> Description`, `Plan -> Goals`) inside an audited transaction.
                """,

            ["memory"] = """
                ## Knowledge-Graph Memory
                - **Retrieval:**
                  - `read_graph` -> returns up to 900 current entities (oldest first) and relations between them.
                  - `search_nodes(query, k?, scopeKey?)` -> hybrid FTS5 BM25 + semantic vector cosine + recency + usefulness search (`k` `1..100`), returning matching entities best first plus relations between matched entities.
                  - `open_nodes(names, scopeKey?)` -> opens named entities directly (missing names skipped).
                - **Mutation (Active Voice Relations):**
                  - `create_entities(entities, scopeKey?)`, `create_relations(relations, scopeKey?)`, `add_observations(observations, scopeKey?)`.
                  - `delete_entities` (soft-supersedes entities and cascades relations), `delete_observations`, `delete_relations`. Missing names on delete are silently skipped per the official MCP memory contract.
                """
        };

    public static string NormalizeTopic(string? topic) =>
        string.IsNullOrWhiteSpace(topic) ? "all" : topic.Trim().ToLowerInvariant();

    public static string GetGuide(string? topic = null)
    {
        var normalized = NormalizeTopic(topic);
        if (normalized == "all")
        {
            var sb = new StringBuilder();
            sb.AppendLine("# KanbanFlow MCP Server Guide");
            sb.AppendLine();
            sb.AppendLine("Use KanbanFlow as the single authoritative source of truth for boards, wiki docs, workspaces, request workflows, ideas, and knowledge-graph memory.");
            foreach (var key in new[] { "app", "planning", "tasks", "rules", "board", "wiki", "files", "sync", "mail", "people", "workspaces", "workflows", "ideas", "memory" })
            {
                sb.AppendLine();
                sb.AppendLine(TopicSections[key].Trim());
            }
            return sb.ToString().Trim();
        }

        if (TopicSections.TryGetValue(normalized, out var section))
            return section.Trim();

        throw new McpException(
            $"Unknown guide topic '{topic}'. Valid topics: {string.Join(", ", AvailableTopics)}.");
    }
}

[McpServerToolType]
public static class KanbanMcpGuideTools
{
    [McpServerTool(Name = "get_kanbanflow_guide")]
    [Description("Read the complete KanbanFlow MCP documentation and operating handbook, or pass a focused topic (all, app, planning, tasks, rules, board, wiki, files, sync, workspaces, workflows, ideas, memory).")]
    public static KanbanMcpGuideResult GetKanbanFlowGuide(
        [Description("Optional topic filter: all | app | planning | tasks | rules | board | wiki | files | sync | workspaces | workflows | ideas | memory (defaults to 'all').")]
        string? topic = null)
    {
        var normalized = KanbanMcpGuide.NormalizeTopic(topic);
        var guide = KanbanMcpGuide.GetGuide(normalized);
        return new KanbanMcpGuideResult(normalized, guide, KanbanMcpGuide.AvailableTopics);
    }
}

[McpServerResourceType]
public static class KanbanMcpGuideResources
{
    [McpServerResource(
        UriTemplate = "kanbanflow://guide",
        Name = "kanbanflow_guide",
        Title = "KanbanFlow MCP Complete Guide",
        MimeType = "text/markdown")]
    [Description("Complete onboarding handbook covering every KanbanFlow MCP feature, app architecture, project plan design, task/subtask authoring rules, schemas, wiki outline rules, and human attribution policy.")]
    public static string ReadFullGuide() => KanbanMcpGuide.GetGuide("all");

    [McpServerResource(
        UriTemplate = "kanbanflow://docs/app",
        Name = "kanbanflow_docs_app",
        Title = "KanbanFlow App Architecture & Feature Guide",
        MimeType = "text/markdown")]
    [Description("Detailed guide to how KanbanFlow works end-to-end across UI routes, outline vs. board ordering, File-Explorer subtasks, links, icons, wiki docs, and plan exports.")]
    public static string ReadAppDocumentation() => KanbanMcpGuide.GetGuide("app");

    [McpServerResource(
        UriTemplate = "kanbanflow://docs/tasks",
        Name = "kanbanflow_docs_tasks",
        Title = "KanbanFlow Task & Subtask Authoring Guide",
        MimeType = "text/markdown")]
    [Description("Rules for filling out projects, tasks, and unlimited-depth subtasks correctly (### Overview + ### Technical Details & Workflow, severity colors, File-Explorer attachments & links, and Definition-of-Done gates).")]
    public static string ReadTasksDocumentation() => KanbanMcpGuide.GetGuide("tasks");

    [McpServerResource(
        UriTemplate = "kanbanflow://docs/planning",
        Name = "kanbanflow_docs_planning",
        Title = "KanbanFlow Project Plan Design Guide",
        MimeType = "text/markdown")]
    [Description("Blueprint for designing a project plan in KanbanFlow (Charter, Phases, Dependency DAG, CompletionOrder sequencing, subtask breakdown, and Executive Plan Export).")]
    public static string ReadPlanningDocumentation() => KanbanMcpGuide.GetGuide("planning");

    [McpServerResource(
        UriTemplate = "kanbanflow://guide/{topic}",
        Name = "kanbanflow_guide_topic",
        Title = "KanbanFlow MCP Topic Guide",
        MimeType = "text/markdown")]
    [Description("Focused KanbanFlow MCP guide section: app, planning, tasks, rules, board, wiki, files, sync, workspaces, workflows, ideas, or memory.")]
    public static string ReadTopicGuide(string topic) => KanbanMcpGuide.GetGuide(topic);
}

public sealed record KanbanMcpGuideResult(string Topic, string Guide, IReadOnlyList<string> AvailableTopics);
