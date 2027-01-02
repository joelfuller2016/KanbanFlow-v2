---
id: help-migration
title: Help content inventory and migration plan
---

# Help inventory and migration plan

Where help lives today in KanbanFlow-v2 (master `2ffe021`, Jan 2, 2027), and which central article in `docs/help/` will own it.

**Nothing listed here was deleted or moved in this change.** Removing a duplicate happens later, only after the central copy is verified against the live UI and the in-app help and AI help read `docs/help/`.

Status values: **central** = already the central copy; **to migrate** = should become or join a central article; **keep (not help)** = reference for developers or operators, not user help.

## Central articles (new)

| Location now | Content | Central owner |
|---|---|---|
| `docs/user-tests/guide/UT-001..UT-019` (added in #753) | Step-by-step guides, one per test case | Moved into `docs/help/<id>.md` (19 articles). The `docs/user-tests/guide/` folder is removed because these were our own guide copies from earlier today, not existing product help. |
| `docs/guides/fleet-multi-repo-process.md` (added in #753) | Multi-repo fleet process map | Moved to [`fleet-multi-repo-process`](fleet-multi-repo-process.md). `docs/guides/` is now empty and removed. |

## In-app help text

| Location now | Content | Future central owner |
|---|---|---|
| `src/KanbanFlow/Components/Shared/FleetDashboard.razor` lines ~93, ~256–262 | Five-step fleet journey help: "Create project", "Describe work", "Select computers & AI", "Start work", "Review results" | `fleet-multi-repo-process` and `add-repo-to-fleet` |
| `src/KanbanFlow/Components/Shared/FleetDashboard.razor` ~172, ~179 (`explain`) | How to reserve a computer slot and choose a card's GSD worker; run explanation | `assign-pcs-to-project` |
| `src/KanbanFlow/Components/Shared/CompactFleetDashboard.razor` ~100 (`hint`) | Where the full card list is; where machine rows get their data | `assign-pcs-to-project` |
| `src/KanbanFlow/Components/Shared/FleetBoardDashboard.razor` ~306, ~409 (`setup-hint`) | "Runner isn't reporting its card. See setup" links | `worker-offline-recovery` |
| `src/KanbanFlow/Components/Shared/AddItemModal.razor` ~17 (`add-item-context-help`) | Context help when adding an item | New article `add-card` (to write) |
| `src/KanbanFlow/Components/Shared/TaskDetailPanel.razor` ~307, ~456 (`task-gsd-worker-help`), ~696 | Field help, including choosing the GSD worker | `take-control`, plus new `card-detail` |
| `src/KanbanFlow/Components/Shared/EditItemModal.razor` ~145 (`edit-project-card-types-help`), ~221, ~258 | Project card types and field help | New `project-settings` |
| `src/KanbanFlow/Components/Shared/IdeaModal.razor` ~46, ~54, ~111 | "Markdown supported." and idea field help | New `ideas` |
| `src/KanbanFlow/Components/Shared/ExportPlanModal.razor` ~312 | Export option help | New `export-plan` |
| `CompanyProfile.razor`, `PersonProfile.razor`, `Organizations.razor`, `DirectoryProjects.razor` (8 `form-text` hints) | Directory field help, including merging people and companies | New `people-and-companies` |
| 17 empty-state blocks across components | "Nothing here yet" messages that tell the user what to do | Stay inline as UI text; each links to its route's article |

## Tooltips

| Location now | Content | Future central owner |
|---|---|---|
| 215 `title="..."` attributes in 36 component files. Largest: `TaskDetailPanel.razor` (65), `ProjectView.razor` (23), `ProjectOutline.razor` (20), `KanbanCard.razor` (16), `ProjectCalendarView.razor` (12), `Home.razor` (7), `NavMenu.razor` (6), `ProjectDocsWiki.razor` (6), `Settings.razor` (5) | Short hover labels for buttons and icons | Tooltips stay inline (they are labels, not articles). Where a tooltip explains a concept, the concept gets a central article and the tooltip can link to it. Needs a pass to separate labels from explanations. |

## Docs and READMEs

| Location now | Content | Future central owner |
|---|---|---|
| `docs/USER-GUIDE.md` (589 lines, 16 sections) | Main user guide: navigation and home, project workspace, board language and filters, task detail, readiness, wiki, export, ideas, MCP section, mail, communication view, AI mail reading, people and companies, file viewer, files workspace, fleet API steps | Split by section into central articles (`home-and-navigation`, `read-board`, `card-detail`, `project-wiki`, `export-plan`, `ideas`, `project-mail`, `people-and-companies`, `file-viewer`, `files-workspace`, `fleet-multi-repo-process`). Largest migration item. |
| `docs/PROJECT-PLAN-AND-TASKS-GUIDE.md` (282 lines) | How to design a project plan and fill in projects, tasks and subtasks | New `project-plan-and-tasks` |
| `docs/TASK-READINESS.md` | Definition of Ready rules | New `readiness` |
| `docs/GITHUB-SYNC.md` | GitHub sync mapping and field ownership | Keep (not help) for operators; a short user article `github-sync` can link to it |
| `docs/fleet-api.md` | Fleet API contracts, including project default repository and merged-is-enough | Keep (not help); `fleet-multi-repo-process` links to it |
| `docs/request-workflow.md`, `docs/idea-workspaces.md`, `docs/workspace-preview.md`, `docs/MEMORY_OWNERSHIP.md` | Workflow, ideas, workspaces, memory ownership | Review each; user-facing parts become articles, the rest stays reference |
| `README.md` (969 lines) | Product overview, sync, runbook, install | Keep (not help), except any user how-to, which moves to articles |
| `docs/user-tests/README.md` | How to run user tests | Keep (tester method, not product help); links to `docs/help/` |
| `docs/test-cases/` | Older feature test cases | Keep (test records) |

## AI help and prompt files

| Location now | Content | Future central owner |
|---|---|---|
| `src/KanbanFlow/Mcp/KanbanMcpGuide.cs` (379 lines) | Built-in MCP server instructions and topic guide (`get_kanbanflow_guide`, resources `kanbanflow://guide`, `kanbanflow://docs/*`), topics app, planning, tasks, rules, board, wiki, files, sync, mail, people, workspaces, workflows, ideas, memory | AI help should answer from `docs/help/` and cite article ids. The MCP guide's how-to text becomes central articles; tool and guardrail instructions for agents can stay in code. |
| `.github/copilot-instructions.md`, `AGENTS.md`, `CLAUDE.md` | Instructions for coding agents working in the repo | Keep (not help). They should point to `docs/help/` for product help. |
| `docs/ai-briefing-schema.md` | Brief format for AI | Keep (not help) |

No separate in-app help center, help drawer or AI help chat exists in the UI today.

## Fleet redesign cutover (planned, nothing deleted)

P0.1 added the planned articles below. Nothing listed here is deleted or moved in this change. Classic Fleet and Needs-you stay the default until P7.2. These old sections retire only at P7.3, after UT-020..042 pass live and the central copies are verified.

| Old section | Where it lives now | Retires at cutover | Replaced by |
|---|---|---|---|
| Classic Fleet map tiles, "N bots idle / N working", per-PC tiles | Live `/fleet`; [`first-glance`](first-glance.md) steps 2–3 | Yes, after P7.3 | [`fleet-rooms`](fleet-rooms.md) |
| Classic Needs-you ranked list of reviews, stuck, deploy, blocked and stale | Live `/needs-you`; [`needs-you`](needs-you.md) | Yes, after P7.3. Human-only items remain; reviews and stuck leave the owner list | [`needs-you-requests`](needs-you-requests.md), [`orchestrator-decisions`](orchestrator-decisions.md) |
| Classic offline / not-reporting recovery on the Fleet map | [`worker-offline-recovery`](worker-offline-recovery.md) | The classic map path retires. Restarting a worker stays a PC admin step | [`fleet-offline-pcs`](fleet-offline-pcs.md) |
| Classic card Worker bar as the only stop / reassign surface | [`stop-requeue-reassign`](stop-requeue-reassign.md) | The classic-only path retires. The same actions remain on the bot sheet | [`fleet-bot-sheet`](fleet-bot-sheet.md) |
| In-app Fleet journey help and machine-row hints | `FleetDashboard.razor`, `CompactFleetDashboard.razor`, `FleetBoardDashboard.razor` (inventoried above) | After the central copies are verified | `fleet-rooms`, `fleet-offline-pcs`, `fleet-multi-repo-process` |
| Needs-you badge counting stuck + deploy + review | `NavMenu.razor` `OwnerCount` | Classic badge stays until P7.2; v2 badge counts only human items | [`needs-you-requests`](needs-you-requests.md) |

Spends over $20, or once the day's spends pass $50, go to Needs-you. Every spend is logged. Stale cards are cleaned up in logged, reversible batches (planned, P3.4). Those rules land with the redesign; they do not delete today's stale list.

## Order for later migration
1. Build the help center and drawer that read `docs/help/` (see the proposal in the PR).
2. Split `docs/USER-GUIDE.md` into articles and verify each on the live UI.
3. Move in-app help paragraphs and the MCP guide how-to text into articles.
4. Only then remove verified duplicates, in a separate PR.
5. After P7.3, retire the classic Fleet and Needs-you sections listed above, and only then.
