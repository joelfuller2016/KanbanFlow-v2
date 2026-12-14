using System.ComponentModel;
using System.Text;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace KanbanFlow.Mcp;

/// <summary>
/// Built-in MCP server instructions and structured topic guide delivered on <c>initialize</c>,
/// exposed via <c>kanbanflow://guide</c> resources, and queryable via <c>get_kanbanflow_guide</c>.
/// </summary>
public static class KanbanMcpGuide
{
    public static readonly IReadOnlyList<string> AvailableTopics =
        ["all", "board", "wiki", "sync", "workspaces", "workflows", "ideas", "memory", "rules"];

    /// <summary>
    /// Sent automatically in the MCP <c>initialize</c> response so any newly connected AI client
    /// understands KanbanFlow's startup workflow, domain model, guardrails, and features immediately.
    /// </summary>
    public const string ServerInstructions = """
        KanbanFlow is a shared human + AI visual project board, documentation wiki, idea workspace, workflow manager, and knowledge-graph memory server backed by SQLite + EF Core.

        1. STARTUP ORIENTATION (READ FIRST)
        - Call `list_projects` first to discover projects, counts, and IDs.
        - Call `get_project_context(projectId)` before planning or making board edits: it loads project docs summary, ordered features, tasks, and the first 200 current memory nodes (loop `memoryCursor: memoryNextCursor` while `memoryTruncated` is true).
        - Use `get_next_tasks(projectId, actor?, limit?)`, `list_project_docs(projectId)`, `list_workspaces`, `list_requests`, and `list_ideas` for deeper domain views.
        - Call `get_kanbanflow_guide(topic?)` or read MCP resource `kanbanflow://guide` (or `kanbanflow://guide/{topic}`) for detailed rules on `board`, `wiki`, `sync`, `workspaces`, `workflows`, `ideas`, `memory`, or `rules`.

        2. ATTRIBUTION, ENUMS & OPERATING RULES
        - Always pass `actor` on every mutation and comment (use the human owner's name, e.g. `"Joel Fuller"`, when acting on their behalf — never label actions as AI).
        - Treat KanbanFlow as authoritative project state; do not mirror project decisions into external files or separate memory stores.
        - All update tools apply partial updates cleanly: omitted fields remain untouched; whitespace/empty optional text clears nullable fields.
        - Valid enum strings (case-insensitive):
          * Status (`WorkStatus`): `Backlog`, `Todo`, `InProgress`, `Review`, `Done`
          * Priority (`TaskPriority`): `Low`, `Medium`, `High`, `Critical`
          * Comment type (`CommentType`): `Note`, `Decision`, `Question`, `Blocked`, `Handoff`, `Verification`, `Comment`
          * Idea status (`IdeaStatus`): `New`, `Triaging`, `Promoted`, `Archived`, `Rejected`

        3. BOARD, TASKS, ACCEPTANCE CRITERIA, CLAIMS & ACTIVITY
        - Hierarchy: `Project -> Feature (nestable) -> Task -> Subtasks / AcceptanceCriteria / Comments / Dependencies`.
        - Definition-of-Done gate: tasks with incomplete acceptance criteria cannot transition to `Done` without checking them off (`list_acceptance_criteria` -> `mark_acceptance_criterion_done`) or supplying an explicit `overrideReason` (`update_task_status`).
        - Claiming & audit: coordinate concurrent work with `claim_task` / `release_task`, log progress or blockers with `add_task_comment`, attach GitHub issues atomically with `project_github_issue`, and inspect retained history (including deleted items) via `list_project_activity` / `list_task_activity`.

        4. PROJECT WIKI DOCUMENTATION (HIERARCHY, OUTLINE FORMAT & ASSETS)
        - Manage wiki nodes via `list_project_docs`, `get_project_doc`, `create_project_doc`, `update_project_doc`, and `delete_project_doc`.
        - Folders (`isFolder: true`), nested sub-folders, pages (`isFolder: false`), and child sub-pages use `parentDocumentId` (`clearParent: true` returns to root; self/descendant cycles are rejected; deleting any folder/page removes its whole subtree leaf-first).
        - Format documentation in outline style: top-level bold bullet points (`- **Topic**`) with indented explanations underneath (`  - Explanation...`).
        - Link targets must resolve cleanly inside KanbanFlow: internal pages use `/project/{projectId}?view=docs&doc={docId}`, same-page sections use GitHub-style `#heading-slug`, and local images/HTML/PDFs under a project's configured `LocalDocsRootPath` use `/api/projects/{projectId}/docs/assets/{encodedRelPath}` (never leave raw relative paths or `file:///` links).

        5. EXTERNAL SYNC (AZURE DEVOPS / GITHUB)
        - `sync_project(projectId, actor?)` pulls work items, attachments, images, and history according to Project Settings. Sync is read-only inbound unless outbound sync is explicitly implemented and requested; local tasks without an external link are never touched or pushed outbound.

        6. IDEA INBOX, VISUAL WORKSPACES, REQUEST WORKFLOWS & MEMORY
        - Ideas: capture and triage via `create_idea`, `list_ideas` (`1..500`), `get_idea`, `update_idea`, and `promote_idea`.
        - Visual Workspaces: ALWAYS call `get_workspace_capabilities` before creating/editing components, placements, or connectors (unknown arguments are rejected). Supply `operationId`, `expectedRevision`, and `actor` on every mutation; paginate with `nextCursor`; turn accepted plans into real board tasks via `propose_workspace_plan` -> `accept_workspace_plan` -> `preview_workspace_publication` -> `publish_workspace_plan`.
        - Request Workflows: discover with `list_requests`, `get_request_context`, and `get_task_workflow`; mutate via `workflow_command` passing `actor`, a unique idempotency `key`, and `requestId` + `expectedVersion` after the initial four creation operations.
        - Knowledge-Graph Memory: `read_graph` returns up to 900 current entities; prefer `search_nodes` (hybrid BM25 + semantic, `k` `1..100`) or `open_nodes` for targeted retrieval, and mutate with `create_entities`, `create_relations` (active voice), `add_observations`, and `delete_*`.
        """;

    private static readonly IReadOnlyDictionary<string, string> TopicSections =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["rules"] = """
                ## Core Operating Rules & Conventions
                - **Human Attribution (`actor`)**
                  - Pass the human owner's name (for example `"Joel Fuller"`) in `actor` whenever editing tasks, status, comments, wiki docs, workflows, workspaces, or sync; never attribute client/board notes as AI when working as the user's assistant.
                - **Authoritative State**
                  - KanbanFlow is the source of truth for board tasks, acceptance criteria, project memory, workflows, and wiki docs. Always read `get_project_context` before making assumptions.
                - **Exact Enum Names (Case-Insensitive)**
                  - `WorkStatus`: `Backlog`, `Todo`, `InProgress`, `Review`, `Done`
                  - `TaskPriority`: `Low`, `Medium`, `High`, `Critical`
                  - `CommentType`: `Note`, `Decision`, `Question`, `Blocked`, `Handoff`, `Verification`, `Comment`
                  - `IdeaStatus`: `New`, `Triaging`, `Promoted`, `Archived`, `Rejected`
                - **Partial Updates & Idempotency**
                  - `update_task`, `update_project_doc`, `update_idea`, `update_acceptance_criterion`, and `update_workspace_component` keep omitted/null fields unchanged.
                  - Workspace commands require a caller-supplied unique `operationId` plus `expectedRevision`; workflow commands require `actor`, unique `key`, and `requestId` + `expectedVersion` once initialized.
                """,

            ["board"] = """
                ## Board, Tasks, Acceptance Criteria, Claims & Activity
                - **Orientation & Ranking**
                  - `list_projects` -> lists projects with feature/task counts.
                  - `get_project_context(projectId, memoryCursor?)` -> loads project README/goals, ordered docs summary, features, tasks, and up to 200 current memory nodes per page (`memoryTruncated` / `memoryNextCursor`).
                  - `get_next_tasks(projectId, actor?, limit?)` -> recommends `1..50` open unblocked tasks ranked for pickup (excludes Done and dependency-blocked tasks).
                - **Task Read & Lifecycle**
                  - `get_task(taskId)` -> returns full description, status, priority, assignee, claim state, acceptance criteria, subtasks, dependencies, and comments.
                  - `create_task(featureId, name, ...)` / `update_task(taskId, update, actor?)` / `delete_task(taskId, actor?)` -> audited task mutations (`create_feature`, `create_subtask`, `create_dependency`, and `reassign_task` are also available on REST and the stdio wrapper).
                  - `project_github_issue(...)` -> idempotently creates a linked board task with canonical GitHub marker and audit record.
                - **Definition of Done & Acceptance Criteria**
                  - `list_acceptance_criteria(taskId)` -> lists completion criteria in display order.
                  - `create_acceptance_criterion(taskId, text, sortOrder?)` -> text <= 1000 chars, rank >= 0.
                  - `update_acceptance_criterion(taskId, criterionId, ...)` & `mark_acceptance_criterion_done(taskId, criterionId, completed?)`.
                  - `update_task_status(taskId, status, actor?, overrideReason?)` enforces completion of all acceptance criteria before moving to `Done` unless an audited `overrideReason` is provided.
                - **Claims, Comments & Retained Activity**
                  - `claim_task(taskId, actor)` / `release_task(taskId, actor)` -> time-bounded exclusive worker lease.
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

            ["sync"] = """
                ## External Work Tracker Synchronization (`sync_project`)
                - **Command:** `sync_project(projectId, actor?)` triggers inbound sync using the project's saved settings (`SyncProvider`, `SyncOrganization`, `SyncProject`, `SyncAssigneeFilter`, `SyncDirection`).
                - **Local Safety Guarantee:** Pulls work items assigned/filtered for the project together with descriptions, attachments, embedded images, and revision history into KanbanFlow. Locally created tasks without an external work item link are untouched and nothing is pushed outbound to Azure DevOps unless outbound sync is explicitly enabled and requested.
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
                - `update_idea(ideaId, ...)` -> partial update (`New`, `Triaging`, `Archived`, `Rejected`; use `promote_idea` instead of setting `Promoted` manually).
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
            foreach (var key in new[] { "rules", "board", "wiki", "sync", "workspaces", "workflows", "ideas", "memory" })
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
    [Description("Read the complete KanbanFlow MCP onboarding guide and operating rules, or pass a focused topic (all, board, wiki, sync, workspaces, workflows, ideas, memory, rules).")]
    public static KanbanMcpGuideResult GetKanbanFlowGuide(
        [Description("Optional topic filter: all | board | wiki | sync | workspaces | workflows | ideas | memory | rules (defaults to 'all').")]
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
    [Description("Complete onboarding handbook covering every KanbanFlow MCP feature, startup flow, schemas, wiki outline rules, and human attribution policy.")]
    public static string ReadFullGuide() => KanbanMcpGuide.GetGuide("all");

    [McpServerResource(
        UriTemplate = "kanbanflow://guide/{topic}",
        Name = "kanbanflow_guide_topic",
        Title = "KanbanFlow MCP Topic Guide",
        MimeType = "text/markdown")]
    [Description("Focused KanbanFlow MCP guide section: board, wiki, sync, workspaces, workflows, ideas, memory, or rules.")]
    public static string ReadTopicGuide(string topic) => KanbanMcpGuide.GetGuide(topic);
}

public sealed record KanbanMcpGuideResult(string Topic, string Guide, IReadOnlyList<string> AvailableTopics);
