#!/usr/bin/env node

import { createUsageLogger } from "./usage-log.mjs";
import { workspaceReadTools, workspaceWriteTools, workspaceWriteActions } from "./workspace-mcp-tools.mjs";
import { workflowTools } from "./workflow-tools.mjs";
import { mailTools, mailToolNames } from "./mail-tools.mjs";
import { directoryTools, directoryToolNames } from "./directory-tools.mjs";
import { fileViewerTools, fileViewerToolNames } from "./file-viewer-tools.mjs";
import { projectFileTools, projectFileToolNames } from "./project-file-tools.mjs";
import { readCloudflareAccess, describeAccessRejection } from "./cloudflare-access.mjs";

const apiBaseUrl = (process.env.KANBANFLOW_API_URL || "http://127.0.0.1:5123").replace(/\/$/, "");
// Optional Cloudflare Access service token for a board published behind Cloudflare Access (see
// cloudflare-access.mjs). Read once. A half-set or unusable token, or one that would go to a
// plain http:// address on another machine, is reported here at startup and again by every tool
// call, which then sends nothing rather than a request that cannot succeed or would expose it.
const cloudflareAccess = readCloudflareAccess(process.env, apiBaseUrl);
// With a token, never follow a redirect: fetch would send the token on to the address it names.
// Without one, follow them as before, so a board behind an ordinary redirecting proxy still works.
const redirectMode = cloudflareAccess.configured ? "manual" : "follow";
if (cloudflareAccess.error) {
  process.stderr.write(`[kanbanflow-mcp] ${cloudflareAccess.error}\n`);
}
const defaultRestTimeoutMs = 10000;
const minRestTimeoutMs = 1;
const parsedRestTimeoutMs = Number.parseInt(process.env.KANBANFLOW_MCP_TIMEOUT_MS || String(defaultRestTimeoutMs), 10);
const restTimeoutMs = Number.isFinite(parsedRestTimeoutMs) && parsedRestTimeoutMs >= minRestTimeoutMs
  ? parsedRestTimeoutMs
  : defaultRestTimeoutMs;
// Two independent protocol hops, deliberately versioned separately (PR #259 review):
// - SUPPORTED_PROTOCOL_VERSIONS is what THIS stdio wrapper speaks to its client. `initialize`
//   echoes the client's requested revision when it is in this list, else the newest we support
//   (SUPPORTED_PROTOCOL_VERSIONS[0]) — rather than unconditionally asserting one revision.
//   2024-11-05 remains supported; it is simply no longer asserted unilaterally.
// - nativeProtocolVersion is the header sent on the HTTP hop to the app's native /mcp server
//   (the revision the ModelContextProtocol.AspNetCore 1.4 SDK negotiates). Unrelated to the
//   stdio hop above and deliberately pinned.
// Newest first — SUPPORTED_PROTOCOL_VERSIONS[0] is the fallback.
// 2025-03-26 is deliberately EXCLUDED: it requires servers to accept JSON-RPC batches
// (batching was only removed in 2025-06-18 — see that revision's changelog, "Remove support
// for JSON-RPC batching"). validateRequest() rejects arrays with -32600, so advertising
// 2025-03-26 would claim conformance we do not have. Only advertise what the handlers implement.
const SUPPORTED_PROTOCOL_VERSIONS = ["2025-06-18", "2024-11-05"];
const protocolVersion = SUPPORTED_PROTOCOL_VERSIONS[0];
const nativeProtocolVersion = "2025-06-18";

// Upper bound on a single NDJSON line. Guards against a peer that streams bytes but never
// sends a "\n" — without it, inputBuffer would grow until the process exhausts memory.
const MAX_STDIO_MESSAGE_BYTES = 8 * 1024 * 1024;

function negotiateProtocolVersion(requested) {
  // Only echo a string we actually support; anything else (absent, number, null, array,
  // unknown revision) falls back to the newest supported version.
  return typeof requested === "string" && SUPPORTED_PROTOCOL_VERSIONS.includes(requested)
    ? requested
    : protocolVersion;
}
let inputBuffer = Buffer.alloc(0);

// Requests we've received an id for but not yet answered (crash-safety, #168). A fatal
// async fault (see the process handlers below) reports a -32603 internal error for these so
// a client isn't left hanging; a request's id is cleared the moment it is answered so the
// fault path and the request's own completion can never both emit a frame for the same id.
const inFlightRequestIds = new Set();

// One recorder per wrapper process, which is one client session — the identity #477 §11 signal 1
// actually counts. Constructed here rather than lazily so the session id is stable from the first
// call. Construction and record() are both non-throwing by contract in usage-log.mjs.
const usageLogger = createUsageLogger();

const AVAILABLE_GUIDE_TOPICS = ["all", "app", "planning", "tasks", "rules", "board", "wiki", "files", "sync", "mail", "people", "workspaces", "workflows", "ideas", "memory"];

const SERVER_INSTRUCTIONS = `KanbanFlow is a shared human + AI visual project board, documentation wiki, idea workspace, workflow manager, and knowledge-graph memory server backed by SQLite + EF Core.

1. STARTUP ORIENTATION (READ FIRST)
- Call \`list_projects\` first to discover projects, counts, and IDs.
- Organizations: every project can belong to one organization (company). \`list_organizations\` lists them with their projects; \`create_project\` and \`update_project\` take \`organizationId\` or \`organizationName\` (\`clearOrganization\` removes it); \`create_organization\`, \`update_organization\` and \`delete_organization\` manage them.
- Call \`get_project_context(projectId)\` before planning or making board edits: it loads project docs summary, ordered features, tasks, and current project memory nodes (paginate \`memoryNextCursor\` if \`memoryTruncated\` is true).
- Query & Fleet coordination: use \`query_tasks(...)\` to filter tasks across ALL projects or one project by \`assignee\`, \`claimedBy\`, \`worker\`, \`status\`, \`priority\`, \`externalNumber\`, \`isBlocked\`, \`ready\`, \`estimated\`, \`planApproved\`, or \`q\`, and use \`get_active_work(projectId?, worker?)\` to see who (person or AI session) is actively working on or assigned to every task.
- Use \`get_next_tasks\` (supports \`ready\`, \`estimated\`, \`planApproved\` filters), \`get_step_context\`, \`list_project_docs\`, \`list_workspaces\`, \`list_requests\`, and \`list_ideas\` for deeper domain views.
- Built-in Documentation Section: call \`get_kanbanflow_guide(topic?)\` for \`app\`, \`planning\`, \`tasks\`, \`rules\`, \`board\`, \`wiki\`, \`files\`, \`sync\`, \`mail\`, \`people\`, \`workspaces\`, \`workflows\`, \`ideas\`, or \`memory\`, OR read MCP resources \`kanbanflow://docs/app\`, \`kanbanflow://docs/tasks\`, \`kanbanflow://docs/planning\`, \`kanbanflow://guide\`, and \`kanbanflow://guide/{topic}\`.

2. ATTRIBUTION, ENUMS & OPERATING RULES
- Always pass \`actor\` on every mutation and comment (use the human owner's name, e.g. "Alex Rivera", when acting on their behalf — never label actions as AI).
- Treat KanbanFlow as authoritative project state; do not mirror project decisions into external files or separate memory stores.
- All update tools apply partial updates cleanly: omitted fields stay untouched; empty/whitespace optional text clears nullable fields.
- Valid enum strings:
  * Status (WorkStatus): Backlog, Todo, InProgress, Review, Done
  * Priority (TaskPriority): Low, Medium, High, Critical (card severity palette: Critical=Red only, High=Yellow, Medium=Blue, Low=Gray)
  * Comment type (CommentType): Note, Decision, Question, Blocked, Handoff, Verification, Comment
  * Idea status (IdeaStatus): New, Triaging, Promoted, Archived, Rejected

3. BOARD, TASKS, FILE-EXPLORER SUBTASKS, READINESS, ACCEPTANCE CRITERIA & ACTIVITY
- Hierarchy: Project -> Feature (Phase, nestable) -> Task -> Unlimited-depth Child Tasks (parentTaskId) / File-Explorer Attachments, Web Links & Linked Docs / AcceptanceCriteria / Comments / Dependencies.
- Task summary, impact, plan & estimation standard:
  * \`executiveSummary\` (1–2 plain-English non-technical sentences, <= 1000 chars) summarizes business value; \`description\` uses \`### Overview\` and \`### Technical Details & Workflow\`.
  * \`impact\` captures the plain-English problem/why/affected users/expected outcome; \`plan\` captures concrete implementation steps (files/components, DB/API changes, test & verification steps) that reference numbered acceptance criteria (\`AC-1\`, \`AC-2\`, ...).
  * Approve concrete plans with \`approve_task_plan(taskId, actor)\` (sets \`planApprovedBy\`/\`planApprovedAt\` and detects drift via \`planDrift\` if \`plan\` or acceptance criteria change after approval).
  * Estimate leaf tasks with \`storyPoints\` (\`3, 5, 8, 13, 21\`, or \`3..1000\`); \`null\` means \`Unestimated\` (not defaulted to 3).
- Ordering separation: \`completionOrder\` sequences the Outline \`Order\` mode, card \`#step\` badges, and Executive Plan Exports independently of Kanban column \`sortOrder\`.
- File-Explorer subtasks (\`parentTaskId\`): nested child tasks stay hidden off main board columns unless \`Subtasks\` (\`?showSubtasks=true\`) is toggled, support 3-zone drag-and-drop reorder/nesting (\`PATCH /api/tasks/{id}/move-in-folder\`), and inherit parent attachments (\`<= 25 MB\`), validated \`http\`/\`https\` links (\`/api/tasks/{id}/links\`), and linked Wiki docs downward.
- Definition-of-Ready gate (\`ReadinessPolicy\`): Projects configure \`readinessPolicy\` (\`Off\` | \`Warn\` | \`Enforce\` | \`EnforceWithApproval\`; new projects default to \`Warn\`, existing migrated boards default to \`Off\`). \`Readiness\` checks four core items: \`impact\`, \`plan\`, Effort (\`storyPoints\`, \`Unestimated\` when null), and \`acceptanceCriteria\` (>= 1), plus \`plan_approval\` (\`approve_task_plan\`) under \`EnforceWithApproval\`. Subtasks inherit \`impact\`, \`plan\`, and ancestor plan approval while requiring their own \`storyPoints\` and acceptance criteria. Starting work (any move into \`InProgress\` from \`Backlog\`, \`Todo\`, \`Review\` or \`Done\`, via \`update_task_status\`, \`assign_task(..., startWork: true)\`, \`update_task\`, \`workflow_command\`, or board drag) under \`Enforce\` / \`EnforceWithApproval\` blocks with 422 unless readiness passes (including plan approval under \`EnforceWithApproval\`) or an explicit \`overrideReason\` is supplied (audit-logged).
- Definition-of-Done gate: tasks with incomplete acceptance criteria cannot transition to \`Done\` without checking them off (\`list_acceptance_criteria\` -> \`mark_acceptance_criterion_done\`) or passing an explicit \`overrideReason\` (\`update_task_status\`).
- Coordinate active work with \`assign_task\` (\`claim: true, startWork: true\` atomically assigns, claims, and moves to \`InProgress\`), \`claim_task\` (automatically assigns unassigned tasks while preserving existing assignees unless \`assignToActor: true\`), and \`release_task\`; inspect full execution context with \`get_step_context(taskId)\`; log updates with \`add_task_comment\`, attach GitHub issues atomically with \`project_github_issue\`, and inspect history via \`list_project_activity\` / \`list_task_activity\`.

4. PROJECT WIKI DOCUMENTATION (HIERARCHY, OUTLINE FORMAT & ASSETS)
- Manage wiki nodes via \`list_project_docs\`, \`get_project_doc\`, \`create_project_doc\`, \`update_project_doc\`, and \`delete_project_doc\`.
- Folders (\`isFolder: true\`), nested sub-folders, pages (\`isFolder: false\`), and child sub-pages use \`parentDocumentId\` (\`clearParent: true\` returns to root; self/descendant cycles are rejected; deleting a parent deletes its whole subtree leaf-first).
- Format wiki docs in outline style: top-level bold bullet points (\`- **Topic**\`) with indented explanations underneath (\`  - Explanation...\`).
- Links must resolve inside KanbanFlow: internal pages use \`/project/{projectId}?view=docs&doc={docId}\`, same-page anchors use GitHub-style \`#heading-slug\`, and local assets under \`LocalDocsRootPath\` use \`/api/projects/{projectId}/docs/assets/{encodedRelPath}\`.
- File viewer: task attachments, email attachments, workspace files and uploaded docs assets open inside KanbanFlow (PDF, Word, spreadsheets and CSV, Markdown, images, text and code; presentations as PDF when LibreOffice is installed). Use \`get_file_viewer(attachmentId | mailAttachmentId | projectId + assetPath)\`, \`convert_file_to_pdf\` (a workspace file's own \`contentUrl\` comes from \`get_project_file\`), and \`get_file_viewer_capabilities\` (see \`get_kanbanflow_guide("files")\`).
- Files workspace: each project gathers its mail's attachments and file links and keeps file locations (server folders, Google Drive, SharePoint, OneDrive) with \`gather_project_files\`, \`list_project_files\`, \`add_file_location\`, \`save_project_file_copy\`, \`upload_project_file\` and \`link_project_file_to_task\` (see \`get_kanbanflow_guide("files")\`).

5. EXTERNAL SYNC (AZURE DEVOPS / GITHUB)
- \`sync_project(projectId, actor?)\` pulls work items, attachments, images, and history according to Project Settings. Sync is read-only inbound unless outbound sync is explicitly implemented and requested; local tasks without an external link are never pushed outbound.
- Project mail: bind email accounts with \`add_project_mail_account\`, read with \`list_project_mail\` (\`scope\` project or all) / \`get_mail_message\` / \`list_project_conversations\`, link email to tasks with \`link_project_mail\`, and sync a connected Gmail, Microsoft 365 or IMAP account with \`sync_mail_account\` (read-only; see \`get_kanbanflow_guide("mail")\`).
- People and companies: every sender and recipient is matched to a person (\`list_people\`, \`get_person_timeline\`) and, by work domain, a company (\`list_companies\`, \`get_company_timeline\`); merge, split and confirm them, and tie them to projects (see \`get_kanbanflow_guide("people")\`).

6. IDEA INBOX, VISUAL WORKSPACES, REQUEST WORKFLOWS & MEMORY
- Ideas: capture and triage via \`create_idea\`, \`list_ideas\` (1..500), \`get_idea\`, \`update_idea\`, and \`promote_idea\`.
- Visual Workspaces: ALWAYS call \`get_workspace_capabilities\` before creating/editing components, placements, or connectors (unknown arguments are rejected). Supply \`operationId\`, \`expectedRevision\`, and \`actor\` on mutations; follow \`nextCursor\` on reads; publish via \`propose_workspace_plan\` -> \`accept_workspace_plan\` -> \`preview_workspace_publication\` -> \`publish_workspace_plan\`.
- Request Workflows: discover with \`list_requests\`, \`get_request_context\`, and \`get_task_workflow\`; mutate via \`workflow_command\` with \`actor\`, a unique idempotency \`key\`, and \`requestId\` + \`expectedVersion\` after the initial four creation operations.
- Knowledge-Graph Memory: \`read_graph\` caps at 900 current entities; prefer \`search_nodes\` (k 1..100) or \`open_nodes\` for targeted lookups, and mutate with \`create_entities\`, \`create_relations\`, \`add_observations\`, and \`delete_*\`.`;

const GUIDE_SECTIONS = {
  app: `## How KanbanFlow Works in Detail (App Architecture & UI Surfaces)
- **Runtime & Storage**
  - Single-file SQLite database (\`KANBANFLOW_DB_PATH\`) served at \`http://127.0.0.1:5123\` by a .NET 10 Blazor Interactive Server application, Minimal REST API (\`/api/*\`, OpenAPI at \`/openapi/v1.json\`), native HTTP MCP (\`POST /mcp\`), and stdio Node MCP wrapper (\`scripts/mcp-server.mjs\`).
- **Web UI Routes**
  - \`/\` -> Portfolio dashboard showing projects, completion %, active claims, next recommended task, and project creation.
  - \`/project/{id}\` -> Main project workspace defaulting to \`?view=board\`, \`?view=timeline\` (Story Points & developer velocity forecast), \`?view=calendar\` (hybrid Gantt Calendar + Month Grid with US Federal Holidays, Time Off auto-adjustment & Working Hours), or \`?view=docs&doc={docId}\`, with an always-visible top Velocity & Timeline ribbon.
  - \`/ideas\`, \`/ideas/board\`, \`/ideas/workspace/{Kind}/{SourceId}\` -> Pre-project idea inbox, gallery, persistent whiteboard canvas, checkpoints, and plan publication.
  - \`/memory\` -> Read-only Decision & Memory Map over hybrid FTS5 + semantic vector knowledge graph (\`900\` source cap; \`80\` rendered nodes / \`320\` edges).
  - \`/settings\` -> DB health diagnostics, LLM/embedding checks, and in-app test runner.
- **Project Workspace Layout & Board Controls**
  - **Collapsible 3-Pane Shell**: Left nav rail + Sticky collapsible Project Outline (\`Phases | Tasks | Steps\` toggles, \`Order | Board\` sequence toggle) + Collapsible Secondary Header Menu + Main Board / Docs surface.
  - **Visual Rules**: Card borders match parent Phase accent color; top-left pill shows global \`#step\` rank; top-right pill strictly enforces severity palette (\`Critical\`=Red only, \`High\`=Yellow, \`Medium\`=Blue, \`Low\`=Gray). Nested subtasks (\`ParentTaskId != null\`) stay hidden off the board by default until \`Subtasks (N)\` (\`?showSubtasks=true\`) is toggled.
  - **Outline-to-Board Feedback**: Hovering an outline item highlights its Phase/Task/Step hierarchy chain without duplicate cards and boosts shadow + border weight on the matching board card.
  - **Task-as-Folder Explorer**: Each task detail drawer supports stretchable left-border panel width and bottom description-border height (persisted in \`localStorage\`, double-click to reset), collapsible whole-section and per-item \`Comments & History\` timeline summaries, and an always-on Phase-to-Subtasks File-Explorer hierarchy rooted at the parent Phase/Feature (\`task-folder-phase\`, with active \`Current\` highlight, 1-click intra-phase navigation across sibling tasks/subtasks, unlimited-depth child subtasks, 3-zone drag-and-drop reorder/nesting/Phase-promotion, distinct SVG icons by node/filetype/web-link, ancestor resource inheritance, inline attachments \`<= 25 MB\` via \`/api/tasks/{id}/attachments\`, \`http\`/\`https\` web links \`/api/tasks/{id}/links\`, and linked Wiki docs \`/api/tasks/{id}/documents\`).
  - **Executive & Technical Plan Export**: \`GET /api/projects/{id}/export-plan\` (\`format=html|download-html|pdf\`, \`detail=executive|full\`, \`order=completion|board\`, plus dynamic Story Points KPIs, inline SVG velocity forecast, Phase Target Windows, and optional \`systemMap\`, \`mainDiagram\`, \`dbMigration\`, and \`legends\`).
  - **Dynamic Velocity, Schedule & Forecast API**: \`GET /api/projects/{id}/velocity\`, \`PATCH /api/projects/{id}/velocity\`, and \`GET\`/\`POST\`/\`DELETE /api/projects/{id}/time-off\` compute Story Points (\`min 3\` per leaf task, parent rollup without double counting), working-hours capacity scaling, 11 observed US Federal Holidays, Time Off blocks, forecast curves, and Gantt task segments.`,

  planning: `## How a Project Plan Is Designed in KanbanFlow
- **Core Principle (One Graph, Two Audiences)**
  - Top-level Phases (\`Feature\`), Milestones (\`ParentTaskId == null\`), and each item's \`executiveSummary\` field (with \`### Overview\` as fallback) are written in clear plain English for executives; \`### Technical Details & Workflow\`, nested File-Explorer subtasks (\`ParentTaskId != null\`), attachments, links, and Wiki pages hold deep engineering steps without cluttering management boards.
- **7-Step Plan Design Blueprint**
  - **1. Project Charter (\`Project\`)**: Populate plain-English \`Description\` (problem + business outcome), measurable \`Goals\`, \`Readme\` (architecture/repos orientation), optional \`RepositoryName\` / \`RepositoryUrl\` (shown at the top of the project page), and optional \`LocalDocsRootPath\` for Wiki visual assets.
  - **2. Delivery Phases (\`Feature\` tree)**: Group work into ordered delivery stages (or parallel functional tracks) via \`Feature.SortOrder\`; KanbanFlow assigns deterministic Phase accent colors across Outline headings and card borders.
  - **3. Top-Level Milestones (\`ParentTaskId == null\`)**: Keep 3–8 trackable deliverables per Phase instead of 50 micro-cards; optionally prefix names (\`M-01:\`, \`T-02:\`) and sequence \`CompletionOrder\` (\`#1..#N\`) independently of board \`SortOrder\`.
  - **4. Dependency DAG (\`create_dependency\`)**: Wire only true hard prerequisites (\`B depends on A\`) so \`Blocked\` badges, \`get_next_tasks\` prioritization, and Export blocker callouts stay accurate without stifling parallel work.
  - **5. Unlimited-Depth Subtask Breakdown (\`parentTaskId\`)**: Decompose complex milestones into child tasks and sub-subtasks inside the File-Explorer tree (level 1 = work step/component, level 2+ = sub-deliverable or verification check); reorder or re-nest anytime via drag-and-drop or \`PATCH /api/tasks/{id}/move-in-folder\`.
  - **6. Shared Context & Folder Inheritance**: Place specs/runbooks in nested Wiki folders (\`isFolder: true\`); attach shared files, web links, and docs at the highest milestone parent where they apply so child/grandchild subtasks inherit them automatically.
  - **7. Verification Gates, Readiness & Executive Export**: Guard milestones with crisp binary Acceptance Criteria (\`AC-1\`, \`AC-2\`, ...) referenced by concrete implementation \`plan\`s, enforce or warn via \`ReadinessPolicy\` (\`Off\`/\`Warn\`/\`Enforce\`/\`EnforceWithApproval\`), approve plans with \`approve_task_plan\`, and verify stakeholders can read \`GET /api/projects/{id}/export-plan?format=html&order=completion&detail=executive\` cleanly (plain-English summaries, impact, readiness summary, % complete without static bars, phase rollups, blockers, and optional numbered diagram legends).`,

  tasks: `## How to Fill Out Projects, Tasks & Subtasks Correctly
- **Title, Executive Summary & Two-Part Description**
  - Start titles with an action verb (plus optional tracking code like \`T-01:\` / \`M-04:\`).
  - Populate \`executiveSummary\` (<= 1000 chars) with 1–2 short, non-technical sentences explaining **what** work happens and **why** it matters to stakeholders — \`ProjectPlanReportBuilder\` exports this directly to leadership reports and child bullet summaries ahead of \`### Overview\`.
  - Format task and major subtask descriptions with two explicit headings parsed by \`ReportDescriptionParser\`:
    * \`### Overview\` -> 2–4 plain-English non-technical sentences used as fallback when \`executiveSummary\` is omitted.
    * \`### Technical Details & Workflow\` -> Concrete targets (files, services, endpoints), settings/configs, ordered execution steps, edge cases, and verification proof commands.
- **Severity / Priority Rules**
  - \`Critical\` (**Red pill ONLY**): active outage, security exposure, or hard cutover/release blocker.
  - \`High\` (**Yellow pill**): critical-path milestone or blocker for current delivery phase.
  - \`Medium\` (**Blue pill**): standard planned deliverable.
  - \`Low\` (**Gray pill**): optional improvement or future cleanup.
- **Subtasks (\`ParentTaskId\`) vs. Acceptance Criteria vs. Legacy Checklists**
  - **Full Nested Subtask (\`create_task(..., parentTaskId)\` / \`POST /api/tasks/{id}/child-tasks\`)**: Any concrete work step or sub-deliverable needing status, priority, description, files, web links, wiki docs, comments, or nested children (still 1-click checkable and draggable in the File-Explorer tree).
  - **Acceptance Criterion (\`create_acceptance_criterion\`)**: Binary pass/fail Definition-of-Done condition (\`AC-1\`, \`AC-2\`, ...) that supports optional \`planReference\` linking back to plan steps and blocks moving the task to \`Done\` until checked off or explicitly overridden.
  - **Legacy Checklist (\`Subtask\` rows)**: Upgrade existing legacy checklist items into full nested tasks via \`POST /api/tasks/{id}/promote-subtasks\` or \`POST /api/projects/{id}/promote-subtasks\`.
- **Story Points (\`storyPoints\`, min \`3\`) & Velocity Estimation**
  - Assign Fibonacci estimates (\`3, 5, 8, 13, 21\`, or \`3..1000\`) to leaf tasks/subtasks. Unset leaf tasks are \`Unestimated\` (\`null\`) rather than defaulted to \`3\` pts. Parent tasks roll up estimated child subtasks automatically without double counting.
- **Task Impact, Plan, Approval & Definition of Ready (\`ReadinessPolicy\`)**
  - Projects configure \`readinessPolicy\` (\`Off\`, \`Warn\`, \`Enforce\`, or \`EnforceWithApproval\`; new projects default to \`Warn\`).
  - Readiness checks four core items: \`impact\`, \`plan\`, Effort (\`storyPoints\`, \`Unestimated\` when null), and \`acceptanceCriteria\` (>= 1), plus \`plan_approval\` under \`EnforceWithApproval\`. Subtasks inherit \`impact\`, \`plan\`, and parent approval while requiring their own \`storyPoints\` and acceptance criteria.
  - Use \`approve_task_plan(taskId, actor)\` to sign off on a concrete \`plan\`; any post-approval edit to \`plan\` or acceptance criteria surfaces \`planDrift\` (and edits to \`impact\`, \`plan\`, \`storyPoints\`, or structural acceptance criteria invalidate prior approval).
  - Under \`Enforce\` / \`EnforceWithApproval\`, starting work (any move into \`InProgress\` from \`Backlog\`, \`Todo\`, \`Review\` or \`Done\`) fails with 422 unless readiness checks pass (plus plan approval under \`EnforceWithApproval\`) or an explicit \`overrideReason\` is provided.
- **File-Explorer Folder Resources, Ordering, Claims & Comments**
  - Upload files via \`POST /api/tasks/{id}/attachments\` (\`<= 25 MB\`), attach validated \`http\`/\`https\` links via \`POST /api/tasks/{id}/links\`, and link Wiki pages via \`POST /api/tasks/{id}/documents\`; attach shared items on the parent folder so descendants inherit automatically via \`GET /api/tasks/{id}/folder\`.
  - Keep \`Assignee\` as durable owner and use \`assign_task(..., claim: true, startWork: true)\` / \`claim_task\` / \`release_task\` when actively working on a task (claiming an unassigned task automatically assigns the actor without overwriting existing assignees unless \`assignToActor: true\`); query status across workers via \`query_tasks\` or \`get_active_work\`, set \`completionOrder\` for roadmap sequence vs. \`sortOrder\` for board/folder order, and log updates with \`Note\`, \`Decision\`, \`Question\`, \`Blocked\`, \`Handoff\`, or \`Verification\` comments.`,

  rules: `## Core Operating Rules & Conventions
- **Human Attribution (\`actor\`)**
  - Pass the human owner's name (for example \`"Alex Rivera"\`) in \`actor\` whenever editing tasks, status, comments, wiki docs, workflows, workspaces, or sync; never attribute client/board notes as AI when working as the user's assistant.
- **Authoritative State**
  - KanbanFlow is the source of truth for board tasks, acceptance criteria, project memory, workflows, and wiki docs.
- **Valid Enum Names**
  - WorkStatus: \`Backlog\`, \`Todo\`, \`InProgress\`, \`Review\`, \`Done\`
  - TaskPriority: \`Low\`, \`Medium\`, \`High\`, \`Critical\`
  - CommentType: \`Note\`, \`Decision\`, \`Question\`, \`Blocked\`, \`Handoff\`, \`Verification\`, \`Comment\`
  - IdeaStatus: \`New\`, \`Triaging\`, \`Promoted\`, \`Archived\`, \`Rejected\``,

  board: `## Board, Tasks, File-Explorer Subtasks, Acceptance Criteria & Activity
- **Orientation, Cross-Project Filtering & Fleet Workload**
  - \`list_projects\`, \`get_project\`, \`get_project_context(projectId)\`, \`get_project_board(projectId)\`, \`get_next_tasks(projectId, limit?, ready?, estimated?, planApproved?)\` (clamped 1..50), \`get_step_context(taskId)\`.
  - \`list_organizations\` (\`GET /api/organizations\`) -> every organization with its projects; \`list_projects(organizationId?)\` filters by one. \`create_organization\`, \`update_organization\` (a rename renames it on every project) and \`delete_organization\` (refused while it has projects).
  - \`query_tasks(...)\` (\`GET /api/tasks\`) -> cross-project or scoped task filter across \`projectId\`/\`projectIds\`, \`featureId\`, \`assignee\`, \`claimedBy\`, \`worker\`, \`status\`, \`priority\`, \`unassignedOnly\`, \`claimedOnly\`, \`activeWorkOnly\`, \`isBlocked\`, \`ready\`, \`estimated\`, \`planApproved\`, \`externalNumber\`/\`externalProvider\`/\`externalRepo\`, and free-text \`q\`, with status/priority/worker/readiness summary counts.
  - \`get_active_work(projectId?, worker?, exactMatch?, includeDone?)\` (\`GET /api/tasks/active-work\` & \`GET /api/projects/{id}/active-work\`) -> Fleet-ready active-worker summary grouped by worker with status breakdowns, \`unclaimedInProgress\`, and \`staleClaims\`.
- **Task & Folder Hierarchy Mutations**
  - \`create_project\` / \`update_project\` (support \`readinessPolicy\`: \`Off\` | \`Warn\` | \`Enforce\` | \`EnforceWithApproval\`, and \`cardTypes\`: the names offered in the Card type dropdown).
  - \`create_feature\`, \`create_task\` (supports \`completionOrder\`, \`parentTaskId\`, \`storyPoints\`, \`executiveSummary\`, \`impact\`, \`plan\`, \`cardType\`), \`update_task\` (supports \`cardType\`, \`executiveSummary\`, \`clearExecutiveSummary\`, \`impact\`, \`clearImpact\`, \`plan\`, \`clearPlan\`, \`storyPoints\`, \`clearStoryPoints\`, \`overrideReason\`), \`approve_task_plan(taskId, actor)\`, \`reassign_task\`, \`delete_task\`, \`create_subtask\`, \`create_dependency\`, \`project_github_issue\`.
  - Velocity & Schedule REST endpoints: \`GET /api/projects/{id}/velocity\`, \`PATCH /api/projects/{id}/velocity\`, and \`GET\`/\`POST\`/\`DELETE /api/projects/{id}/time-off\`.
  - REST Folder & Tree & Readiness operations: \`PATCH /api/tasks/{id}/impact\`, \`PATCH /api/tasks/{id}/plan\`, \`POST /api/tasks/{id}/plan/approve\`, \`POST /api/tasks/{id}/child-tasks\`, \`PATCH /api/tasks/{id}/move-in-folder\`, \`POST /api/tasks/{id}/links\`, \`/api/tasks/{id}/attachments\`, \`/api/tasks/{id}/documents\`, \`/api/tasks/{id}/folder\`, and \`POST /api/projects/{id}/promote-subtasks\`.
- **Definition of Done & Acceptance Criteria**
  - \`list_acceptance_criteria\`, \`create_acceptance_criterion\` (<= 1000 chars, optional \`completed\`, \`planReference\`), \`update_acceptance_criterion\` (supports \`planReference\`, \`clearPlanReference\`), \`mark_acceptance_criterion_done\`. Under \`Enforce\`/\`EnforceWithApproval\` \`readinessPolicy\`, moving into \`InProgress\` from any other status requires Definition of Ready (Impact, Plan, Effort, >= 1 Acceptance Criterion, plus \`approve_task_plan\` under \`EnforceWithApproval\`) or an explicit \`overrideReason\`. Tasks with open criteria require completion or an explicit \`overrideReason\` in \`update_task_status\` before moving to \`Done\`.
- **Assignments, Claims, Comments & Activity**
  - \`assign_task(taskId, assignee?, actor?, claim?, startWork?, overrideReason?)\`, \`claim_task(taskId, actor, assignToActor?)\`, \`release_task(taskId, actor?)\`, \`add_task_comment\`, \`list_project_activity\`, \`list_task_activity\`.`,

  wiki: `## Project Wiki Documentation & Visual Assets
- **Wiki Tools**
  - \`list_project_docs(projectId)\`, \`get_project_doc(projectId, docId)\`, \`create_project_doc\`, \`update_project_doc\`, \`delete_project_doc\`.
- **Folders, Sub-folders & Sub-pages**
  - Set \`isFolder: true\` for folders, nest any folder or page using \`parentDocumentId\`, pass \`clearParent: true\` to move back to root, and note \`delete_project_doc\` removes the entire nested subtree leaf-first.
- **Outline Format & Links**
  - Author wiki docs in scannable outline format: bold outline bullets (\`- **Topic**\`) with indented explanations (\`  - Explanation...\`).
  - Use \`/project/{projectId}?view=docs&doc={docId}\`, \`#heading-slug\`, or \`/api/projects/{projectId}/docs/assets/{encodedRelPath}\`. Never leave raw relative paths or \`file:///\` links.`,

  files: `## File Viewer (Attachments, Task Folders & Docs Assets)
- **Viewers:** PDF in the prebuilt PDF.js viewer, Word \`.docx\` (docx-preview), Excel/OpenDocument/CSV (SheetJS, sanitized with DOMPurify), Markdown (Markdig with the description sanitizer), images (viewer.js), text and code (highlight.js) and video. Presentations (\`.pptx\`, \`.ppt\`, \`.ppsx\`, \`.pps\`, \`.odp\`) show as PDF only when LibreOffice (\`soffice\`) is installed on the server; otherwise they offer a download, like every type without a viewer.
- **Tools:** \`get_file_viewer_capabilities\` -> viewers, extensions, every library with its pinned version and license, the large-file warning size and whether LibreOffice is available. \`get_file_viewer(attachmentId)\`, \`get_file_viewer(mailAttachmentId)\` (an email attachment) or \`get_file_viewer(projectId, assetPath)\` -> \`viewer\`, \`language\`, \`largeFile\`, \`contentUrl\`, \`downloadUrl\`, \`pdfUrl\`. \`convert_file_to_pdf\` -> the cached PDF form (\`pdfUrl\`) of a PDF or presentation.
- **REST:** \`GET /api/file-viewer\`, \`GET /api/attachments/{id}/viewer\`, \`GET /api/attachments/{id}/pdf\`, \`GET /api/projects/{id}/docs/asset-viewer/{path}\`, \`GET /api/projects/{id}/docs/asset-pdf/{path}\`, \`GET /api/mail/attachments/{id}/viewer\` and \`/pdf\`. The bytes come from the same-origin \`/api/attachments/{id}\` and \`/api/projects/{id}/docs/assets/{path}\` routes.

## Project Files Workspace (KF-41)
- **Locations:** \`list_file_locations(projectId)\`, \`add_file_location(projectId, kind, name, folder?, makeDefault?)\` with kind \`HostFolder\` (a folder on the KanbanFlow server), \`GoogleDrive\` (a folder link or id; My Drive when empty) or \`SharePoint\`/\`OneDrive\` (a folder sharing link; the person's OneDrive when empty), \`update_file_location\` (rename a cloud location, \`makeDefault\`), \`remove_file_location\` (copies saved there stay), \`browse_file_location(projectId, locationId, folder?)\`. Cloud locations need a browser sign-in: each carries \`connectUrl\`.
- **Files:** \`gather_project_files(projectId)\` collects every attachment and Google or Microsoft file link in the project's mail and the Google or Microsoft links on its tasks (oldest first; a file shared twice is listed once; repeat safely). \`list_project_files(projectId, source?, query?)\`, \`get_project_file\`, \`add_project_file_link(projectId, url, title?)\`, \`refresh_project_files(projectId, fileId?)\` (access: Available, NoAccess, Missing, Unknown).
- **Actions:** \`save_project_file_copy(projectId, fileId, locationId?, format?)\` (Google Docs, Sheets and Slides export to Office, or PDF with \`format: pdf\`; Office files in SharePoint or OneDrive can be saved as PDF), \`upload_project_file(projectId, fileName, contentBase64, contentType?, locationId?)\` (at most 20 MB over MCP), \`link_project_file_to_task(projectId, fileId, taskId)\` (a cloud file as a link, others as a stored attachment of at most 25 MB). Workspace files open in the viewer through \`GET /api/projects/{id}/files/{fileId}/viewer\`.
- **REST:** \`/api/projects/{id}/files/locations\` (GET, POST; PUT and DELETE by id; \`/browse\`; \`/connect/google\` and \`/connect/microsoft\`), \`/api/projects/{id}/files\` (GET; \`/gather\`, \`/refresh\`, \`/links\`, \`/upload\`), and per file \`/copy\`, \`/tasks\`, \`/refresh\`, \`/content\` (\`?format=pdf\`, \`?download=true\`), \`/viewer\` and \`/pdf\`.`,

  sync: `## External Work Tracker Synchronization (\`sync_project\`)
- Call \`sync_project(projectId, actor?)\` to pull Azure DevOps / GitHub items, attachments, images, and history according to Project Settings.
- Sync is strictly inbound unless outbound sync is explicitly requested and built; locally created tasks without an external link are never touched or pushed outbound.`,

  mail: `## Project Mail (Email Accounts, Sync & Import)
- Accounts: \`list_mail_accounts\`, \`get_mail_account\` (its \`connectGooglePath\` and \`connectMicrosoftPath\` are the browser sign-ins a person opens), \`create_mail_account\`, \`update_mail_account\`, \`disconnect_mail_account\`, \`delete_mail_account\`; \`set_mail_account_imap\` saves an IMAP account's server and password (never returned).
- Project bindings: \`list_project_mail_accounts\`, \`add_project_mail_account\` (by \`mailAccountId\` or \`address\`; filters \`labels\`, \`startDate\`, \`participantFilter\`, \`allMailBelongsToProject\`, \`syncEnabled\`), \`update_project_mail_account\`, \`remove_project_mail_account\`.
- Sync and import: \`sync_mail_account\` reads a connected Gmail, Microsoft 365 or IMAP account read-only; \`import_project_mail_message\` stores one email from its RFC 822 source.
- Two lists: \`scope=project\` (default) is the project's mail; \`scope=all\` is every email in the project's accounts. Mail belongs to the project by a binding rule, a verified or suggested link on it or its conversation, or as a reply to a verified email, unless marked not this project.
- Reading: \`list_project_mail\` (newest first; follow \`nextCursor\`; filters \`linkState\`, \`participant\`, \`waitingOnReply\`, \`hasAttachments\`, \`taskId\`, \`personId\`, \`companyId\`), \`list_project_conversations\`, \`get_mail_message\`, \`get_mail_conversation\`, \`get_project_mail_timeline\`, \`list_project_mail_participants\`, \`list_task_mail\`, \`get_mail_message_source\` (up to 5 MB).
- Linking: \`link_project_mail\` (an email or a whole conversation, to the project or a task or feature), \`list_project_mail_links\`, \`remove_project_mail_link\`, \`reject_project_mail\`.
- AI reading: \`get_mail_insight\`, \`read_mail_with_ai\`, \`get_conversation_insight\`, \`summarize_conversation_with_ai\`, \`run_mail_ai\`, \`get_mail_ai_prompt\`, \`update_mail_ai_prompt\`. Suggestions become suggested links (source Ai) and never overwrite a person's choice; switch an account off with \`update_mail_account(aiReadingEnabled: false)\`.`,

  people: `## People & Companies (Directory from the Mail)
- Matching: every sender and recipient of stored mail is matched as each email arrives. An exact address is a person; a work domain is a company; free-mail domains (gmail.com, outlook.com, yahoo.com and the like) never become one. A notice sent for someone ("Name (via Google Sheets)", calendar notices) resolves to the person behind it. A match is made only when exactly one candidate fits; otherwise the entry is \`Suggested\` or, for a notice, \`SuggestedNew\`.
- People: \`list_people\`, \`get_person\`, \`create_person\`, \`update_person\` (saving confirms; pass only \`status: "Confirmed"\` to confirm), \`merge_people\`, \`split_person\`, \`get_person_timeline\`.
- Companies: \`list_companies\`, \`get_company\`, \`create_company\`, \`update_company\`, \`merge_companies\`, \`split_company\`, \`get_company_timeline\`.
- Saved values (\`nameSetByUser\`, \`titleSetByUser\`, \`companySetByUser\`), merges and splits are never overwritten by later syncs or AI runs.
- Projects: \`get_project_directory\` (people and companies in the project's mail, ties, and the project's Company text matched by name), \`tie_to_project\`, \`untie_from_project\`.
- Mail: \`list_mail_participants(messageIds)\`, \`match_mail_directory(messageId?)\` (idempotent backfill), \`get_directory_suggestions\`.`,

  workspaces: `## Idea & Project Workspaces
- Call \`get_workspace_capabilities\` before creating/editing components, placements, or connectors (unknown arguments are rejected).
- Supply \`operationId\`, \`expectedRevision\`, and \`actor\` on mutations; follow \`nextCursor\` on \`list_workspaces\`, \`list_workspace_components\`, and \`get_workspace_changes\`.
- Publish accepted plans via \`propose_workspace_plan\` -> \`accept_workspace_plan\` -> \`link_workspace_project\` / \`create_workspace_project\` -> \`preview_workspace_publication\` -> \`publish_workspace_plan\`.`,

  workflows: `## Request Workflows
- Read with \`list_requests\`, \`get_request_context\`, and \`get_task_workflow\`.
- Mutate with \`workflow_command\`: always pass \`actor\` and unique \`key\`, plus \`requestId\` and \`expectedVersion\` after the initial four operations (\`capture\`, \`adopt_idea\`, \`create_project\`, \`register_repository\`).`,

  ideas: `## Idea Inbox
- Manage ideas via \`create_idea\`, \`list_ideas\` (limit 1..500), \`get_idea\`, \`update_idea\` (\`New\`, \`Triaging\`, \`Archived\`, \`Rejected\`; pass \`clearPriority: true\` to clear priority back to unset), and \`promote_idea\`.`,

  memory: `## Knowledge-Graph Memory
- Read with \`read_graph\` (capped at 900 current entities), \`search_nodes\` (hybrid BM25 + semantic, k 1..100), and \`open_nodes\`.
- Mutate with \`create_entities\`, \`create_relations\` (active voice), \`add_observations\`, \`delete_entities\`, \`delete_observations\`, and \`delete_relations\`.`
};

function getGuideContent(rawTopic) {
  const normalized = typeof rawTopic === "string" && rawTopic.trim().length > 0
    ? rawTopic.trim().toLowerCase()
    : "all";

  if (normalized === "all") {
    const sections = ["app", "planning", "tasks", "rules", "board", "wiki", "files", "sync", "mail", "people", "workspaces", "workflows", "ideas", "memory"]
      .map(key => GUIDE_SECTIONS[key]);
    return {
      topic: "all",
      guide: [
        "# KanbanFlow MCP Server Guide",
        "",
        "Use KanbanFlow as the single authoritative source of truth for boards, wiki docs, workspaces, request workflows, ideas, and knowledge-graph memory.",
        "",
        ...sections.flatMap(sec => [sec, ""])
      ].join("\n").trim(),
      availableTopics: AVAILABLE_GUIDE_TOPICS
    };
  }

  if (Object.hasOwn(GUIDE_SECTIONS, normalized)) {
    return {
      topic: normalized,
      guide: GUIDE_SECTIONS[normalized],
      availableTopics: AVAILABLE_GUIDE_TOPICS
    };
  }

  throw new McpError(-32602, `Unknown guide topic '${rawTopic}'. Valid topics: ${AVAILABLE_GUIDE_TOPICS.join(", ")}.`);
}

const tools = [
  ...workspaceReadTools,
  ...workspaceWriteTools,
  ...workflowTools,
  ...mailTools,
  ...directoryTools,
  ...fileViewerTools,
  ...projectFileTools,
  {
    name: "list_projects",
    description: "List all projects with feature and task counts and their organization (organizationId, organizationName; company is the same name). Optionally filter by organizationId or by company/organization name (case-insensitive). list_organizations shows every organization with its projects.",
    inputSchema: {
      type: "object",
      properties: {
        company: { type: "string", description: "Optional company or organization name filter (case-insensitive)." },
        organizationId: { type: "integer", minimum: 1, description: "Optional organization id filter (from list_organizations)." }
      }
    }
  },
  {
    name: "list_organizations",
    description: "List every organization (company) with its id, name, description and the projects that belong to it (id and name). Use the id as organizationId in create_project, update_project or list_projects. Projects in no organization are the ones list_projects returns with a null organizationId.",
    inputSchema: {
      type: "object",
      properties: {}
    }
  },
  {
    name: "get_project",
    description: "Get one project with ordered features and task counts.",
    inputSchema: {
      type: "object",
      properties: {
        projectId: { type: "integer", minimum: 1, description: "Project id to inspect." }
      },
      required: ["projectId"]
    }
  },
  {
    name: "list_project_tasks",
    description: "List tasks in a project as a flat ordered list, optionally filtered by assignee, claimedBy, worker, status, priority, or search query.",
    inputSchema: {
      type: "object",
      properties: {
        projectId: { type: "integer", minimum: 1, description: "Project id to inspect." },
        assignee: { type: "string", description: "Optional Assignee filter." },
        claimedBy: { type: "string", description: "Optional active ClaimedBy filter." },
        worker: { type: "string", description: "Optional filter matching Assignee OR active ClaimedBy." },
        status: { type: "string", description: "Optional status or comma-separated statuses." },
        priority: { type: "string", description: "Optional priority or comma-separated priorities." },
        q: { type: "string", description: "Optional search text." },
        excludeDone: { type: "boolean", description: "Exclude Done tasks." },
        includeSubtasks: { type: "boolean", description: "Include nested subtasks (default true)." }
      },
      required: ["projectId"]
    }
  },
  {
    name: "query_tasks",
    description: "Query and filter tasks across ALL projects or scoped project(s)/feature(s). Filter by assignee, claimedBy, worker (matches assignee OR active claim), status(es), priority(ies), blocked state, unassigned/claimed/activeWork flags, externalNumber/provider/repo (for Fleet), or free-text q. Returns matching items plus status/priority/worker summary counts.",
    inputSchema: {
      type: "object",
      properties: {
        projectId: { type: "integer", minimum: 1, description: "Optional single project id." },
        projectIds: { type: "string", description: "Optional comma-separated project ids (e.g. '7,11')." },
        featureId: { type: "integer", minimum: 1, description: "Optional feature id filter." },
        includeSubfeatures: { type: "boolean", description: "Include nested sub-features when featureId is set (default true)." },
        parentTaskId: { type: "integer", minimum: 1, description: "Optional parent task id." },
        includeSubtasks: { type: "boolean", description: "Include nested subtasks (default true)." },
        assignee: { type: "string", description: "Filter by Assignee (or 'unassigned')." },
        claimedBy: { type: "string", description: "Filter by active ClaimedBy holder." },
        worker: { type: "string", description: "Filter matching EITHER Assignee OR active ClaimedBy." },
        exactMatch: { type: "boolean", description: "Exact case-insensitive match for assignee/claimedBy/worker." },
        unassignedOnly: { type: "boolean", description: "True for unassigned only; false for assigned only." },
        claimedOnly: { type: "boolean", description: "True for active-claimed only; false for unclaimed." },
        activeWorkOnly: { type: "boolean", description: "True for tasks with active claim OR InProgress status." },
        includeStaleClaims: { type: "boolean", description: "Include expired claims when evaluating claim filters." },
        status: { type: "string", description: "Optional status or comma-separated statuses: Backlog, Todo, InProgress, Review, Done." },
        excludeDone: { type: "boolean", description: "Exclude Done tasks." },
        priority: { type: "string", description: "Optional priority or comma-separated priorities: Low, Medium, High, Critical." },
        isBlocked: { type: "boolean", description: "True for blocked tasks only; false for ready tasks." },
        hasExternalLink: { type: "boolean", description: "True for tasks linked to GitHub/Azure; false for local only." },
        externalProvider: { type: "string", description: "Optional external provider filter (GitHub, AzureDevOps)." },
        externalNumber: { type: "integer", minimum: 1, description: "Optional external issue or PR number." },
        externalRepo: { type: "string", description: "Optional external repo filter (owner/repo or repo)." },
        q: { type: "string", description: "Optional free-text search across name, summary, description, feature, project, assignee, claimedBy." },
        includeDescription: { type: "boolean", description: "Include full markdown description on returned items." },
        sortBy: { type: "string", description: "Sort field: updatedAt, createdAt, priority, status, completionOrder, sortOrder, name, id, claimedAt." },
        sortDir: { type: "string", enum: ["asc", "desc"], description: "Sort direction." },
        limit: { type: "integer", description: "Max items to return (clamped 1-500, default 100)." },
        offset: { type: "integer", minimum: 0, description: "Pagination offset (default 0)." },
        ready: { type: "boolean", description: "True for Definition-of-Ready tasks only; false for unready tasks only." },
        estimated: { type: "boolean", description: "True for tasks with explicit StoryPoints (>= 3); false for unestimated tasks." },
        planApproved: { type: "boolean", description: "True for tasks whose current plan revision is approved; false otherwise." }
      }
    }
  },
  {
    name: "get_active_work",
    description: "Get a Fleet-ready snapshot of who (person or AI session) is actively working on or assigned to tasks across all projects or one project, grouped by worker with status counts, unclaimed InProgress tasks, and stale claims.",
    inputSchema: {
      type: "object",
      properties: {
        projectId: { type: "integer", minimum: 1, description: "Optional project id to scope to one project." },
        worker: { type: "string", description: "Optional worker/assignee filter." },
        exactMatch: { type: "boolean", description: "Exact case-insensitive worker match (default false)." },
        includeDone: { type: "boolean", description: "Include Done tasks in worker status counts and assigned lists (default false)." }
      }
    }
  },
  {
    name: "assign_task",
    description: "Assign or unassign a task atomically, optionally claiming it (claim=true) and moving Backlog/Todo tasks to InProgress (startWork=true) so AI agents, humans, and Fleet know who owns and is working on the task. Pass overrideReason if startWork=true triggers an enforced ReadinessPolicy.",
    inputSchema: {
      type: "object",
      properties: {
        taskId: { type: "integer", minimum: 1, description: "Task id to assign or unassign." },
        assignee: { type: ["string", "null"], description: "Person or AI session name, or empty/null to clear Assignee." },
        actor: { type: "string", description: "Optional actor label recorded in the audit trail (default 'mcp-agent')." },
        claim: { type: "boolean", description: "Also claim/renew an active worker lease on this task atomically." },
        startWork: { type: "boolean", description: "Move Backlog or Todo tasks to InProgress atomically." },
        overrideReason: { type: "string", description: "Optional override reason when startWork=true transitions Backlog/Todo -> InProgress under an enforced ReadinessPolicy." }
      },
      required: ["taskId"]
    }
  },
  {
    name: "approve_task_plan",
    description: "Approve a task's current non-empty implementation plan revision for Definition-of-Ready enforcement (EnforceWithApproval). Emits a TaskPlanApproved activity event.",
    inputSchema: {
      type: "object",
      properties: {
        taskId: { type: "integer", minimum: 1, description: "Task id whose plan to approve." },
        actor: { type: "string", description: "Optional actor label recorded as planApprovedBy (default 'mcp-agent')." }
      },
      required: ["taskId"]
    }
  },
  {
    name: "get_task",
    description: "Get one task with feature information, subtasks, and comments.",
    inputSchema: {
      type: "object",
      properties: {
        taskId: { type: "integer", minimum: 1, description: "Task id to inspect." }
      },
      required: ["taskId"]
    }
  },
  {
    name: "get_project_board",
    description: "Get project tasks grouped by Kanban status.",
    inputSchema: {
      type: "object",
      properties: {
        projectId: { type: "integer", minimum: 1, description: "Project id to inspect." }
      },
      required: ["projectId"]
    }
  },
  {
    name: "get_project_context",
    description: "Get AI-readable project metadata, summary counts, requirements, nested features, tasks, subtasks, and comments.",
    inputSchema: {
      type: "object",
      properties: {
        projectId: { type: "integer", description: "Project id to inspect." }
      },
      required: ["projectId"]
    }
  },
  {
    name: "get_next_tasks",
    description: "Get ranked next-task recommendations for a project, including storyPoints and readiness evaluation.",
    inputSchema: {
      type: "object",
      properties: {
        projectId: { type: "integer", description: "Project id to inspect." },
        limit: { type: "integer", description: "Optional maximum number of recommendations (clamped to 1-50). Matches the REST clamp (#151) and the native tool." },
        ready: { type: "boolean", description: "Optional filter: true for Definition-of-Ready tasks only; false for unready tasks only." },
        estimated: { type: "boolean", description: "Optional filter: true for tasks with explicit StoryPoints (>= 3); false for unestimated tasks." },
        planApproved: { type: "boolean", description: "Optional filter: true for tasks whose current plan revision is approved; false otherwise." }
      },
      required: ["projectId"]
    }
  },
  {
    name: "claim_task",
    description: "Claim a task for an AI or human actor, or renew your own claim. Automatically assigns unassigned tasks to the claiming actor (preserving an existing assignee unless assignToActor=true). Another actor's fresh claim conflicts; after the configured TTL, takeover is audited as TaskClaimStolen.",
    inputSchema: {
      type: "object",
      properties: {
        taskId: { type: "integer", description: "Task id to claim." },
        actor: { type: "string", description: "Actor claiming the task." },
        assignToActor: { type: ["boolean", "null"], description: "Optional. Null assigns only when unassigned; true overwrites Assignee with actor; false leaves Assignee untouched." }
      },
      required: ["taskId", "actor"]
    }
  },
  {
    name: "release_task",
    description: "Release a task claimed by the same actor. Actor defaults to \"mcp-agent\" when omitted.",
    inputSchema: {
      type: "object",
      properties: {
        taskId: { type: "integer", description: "Task id to release." },
        actor: { type: "string", description: "Optional actor releasing the task. Defaults to \"mcp-agent\" (mirrors the native tool)." }
      },
      required: ["taskId"]
    }
  },
  {
    name: "unblock_worker_card",
    description: "Clear a workerBlocked stall flag so an operator can lease or start the card again. Resets stallRetryCount and writes an audited note.",
    inputSchema: {
      type: "object",
      properties: {
        taskId: { type: "integer", description: "Task id to unblock." },
        actor: { type: "string", description: "Operator clearing the block." }
      },
      required: ["taskId", "actor"]
    }
  },
  {
    name: "update_task_status",
    description: "Move a task to a different Kanban status. Moving into InProgress from any other status under Enforce/EnforceWithApproval ReadinessPolicy refuses unready tasks (HTTP 422), and moving to Done refuses unmet acceptance criteria (HTTP 422); pass overrideReason to record an audited bypass.",
    inputSchema: {
      type: "object",
      properties: {
        taskId: { type: "integer", description: "Task id to update." },
        status: {
          type: "string",
          enum: ["Backlog", "Todo", "InProgress", "Review", "Done"],
          description: "New task status."
        },
        actor: {
          type: "string",
          description: "Optional actor label recorded in the audit trail (default 'mcp-agent')."
        },
        overrideReason: {
          type: "string",
          description: "Optional. Needed only to bypass an enforced Definition-of-Ready gate (any move into InProgress) or Definition-of-Done gate (-> Done) with a short explanation recorded as an audited Verification comment."
        }
      },
      required: ["taskId", "status"]
    }
  },
  {
    name: "add_task_comment",
    description: "Add a comment to a task's activity stream.",
    inputSchema: {
      type: "object",
      properties: {
        taskId: { type: "integer", description: "Task id to comment on." },
        text: { type: "string", description: "Comment text." },
        author: { type: "string", description: "Optional comment author." },
        type: {
          type: "string",
          enum: ["Note", "Decision", "Question", "Blocked", "Handoff", "Verification", "Comment"],
          description: "Optional typed handoff comment kind. Defaults to Note. Comment is accepted for backwards compatibility."
        }
      },
      required: ["taskId", "text"]
    }
  },

  // ── Authoring tools (R-2.2): agents can create + update + delete the entities they need. ──

  {
    name: "create_project",
    description: "Create a new project. Optional fields set its organization (organizationId from list_organizations, or organizationName, which matches an organization by name or creates it; company is the older name for organizationName), first-class documentation surfaces (description, goals, readme markdown), repository metadata (repositoryName, repositoryUrl), readinessPolicy (Off | Warn | Enforce | EnforceWithApproval), and System Map integration (systemMapStudioUrl, systemMapSlug, systemMapSourcePath).",
    inputSchema: {
      type: "object",
      properties: {
        name: { type: "string", description: "Project name (required, ≤200 chars)." },
        organizationId: { type: "integer", minimum: 1, description: "Optional organization id (from list_organizations) the project belongs to." },
        organizationName: { type: "string", description: "Optional organization name (≤120 chars): an existing organization with this name (case-insensitive), or a new one." },
        company: { type: "string", description: "Older name for organizationName: the company or organization name (≤120 chars)." },
        description: { type: "string", description: "Optional short description (markdown)." },
        goals: { type: "string", description: "Optional high-level goals (markdown)." },
        readme: { type: "string", description: "Optional living README for the project (markdown). Primary documentation surface for agents." },
        repositoryName: { type: "string", description: "Optional short source repository name (e.g., owner/repo, ≤200 chars)." },
        repositoryUrl: { type: "string", description: "Optional clickable http/https URL of the source repository (≤2048 chars)." },
        readinessPolicy: { type: "string", enum: ["Off", "Warn", "Enforce", "EnforceWithApproval"], description: "Optional Definition-of-Ready policy: Off | Warn | Enforce | EnforceWithApproval (defaults to Warn)." },
        cardTypes: { type: "array", items: { type: "string", maxLength: 40 }, maxItems: 30, description: "Optional card types offered in the Card type dropdown, in order. Defaults to Task, Bug, Enhancement, Chore." },
        systemMapStudioUrl: { type: "string", description: "Optional System Map Studio base URL (e.g., http://127.0.0.1:5130 or https://systemmap.heystack.studio)." },
        systemMapSlug: { type: "string", description: "Optional System Map Studio system slug (e.g., sbe) for live export diagrams." },
        systemMapSourcePath: { type: "string", description: "Optional custom server file/directory path or direct http/https URL to a *-map-data.js/.json file." }
      },
      required: ["name"]
    }
  },
  {
    name: "update_project",
    description: "Update project metadata, organization, repository metadata, readinessPolicy, forecast schedule settings, System Map configuration, and living documentation. Move a project to an organization with organizationId (from list_organizations) or organizationName (an existing organization by name, or a new one); clearOrganization removes it from its organization; company is the older name for organizationName. For optional fields: omit or null to preserve, empty/whitespace to clear, non-empty text to replace.",
    inputSchema: {
      type: "object",
      properties: {
        projectId: { type: "integer", minimum: 1, description: "Project id to update." },
        name: { type: ["string", "null"], description: "Optional new project name (omit or null to preserve existing name; must be non-blank if provided)." },
        organizationId: { type: ["integer", "null"], minimum: 1, description: "Optional organization id (from list_organizations) to move the project to." },
        organizationName: { type: ["string", "null"], description: "Optional organization name (<=120 chars) to move the project to: an existing organization (case-insensitive) or a new one. Empty/whitespace clears." },
        clearOrganization: { type: "boolean", description: "Set true to remove the project from its organization." },
        company: { type: ["string", "null"], description: "Older name for organizationName (<=120 chars): omit or null to preserve, empty/whitespace to clear, non-empty text to replace." },
        executiveSummary: { type: ["string", "null"], maxLength: 1000, description: "Short non-technical summary (<= 1000 chars) for Executive Project Plans: omit or null to preserve, empty/whitespace to clear, non-empty text to replace." },
        clearExecutiveSummary: { type: "boolean", description: "Set true to clear executiveSummary back to unset." },
        description: { type: ["string", "null"], description: "Markdown description: omit or null to preserve, empty/whitespace to clear, non-empty text to replace." },
        goals: { type: ["string", "null"], description: "Markdown goals: omit or null to preserve, empty/whitespace to clear, non-empty text to replace." },
        readme: { type: ["string", "null"], description: "Markdown README: omit or null to preserve, empty/whitespace to clear, non-empty text to replace." },
        repositoryName: { type: ["string", "null"], description: "Short source repository name: omit or null to preserve, empty/whitespace to clear, non-empty text to replace." },
        repositoryUrl: { type: ["string", "null"], description: "Source repository URL (http/https): omit or null to preserve, empty/whitespace to clear, non-empty text to replace." },
        readinessPolicy: { type: ["string", "null"], description: "Optional Definition-of-Ready policy: Off | Warn | Enforce | EnforceWithApproval." },
        cardTypes: { type: ["array", "null"], items: { type: "string", maxLength: 40 }, maxItems: 30, description: "Full list of card types for the Card type dropdown, in order: omit or null to preserve, an empty list restores the defaults. Cards keep a type that is taken off the list." },
        targetVelocityPointsPerDay: { type: ["number", "null"], description: "Optional planned velocity in Story Points per workday (> 0 and <= 500)." },
        clearTargetVelocity: { type: "boolean", description: "Set true to clear targetVelocityPointsPerDay back to automatic measured velocity." },
        includeWeekendsInForecast: { type: ["boolean", "null"], description: "Optional flag to count weekends (7-day weeks) in timeline forecasts." },
        excludeUsHolidaysInForecast: { type: ["boolean", "null"], description: "Optional flag to exclude US Federal Holidays from timeline forecasts." },
        systemMapStudioUrl: { type: ["string", "null"], description: "System Map Studio base URL: omit or null to preserve, empty/whitespace to clear, non-empty text to replace." },
        systemMapSlug: { type: ["string", "null"], description: "System Map Studio system slug: omit or null to preserve, empty/whitespace to clear, non-empty text to replace." },
        systemMapSourcePath: { type: ["string", "null"], description: "Custom map file/folder path or http/https URL: omit or null to preserve, empty/whitespace to clear, non-empty text to replace." },
        actor: { type: "string", description: "Optional actor label recorded in the audit trail (default 'mcp-agent')." }
      },
      required: ["projectId"]
    }
  },
  {
    name: "create_organization",
    description: "Create an organization (company) that projects can belong to. Names are unique without regard to case or spacing; creating a name that exists fails and names the existing organization.",
    inputSchema: {
      type: "object",
      properties: {
        name: { type: "string", description: "Organization name (required, <=120 chars)." },
        description: { type: "string", description: "Optional markdown description." },
        actor: { type: "string", description: "Optional actor label recorded in the audit trail (default 'mcp-agent')." }
      },
      required: ["name"]
    }
  },
  {
    name: "update_organization",
    description: "Rename an organization or change its description. Omit or pass null to keep a field; an empty description clears it. A rename also renames the organization on every one of its projects.",
    inputSchema: {
      type: "object",
      properties: {
        organizationId: { type: "integer", minimum: 1, description: "The organization id (from list_organizations)." },
        name: { type: ["string", "null"], description: "Optional new name (<=120 chars)." },
        description: { type: ["string", "null"], description: "Optional markdown description: omit or null to keep, empty/whitespace to clear." },
        actor: { type: "string", description: "Optional actor label recorded in the audit trail (default 'mcp-agent')." }
      },
      required: ["organizationId"]
    }
  },
  {
    name: "delete_organization",
    description: "Delete an organization that has no projects. An organization with projects is refused: move its projects with update_project (organizationId) or clear them (clearOrganization) first. Projects are never deleted by this tool.",
    inputSchema: {
      type: "object",
      properties: {
        organizationId: { type: "integer", minimum: 1, description: "The organization id (from list_organizations)." },
        actor: { type: "string", description: "Optional actor label recorded in the audit trail (default 'mcp-agent')." }
      },
      required: ["organizationId"]
    }
  },
  {
    name: "create_feature",
    description: "Create a feature inside a project. Optionally nest under a parent feature via parentFeatureId (cycle-protected).",
    inputSchema: {
      type: "object",
      properties: {
        projectId: { type: "integer", minimum: 1, description: "Project id this feature belongs to." },
        name: { type: "string", description: "Feature name (≤200 chars)." },
        description: { type: "string", description: "Optional feature description (markdown)." },
        parentFeatureId: { type: "integer", minimum: 1, description: "Optional parent feature id for nesting." },
        sortOrder: { type: "integer", minimum: 0, description: "Optional sort order within parent." }
      },
      required: ["projectId", "name"]
    }
  },
  {
    name: "update_feature",
    description: "Update an existing feature. For description: omit or null to preserve, empty/whitespace to clear, non-empty text to replace. Set parentFeatureId to 0 to make it top-level (cycle-protected).",
    inputSchema: {
      type: "object",
      properties: {
        featureId: { type: "integer", minimum: 1, description: "Feature id to update." },
        name: { type: "string", description: "New name (required by API; must be non-empty)." },
        executiveSummary: { type: ["string", "null"], maxLength: 1000, description: "Short non-technical summary (<= 1000 chars) for Executive Project Plans: omit or null to preserve, empty/whitespace to clear, non-empty text to replace." },
        clearExecutiveSummary: { type: "boolean", description: "Set true to clear executiveSummary back to unset." },
        description: { type: ["string", "null"], description: "Markdown description: omit or null to preserve, empty/whitespace to clear, non-empty text to replace." },
        parentFeatureId: { type: "integer", minimum: 0, description: "New parent feature id, or 0 to make top-level." },
        sortOrder: { type: "integer", minimum: 0, description: "New sort order within parent." }
      },
      required: ["featureId", "name"]
    }
  },
  {
    name: "delete_feature",
    description: "Delete a feature. Cascades to its tasks and their children. Errors if the feature has child features (delete those first).",
    inputSchema: {
      type: "object",
      properties: {
        featureId: { type: "integer", minimum: 1, description: "Feature id to delete." }
      },
      required: ["featureId"]
    }
  },
  {
    name: "project_github_issue",
    description: "Atomically create one board task with its verified GitHub identity and audit. Same-project retries return the existing card unchanged; conflicts require reconciliation. Does not write to GitHub.",
    inputSchema: {
      type: "object",
      properties: {
        featureId: { type: "integer", minimum: 1 },
        name: { type: "string", maxLength: 500 },
        repositoryExternalId: { type: "string" },
        repositoryOwner: { type: "string" },
        repositoryName: { type: "string" },
        externalNodeId: { type: "string" },
        externalNumber: { type: "integer", minimum: 1 },
        url: { type: "string" },
        description: { type: "string", description: "Complete original Markdown; whitespace is preserved." },
        status: { type: "string", enum: ["Backlog", "Todo", "InProgress", "Review", "Done"] },
        priority: { type: "string", enum: ["Low", "Medium", "High", "Critical"] },
        assignee: { type: "string" },
        sortOrder: { type: "number" },
        actor: { type: "string" },
        overrideReason: { type: "string", maxLength: 1000, description: "Optional override reason when projecting straight into InProgress under an enforced ReadinessPolicy; recorded as an audited Verification comment." }
      },
      required: ["featureId", "name", "repositoryExternalId", "repositoryOwner", "repositoryName", "externalNodeId", "externalNumber", "url"]
    }
  },
  {
    name: "create_task",
    description: "Create a task inside a feature. Defaults: status=Backlog, priority=Low.",
    inputSchema: {
      type: "object",
      properties: {
        featureId: { type: "integer", minimum: 1, description: "Feature id this task belongs to." },
        name: { type: "string", description: "Task name (≤500 chars)." },
        description: { type: "string", description: "Optional task description (markdown)." },
        status: {
          type: "string",
          enum: ["Backlog", "Todo", "InProgress", "Review", "Done"],
          description: "Optional initial status. Defaults to Backlog."
        },
        priority: {
          type: "string",
          enum: ["Low", "Medium", "High", "Critical"],
          description: "Optional initial priority. Defaults to Low."
        },
        assignee: { type: "string", description: "Optional free-text assignee label." },
        sortOrder: { type: "number", description: "Optional finite task rank within the column; may be fractional." },
        completionOrder: { type: "number", description: "Optional finite execution/completion order rank (decoupled from board sortOrder)." },
        parentTaskId: { type: "integer", minimum: 1, description: "Optional parent task id in the same feature for nested child subtasks." },
        storyPoints: { type: "integer", minimum: 3, description: "Optional developer story points estimate (minimum 3; omit for null/Unestimated)." },
        executiveSummary: { type: "string", maxLength: 1000, description: "Optional short non-technical summary (<= 1000 chars) exported to Executive Project Plans." },
        impact: { type: "string", maxLength: 2000, description: "Optional why/value & blast-radius statement (<= 2000 chars)." },
        plan: { type: "string", description: "Optional markdown execution & verification plan mapped to acceptance criteria (AC-1..N)." },
        overrideReason: { type: "string", description: "Optional override reason if creating directly in InProgress under an enforced ReadinessPolicy." },
        systemMapViewSlug: { type: "string", maxLength: 120, description: "Optional System Map Studio view slug linking this task to a diagram view." },
        systemMapNodeId: { type: "string", maxLength: 120, description: "Optional System Map Studio node id linking this task to a node on the diagram." },
        cardType: { type: "string", maxLength: 40, description: "Optional card type, one of the project's cardTypes from get_project_context (e.g. Bug, Task; case-insensitive)." },
        actor: { type: "string", description: "Optional actor label recorded in the audit trail (default 'mcp-agent')." }
      },
      required: ["featureId", "name"]
    }
  },
  {
    name: "update_task",
    description: "Update task fields (name, description, impact, plan, storyPoints, status, priority, assignee, cardType). For optional text fields: omit or null to preserve, empty/whitespace to clear, non-empty text to replace. Use update_task_status for status-only or reassign_task to move between features.",
    inputSchema: {
      type: "object",
      properties: {
        taskId: { type: "integer", minimum: 1, description: "Task id to update." },
        name: { type: "string", description: "New name (required by API; must be non-empty)." },
        executiveSummary: { type: ["string", "null"], maxLength: 1000, description: "Short non-technical summary (<= 1000 chars) for Executive Project Plans: omit or null to preserve, empty/whitespace to clear, non-empty text to replace." },
        clearExecutiveSummary: { type: "boolean", description: "Set true to clear executiveSummary back to unset." },
        impact: { type: ["string", "null"], maxLength: 2000, description: "Why/value & blast-radius statement (<= 2000 chars): omit or null to preserve, empty/whitespace to clear, non-empty text to replace." },
        clearImpact: { type: "boolean", description: "Set true to clear impact back to unset." },
        plan: { type: ["string", "null"], description: "Markdown execution & verification plan: omit or null to preserve, empty/whitespace to clear, non-empty text to replace. Changing plan clears prior approval." },
        clearPlan: { type: "boolean", description: "Set true to clear plan (and plan approval) back to unset." },
        description: { type: ["string", "null"], description: "Markdown description: omit or null to preserve, empty/whitespace to clear, non-empty text to replace." },
        status: {
          type: "string",
          enum: ["Backlog", "Todo", "InProgress", "Review", "Done"],
          description: "New status."
        },
        priority: {
          type: "string",
          enum: ["Low", "Medium", "High", "Critical"],
          description: "New priority."
        },
        assignee: { type: ["string", "null"], description: "Assignee label: omit or null to preserve, empty/whitespace to clear, non-empty text to replace." },
        sortOrder: { type: "number", description: "New finite task rank within the column; may be fractional." },
        completionOrder: { type: "number", description: "Optional finite execution/completion order rank (decoupled from board sortOrder)." },
        clearCompletionOrder: { type: "boolean", description: "Set true to clear explicit completionOrder back to automatic dependency ordering." },
        parentTaskId: { type: "integer", minimum: 0, description: "Optional parent task id to nest under (0 removes parent)." },
        clearParentTask: { type: "boolean", description: "Set true to promote a nested subtask back to top level." },
        storyPoints: { type: "integer", minimum: 3, description: "Optional developer story points estimate (minimum 3)." },
        clearStoryPoints: { type: "boolean", description: "Set true to clear explicit story points back to unset." },
        systemMapViewSlug: { type: ["string", "null"], maxLength: 120, description: "System Map Studio view slug: omit or null to preserve, empty/whitespace to clear." },
        systemMapNodeId: { type: ["string", "null"], maxLength: 120, description: "System Map Studio node id: omit or null to preserve, empty/whitespace to clear." },
        clearSystemMapLink: { type: "boolean", description: "Set true to clear both systemMapViewSlug and systemMapNodeId." },
        cardType: { type: ["string", "null"], maxLength: 40, description: "Card type, one of the project's cardTypes (case-insensitive): omit or null to preserve, empty/whitespace to clear." },
        assignedRole: { type: ["string", "null"], description: "Squad role: frontend, backend, qa, infra, or any. Omit or null to preserve, empty to clear." },
        clearAssignedRole: { type: "boolean", description: "Set true to clear assignedRole back to any." },
        requiredCapabilities: { type: ["array", "null"], items: { type: "string" }, description: "Required CLI names: claude, codex, agy." },
        clearRequiredCapabilities: { type: "boolean", description: "Set true to clear required CLI capabilities." },
        preferredCli: { type: ["string", "null"], description: "Preferred CLI: claude, codex, or agy." },
        clearPreferredCli: { type: "boolean", description: "Set true to clear preferredCli." },
        overrideReason: { type: "string", description: "Optional override reason when moving into InProgress under an enforced ReadinessPolicy (use update_task_status for Done overrides)." }
      },
      required: ["taskId", "name"]
    }
  },
  {
    name: "delete_task",
    description: "Delete a task. Cascades to its subtasks, acceptance criteria, comments, and dependencies. Activity row remains in audit log.",
    inputSchema: {
      type: "object",
      properties: {
        taskId: { type: "integer", minimum: 1, description: "Task id to delete." },
        actor: { type: "string", description: "Optional actor label recorded in the audit trail (default 'mcp-agent')." }
      },
      required: ["taskId"]
    }
  },
  {
    name: "reassign_task",
    description: "Reassign a task to a different feature (typically in the same project). Project-boundary enforcement (#83) rejects a cross-project move with a 422.",
    inputSchema: {
      type: "object",
      properties: {
        taskId: { type: "integer", minimum: 1, description: "Task id to reassign." },
        featureId: { type: "integer", minimum: 1, description: "Target feature id." }
      },
      required: ["taskId", "featureId"]
    }
  },
  {
    name: "get_step_context",
    description: "AI agent's primary entry point: returns one task (including impact, plan, approval, readiness evaluation, storyPoints) plus feature breadcrumb, numbered acceptance criteria (AC-N + planReference), recursive subtasks, resolved dependencies (with names + status + IsComplete), recent comments (latest first), related requirements, and recent activity events. One call instead of five round-trips.",
    inputSchema: {
      type: "object",
      properties: {
        taskId: { type: "integer", minimum: 1, description: "Task id to bundle context for." }
      },
      required: ["taskId"]
    }
  },

  // ── Subtask CRUD ───────────────────────────────────────────────────

  {
    name: "list_subtasks",
    description: "List all subtasks for a task (ordered by SortOrder). Returns a flat list with ParentSubtaskId so the caller can build a tree.",
    inputSchema: {
      type: "object",
      properties: {
        taskId: { type: "integer", minimum: 1, description: "Task id whose subtasks to list." }
      },
      required: ["taskId"]
    }
  },
  {
    name: "create_subtask",
    description: "Create a subtask under a task. Optionally nest under a parent subtask via parentSubtaskId (cycle-protected).",
    inputSchema: {
      type: "object",
      properties: {
        taskId: { type: "integer", minimum: 1, description: "Task id this subtask belongs to." },
        text: { type: "string", description: "Subtask text (required, non-empty)." },
        parentSubtaskId: { type: "integer", minimum: 1, description: "Optional parent subtask id (must belong to the same task)." },
        sortOrder: { type: "integer", minimum: 0, description: "Optional sort order within the parent group." }
      },
      required: ["taskId", "text"]
    }
  },
  {
    name: "update_subtask",
    description: "Update a subtask's text, completed flag, parent, and/or sort order. Set parentSubtaskId to 0 to detach from any parent (make top-level under the task).",
    inputSchema: {
      type: "object",
      properties: {
        subtaskId: { type: "integer", minimum: 1, description: "Subtask id to update." },
        text: { type: "string", description: "New text. If omitted, text is left unchanged." },
        completed: { type: "boolean", description: "New completed flag." },
        parentSubtaskId: { type: "integer", minimum: 0, description: "New parent subtask id, or 0 to detach." },
        sortOrder: { type: "integer", minimum: 0, description: "New sort order within parent group." }
      },
      required: ["subtaskId"]
    }
  },
  {
    name: "mark_subtask_done",
    description: "Convenience: toggle a subtask's completed flag without supplying its text. Equivalent to update_subtask with only the completed field set.",
    inputSchema: {
      type: "object",
      properties: {
        subtaskId: { type: "integer", minimum: 1, description: "Subtask id to mark." },
        completed: { type: "boolean", description: "True to mark done, false to mark not-done." }
      },
      required: ["subtaskId", "completed"]
    }
  },
  {
    name: "delete_subtask",
    description: "Delete a subtask. Cascades to any child subtasks under it.",
    inputSchema: {
      type: "object",
      properties: {
        subtaskId: { type: "integer", minimum: 1, description: "Subtask id to delete." }
      },
      required: ["subtaskId"]
    }
  },

  // ── Acceptance criterion CRUD ──────────────────────────────────────

  {
    name: "list_acceptance_criteria",
    description: "List acceptance criteria for a task (ordered by SortOrder).",
    inputSchema: {
      type: "object",
      properties: {
        taskId: { type: "integer", minimum: 1, description: "Task id whose acceptance criteria to list." }
      },
      required: ["taskId"]
    }
  },
  {
    name: "create_acceptance_criterion",
    description: "Create an acceptance criterion on a task. Acceptance criteria are checkable definition-of-done items separate from subtasks.",
    inputSchema: {
      type: "object",
      properties: {
        taskId: { type: "integer", minimum: 1, description: "Task id this acceptance criterion belongs to." },
        text: { type: "string", description: "Acceptance criterion text (required, non-empty)." },
        sortOrder: { type: "integer", minimum: 0, description: "Optional sort order within the task's criteria list." },
        completed: { type: "boolean", description: "Optional initial completion state (default false)." },
        planReference: { type: "string", maxLength: 64, description: "Optional reference into the task's Plan (<= 64 chars, e.g. 'Step 2')." }
      },
      required: ["taskId", "text"]
    }
  },
  {
    name: "update_acceptance_criterion",
    description: "Update an acceptance criterion's text, completed flag, sort order, and/or planReference.",
    inputSchema: {
      type: "object",
      properties: {
        acId: { type: "integer", minimum: 1, description: "Acceptance criterion id to update." },
        text: { type: "string", description: "New text. If omitted, text is left unchanged." },
        completed: { type: "boolean", description: "New completed flag." },
        sortOrder: { type: "integer", minimum: 0, description: "New sort order." },
        planReference: { type: ["string", "null"], maxLength: 64, description: "Optional reference into the task's Plan (<= 64 chars). Omit to leave unchanged." },
        clearPlanReference: { type: "boolean", description: "Set true to clear planReference back to null." }
      },
      required: ["acId"]
    }
  },
  {
    name: "mark_acceptance_criterion_done",
    description: "Convenience: toggle an acceptance criterion's completed flag without supplying its text. Equivalent to update_acceptance_criterion with only the completed field set.",
    inputSchema: {
      type: "object",
      properties: {
        acId: { type: "integer", minimum: 1, description: "Acceptance criterion id to mark." },
        completed: { type: "boolean", description: "Optional. True (the default) marks done, false marks not-done." }
      },
      // `completed` is OPTIONAL, matching the native /mcp tool of the same name (#438). It was
      // required here while native defaulted it to true, so the identical call succeeded on one
      // transport and failed -32602 on the other. Relaxing rather than tightening keeps every
      // existing caller working, and the default the tool NAME implies is the useful one.
      required: ["acId"]
    }
  },
  {
    name: "delete_acceptance_criterion",
    description: "Delete an acceptance criterion.",
    inputSchema: {
      type: "object",
      properties: {
        acId: { type: "integer", minimum: 1, description: "Acceptance criterion id to delete." }
      },
      required: ["acId"]
    }
  },

  // ── Task dependency CRUD ───────────────────────────────────────────

  {
    name: "list_dependencies",
    description: "List dependencies involving a task — both directions (tasks this task depends on, and tasks that depend on this task).",
    inputSchema: {
      type: "object",
      properties: {
        taskId: { type: "integer", minimum: 1, description: "Task id whose dependencies to list." }
      },
      required: ["taskId"]
    }
  },
  {
    name: "create_dependency",
    description: "Create a dependency between two tasks (same project; cycle-protected). For type=DependsOn, taskId is the blocked task and otherTaskId is the blocker. For type=Blocks, taskId is the blocker and otherTaskId is the blocked task. Defaults to DependsOn.",
    inputSchema: {
      type: "object",
      properties: {
        taskId: { type: "integer", minimum: 1, description: "Route task id (interpreted via 'type': blocked when DependsOn, blocker when Blocks)." },
        otherTaskId: { type: "integer", minimum: 1, description: "The other task in the relationship — the blocker (when type=DependsOn) or the blocked task (when type=Blocks)." },
        type: {
          type: "string",
          enum: ["DependsOn", "Blocks"],
          description: "Optional dependency direction. Defaults to DependsOn."
        }
      },
      required: ["taskId", "otherTaskId"]
    }
  },
  {
    name: "delete_dependency",
    description: "Delete a task dependency by its id.",
    inputSchema: {
      type: "object",
      properties: {
        dependencyId: { type: "integer", minimum: 1, description: "Dependency id to delete." }
      },
      required: ["dependencyId"]
    }
  },

  // ── Activity ────────────────────────────────────────────────────────

  {
    name: "list_project_activity",
    description: "Read retained project history, including child changes. Pass includePage=true for items, total, nextBeforeId; use nextBeforeId as beforeId for older entries. Default response remains an array.",
    inputSchema: {
      type: "object",
      properties: {
        projectId: { type: "integer", minimum: 1, description: "Project id whose activity to list." },
        beforeId: { type: "integer", minimum: 1, description: "Older-than cursor from nextBeforeId." },
        includePage: { type: "boolean", description: "Return paging metadata with the events." },
        limit: { type: "integer", minimum: 1, maximum: 500, description: "Optional max number of events. Server clamps to [1, 500] and defaults to 100." }
      },
      required: ["projectId"]
    }
  },
  {
    name: "list_task_activity",
    description: "Read retained task history, including child changes. Pass includePage=true for items, total, nextBeforeId; use nextBeforeId as beforeId for older entries. Default response remains an array.",
    inputSchema: {
      type: "object",
      properties: {
        taskId: { type: "integer", minimum: 1, description: "Task id whose activity to list." },
        beforeId: { type: "integer", minimum: 1, description: "Older-than cursor from nextBeforeId." },
        includePage: { type: "boolean", description: "Return paging metadata with the events." },
        limit: { type: "integer", minimum: 1, maximum: 500, description: "Optional max number of events. Server clamps to [1, 500] and defaults to 100." }
      },
      required: ["taskId"]
    }
  },

  // ── Idea inbox CRUD (#180) ─────────────────────────────────────────

  {
    name: "create_idea",
    description: "Capture a new idea in the inbox. Always starts status=New. Promote it later with promote_idea.",
    inputSchema: {
      type: "object",
      properties: {
        title: { type: "string", description: "Idea title (required, ≤500 chars)." },
        body: { type: "string", description: "Optional markdown brain-dump body." },
        plan: { type: "string", description: "Optional markdown plan (problem · approach · scope · value)." },
        tags: { type: "string", description: "Optional comma-separated tags." },
        priority: {
          type: "string",
          enum: ["Low", "Medium", "High", "Critical"],
          description: "Optional priority."
        },
        actor: { type: "string", description: "Optional actor label recorded in the audit trail." }
      },
      required: ["title"]
    }
  },
  {
    name: "list_ideas",
    description: "List ideas with optional status/tag/search filters. Use to triage the inbox before promoting.",
    inputSchema: {
      type: "object",
      properties: {
        status: {
          type: "string",
          enum: ["New", "Triaging", "Promoted", "Archived", "Rejected"],
          description: "Optional status filter."
        },
        tag: { type: "string", description: "Optional case-insensitive tag substring filter." },
        q: { type: "string", description: "Optional case-insensitive search across title + body." },
        limit: { type: "integer", description: "Optional max results (clamped to 1-500)." },
        offset: { type: "integer", minimum: 0, description: "Optional offset for paging." }
      }
    }
  },
  {
    name: "get_idea",
    description: "Get one idea in detail (title, body, plan, status, tags, priority, promoted project id).",
    inputSchema: {
      type: "object",
      properties: {
        ideaId: { type: "integer", minimum: 1, description: "Idea id to inspect." }
      },
      required: ["ideaId"]
    }
  },
  {
    name: "update_idea",
    description: "Update mutable idea fields (title, body, plan, status, tags, priority). For body/plan/tags: omit or null to preserve, empty/whitespace to clear, non-empty text to replace. Use clearPriority to unset priority. Other omitted/null fields are left unchanged.",
    inputSchema: {
      type: "object",
      properties: {
        ideaId: { type: "integer", minimum: 1, description: "Idea id to update." },
        expectedWorkflowVersion: { type: "integer", minimum: 0, description: "workflowVersion from the original get_idea/list_ideas read. Reload after a conflict before editing again." },
        title: { type: "string", description: "New title (≤500 chars)." },
        body: { type: ["string", "null"], description: "Markdown body: omit or null to preserve, empty/whitespace to clear, non-empty text to replace." },
        plan: { type: ["string", "null"], description: "Markdown plan: omit or null to preserve, empty/whitespace to clear, non-empty text to replace." },
        status: {
          type: "string",
          // `Promoted` is DERIVED and deliberately absent (#283): the service rejects it here, so
          // advertising it would hand agents a status that always 400s. promote_idea is its only
          // writer. (list_ideas keeps it — filtering by promoted ideas is legitimate.)
          enum: ["New", "Triaging", "Archived", "Rejected"],
          description: "New status. 'Promoted' is derived and terminal — use promote_idea (it also creates the linked project); an already-promoted idea cannot be moved to another status either, though its other fields stay editable."
        },
        tags: { type: ["string", "null"], description: "Comma-separated tags: omit or null to preserve, empty/whitespace to clear, non-empty text to replace." },
        priority: {
          type: ["string", "null"],
          enum: ["Low", "Medium", "High", "Critical", null],
          description: "New priority. Omit or send null to leave it unchanged unless clearPriority is true."
        },
        clearPriority: { type: "boolean", description: "Set to true to unset the current priority. Omit priority when clearing it." },
        actor: { type: "string", description: "Optional actor label recorded in the audit trail." }
      },
      required: ["ideaId", "expectedWorkflowVersion"]
    }
  },
  {
    name: "promote_idea",
    description: "Promote an idea into a new project (Title→Name, Body→Description, Plan→Goals). Fails if already promoted. Returns the idea id and new project id.",
    inputSchema: {
      type: "object",
      properties: {
        ideaId: { type: "integer", minimum: 1, description: "Idea id to promote." },
        actor: { type: "string", description: "Optional actor label recorded in the audit trail." }
      },
      required: ["ideaId"]
    }
  },

  // ── Knowledge-graph memory tools (#224) — official MCP memory server contract ──
  // These proxy to the NATIVE MCP server at POST {API}/mcp (stateless Streamable HTTP) rather
  // than a REST route: the knowledge-graph semantics (name resolution, dupe skipping, cascade)
  // live in the native tools, and forwarding keeps one source of truth. Shapes match
  // modelcontextprotocol/servers src/memory exactly; scopeKey/actor are optional extensions.

  {
    name: "create_entities",
    description: "Create multiple new entities in the knowledge-graph memory. Entities whose name already exists are ignored; returns only the newly created entities.",
    inputSchema: {
      type: "object",
      properties: {
        entities: {
          type: "array",
          description: "Entities to create.",
          items: {
            type: "object",
            properties: {
              name: { type: "string", description: "Unique entity name (identity text)." },
              entityType: { type: "string", description: "Free-form entity type label (e.g. 'person', 'project')." },
              observations: { type: "array", items: { type: "string" }, description: "Optional atomic facts about the entity." }
            },
            required: ["name", "entityType"]
          }
        },
        scopeKey: { type: "string", description: "Optional memory namespace key (default 'knowledge-graph')." },
        actor: { type: "string", description: "Optional actor label recorded in the audit trail." }
      },
      required: ["entities"]
    }
  },
  {
    name: "create_relations",
    description: "Create multiple new relations between existing knowledge-graph entities (directed, active voice). Exact duplicates are skipped; errors if a referenced entity does not exist.",
    inputSchema: {
      type: "object",
      properties: {
        relations: {
          type: "array",
          description: "Relations to create.",
          items: {
            type: "object",
            properties: {
              from: { type: "string", description: "Source entity name." },
              to: { type: "string", description: "Target entity name." },
              relationType: { type: "string", description: "Active-voice relation verb (e.g. 'works_at')." }
            },
            required: ["from", "to", "relationType"]
          }
        },
        scopeKey: { type: "string", description: "Optional memory namespace key (default 'knowledge-graph')." },
        actor: { type: "string", description: "Optional actor label recorded in the audit trail." }
      },
      required: ["relations"]
    }
  },
  {
    name: "add_observations",
    description: "Add new observations to existing knowledge-graph entities. Already-present observations are skipped; returns the observations actually added per entity. Errors if an entity does not exist.",
    inputSchema: {
      type: "object",
      properties: {
        observations: {
          type: "array",
          description: "Additions per entity.",
          items: {
            type: "object",
            properties: {
              entityName: { type: "string", description: "Name of the entity to add observations to." },
              contents: { type: "array", items: { type: "string" }, description: "Observation strings to add." }
            },
            required: ["entityName", "contents"]
          }
        },
        scopeKey: { type: "string", description: "Optional memory namespace key (default 'knowledge-graph')." },
        actor: { type: "string", description: "Optional actor label recorded in the audit trail." }
      },
      required: ["observations"]
    }
  },
  {
    name: "delete_entities",
    description: "Delete entities from the knowledge-graph memory by name, cascading their relations. Missing names are silently skipped. Deletion is a soft-supersede — audit history remains.",
    inputSchema: {
      type: "object",
      properties: {
        entityNames: { type: "array", items: { type: "string" }, description: "Names of the entities to delete." },
        scopeKey: { type: "string", description: "Optional memory namespace key (default 'knowledge-graph')." },
        actor: { type: "string", description: "Optional actor label recorded in the audit trail." }
      },
      required: ["entityNames"]
    }
  },
  {
    name: "delete_observations",
    description: "Delete specific observations from knowledge-graph entities. Missing entities or observations are silently skipped.",
    inputSchema: {
      type: "object",
      properties: {
        deletions: {
          type: "array",
          description: "Deletions per entity.",
          items: {
            type: "object",
            properties: {
              entityName: { type: "string", description: "Name of the entity to delete observations from." },
              observations: { type: "array", items: { type: "string" }, description: "Observation strings to remove." }
            },
            required: ["entityName", "observations"]
          }
        },
        scopeKey: { type: "string", description: "Optional memory namespace key (default 'knowledge-graph')." },
        actor: { type: "string", description: "Optional actor label recorded in the audit trail." }
      },
      required: ["deletions"]
    }
  },
  {
    name: "delete_relations",
    description: "Delete relations from the knowledge-graph memory (matched exactly). Missing relations or entities are silently skipped.",
    inputSchema: {
      type: "object",
      properties: {
        relations: {
          type: "array",
          description: "Relations to delete.",
          items: {
            type: "object",
            properties: {
              from: { type: "string", description: "Source entity name." },
              to: { type: "string", description: "Target entity name." },
              relationType: { type: "string", description: "Relation verb to match." }
            },
            required: ["from", "to", "relationType"]
          }
        },
        scopeKey: { type: "string", description: "Optional memory namespace key (default 'knowledge-graph')." },
        actor: { type: "string", description: "Optional actor label recorded in the audit trail." }
      },
      required: ["relations"]
    }
  },
  {
    name: "read_graph",
    description: "Read the entire knowledge-graph memory: every current entity and the relations between them (capped at the first 900 entities).",
    inputSchema: {
      type: "object",
      properties: {
        scopeKey: { type: "string", description: "Optional memory namespace key (default 'knowledge-graph')." }
      }
    }
  },
  {
    name: "search_nodes",
    description: "Search the knowledge-graph memory (hybrid semantic + keyword retrieval; degrades to keyword when embeddings are unavailable). Returns matching entities plus only the relations between them.",
    inputSchema: {
      type: "object",
      properties: {
        query: { type: "string", description: "Free-text query; matches names, types, and observations." },
        k: { type: "integer", minimum: 1, maximum: 100, description: "Optional max entities to return (default 10)." },
        scopeKey: { type: "string", description: "Optional memory namespace key (default 'knowledge-graph')." }
      },
      required: ["query"]
    }
  },
  {
    name: "open_nodes",
    description: "Open specific knowledge-graph entities by name: returns those entities plus only the relations between them. Missing names are silently skipped.",
    inputSchema: {
      type: "object",
      properties: {
        names: { type: "array", items: { type: "string" }, description: "Names of the entities to open." },
        scopeKey: { type: "string", description: "Optional memory namespace key (default 'knowledge-graph')." }
      },
      required: ["names"]
    }
  },
  {
    name: "get_kanbanflow_guide",
    description: "Read the complete KanbanFlow MCP onboarding guide and documentation, or pass a focused topic (all, app, planning, tasks, rules, board, wiki, files, sync, workspaces, workflows, ideas, memory).",
    inputSchema: {
      type: "object",
      properties: {
        topic: { type: "string", description: "Optional topic filter: all | app | planning | tasks | rules | board | wiki | files | sync | workspaces | workflows | ideas | memory (defaults to 'all')." }
      }
    }
  },
  {
    name: "sync_project",
    description: "Synchronize external work items (Azure DevOps or GitHub) into the project's local Kanban board according to its Project Settings. Locally created tasks without an external link are never pushed outbound.",
    inputSchema: {
      type: "object",
      properties: {
        projectId: { type: "integer", minimum: 1, description: "Project id (from list_projects)." },
        actor: { type: "string", description: "Optional actor label recorded in the audit trail (default 'mcp-agent')." }
      },
      required: ["projectId"]
    }
  },
  {
    name: "list_project_docs",
    description: "List all wiki documentation pages and folders in a project ordered by pinned status and sort order.",
    inputSchema: {
      type: "object",
      properties: {
        projectId: { type: "integer", minimum: 1, description: "Project id." }
      },
      required: ["projectId"]
    }
  },
  {
    name: "get_project_doc",
    description: "Read the full Markdown content and metadata of one project wiki documentation page or folder.",
    inputSchema: {
      type: "object",
      properties: {
        projectId: { type: "integer", minimum: 1, description: "Project id." },
        docId: { type: "integer", minimum: 1, description: "Document or folder id." }
      },
      required: ["projectId", "docId"]
    }
  },
  {
    name: "create_project_doc",
    description: "Create a new Markdown wiki documentation page or folder (optionally nested under parentDocumentId).",
    inputSchema: {
      type: "object",
      properties: {
        projectId: { type: "integer", minimum: 1, description: "Project id." },
        title: { type: "string", description: "Page or folder title (required, <= 200 chars)." },
        category: { type: "string", description: "Optional category label." },
        content: { type: "string", description: "Markdown body or folder overview notes." },
        isPinned: { type: "boolean", description: "Pin to Quick Links in the wiki sidebar." },
        parentDocumentId: { type: "integer", minimum: 1, description: "Optional parent folder or page id for nesting." },
        isFolder: { type: "boolean", description: "True to create a folder; false to create a page." },
        actor: { type: "string", description: "Optional actor label recorded in UpdatedBy and the audit trail." }
      },
      required: ["projectId", "title"]
    }
  },
  {
    name: "update_project_doc",
    description: "Update an existing project wiki page/folder (title, category, markdown content, pinned state, parent folder/page, or folder flag). Omitted fields stay unchanged.",
    inputSchema: {
      type: "object",
      properties: {
        projectId: { type: "integer", minimum: 1, description: "Project id." },
        docId: { type: "integer", minimum: 1, description: "Document or folder id to update." },
        title: { type: "string", description: "Optional updated title." },
        category: { type: "string", description: "Optional updated category." },
        content: { type: "string", description: "Optional updated Markdown body." },
        isPinned: { type: "boolean", description: "Optional updated pin state." },
        parentDocumentId: { type: "integer", minimum: 0, description: "Optional parent folder/page id (0 clears parent)." },
        clearParent: { type: "boolean", description: "True to move the page or folder back to project wiki root." },
        isFolder: { type: "boolean", description: "Optional folder flag update." },
        actor: { type: "string", description: "Optional actor label recorded in UpdatedBy and the audit trail." }
      },
      required: ["projectId", "docId"]
    }
  },
  {
    name: "delete_project_doc",
    description: "Delete a project wiki documentation page or folder (and any nested sub-folders/sub-pages inside it leaf-first).",
    inputSchema: {
      type: "object",
      properties: {
        projectId: { type: "integer", minimum: 1, description: "Project id." },
        docId: { type: "integer", minimum: 1, description: "Document or folder id to delete." },
        actor: { type: "string", description: "Optional actor label recorded in the audit trail." }
      },
      required: ["projectId", "docId"]
    }
  },
  {
    name: "list_project_memory",
    description: "List shared project memory notes that every Claude, Codex and GSD lane can read.",
    inputSchema: {
      type: "object",
      properties: {
        projectId: { type: "integer", minimum: 1, description: "Project id." },
        includeSuperseded: { type: "boolean", description: "When true, include superseded notes." }
      },
      required: ["projectId"]
    }
  },
  {
    name: "create_project_memory",
    description: "Write a shared project memory note. Pass author or agentName, optional provider and tags, and optional supersedesId.",
    inputSchema: {
      type: "object",
      properties: {
        projectId: { type: "integer", minimum: 1 },
        title: { type: "string" },
        content: { type: "string" },
        author: { type: "string" },
        agentName: { type: "string" },
        provider: { type: "string" },
        tags: { type: "string" },
        supersedesId: { type: "integer" }
      },
      required: ["projectId", "title", "content"]
    }
  },
  {
    name: "delete_project_memory",
    description: "Delete a shared project memory note by id.",
    inputSchema: {
      type: "object",
      properties: {
        projectId: { type: "integer", minimum: 1 },
        noteId: { type: "integer", minimum: 1 },
        actor: { type: "string" }
      },
      required: ["projectId", "noteId"]
    }
  },
  {
    name: "list_task_handoffs",
    description: "Read the structured lane handoff log for a card before taking the work over.",
    inputSchema: {
      type: "object",
      properties: { taskId: { type: "integer", minimum: 1 } },
      required: ["taskId"]
    }
  },
  {
    name: "create_task_handoff",
    description: "Append a structured handoff to a card. GitHub PR and issue URLs are linked onto the card automatically.",
    inputSchema: {
      type: "object",
      properties: {
        taskId: { type: "integer", minimum: 1 },
        agentName: { type: "string" },
        summary: { type: "string" },
        machineId: { type: "string" },
        provider: { type: "string" },
        nextStep: { type: "string" },
        branch: { type: "string" },
        prUrl: { type: "string" },
        issueUrl: { type: "string" },
        status: { type: "string" }
      },
      required: ["taskId", "agentName", "summary"]
    }
  },
  {
    name: "get_task_lease",
    description: "Read the active timed lease on a card.",
    inputSchema: {
      type: "object",
      properties: { taskId: { type: "integer", minimum: 1 } },
      required: ["taskId"]
    }
  },
  {
    name: "acquire_task_lease",
    description: "Acquire a timed exclusive lease on a card for a machine lane. Another lane's fresh lease conflicts.",
    inputSchema: {
      type: "object",
      properties: {
        taskId: { type: "integer", minimum: 1 },
        machineId: { type: "string" },
        laneId: { type: "string" },
        provider: { type: "string" },
        ttlSeconds: { type: "integer" }
      },
      required: ["taskId", "machineId", "laneId"]
    }
  },
  {
    name: "heartbeat_task_lease",
    description: "Renew a card lease you hold. Pass rateLimited=true to release it so another lane can fail over.",
    inputSchema: {
      type: "object",
      properties: {
        taskId: { type: "integer", minimum: 1 },
        machineId: { type: "string" },
        laneId: { type: "string" },
        provider: { type: "string" },
        ttlSeconds: { type: "integer" },
        rateLimited: { type: "boolean" }
      },
      required: ["taskId", "machineId", "laneId"]
    }
  },
  {
    name: "release_task_lease",
    description: "Release a card lease held by the same machine and lane.",
    inputSchema: {
      type: "object",
      properties: {
        taskId: { type: "integer", minimum: 1 },
        machineId: { type: "string" },
        laneId: { type: "string" }
      },
      required: ["taskId", "machineId", "laneId"]
    }
  },
  {
    name: "report_fleet_capabilities",
    description: "Heartbeat a Fleet PC/VM and persist detected CLI capabilities (claude, codex, agy).",
    inputSchema: {
      type: "object",
      properties: {
        machineId: { type: "string" },
        displayName: { type: "string" },
        capabilities: { type: "array" },
        roles: { type: "array", items: { type: "string" } },
        preferredCli: { type: "string" }
      },
      required: ["machineId"]
    }
  },
  {
    name: "get_task_fleet_activity",
    description: "Read one card's Fleet leases, handoffs, verifier rounds and linked memory notes.",
    inputSchema: {
      type: "object",
      properties: { taskId: { type: "integer", minimum: 1 } },
      required: ["taskId"]
    }
  },
  {
    name: "get_task_fleet_routing",
    description: "Read a card's squad/CLI routing and eligible Fleet machines.",
    inputSchema: {
      type: "object",
      properties: { taskId: { type: "integer", minimum: 1 } },
      required: ["taskId"]
    }
  },
  {
    name: "record_orchestrator_decision",
    description: "Append an orchestrator decision. kind and summary are required; amountUsd is required for spend.",
    inputSchema: {
      type: "object",
      properties: {
        actor: { type: "string" }, kind: { type: "string" }, summary: { type: "string" },
        taskId: { type: "integer" }, machineId: { type: "string" }, laneId: { type: "string" },
        reason: { type: "string" }, reversible: { type: "boolean" }, reverseAction: { type: "string" },
        reverseArgs: { type: "object" }, audience: { type: "string" }, recommendation: { type: "string" },
        amountUsd: { type: "number" }
      },
      required: ["actor", "kind", "summary"]
    }
  },
  {
    name: "list_orchestrator_decisions",
    description: "List orchestrator decisions newest first.",
    inputSchema: {
      type: "object",
      properties: {
        since: { type: "string" }, taskId: { type: "integer" }, audience: { type: "string" },
        status: { type: "string" }, limit: { type: "integer" }
      }
    }
  }
];

process.stdin.on("data", chunk => {
  inputBuffer = Buffer.concat([inputBuffer, chunk]);
  readMessages();
});

// A client that writes its requests and then closes stdin is shutting down normally, not
// crashing — closing stdin must not be treated as license to drop a response that is still
// waiting on its REST round-trip (inFlightRequestIds, #168 above). Each REST hop is individually
// bounded by restTimeoutMs (an AbortController fires at that mark — see restJson/
// nativeMcpToolCall); most tools make one hop, so the deadline below (that same bound plus a
// small margin) is generous, but a compound tool that awaits two hops sequentially (get_task)
// can legitimately still be running when it fires — measured: two 3s hops, each individually well
// under a 4s per-request timeout, together still reach the deadline branch below (4s timeout + 1s
// margin measured from "end", vs. ~6s for both hops in sequence). If it fires with request(s)
// still tracked, they are named on stderr (see the branch below) rather than left silent as
// before — this is a backstop against a
// genuine hang, not a promise that every tool settles inside it. The exit code stays 0 even then:
// an MCP supervisor (Claude Code among others) may treat a non-zero exit as a server failure, and
// this shutdown is still orderly from the transport's own point of view — the stderr line is the
// signal, not the exit code (see the issue's Open questions for the case against changing that).
//
// PRECONDITION this does NOT cover: the client must keep READING stdout, not merely keep it open.
// process.stdout.write() is a blocking, synchronous syscall on Windows (Node's own documented
// behavior for pipes on this platform); a peer that holds its read end open but never drains it
// makes that write block once a response exceeds the OS pipe buffer, freezing this entire
// single-threaded process — including the drainInterval below and its own deadline, since neither
// can run until the blocked write returns. Measured: a 2.6MB response with no reader is still
// blocked at 5s; the identical response with a reader completes in ~140ms. Not redesigned here:
// every real MCP client reads its own stdout continuously by construction (that's how it receives
// ANY response, not just this one), so a peer that stops reading without closing is already
// violating the transport's own contract, independent of this fix.
process.stdin.on("end", () => {
  // On POSIX, a pipe write can still be QUEUED (not yet flushed to the OS) when write() returns,
  // so checking inFlightRequestIds alone could exit before the last frame is actually sent.
  // writableLength is 0 immediately after a synchronous Windows write (measured) and also reads 0
  // once stdout is EPIPE-broken (measured), so this adds real POSIX safety without changing
  // Windows behavior or risking a wedge against a dead pipe.
  const drained = () => inFlightRequestIds.size === 0 && process.stdout.writableLength === 0;
  if (drained()) {
    process.exit(0);
    return;
  }
  const deadline = Date.now() + restTimeoutMs + 1000;
  const drainInterval = setInterval(() => {
    if (drained()) {
      clearInterval(drainInterval);
      process.exit(0);
      return;
    }
    if (Date.now() > deadline) {
      clearInterval(drainInterval);
      // Request(s) genuinely still in flight at the deadline: their REST call may already have
      // completed (or still will) server-side, so answering them here with an error would
      // actively mislead a client that retries a "failed" write which in fact succeeded — the
      // same silence-over-a-false-answer reasoning as leaving them unanswered today. Named on
      // stderr instead so it is at least observable; exit code stays 0 on purpose (see above).
      if (inFlightRequestIds.size > 0) {
        try {
          process.stderr.write(`[kanbanflow-mcp] exiting with request(s) still in flight after ${restTimeoutMs + 1000}ms: ${JSON.stringify([...inFlightRequestIds])}\n`);
        } catch {
          // stderr is unavailable too (see its own "error" listener below) — nothing else to do.
        }
      }
      process.exit(0);
    }
  }, 25);
});
process.stdin.resume();

// Crash-safety (#168): a rejected promise with no catch handler, or a throw in a callback
// outside the per-request try/catch, would otherwise terminate this long-running stdio
// wrapper and silently drop every subsequent request. Log the fault to STDERR only — stdout
// carries the JSON-RPC framing and any stray byte there corrupts the stream — answer any
// in-flight request with an internal error (the -32603 is itself a JSON-RPC frame and so
// correctly goes to stdout), and stay alive. process.exit is deliberately NOT called: a
// single bad turn must not take the server down.
function reportFatal(kind, reason) {
  try {
    const detail = reason instanceof Error ? (reason.stack || reason.message) : String(reason);
    process.stderr.write(`[kanbanflow-mcp] ${kind}: ${detail}\n`);
  } catch {
    // stderr itself is unavailable — nothing safe is left to do.
  }
  // Snapshot the ids: writeError clears each from the set as it responds.
  for (const id of [...inFlightRequestIds]) {
    try {
      writeError(id, -32603, `Internal error (${kind}).`);
    } catch {
      // A failed write must not re-enter the fault handler.
    }
  }
}

process.on("unhandledRejection", reason => reportFatal("unhandledRejection", reason));
process.on("uncaughtException", error => reportFatal("uncaughtException", error));

// A client that stops reading stdout (closes/destroys its read side, or simply exits without
// draining it) makes every subsequent process.stdout.write() fail with EPIPE. That failure
// surfaces asynchronously as an "error" event, on its own event-loop tick — never as a
// synchronous throw from write() itself (verified: 60 writes after the peer closed, 0 synchronous
// throws). A Node stream with zero "error" listeners throws that error back into the event loop,
// which — with no listener here — would reach uncaughtException on a LATER tick than the one that
// started the write, cascading into reportFatal: reportFatal answers EVERY currently in-flight id
// when it runs (see its own comment above), not just the one that faulted, so an EPIPE on one
// response would force-claim a DIFFERENT, still-genuinely-pending request and exit before its own
// real REST completion (measured live — see the PR's test evidence for the before/after trace).
//
// This does NOT recover the lost response — EPIPE is permanent, so this client was never going to
// see it, listener or not. What swallowing it here actually buys: no stack trace per failed write
// (there can be many, not one — measured 56 of 60 in one run), and the drain above is left to run
// to its own real completion instead of being cut short by a fault that has nothing to do with it.
let stdoutErrorLogged = false;
process.stdout.on("error", error => {
  if (stdoutErrorLogged) return;
  stdoutErrorLogged = true;
  try {
    process.stderr.write(`[kanbanflow-mcp] stdout error (client stopped reading): ${error.code || error.message}\n`);
  } catch {
    // Best-effort only: a synchronous throw here would be caught, but if the client has ALSO
    // stopped reading stderr, this write fails the same way stdout's did — asynchronously, past
    // this catch. process.stderr's own "error" listener below is what actually stops THAT from
    // reaching uncaughtException and re-triggering the exact cascade this listener exists to avoid
    // (measured: both pipes dead with no stderr listener, exit at 78-98ms via the force-claim
    // above; with it, 400ms+, i.e. the real REST completion).
  }
});

// Same failure shape as the stdout listener above, for the stderr writes IN this file (this one's
// own catch block just above, and reportFatal's, #168): if the client has also stopped reading
// stderr, those writes fail asynchronously too, and with no listener here THAT reaches
// uncaughtException and cascades into reportFatal exactly as an unguarded stdout EPIPE would.
// There is nothing else to do with a broken stderr but drop it — it is already the last-resort
// logging channel (see reportFatal's own comment above).
process.stderr.on("error", () => {});

class McpError extends Error {
  constructor(code, message, data = undefined) {
    super(message);
    this.code = code;
    this.data = data;
  }
}

function readMessages() {
  // Newline-delimited JSON per the MCP stdio spec. A chunk may split mid-message,
  // so anything after the last newline is retained in inputBuffer until it completes.
  while (inputBuffer.length > 0) {
    const newlineIndex = inputBuffer.indexOf("\n");
    if (newlineIndex === -1) {
      // Bound the retained partial: a peer that never sends "\n" would otherwise grow
      // inputBuffer without limit until the process runs out of memory.
      if (inputBuffer.length > MAX_STDIO_MESSAGE_BYTES) {
        inputBuffer = Buffer.alloc(0); // drop the oversized partial; do not try to parse it
        writeMessage({
          jsonrpc: "2.0",
          id: null,
          error: {
            code: -32700,
            message: `Parse error: message exceeded ${MAX_STDIO_MESSAGE_BYTES} bytes without a newline delimiter`,
          },
        });
      }
      return; // partial message; wait for more input
    }

    // Slice the line off first so a throw inside handleRawMessage cannot re-process it.
    const line = inputBuffer.subarray(0, newlineIndex).toString("utf8");
    inputBuffer = inputBuffer.subarray(newlineIndex + 1);

    // Tolerate CRLF senders and blank keep-alive lines.
    const rawMessage = line.replace(/\r$/, "").trim();
    if (rawMessage.length === 0) continue;

    handleRawMessage(rawMessage);
  }
}

function handleRawMessage(rawMessage) {
  let message;
  try {
    message = JSON.parse(rawMessage);
  } catch (error) {
    writeError(null, -32700, `Parse error: ${error.message}`);
    return;
  }

  // Track answerable request ids (crash-safety #168) so reportFatal can respond -32603 for an
  // in-flight request instead of leaving the client hanging. The id is removed once the request
  // settles; claimResponse also removes it on the first response so no id is answered twice.
  const trackedId = isPlainObject(message) && hasRequestId(message)
    && isValidJsonRpcId(message.id) && message.id !== null ? message.id : undefined;
  if (trackedId !== undefined) inFlightRequestIds.add(trackedId);

  handleMessage(message)
    .catch(error => {
      if (hasRequestId(message)) {
        writeError(message.id, error.code ?? -32000, error.message, error.data);
      }
    })
    .finally(() => {
      if (trackedId !== undefined) inFlightRequestIds.delete(trackedId);
    });
}

async function handleMessage(message) {
  const validation = validateRequest(message);
  if (!validation.ok) {
    if (validation.shouldRespond) {
      writeError(validation.id, -32600, validation.message);
    }
    return;
  }

  const { id, method, params } = message;
  const shouldRespond = hasRequestId(message);

  if (method === "initialize") {
    if (!shouldRespond) return;
    writeResult(id, {
      protocolVersion: negotiateProtocolVersion(message?.params?.protocolVersion),
      capabilities: { tools: {}, resources: {} },
      serverInfo: { name: "kanbanflow-mcp", version: "0.1.0" },
      instructions: SERVER_INSTRUCTIONS
    });
    return;
  }

  if (method === "notifications/initialized") {
    return;
  }

  if (method === "resources/list") {
    if (!shouldRespond) return;
    writeResult(id, {
      resources: [
        {
          uri: "kanbanflow://guide",
          name: "kanbanflow_guide",
          title: "KanbanFlow MCP Complete Guide",
          description: "Complete onboarding handbook covering all KanbanFlow MCP features, app architecture, project plan design, task/subtask authoring rules, workflows, schemas, wiki formatting, and operating rules.",
          mimeType: "text/markdown"
        },
        {
          uri: "kanbanflow://docs/app",
          name: "kanbanflow_docs_app",
          title: "KanbanFlow App Architecture & Feature Guide",
          description: "Detailed guide to how KanbanFlow works end-to-end across UI routes, outline vs. board ordering, File-Explorer subtasks, links, icons, wiki docs, and plan exports.",
          mimeType: "text/markdown"
        },
        {
          uri: "kanbanflow://docs/tasks",
          name: "kanbanflow_docs_tasks",
          title: "KanbanFlow Task & Subtask Authoring Guide",
          description: "Rules for filling out projects, tasks, and unlimited-depth subtasks correctly (### Overview + ### Technical Details & Workflow, severity colors, File-Explorer attachments & links, and Definition-of-Done gates).",
          mimeType: "text/markdown"
        },
        {
          uri: "kanbanflow://docs/planning",
          name: "kanbanflow_docs_planning",
          title: "KanbanFlow Project Plan Design Guide",
          description: "Blueprint for designing a project plan in KanbanFlow (Charter, Phases, Dependency DAG, CompletionOrder sequencing, subtask breakdown, and Executive Plan Export).",
          mimeType: "text/markdown"
        }
      ]
    });
    return;
  }

  if (method === "resources/templates/list") {
    if (!shouldRespond) return;
    writeResult(id, {
      resourceTemplates: [
        {
          uriTemplate: "kanbanflow://guide/{topic}",
          name: "kanbanflow_guide_topic",
          title: "KanbanFlow MCP Topic Guide",
          description: "Focused KanbanFlow MCP guide section: app, planning, tasks, rules, board, wiki, files, sync, workspaces, workflows, ideas, or memory.",
          mimeType: "text/markdown"
        }
      ]
    });
    return;
  }

  if (method === "resources/read") {
    if (!shouldRespond) return;
    const uri = params?.uri;
    const validDocsTopics = new Set(["app", "tasks", "planning"]);
    if (typeof uri !== "string") {
      throw new McpError(-32602, `Unknown resource URI '${uri}'. Expected 'kanbanflow://guide', 'kanbanflow://guide/{topic}', or 'kanbanflow://docs/{app|tasks|planning}'.`);
    }
    let suffix = null;
    const decodeUriSuffix = (raw) => {
      try {
        return decodeURIComponent(raw);
      } catch (err) {
        if (err instanceof URIError) {
          throw new McpError(-32602, `Invalid resource URI encoding '${uri}'.`);
        }
        throw err;
      }
    };
    if (uri === "kanbanflow://guide") {
      suffix = "all";
    } else if (uri.startsWith("kanbanflow://guide/")) {
      suffix = decodeUriSuffix(uri.slice("kanbanflow://guide/".length));
    } else if (uri.startsWith("kanbanflow://docs/")) {
      const docsTopic = decodeUriSuffix(uri.slice("kanbanflow://docs/".length)).trim().toLowerCase();
      if (!validDocsTopics.has(docsTopic)) {
        throw new McpError(-32602, `Unknown documentation resource URI '${uri}'. Expected 'kanbanflow://docs/app', 'kanbanflow://docs/tasks', or 'kanbanflow://docs/planning'.`);
      }
      suffix = docsTopic;
    }
    if (suffix === null) {
      throw new McpError(-32602, `Unknown resource URI '${uri}'. Expected 'kanbanflow://guide', 'kanbanflow://guide/{topic}', or 'kanbanflow://docs/{app|tasks|planning}'.`);
    }
    const content = getGuideContent(suffix);
    writeResult(id, {
      contents: [
        {
          uri,
          mimeType: "text/markdown",
          text: content.guide
        }
      ]
    });
    return;
  }

  if (method === "tools/list") {
    if (!shouldRespond) return;
    writeResult(id, { tools });
    return;
  }

  if (method === "tools/call") {
    if (!shouldRespond) return;
    if (!isPlainObject(params) || typeof params.name !== "string") {
      throw new McpError(-32602, "tools/call params must include a string name.");
    }
    const toolName = params.name;
    const args = params.arguments ?? {};
    if (!isPlainObject(args)) {
      throw new McpError(-32602, "tools/call arguments must be an object.");
    }
    // Record EVERY tool call, both outcomes (#477 §11). This is the only choke point every call
    // passes through, and the error path matters as much as the happy one: a refused claim (409)
    // is the collision signal, and a Definition-of-Done refusal (422) is the gate doing its job.
    // Logging a failure as if it never happened would erase exactly the evidence the trial needs.
    const startedAt = Date.now();
    let result;
    try {
      const workspaceTool = [...workspaceReadTools, ...workspaceWriteTools].find(tool => tool.name === toolName);
      if (workspaceTool) {
        const allowed = workspaceTool.inputSchema.properties;
        for (const name of Object.keys(args)) {
          if (!Object.hasOwn(allowed, name)) {
            throw new McpError(-32602, `Unsupported workspace argument '${name}'. It was not saved.`);
          }
        }
      }
      result = await callTool(toolName, args);
    } catch (error) {
      usageLogger.record({ tool: toolName, args, outcome: "error", ms: Date.now() - startedAt, error });
      throw error;
    }
    usageLogger.record({ tool: toolName, args, outcome: "ok", ms: Date.now() - startedAt });
    writeResult(id, {
      ...(isPlainObject(result) ? { structuredContent: result } : {}),
      content: [
        {
          type: "text",
          text: JSON.stringify(result, null, 2)
        }
      ]
    });
    return;
  }

  if (shouldRespond) {
    writeError(id, -32601, `Method not found: ${method}`);
  }
}

function validateRequest(message) {
  const id = isPlainObject(message) && hasRequestId(message) && isValidJsonRpcId(message.id) ? message.id : null;
  const shouldRespond = true;

  if (!isPlainObject(message)) {
    return { ok: false, id, shouldRespond, message: "Invalid request: message must be an object." };
  }

  if (message.jsonrpc !== "2.0") {
    return { ok: false, id, shouldRespond, message: "Invalid request: jsonrpc must be \"2.0\"." };
  }

  if (hasRequestId(message) && !isValidJsonRpcId(message.id)) {
    return { ok: false, id: null, shouldRespond, message: "Invalid request: id must be a string, number, or null." };
  }

  if (typeof message.method !== "string" || message.method.trim().length === 0) {
    return { ok: false, id, shouldRespond, message: "Invalid request: method must be a non-empty string." };
  }

  if (message.params !== undefined && !isPlainObject(message.params) && !Array.isArray(message.params)) {
    return { ok: false, id, shouldRespond, message: "Invalid request: params must be an object or array when provided." };
  }

  return { ok: true };
}

function hasRequestId(message) {
  return Object.prototype.hasOwnProperty.call(message, "id");
}

function isValidJsonRpcId(id) {
  return id === null || typeof id === "string" || typeof id === "number";
}

function isPlainObject(value) {
  return value !== null && typeof value === "object" && !Array.isArray(value);
}

async function callTool(toolName, args) {
  // Project mail (KF-37), people and companies (KF-39), the file viewer (KF-42) and the Files workspace (KF-41) run in the native
  // MCP server; forward them unchanged.
  if (mailToolNames.has(toolName) || directoryToolNames.has(toolName) || fileViewerToolNames.has(toolName) || projectFileToolNames.has(toolName))
    return nativeMcpToolCall(toolName, args);
  switch (toolName) {
    case "list_requests":
    case "get_request_context":
    case "get_task_workflow":
    case "workflow_command":
      return nativeMcpToolCall(toolName, args);
    case "list_projects": {
      const qp = new URLSearchParams();
      const company = optionalNonEmptyString(args, "company");
      if (company !== undefined) qp.set("company", company);
      const organizationId = optionalInt(args, "organizationId", { min: 1 });
      if (organizationId !== undefined) qp.set("organizationId", String(organizationId));
      const qs = qp.toString();
      return restJson(`/api/projects${qs ? `?${qs}` : ""}`);
    }
    case "list_organizations":
      return restJson("/api/organizations");
    case "get_project":
      return restJson(`/api/projects/${requiredInt(args, "projectId", { min: 1 })}`);
    case "list_project_tasks": {
      const projectId = requiredInt(args, "projectId", { min: 1 });
      const qp = new URLSearchParams();
      for (const key of ["assignee", "claimedBy", "worker", "status", "priority", "q"]) {
        const val = optionalNonEmptyString(args, key);
        if (val !== undefined) qp.set(key, val);
      }
      const excludeDone = optionalBool(args, "excludeDone");
      if (excludeDone !== undefined) qp.set("excludeDone", String(excludeDone));
      const includeSubtasks = optionalBool(args, "includeSubtasks");
      if (includeSubtasks !== undefined) qp.set("includeSubtasks", String(includeSubtasks));
      const qs = qp.toString();
      return restJson(`/api/projects/${projectId}/tasks${qs ? `?${qs}` : ""}`);
    }
    case "query_tasks": {
      const qp = new URLSearchParams();
      const projectId = optionalInt(args, "projectId", { min: 1 });
      if (projectId !== undefined) qp.set("projectId", String(projectId));
      const featureId = optionalInt(args, "featureId", { min: 1 });
      if (featureId !== undefined) qp.set("featureId", String(featureId));
      const parentTaskId = optionalInt(args, "parentTaskId", { min: 1 });
      if (parentTaskId !== undefined) qp.set("parentTaskId", String(parentTaskId));
      const externalNumber = optionalInt(args, "externalNumber", { min: 1 });
      if (externalNumber !== undefined) qp.set("externalNumber", String(externalNumber));
      for (const key of [
        "projectIds", "assignee", "claimedBy", "worker", "status",
        "priority", "externalProvider", "externalRepo", "q", "sortBy"
      ]) {
        const val = optionalNonEmptyString(args, key);
        if (val !== undefined) qp.set(key, val);
      }
      if (args.sortDir !== undefined && args.sortDir !== null) {
        assertEnum(args, "sortDir", ["asc", "desc"]);
        qp.set("sortDir", args.sortDir);
      }
      for (const key of [
        "includeSubfeatures", "includeSubtasks", "exactMatch", "unassignedOnly",
        "claimedOnly", "activeWorkOnly", "includeStaleClaims", "excludeDone",
        "isBlocked", "hasExternalLink", "includeDescription",
        "ready", "estimated", "planApproved"
      ]) {
        const flag = optionalBool(args, key);
        if (flag !== undefined) qp.set(key, String(flag));
      }
      const limit = optionalClampedInt(args, "limit", { min: 1, max: 500 });
      if (limit !== undefined) qp.set("limit", String(limit));
      const offset = optionalInt(args, "offset", { min: 0 });
      if (offset !== undefined) qp.set("offset", String(offset));
      const qs = qp.toString();
      return restJson(`/api/tasks${qs ? `?${qs}` : ""}`);
    }
    case "get_active_work": {
      const projectId = optionalInt(args, "projectId", { min: 1 });
      const qp = new URLSearchParams();
      const worker = optionalNonEmptyString(args, "worker");
      if (worker !== undefined) qp.set("worker", worker);
      const exactMatch = optionalBool(args, "exactMatch");
      if (exactMatch !== undefined) qp.set("exactMatch", String(exactMatch));
      const includeDone = optionalBool(args, "includeDone");
      if (includeDone !== undefined) qp.set("includeDone", String(includeDone));
      const qs = qp.toString();
      const basePath = projectId !== undefined
        ? `/api/projects/${projectId}/active-work`
        : "/api/tasks/active-work";
      return restJson(`${basePath}${qs ? `?${qs}` : ""}`);
    }
    case "assign_task": {
      const taskId = requiredInt(args, "taskId", { min: 1 });
      const claim = optionalBool(args, "claim") ?? false;
      const startWork = optionalBool(args, "startWork") ?? false;
      const assignee = optionalString(args, "assignee");
      const overrideReason = optionalNonEmptyString(args, "overrideReason");
      return restJson(`/api/tasks/${taskId}/assignee`, {
        method: "PATCH",
        body: {
          assignee: assignee ?? null,
          actor: optionalString(args, "actor")?.trim() || "mcp-agent",
          claim,
          startWork,
          ...(overrideReason !== undefined ? { overrideReason } : {})
        }
      });
    }
    case "approve_task_plan":
      return restJson(`/api/tasks/${requiredInt(args, "taskId", { min: 1 })}/plan/approve`, {
        method: "POST",
        body: { actor: optionalString(args, "actor")?.trim() || "mcp-agent" }
      });
    case "get_task": {
      const taskId = requiredInt(args, "taskId", { min: 1 });
      const task = await restJson(`/api/tasks/${taskId}`);
      const comments = await restJson(`/api/tasks/${taskId}/comments`);
      return { ...task, comments };
    }
    case "get_project_board":
      return restJson(`/api/projects/${requiredInt(args, "projectId", { min: 1 })}/board`);
    case "get_project_context":
      return restJson(`/api/projects/${requiredInt(args, "projectId")}/context`);
    case "get_next_tasks": {
      const projectId = requiredInt(args, "projectId");
      // Clamped, not rejected: matches TaskRanking.cs's Math.Clamp(limit, 1, 50), which both REST
      // and the native tool run through (F5 parity fix).
      const qp = new URLSearchParams();
      const limit = optionalClampedInt(args, "limit", { min: 1, max: 50 });
      if (limit !== undefined) qp.set("limit", String(limit));
      for (const key of ["ready", "estimated", "planApproved"]) {
        const flag = optionalBool(args, key);
        if (flag !== undefined) qp.set(key, String(flag));
      }
      const qs = qp.toString();
      return restJson(`/api/projects/${projectId}/next-tasks${qs ? `?${qs}` : ""}`);
    }
    case "claim_task": {
      const assignToActor = optionalBool(args, "assignToActor");
      return restJson(`/api/tasks/${requiredInt(args, "taskId")}/claim`, {
        method: "POST",
        body: {
          actor: requiredString(args, "actor"),
          ...(assignToActor !== undefined ? { assignToActor } : {})
        }
      });
    }
    case "release_task":
      return restJson(`/api/tasks/${requiredInt(args, "taskId")}/release`, {
        method: "POST",
        // Actor is optional and defaults to "mcp-agent", mirroring the native tool (#168).
        body: { actor: optionalNonEmptyString(args, "actor") ?? "mcp-agent" }
      });
    case "unblock_worker_card":
      return restJson(`/api/tasks/${requiredInt(args, "taskId")}/lease/unblock`, {
        method: "POST",
        body: { actor: requiredString(args, "actor") }
      });
    case "update_task_status":
      assertEnum(args, "status", ["Backlog", "Todo", "InProgress", "Review", "Done"]);
      return restJson(`/api/tasks/${requiredInt(args, "taskId")}/status`, {
        method: "PATCH",
        // overrideReason is forwarded so a wrapper client has the SAME escape hatch as the native
        // tool. Without it an agent on this wrapper hits the Definition-of-Done gate (#428) with
        // no way past it — a 422 it can neither satisfy nor override.
        body: {
          // Trim + treat whitespace-only as absent, matching the native tool's
          // `string.IsNullOrWhiteSpace(actor) ? DefaultActor : actor.Trim()`. Forwarding "  "
          // verbatim would attribute audit rows to a blank actor on this path only.
          actor: optionalString(args, "actor")?.trim() || "mcp-agent",
          status: args.status,
          overrideReason: optionalNonEmptyString(args, "overrideReason")
        }
      });
    case "add_task_comment":
      return restJson(`/api/tasks/${requiredInt(args, "taskId")}/comments`, {
        method: "POST",
        body: { text: requiredString(args, "text", { preserveWhitespace: true }), author: args.author ?? "MCP", type: optionalCommentType(args) }
      });

    // ── Authoring tools ──

    case "create_project":
      return restJson("/api/projects", {
        method: "POST",
        body: {
          name: requiredString(args, "name"),
          organizationId: optionalInt(args, "organizationId", { min: 1 }),
          organizationName: optionalNonEmptyString(args, "organizationName"),
          company: optionalNonEmptyString(args, "company"),
          description: optionalNonEmptyString(args, "description"),
          goals: optionalNonEmptyString(args, "goals"),
          readme: optionalNonEmptyString(args, "readme"),
          repositoryName: optionalNonEmptyString(args, "repositoryName"),
          repositoryUrl: optionalNonEmptyString(args, "repositoryUrl"),
          readinessPolicy: optionalNonEmptyString(args, "readinessPolicy"),
          cardTypes: optionalStringArray(args, "cardTypes"),
          systemMapStudioUrl: optionalNonEmptyString(args, "systemMapStudioUrl"),
          systemMapSlug: optionalNonEmptyString(args, "systemMapSlug"),
          systemMapSourcePath: optionalNonEmptyString(args, "systemMapSourcePath")
        }
      });
    case "update_project": {
      const clearTargetVelocity = optionalBool(args, "clearTargetVelocity");
      return restJson(`/api/projects/${requiredInt(args, "projectId", { min: 1 })}`, {
        method: "PUT",
        actor: optionalString(args, "actor"),
        body: {
          name: optionalString(args, "name"),
          organizationId: optionalInt(args, "organizationId", { min: 1 }),
          organizationName: optionalString(args, "organizationName"),
          clearOrganization: optionalBool(args, "clearOrganization") === true ? true : undefined,
          company: optionalString(args, "company"),
          executiveSummary: optionalString(args, "executiveSummary"),
          clearExecutiveSummary: args.clearExecutiveSummary === true ? true : undefined,
          description: optionalString(args, "description"),
          goals: optionalString(args, "goals"),
          readme: optionalString(args, "readme"),
          repositoryName: optionalString(args, "repositoryName"),
          repositoryUrl: optionalString(args, "repositoryUrl"),
          readinessPolicy: optionalNonEmptyString(args, "readinessPolicy"),
          cardTypes: optionalStringArray(args, "cardTypes"),
          targetVelocityPointsPerDay: clearTargetVelocity === true ? undefined : optionalFiniteNumber(args, "targetVelocityPointsPerDay"),
          clearTargetVelocity: clearTargetVelocity === true ? true : undefined,
          includeWeekendsInForecast: optionalBool(args, "includeWeekendsInForecast"),
          excludeUsHolidaysInForecast: optionalBool(args, "excludeUsHolidaysInForecast"),
          systemMapStudioUrl: optionalString(args, "systemMapStudioUrl"),
          systemMapSlug: optionalString(args, "systemMapSlug"),
          systemMapSourcePath: optionalString(args, "systemMapSourcePath")
        }
      });
    }
    case "create_organization":
      return restJson("/api/organizations", {
        method: "POST",
        body: {
          name: requiredString(args, "name"),
          description: optionalNonEmptyString(args, "description"),
          // Trimmed and whitespace-only treated as absent, matching the native tool's actor rule.
          actor: optionalString(args, "actor")?.trim() || "mcp-agent"
        }
      });
    case "update_organization":
      return restJson(`/api/organizations/${requiredInt(args, "organizationId", { min: 1 })}`, {
        method: "PUT",
        body: {
          name: optionalString(args, "name"),
          description: optionalString(args, "description"),
          actor: optionalString(args, "actor")?.trim() || "mcp-agent"
        }
      });
    case "delete_organization": {
      // Actor as a query parameter, as delete_task does: DELETE bodies are commonly dropped.
      const actor = optionalString(args, "actor")?.trim() || "mcp-agent";
      const organizationId = requiredInt(args, "organizationId", { min: 1 });
      await restJson(`/api/organizations/${organizationId}?actor=${encodeURIComponent(actor)}`, { method: "DELETE" });
      return { id: organizationId, message: "Organization deleted" };
    }
    case "create_feature":
      return restJson(`/api/projects/${requiredInt(args, "projectId", { min: 1 })}/features`, {
        method: "POST",
        body: {
          name: requiredString(args, "name"),
          description: optionalNonEmptyString(args, "description"),
          parentFeatureId: optionalInt(args, "parentFeatureId", { min: 1 }),
          sortOrder: optionalInt(args, "sortOrder", { min: 0 })
        }
      });
    case "update_feature":
      return restJson(`/api/features/${requiredInt(args, "featureId", { min: 1 })}`, {
        method: "PUT",
        body: {
          name: requiredString(args, "name"),
          executiveSummary: optionalString(args, "executiveSummary"),
          clearExecutiveSummary: args.clearExecutiveSummary === true ? true : undefined,
          description: optionalString(args, "description"),
          parentFeatureId: optionalInt(args, "parentFeatureId", { min: 0 }),
          sortOrder: optionalInt(args, "sortOrder", { min: 0 })
        }
      });
    case "delete_feature":
      return restJson(`/api/features/${requiredInt(args, "featureId", { min: 1 })}`, { method: "DELETE" });
    case "project_github_issue":
      return restJson(`/api/features/${requiredInt(args, "featureId", { min: 1 })}/external-work-item-projections/github`, {
        method: "POST",
        body: {
          name: requiredString(args, "name"),
          repositoryExternalId: requiredString(args, "repositoryExternalId"),
          repositoryOwner: requiredString(args, "repositoryOwner"),
          repositoryName: requiredString(args, "repositoryName"),
          externalNodeId: requiredString(args, "externalNodeId"),
          externalNumber: requiredInt(args, "externalNumber", { min: 1 }),
          url: requiredString(args, "url"),
          description: args.description === "" ? "" : optionalString(args, "description"),
          status: optionalString(args, "status"),
          priority: optionalString(args, "priority"),
          assignee: optionalString(args, "assignee"),
          sortOrder: optionalFiniteNumber(args, "sortOrder"),
          actor: optionalString(args, "actor") ?? "mcp-agent",
          overrideReason: optionalString(args, "overrideReason")
        }
      });
    case "create_task":
      if (args.status !== undefined && args.status !== null)
        assertEnum(args, "status", ["Backlog", "Todo", "InProgress", "Review", "Done"]);
      if (args.priority !== undefined && args.priority !== null)
        assertEnum(args, "priority", ["Low", "Medium", "High", "Critical"]);
      return restJson(`/api/features/${requiredInt(args, "featureId", { min: 1 })}/tasks`, {
        method: "POST",
        body: {
          name: requiredString(args, "name"),
          description: optionalNonEmptyString(args, "description"),
          status: optionalString(args, "status"),
          priority: optionalString(args, "priority"),
          assignee: optionalNonEmptyString(args, "assignee"),
          sortOrder: optionalFiniteNumber(args, "sortOrder"),
          completionOrder: optionalFiniteNumber(args, "completionOrder"),
          parentTaskId: optionalInt(args, "parentTaskId", { min: 1 }),
          storyPoints: optionalInt(args, "storyPoints", { min: 3 }),
          executiveSummary: optionalNonEmptyString(args, "executiveSummary"),
          impact: optionalNonEmptyString(args, "impact"),
          plan: optionalNonEmptyString(args, "plan"),
          overrideReason: optionalNonEmptyString(args, "overrideReason"),
          systemMapViewSlug: optionalNonEmptyString(args, "systemMapViewSlug"),
          systemMapNodeId: optionalNonEmptyString(args, "systemMapNodeId"),
          cardType: optionalNonEmptyString(args, "cardType"),
          // Actor is optional and defaults to "mcp-agent", mirroring the native tool (F2 parity fix).
          actor: optionalString(args, "actor")?.trim() || "mcp-agent"
        }
      });
    case "update_task":
      if (args.status !== undefined && args.status !== null)
        assertEnum(args, "status", ["Backlog", "Todo", "InProgress", "Review", "Done"]);
      if (args.priority !== undefined && args.priority !== null)
        assertEnum(args, "priority", ["Low", "Medium", "High", "Critical"]);
      return restJson(`/api/tasks/${requiredInt(args, "taskId", { min: 1 })}`, {
        method: "PUT",
        body: {
          name: requiredString(args, "name"),
          executiveSummary: optionalString(args, "executiveSummary"),
          clearExecutiveSummary: args.clearExecutiveSummary === true ? true : undefined,
          impact: optionalString(args, "impact"),
          clearImpact: args.clearImpact === true ? true : undefined,
          plan: optionalString(args, "plan"),
          clearPlan: args.clearPlan === true ? true : undefined,
          description: optionalString(args, "description"),
          status: optionalString(args, "status"),
          priority: optionalString(args, "priority"),
          assignee: optionalString(args, "assignee"),
          sortOrder: optionalFiniteNumber(args, "sortOrder"),
          completionOrder: optionalFiniteNumber(args, "completionOrder"),
          clearCompletionOrder: args.clearCompletionOrder === true ? true : undefined,
          parentTaskId: optionalInt(args, "parentTaskId", { min: 0 }),
          clearParentTask: args.clearParentTask === true ? true : undefined,
          storyPoints: optionalInt(args, "storyPoints", { min: 3 }),
          clearStoryPoints: args.clearStoryPoints === true ? true : undefined,
          systemMapViewSlug: optionalString(args, "systemMapViewSlug"),
          systemMapNodeId: optionalString(args, "systemMapNodeId"),
          clearSystemMapLink: args.clearSystemMapLink === true ? true : undefined,
          cardType: optionalString(args, "cardType"),
          assignedRole: optionalString(args, "assignedRole"),
          clearAssignedRole: args.clearAssignedRole === true ? true : undefined,
          requiredCapabilities: Array.isArray(args.requiredCapabilities) ? args.requiredCapabilities : undefined,
          clearRequiredCapabilities: args.clearRequiredCapabilities === true ? true : undefined,
          preferredCli: optionalString(args, "preferredCli"),
          clearPreferredCli: args.clearPreferredCli === true ? true : undefined,
          overrideReason: optionalNonEmptyString(args, "overrideReason")
        }
      });
    case "delete_task": {
      // Actor is optional and defaults to "mcp-agent", mirroring the native tool (F3 parity fix).
      // Forwarded as a query parameter, not a body: DELETE request bodies are commonly dropped by
      // HTTP clients and intermediate proxies (see the same choice on the REST route itself).
      const actor = optionalString(args, "actor")?.trim() || "mcp-agent";
      return restJson(`/api/tasks/${requiredInt(args, "taskId", { min: 1 })}?actor=${encodeURIComponent(actor)}`, { method: "DELETE" });
    }
    case "reassign_task":
      return restJson(`/api/tasks/${requiredInt(args, "taskId", { min: 1 })}/feature`, {
        method: "PATCH",
        body: { featureId: requiredInt(args, "featureId", { min: 1 }) }
      });
    case "get_step_context":
      return restJson(`/api/tasks/${requiredInt(args, "taskId", { min: 1 })}/context`);

    // ── Subtask CRUD ──

    case "list_subtasks":
      return restJson(`/api/tasks/${requiredInt(args, "taskId", { min: 1 })}/subtasks`);
    case "create_subtask":
      return restJson(`/api/tasks/${requiredInt(args, "taskId", { min: 1 })}/subtasks`, {
        method: "POST",
        body: {
          text: requiredString(args, "text"),
          parentSubtaskId: optionalInt(args, "parentSubtaskId", { min: 1 }),
          sortOrder: optionalInt(args, "sortOrder", { min: 0 })
        }
      });
    case "update_subtask":
      return restJson(`/api/subtasks/${requiredInt(args, "subtaskId", { min: 1 })}`, {
        method: "PUT",
        body: {
          text: optionalString(args, "text"),
          completed: optionalBool(args, "completed"),
          parentSubtaskId: optionalInt(args, "parentSubtaskId", { min: 0 }),
          sortOrder: optionalInt(args, "sortOrder", { min: 0 })
        }
      });
    case "mark_subtask_done":
      return restJson(`/api/subtasks/${requiredInt(args, "subtaskId", { min: 1 })}`, {
        method: "PUT",
        body: { completed: requiredBool(args, "completed") }
      });
    case "delete_subtask":
      return restJson(`/api/subtasks/${requiredInt(args, "subtaskId", { min: 1 })}`, { method: "DELETE" });

    // ── Acceptance criterion CRUD ──

    case "list_acceptance_criteria":
      return restJson(`/api/tasks/${requiredInt(args, "taskId", { min: 1 })}/acceptance-criteria`);
    case "create_acceptance_criterion":
      return restJson(`/api/tasks/${requiredInt(args, "taskId", { min: 1 })}/acceptance-criteria`, {
        method: "POST",
        body: {
          text: requiredString(args, "text"),
          sortOrder: optionalInt(args, "sortOrder", { min: 0 }),
          completed: optionalBool(args, "completed"),
          planReference: optionalNonEmptyString(args, "planReference")
        }
      });
    case "update_acceptance_criterion":
      return restJson(`/api/acceptance-criteria/${requiredInt(args, "acId", { min: 1 })}`, {
        method: "PUT",
        body: {
          text: optionalString(args, "text"),
          completed: optionalBool(args, "completed"),
          sortOrder: optionalInt(args, "sortOrder", { min: 0 }),
          planReference: optionalString(args, "planReference"),
          clearPlanReference: args.clearPlanReference === true ? true : undefined
        }
      });
    case "mark_acceptance_criterion_done":
      return restJson(`/api/acceptance-criteria/${requiredInt(args, "acId", { min: 1 })}`, {
        method: "PUT",
        body: { completed: optionalBool(args, "completed") ?? true }
      });
    case "delete_acceptance_criterion":
      return restJson(`/api/acceptance-criteria/${requiredInt(args, "acId", { min: 1 })}`, { method: "DELETE" });

    // ── Task dependency CRUD ──

    case "list_dependencies":
      return restJson(`/api/tasks/${requiredInt(args, "taskId", { min: 1 })}/dependencies`);
    case "create_dependency": {
      const taskId = requiredInt(args, "taskId", { min: 1 });
      const otherTaskId = requiredInt(args, "otherTaskId", { min: 1 });
      let type;
      if (args.type !== undefined && args.type !== null && args.type !== "") {
        assertEnum(args, "type", ["DependsOn", "Blocks"]);
        type = args.type;
      }
      // For type=Blocks, the route task IS the blocker, so the other side is the BLOCKED
      // task — that field is `BlockedTaskId` server-side. For DependsOn, the other side
      // is the BLOCKING task — `DependsOnTaskItemId`. Sending the wrong one silently
      // inverted the relationship before this fix.
      const body = type === "Blocks"
        ? { blockedTaskId: otherTaskId, type }
        : { dependsOnTaskItemId: otherTaskId, type };
      return restJson(`/api/tasks/${taskId}/dependencies`, { method: "POST", body });
    }
    case "delete_dependency":
      return restJson(`/api/task-dependencies/${requiredInt(args, "dependencyId", { min: 1 })}`, { method: "DELETE" });

    // ── Activity ──

    case "list_project_activity": {
      const projectId = requiredInt(args, "projectId", { min: 1 });
      const limit = optionalInt(args, "limit", { min: 1, max: 500 });
      const beforeId = optionalInt(args, "beforeId", { min: 1 });
      const includePage = optionalBool(args, "includePage");
      const params = new URLSearchParams();
      if (limit !== undefined) params.set("limit", limit);
      if (beforeId !== undefined) params.set("beforeId", beforeId);
      if (includePage !== undefined) params.set("includePage", includePage);
      const encoded = params.toString();
      const query = encoded ? `?${encoded}` : "";
      return restJson(`/api/projects/${projectId}/activity${query}`);
    }
    case "list_task_activity": {
      const taskId = requiredInt(args, "taskId", { min: 1 });
      const limit = optionalInt(args, "limit", { min: 1, max: 500 });
      const beforeId = optionalInt(args, "beforeId", { min: 1 });
      const includePage = optionalBool(args, "includePage");
      const params = new URLSearchParams();
      if (limit !== undefined) params.set("limit", limit);
      if (beforeId !== undefined) params.set("beforeId", beforeId);
      if (includePage !== undefined) params.set("includePage", includePage);
      const encoded = params.toString();
      const query = encoded ? `?${encoded}` : "";
      return restJson(`/api/tasks/${taskId}/activity${query}`);
    }

    // ── Idea inbox CRUD ──

    case "create_idea":
      // A present-but-blank enum is invalid (consistent with native tools + REST):
      // only a genuinely omitted (undefined/null) value stays optional.
      if (args.priority !== undefined && args.priority !== null)
        assertEnum(args, "priority", ["Low", "Medium", "High", "Critical"]);
      return restJson("/api/ideas", {
        method: "POST",
        body: {
          title: requiredString(args, "title"),
          body: optionalNonEmptyString(args, "body"),
          plan: optionalNonEmptyString(args, "plan"),
          tags: optionalNonEmptyString(args, "tags"),
          priority: optionalString(args, "priority"),
          // Actor is optional and defaults to "mcp-agent", mirroring the native tool (F4 parity fix).
          actor: optionalString(args, "actor")?.trim() || "mcp-agent"
        }
      });
    case "list_ideas": {
      if (args.status !== undefined && args.status !== null && args.status !== "")
        assertEnum(args, "status", ["New", "Triaging", "Promoted", "Archived", "Rejected"]);
      const params = new URLSearchParams();
      const status = optionalNonEmptyString(args, "status");
      if (status !== undefined) params.set("status", status);
      const tag = optionalNonEmptyString(args, "tag");
      if (tag !== undefined) params.set("tag", tag);
      const q = optionalNonEmptyString(args, "q");
      if (q !== undefined) params.set("q", q);
      // Clamped, not rejected: matches IdeaService.cs's Math.Clamp(limit, 1, 500) (F5 parity fix).
      const limit = optionalClampedInt(args, "limit", { min: 1, max: 500 });
      if (limit !== undefined) params.set("limit", String(limit));
      const offset = optionalInt(args, "offset", { min: 0 });
      if (offset !== undefined) params.set("offset", String(offset));
      const query = params.toString();
      return restJson(`/api/ideas${query ? `?${query}` : ""}`);
    }
    case "get_idea":
      return restJson(`/api/ideas/${requiredInt(args, "ideaId", { min: 1 })}`);
    case "update_idea":
      // A present-but-blank enum is invalid (consistent with native tools + REST):
      // only a genuinely omitted (undefined/null) value stays optional.
      // `Promoted` is excluded on purpose (#283): it is derived, and the service refuses to set it
      // here, so accepting it would only forward a guaranteed rejection. Fail fast, and say where
      // the status actually comes from. (list_ideas still accepts it as a filter.)
      if (args.status !== undefined && args.status !== null)
        assertEnum(args, "status", ["New", "Triaging", "Archived", "Rejected"],
          "Promoted is a derived status and cannot be set directly — use promote_idea to promote an idea (it also creates the linked project).");
      if (args.priority !== undefined && args.priority !== null)
        assertEnum(args, "priority", ["Low", "Medium", "High", "Critical"]);
      return restJson(`/api/ideas/${requiredInt(args, "ideaId", { min: 1 })}`, {
        method: "PATCH",
        body: {
          expectedWorkflowVersion: requiredInt(args, "expectedWorkflowVersion", { min: 0 }),
          title: optionalNonEmptyString(args, "title"),
          body: optionalString(args, "body"),
          plan: optionalString(args, "plan"),
          status: optionalString(args, "status"),
          tags: optionalString(args, "tags"),
          priority: optionalString(args, "priority"),
          clearPriority: optionalBool(args, "clearPriority"),
          // Actor is optional and defaults to "mcp-agent", mirroring the native tool (F4 parity fix).
          actor: optionalString(args, "actor")?.trim() || "mcp-agent"
        }
      });
    case "promote_idea":
      return restJson(`/api/ideas/${requiredInt(args, "ideaId", { min: 1 })}/promote`, {
        method: "POST",
        // Actor is optional and defaults to "mcp-agent", mirroring the native tool (F4 parity fix).
        body: { actor: optionalString(args, "actor")?.trim() || "mcp-agent" }
      });

    case "get_workspace_capabilities":
      return restJson("/api/workspace-capabilities");
    case "create_workspace": {
      const body = { operationId: workspaceRequiredString(args, "operationId"), actor: optionalString(args, "actor") ?? "mcp-agent" };
      for (const key of ["title", "body", "plan", "tags", "priority"]) {
        const value = optionalString(args, key);
        if (value !== undefined) body[key] = value;
      }
      const projectId = optionalInt(args, "projectId", { min: 1 });
      if (projectId !== undefined) body.projectId = projectId;
      return restJson("/api/workspaces", { method: "POST", body });
    }
    case "workspace_command":
    case "create_workspace_component":
    case "update_workspace_component":
    case "remove_workspace_component":
    case "add_workspace_placement":
    case "remove_component_placement":
    case "move_workspace_components":
    case "add_workspace_connector":
    case "remove_workspace_connector":
    case "add_workspace_comment":
    case "save_workspace_checkpoint":
    case "propose_workspace_plan":
    case "accept_workspace_plan":
    case "link_workspace_project":
    case "create_workspace_project":
    case "publish_workspace_plan": {
      if (!isPlainObject(args.payload)) throw new McpError(-32602, "payload must be a JSON object.");
      const action = workspaceWriteActions[toolName] ?? workspaceRequiredString(args, "action");
      return restJson(`/api/workspaces/${encodeURIComponent(workspaceRequiredString(args, "workspaceId"))}/commands`, {
        method: "POST",
        body: { operationId: workspaceRequiredString(args, "operationId"), expectedRevision: requiredInt(args, "expectedRevision", { min: 0 }),
          action, payload: args.payload, actor: optionalString(args, "actor") ?? "mcp-agent" },
      });
    }
    case "preview_workspace_publication": {
      const body = {
        expectedRevision: requiredInt(args, "expectedRevision", { min: 0 }),
        expectedProjectPlanRevision: requiredInt(args, "expectedProjectPlanRevision", { min: 0 }),
      };
      if (args.itemIds !== undefined && args.itemIds !== null) {
        if (!Array.isArray(args.itemIds) || !args.itemIds.every(item => typeof item === "string")) {
          throw new McpError(-32602, "itemIds must be an array of canonical item identifiers.");
        }
        body.itemIds = args.itemIds;
      }
      const featureId = optionalInt(args, "featureId", { min: 1 });
      const featureName = optionalString(args, "featureName");
      if (featureId !== undefined) body.featureId = featureId;
      if (featureName !== undefined) body.featureName = featureName;
      return restJson(`/api/workspaces/${encodeURIComponent(workspaceRequiredString(args, "workspaceId"))}/publication-preview`, {
        method: "POST", body,
      });
    }
    case "list_workspaces": {
      const query = new URLSearchParams();
      for (const key of ["kind", "status", "q", "cursor"]) {
        const value = optionalString(args, key);
        if (value !== undefined) query.set(key, value);
      }
      const limit = optionalInt(args, "limit", { min: 1, max: 500 });
      if (limit !== undefined) query.set("limit", String(limit));
      return restJson(`/api/workspaces?${query}`);
    }
    case "get_workspace_context":
      return restJson(`/api/workspaces/${encodeURIComponent(workspaceRequiredString(args, "workspaceId"))}/context`);
    case "list_workspace_components":
    case "get_workspace_changes": {
      const query = new URLSearchParams();
      const cursor = optionalString(args, "cursor");
      const limit = optionalInt(args, "limit", { min: 1, max: 500 });
      if (cursor !== undefined) query.set("cursor", cursor);
      if (limit !== undefined) query.set("limit", String(limit));
      if (toolName === "get_workspace_changes") {
        const after = optionalInt(args, "afterActivityId", { min: 0 });
        if (after !== undefined) query.set("afterActivityId", String(after));
      }
      const collection = toolName === "get_workspace_changes" ? "changes" : "components";
      return restJson(`/api/workspaces/${encodeURIComponent(workspaceRequiredString(args, "workspaceId"))}/${collection}?${query}`);
    }
    case "get_workspace_component": {
      const query = new URLSearchParams({ componentId: workspaceRequiredString(args, "componentId") });
      return restJson(`/api/workspaces/${encodeURIComponent(workspaceRequiredString(args, "workspaceId"))}/component?${query}`);
    }

    // ── Knowledge-graph memory tools (#224) — forwarded to the native MCP server ──
    // The graph semantics live in the native tools; the wrapper forwards the call verbatim so
    // stdio clients get exactly the same behavior (single source of truth, no drift).

    case "create_entities":
    case "create_relations":
    case "add_observations":
    case "delete_entities":
    case "delete_observations":
    case "delete_relations":
    case "read_graph":
    case "search_nodes":
    case "open_nodes":
      return nativeMcpToolCall(toolName, args);

    case "get_kanbanflow_guide":
      return getGuideContent(optionalString(args, "topic"));

    case "sync_project":
      return restJson(`/api/projects/${requiredInt(args, "projectId", { min: 1 })}/sync`, {
        method: "POST",
        actor: optionalString(args, "actor")?.trim() || "mcp-agent"
      });

    case "list_project_docs":
      return restJson(`/api/projects/${requiredInt(args, "projectId", { min: 1 })}/docs`);

    case "get_project_doc":
      return restJson(`/api/projects/${requiredInt(args, "projectId", { min: 1 })}/docs/${requiredInt(args, "docId", { min: 1 })}`);

    case "create_project_doc": {
      const projectId = requiredInt(args, "projectId", { min: 1 });
      const body = { title: requiredString(args, "title") };
      const category = optionalString(args, "category");
      const content = optionalString(args, "content");
      const isPinned = optionalBool(args, "isPinned");
      const parentDocumentId = optionalInt(args, "parentDocumentId", { min: 1 });
      const isFolder = optionalBool(args, "isFolder");
      if (category !== undefined) body.category = category;
      if (content !== undefined) body.content = content;
      if (isPinned !== undefined) body.isPinned = isPinned;
      if (parentDocumentId !== undefined) body.parentDocumentId = parentDocumentId;
      if (isFolder !== undefined) body.isFolder = isFolder;
      return restJson(`/api/projects/${projectId}/docs`, {
        method: "POST",
        body,
        actor: optionalString(args, "actor")?.trim() || "mcp-agent"
      });
    }

    case "update_project_doc": {
      const projectId = requiredInt(args, "projectId", { min: 1 });
      const docId = requiredInt(args, "docId", { min: 1 });
      const body = {};
      const title = optionalString(args, "title");
      const category = optionalString(args, "category");
      const content = optionalString(args, "content");
      const isPinned = optionalBool(args, "isPinned");
      const parentDocumentId = optionalInt(args, "parentDocumentId", { min: 0 });
      const clearParent = optionalBool(args, "clearParent");
      const isFolder = optionalBool(args, "isFolder");
      if (title !== undefined) body.title = title;
      if (category !== undefined) body.category = category;
      if (content !== undefined) body.content = content;
      if (isPinned !== undefined) body.isPinned = isPinned;
      if (parentDocumentId !== undefined) body.parentDocumentId = parentDocumentId;
      if (clearParent !== undefined) body.clearParent = clearParent;
      if (isFolder !== undefined) body.isFolder = isFolder;
      return restJson(`/api/projects/${projectId}/docs/${docId}`, {
        method: "PUT",
        body,
        actor: optionalString(args, "actor")?.trim() || "mcp-agent"
      });
    }

    case "delete_project_doc": {
      const projectId = requiredInt(args, "projectId", { min: 1 });
      const docId = requiredInt(args, "docId", { min: 1 });
      await restJson(`/api/projects/${projectId}/docs/${docId}`, {
        method: "DELETE",
        actor: optionalString(args, "actor")?.trim() || "mcp-agent"
      });
      return { id: docId, deleted: true, message: `Deleted document ${docId}.` };
    }
    case "list_project_memory": {
      const projectId = requiredInt(args, "projectId", { min: 1 });
      const include = optionalBool(args, "includeSuperseded");
      const qs = include === true ? "?includeSuperseded=true" : "";
      return restJson(`/api/projects/${projectId}/memory${qs}`);
    }
    case "create_project_memory":
      return restJson(`/api/projects/${requiredInt(args, "projectId", { min: 1 })}/memory`, {
        method: "POST",
        body: {
          title: requiredString(args, "title"),
          content: requiredString(args, "content", { preserveWhitespace: true }),
          author: optionalString(args, "author"),
          agentName: optionalString(args, "agentName"),
          provider: optionalString(args, "provider"),
          tags: optionalString(args, "tags"),
          supersedesId: optionalInt(args, "supersedesId")
        }
      });
    case "delete_project_memory": {
      const projectId = requiredInt(args, "projectId", { min: 1 });
      const noteId = requiredInt(args, "noteId", { min: 1 });
      const actor = optionalString(args, "actor")?.trim() || "mcp-agent";
      await restJson(`/api/projects/${projectId}/memory/${noteId}?actor=${encodeURIComponent(actor)}`, {
        method: "DELETE",
        actor
      });
      return { deleted: true, projectId, noteId };
    }
    case "list_task_handoffs":
      return restJson(`/api/tasks/${requiredInt(args, "taskId", { min: 1 })}/handoffs`);
    case "create_task_handoff":
      return restJson(`/api/tasks/${requiredInt(args, "taskId", { min: 1 })}/handoffs`, {
        method: "POST",
        body: {
          agentName: requiredString(args, "agentName"),
          summary: requiredString(args, "summary", { preserveWhitespace: true }),
          machineId: optionalString(args, "machineId"),
          provider: optionalString(args, "provider"),
          nextStep: optionalString(args, "nextStep"),
          branch: optionalString(args, "branch"),
          prUrl: optionalString(args, "prUrl"),
          issueUrl: optionalString(args, "issueUrl"),
          status: optionalString(args, "status")
        }
      });
    case "get_task_lease": {
      const taskId = requiredInt(args, "taskId", { min: 1 });
      try {
        const lease = await restJson(`/api/tasks/${taskId}/lease`);
        return { taskId, active: true, lease };
      } catch (error) {
        if (error instanceof McpError && /no active lease/i.test(error.message))
          return { taskId, active: false };
        throw error;
      }
    }
    case "acquire_task_lease":
      return restJson(`/api/tasks/${requiredInt(args, "taskId", { min: 1 })}/lease`, {
        method: "POST",
        body: {
          machineId: requiredString(args, "machineId"),
          laneId: requiredString(args, "laneId"),
          provider: optionalString(args, "provider"),
          ttlSeconds: optionalInt(args, "ttlSeconds")
        }
      });
    case "heartbeat_task_lease":
      return restJson(`/api/tasks/${requiredInt(args, "taskId", { min: 1 })}/lease/heartbeat`, {
        method: "POST",
        body: {
          machineId: requiredString(args, "machineId"),
          laneId: requiredString(args, "laneId"),
          provider: optionalString(args, "provider"),
          ttlSeconds: optionalInt(args, "ttlSeconds"),
          rateLimited: optionalBool(args, "rateLimited") === true
        }
      });
    case "release_task_lease": {
      const taskId = requiredInt(args, "taskId", { min: 1 });
      const machineId = requiredString(args, "machineId");
      const laneId = requiredString(args, "laneId");
      await restJson(`/api/tasks/${taskId}/lease?machineId=${encodeURIComponent(machineId)}&laneId=${encodeURIComponent(laneId)}`, {
        method: "DELETE"
      });
      return { released: true, taskId, machineId, laneId };
    }
    case "report_fleet_capabilities":
      return restJson("/api/fleet/heartbeat", {
        method: "POST",
        body: {
          machineId: requiredString(args, "machineId"),
          displayName: optionalString(args, "displayName"),
          capabilities: Array.isArray(args.capabilities) ? args.capabilities : undefined,
          roles: Array.isArray(args.roles) ? args.roles : undefined,
          preferredCli: optionalString(args, "preferredCli")
        }
      });
    case "get_task_fleet_activity":
      return restJson(`/api/tasks/${requiredInt(args, "taskId", { min: 1 })}/fleet-activity`);
    case "get_task_fleet_routing":
      return restJson(`/api/tasks/${requiredInt(args, "taskId", { min: 1 })}/fleet-routing`);
    case "record_orchestrator_decision":
      return restJson("/api/fleet/decisions", {
        method: "POST",
        body: {
          actor: requiredString(args, "actor"),
          kind: requiredString(args, "kind"),
          summary: requiredString(args, "summary", { preserveWhitespace: true }),
          taskId: optionalInt(args, "taskId"),
          machineId: optionalString(args, "machineId"),
          laneId: optionalString(args, "laneId"),
          reason: optionalString(args, "reason", { preserveWhitespace: true }),
          reversible: optionalBool(args, "reversible") === true,
          reverseAction: optionalString(args, "reverseAction"),
          reverseArgs: args.reverseArgs,
          audience: optionalString(args, "audience"),
          recommendation: optionalString(args, "recommendation", { preserveWhitespace: true }),
          amountUsd: args.amountUsd
        }
      });
    case "list_orchestrator_decisions": {
      const qs = new URLSearchParams();
      if (optionalString(args, "since")) qs.set("since", optionalString(args, "since"));
      if (optionalInt(args, "taskId") != null) qs.set("taskId", String(optionalInt(args, "taskId")));
      if (optionalString(args, "audience")) qs.set("audience", optionalString(args, "audience"));
      if (optionalString(args, "status")) qs.set("status", optionalString(args, "status"));
      if (optionalInt(args, "limit") != null) qs.set("limit", String(optionalInt(args, "limit")));
      const suffix = qs.toString();
      return restJson(`/api/fleet/decisions${suffix ? `?${suffix}` : ""}`);
    }

    default:
      throw new McpError(-32601, `Unknown tool: ${toolName}`);
  }
}

// ── Native MCP forwarding (#224) ─────────────────────────────────────
// POST a single JSON-RPC tools/call to the app's native Streamable HTTP MCP endpoint (/mcp).
// The native server runs stateless (Program.cs), so no initialize handshake or session id is
// needed. The response may be plain JSON or a text/event-stream frame — both are handled.

let nativeMcpNextId = 1;

// A mail sync downloads a whole mailbox page by page, and an AI read waits on the model, in one native
// call, so they get a longer budget than ordinary calls (KF-37 and KF-40 reviews). KANBANFLOW_MCP_TIMEOUT_MS still raises it when set higher.
const longRunningTimeoutMs = Math.max(restTimeoutMs, 10 * 60 * 1000);
const longRunningNativeTools = new Set(["sync_mail_account", "run_mail_ai", "read_mail_with_ai", "summarize_conversation_with_ai",
  "match_mail_directory", "convert_file_to_pdf", "gather_project_files", "refresh_project_files", "save_project_file_copy",
  "upload_project_file"]);

function nativeTimeoutFor(toolName) {
  return longRunningNativeTools.has(toolName) ? longRunningTimeoutMs : restTimeoutMs;
}

// The Cloudflare Access headers for every request, or the reason none can be sent. Called before
// a request's timeout timer starts, so a refusal here leaves no timer holding the process open.
function accessHeaders() {
  if (cloudflareAccess.error) throw new McpError(-32000, cloudflareAccess.error);
  return cloudflareAccess.headers;
}

// The board answers every route the wrapper calls with JSON, so a redirect it was not allowed to
// follow, or one that ended on Cloudflare's sign-in page, means the request never reached it.
// Explain that, or an error of Cloudflare's own, instead of reporting it as the board's answer.
function throwIfAccessRejected(response, body, detail) {
  const message = describeAccessRejection(response, { apiBaseUrl, accessConfigured: cloudflareAccess.configured, body });
  if (message) throw new McpError(-32000, message, { status: response.status, ...detail });
}

async function nativeMcpToolCall(toolName, args) {
  const access = accessHeaders();
  const controller = new AbortController();
  const timeoutMs = nativeTimeoutFor(toolName);
  const timeout = setTimeout(() => controller.abort(), timeoutMs);
  const requestId = nativeMcpNextId++;

  let response;
  let text;
  try {
    response = await fetch(`${apiBaseUrl}/mcp`, {
      method: "POST",
      headers: {
        "Content-Type": "application/json",
        Accept: "application/json, text/event-stream",
        "MCP-Protocol-Version": nativeProtocolVersion,
        ...access
      },
      body: JSON.stringify({
        jsonrpc: "2.0",
        id: requestId,
        method: "tools/call",
        params: { name: toolName, arguments: args }
      }),
      redirect: redirectMode,
      signal: controller.signal
    });
    text = await response.text();
  } catch (error) {
    if (error.name === "AbortError") {
      throw new McpError(-32000, `Native MCP request timed out after ${timeoutMs}ms.`, { tool: toolName, timeoutMs });
    }
    throw new McpError(-32000, `Native MCP request failed: ${error.message}`, { tool: toolName });
  } finally {
    clearTimeout(timeout);
  }

  throwIfAccessRejected(response, text, { tool: toolName });

  if (!response.ok) {
    throw new McpError(-32000, `Native MCP ${response.status} ${response.statusText}: ${text}`, {
      status: response.status,
      statusText: response.statusText,
      tool: toolName
    });
  }

  const contentType = response.headers.get("content-type") || "";
  const message = contentType.includes("text/event-stream")
    ? extractSseJsonRpcMessage(text, requestId)
    : parseJsonOrText(text);

  if (!isNativeMcpResponse(message, requestId)) {
    throw new McpError(-32000, `Native MCP returned no matching terminal response for ${toolName}.`, { body: text });
  }
  if (Object.hasOwn(message, "error")) {
    throw new McpError(message.error.code, message.error.message, message.error.data);
  }

  const result = message.result ?? {};
  const inner = Array.isArray(result.content)
    ? result.content.find(item => item?.type === "text")?.text
    : undefined;
  if (result.isError) {
    throw new McpError(-32000, inner || `Native MCP tool ${toolName} failed.`, { tool: toolName });
  }
  // Prefer structuredContent when the SDK emits it; otherwise the text content carries the
  // tool's JSON-serialized return value.
  if (result.structuredContent !== undefined && result.structuredContent !== null) {
    return result.structuredContent;
  }
  return inner === undefined ? null : parseJsonOrText(inner);
}

// Native SSE may contain notifications or server requests before the tool response. A request
// in the opposite direction can reuse our id; only a matching terminal response may complete it.
function isNativeMcpResponse(message, requestId) {
  if (!isPlainObject(message) || message.jsonrpc !== "2.0" || message.id !== requestId
      || Object.hasOwn(message, "method")) return false;
  const hasResult = Object.hasOwn(message, "result");
  const hasError = Object.hasOwn(message, "error");
  if (hasResult === hasError) return false;
  return hasResult || (isPlainObject(message.error) && Number.isInteger(message.error.code)
    && typeof message.error.message === "string");
}

// SSE data lines are joined per event; unrelated/malformed frames never become a fallback.
function extractSseJsonRpcMessage(body, requestId) {
  for (const rawEvent of body.split(/\r?\n\r?\n/)) {
    const dataLines = rawEvent
      .split(/\r?\n/)
      .filter(line => line.startsWith("data:"))
      .map(line => line.slice(5).trimStart());
    if (dataLines.length === 0) continue;

    try {
      const parsed = JSON.parse(dataLines.join("\n"));
      if (isNativeMcpResponse(parsed, requestId)) {
        return parsed;
      }
    } catch {
      // Not JSON (keep scanning) — e.g. a comment/heartbeat frame.
    }
  }
  return null;
}

// Nullable-text updates have three states: omitted/null preserves, empty/whitespace clears,
// and non-empty text replaces. Preserve the caller's actual string here; the receiving
// REST/service boundary owns normalization and auditing. JSON.stringify must not drop "".
function optionalString(args, name) {
  const value = args[name];
  if (value === undefined || value === null) return undefined;
  if (typeof value !== "string") {
    throw new McpError(-32602, `${name} must be a string when provided.`);
  }
  return value;
}

// Compatibility policy for creation, filters, actors and the optional idea title.
// Unlike nullable update fields, these call sites historically treat exactly "" as absent.
// Do not trim here: whitespace handling remains with each existing receiving contract.
function optionalNonEmptyString(args, name) {
  const value = optionalString(args, name);
  return value === "" ? undefined : value;
}

function optionalCommentType(args) {
  if (args.type === undefined || args.type === null || args.type === "") return undefined;
  assertEnum(args, "type", ["Note", "Decision", "Question", "Blocked", "Handoff", "Verification", "Comment"]);
  return args.type;
}

function auditHeaderActor(actor) {
  const value = typeof actor === "string" ? actor.trim() : "";
  // Kestrel expects printable ASCII in this header. Keep the full authored actor in JSON.
  return value && /^[\x20-\x7e]+$/.test(value) ? value : "mcp-agent";
}

async function restJson(path, options = {}) {
  const access = accessHeaders();
  const controller = new AbortController();
  const timeout = setTimeout(() => controller.abort(), restTimeoutMs);
  const requestOptions = {
    method: options.method || "GET",
    headers: { Accept: "application/json", "X-KanbanFlow-Actor": auditHeaderActor(options.actor ?? options.body?.actor), ...access },
    redirect: redirectMode,
    signal: controller.signal
  };

  if (options.body !== undefined) {
    requestOptions.headers["Content-Type"] = "application/json";
    requestOptions.body = JSON.stringify(options.body);
  }

  let response;
  let text;
  try {
    response = await fetch(`${apiBaseUrl}${path}`, requestOptions);
    text = await response.text();
  } catch (error) {
    if (error.name === "AbortError") {
      throw new McpError(-32000, `REST request timed out after ${restTimeoutMs}ms.`, { path, timeoutMs: restTimeoutMs });
    }
    throw new McpError(-32000, `REST request failed: ${error.message}`, { path });
  } finally {
    clearTimeout(timeout);
  }

  throwIfAccessRejected(response, text, { path });

  const payload = text.length > 0 ? parseJsonOrText(text) : null;

  if (!response.ok) {
    const detail = typeof payload === "string" ? payload : JSON.stringify(payload);
    throw new McpError(-32000, `REST ${response.status} ${response.statusText}: ${detail}`, {
      status: response.status,
      statusText: response.statusText,
      path,
      payload
    });
  }

  return payload;
}

function parseJsonOrText(text) {
  try {
    return JSON.parse(text);
  } catch {
    return text;
  }
}

// Integer coercion is deliberately strict (#168): only a real number, or a base-10 integer
// STRING, is accepted. Number() alone silently coerces bad input — Number(true)===1,
// Number([5])===5, Number("")===0, Number("  ")===0, Number(" 3 ")===3 — so those types (and
// whitespace-padded / decimal / hex / exponent strings) are rejected BEFORE coercion. Anything
// that isn't an integer after that throws JSON-RPC invalid-params (-32602).
function coerceInt(rawValue, name) {
  let value;
  if (typeof rawValue === "number") {
    value = rawValue;
  } else if (typeof rawValue === "string" && /^[+-]?\d+$/.test(rawValue)) {
    value = Number(rawValue);
  } else {
    throw new McpError(-32602, `${name} must be an integer.`);
  }
  // Number.isSafeInteger (not isInteger): a huge id string like "99999999999999999999" would
  // Number()-round to a nearby float that is still "integer" but a WRONG entity id — reject it.
  // Ids here are 32-bit DB keys, so the safe-integer range is far more than enough (#168 review).
  if (!Number.isSafeInteger(value)) {
    throw new McpError(-32602, `${name} must be a safe integer.`);
  }
  return value;
}

function assertIntRange(value, name, min, max) {
  if (min !== undefined && value < min) {
    throw new McpError(-32602, `${name} must be greater than or equal to ${min}.`);
  }
  if (max !== undefined && value > max) {
    throw new McpError(-32602, `${name} must be less than or equal to ${max}.`);
  }
}

function requiredInt(args, name, { min = undefined, max = undefined } = {}) {
  const value = coerceInt(args[name], name);
  assertIntRange(value, name, min, max);
  return value;
}

function optionalInt(args, name, { min = undefined, max = undefined } = {}) {
  // Only null/undefined mean "not provided". An explicit "" (or any other non-integer value) is a
  // provided-but-invalid value, so it is rejected by coerceInt (-32602) rather than silently
  // falling back to the default — keeping the strict-int guarantee for optional params too (#168 review).
  if (args[name] === undefined || args[name] === null) return undefined;
  const value = coerceInt(args[name], name);
  assertIntRange(value, name, min, max);
  return value;
}

// Like optionalInt, but an out-of-range value is CLAMPED rather than rejected (-32602 is reserved
// for a value that isn't an integer at all; coerceInt above still enforces that). This mirrors the
// Math.Clamp the REST/native side already applies downstream (TaskRanking.cs, IdeaService.cs) —
// the wrapper was rejecting what those callees would have silently clamped anyway (F5 parity fix).
//
// coerceInt's own strictness only guarantees a SAFE integer (up to 2^53) — wider than the Int32
// both downstream paths actually bind. Without the check below, a value like 3000000000 would
// clamp "successfully" to `max` here, while native's `int` parameter fails to bind it and REST's
// `int?` query binding answers 400 — three different outcomes for the same nonsensical input, the
// exact drift this fix exists to close. Reject it the same way coerceInt rejects a non-integer,
// BEFORE it ever reaches the min/max clamp.
const INT32_MIN = -2147483648;
const INT32_MAX = 2147483647;

function optionalClampedInt(args, name, { min = undefined, max = undefined } = {}) {
  if (args[name] === undefined || args[name] === null) return undefined;
  const value = coerceInt(args[name], name);
  if (value < INT32_MIN || value > INT32_MAX) {
    throw new McpError(-32602, `${name} must fit in a 32-bit integer.`);
  }
  if (min !== undefined && value < min) return min;
  if (max !== undefined && value > max) return max;
  return value;
}

function optionalStringArray(args, name) {
  const value = args[name];
  if (value === undefined || value === null) return undefined;
  if (!Array.isArray(value) || value.some((item) => typeof item !== "string")) {
    throw new McpError(-32602, `${name} must be an array of strings when provided.`);
  }
  return value;
}

function optionalFiniteNumber(args, name) {
  if (args[name] === undefined || args[name] === null) return undefined;
  const value = args[name];
  if (typeof value !== "number" || !Number.isFinite(value)) {
    throw new McpError(-32602, `${name} must be a finite number.`);
  }
  return value;
}

function requiredString(args, name, { preserveWhitespace = false } = {}) {
  const value = args[name];
  if (typeof value !== "string" || value.trim().length === 0) {
    throw new McpError(-32602, `${name} is required.`);
  }
  return preserveWhitespace ? value : value.trim();
}

// Workspace receipt/target identities belong to the shared domain validator. Never
// silently trim them into a different operation or target than the caller supplied.
function workspaceRequiredString(args, name) {
  const value = args[name];
  if (typeof value !== "string" || value.length === 0) {
    throw new McpError(-32602, `${name} is required.`);
  }
  return value;
}

// `hint` is optional: when a value is rejected for a reason the allowed-list alone does not explain
// (e.g. update_idea's `Promoted`, which is derived rather than simply invalid), it appends the
// remedy. Omitting it yields the original message verbatim, so existing callers are unchanged.
function assertEnum(args, name, allowedValues, hint) {
  if (!allowedValues.includes(args[name])) {
    const remedy = hint ? ` ${hint}` : "";
    throw new McpError(-32602, `${name} must be one of: ${allowedValues.join(", ")}.${remedy}`);
  }
}

function requiredBool(args, name) {
  const value = args[name];
  if (typeof value !== "boolean") {
    throw new McpError(-32602, `${name} is required and must be a boolean.`);
  }
  return value;
}

function optionalBool(args, name) {
  const value = args[name];
  if (value === undefined || value === null) return undefined;
  if (typeof value !== "boolean") {
    throw new McpError(-32602, `${name} must be a boolean when provided.`);
  }
  return value;
}

function writeResult(id, result) {
  if (!claimResponse(id)) return;
  writeMessage({ jsonrpc: "2.0", id, result });
}

function writeError(id, code, message, data = undefined) {
  if (!claimResponse(id)) return;
  const error = data === undefined ? { code, message } : { code, message, data };
  writeMessage({ jsonrpc: "2.0", id, error });
}

// Guarantees at most one response per tracked request id (#168). Protocol-level responses with
// a null id (e.g. parse errors) always pass through. A tracked id is cleared here on first use
// so a fatal-fault -32603 (reportFatal) and the request's own completion can't both frame it.
function claimResponse(id) {
  if (id === null || id === undefined) return true;
  if (!inFlightRequestIds.has(id)) return false;
  inFlightRequestIds.delete(id);
  return true;
}

function writeMessage(message) {
  // MCP stdio framing is newline-delimited JSON (spec 2025-06-18, Transports/stdio:
  // "Messages are delimited by newlines, and MUST NOT contain embedded newlines").
  // JSON.stringify escapes U+000A and U+000D inside string values, so no raw 0x0A/0x0D
  // byte is ever emitted and the delimiter is unambiguous for any "\n"-splitting reader.
  // (U+2028/U+2029/U+0085 ARE emitted raw, but none of them is 0x0A — they only matter to
  // a reader that splits on Unicode line boundaries, e.g. Python's str.splitlines().)
  process.stdout.write(JSON.stringify(message) + "\n");
}
