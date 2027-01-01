# KanbanFlow

KanbanFlow v2 is an AI-first project board: Blazor UI, REST, and MCP over one SQLite graph. GitHub owns issues and PRs. The board owns claims, dependencies, acceptance criteria, ordering, and Fleet execution.

## Repo map

- `src/KanbanFlow/` — app, API, Blazor UI, MCP, and Fleet services
- `src/KanbanFlow/Services/FleetWorkQueueStore.cs` — owner queue and `POST /api/fleet/next`
- `src/KanbanFlow/Services/FleetHandoffPipelineService.cs` — briefs, packets, stage gates, deploy approval, cleanup
- `src/KanbanFlow/Services/FleetCardEventStore.cs` — card milestone timeline and bot status updates
- `tests/KanbanFlow.Tests/` — xUnit
- `scripts/verify.ps1` — local gate (restore, build, tests, AGENTS.md sections)
- `.github/workflows/ci.yml` — GitHub Actions `build-and-test` and `gitleaks`
- `docs/USER-GUIDE.md` — product and runner contract
- `docs/fleet-api.md` — Fleet update, handoff packet, and lease release contracts
- `JOURNAL.md` — running work record; newest entry first

## Conventions

- Schema changes are additive `Ensure*` startup patchers, not EF migrations.
- Board mutations go through domain services or `SaveChangesWithAuditAsync`. Data and audit commit together.
- Open access is intentional: no auth, CORS lock, or rate limiting.
- Preserve full authored text. Do not truncate stored requests, comments, or evidence.
- Keep the current UI unless a change is bounded, verified, and user-tested.
- Never print secrets. Never merge; the owner merges.

## Build and tests

```bash
dotnet build KanbanFlow.slnx -warnaserror
dotnet test KanbanFlow.slnx --no-build
pwsh -NoProfile -File scripts/verify.ps1
```

GitHub Actions job `build-and-test` runs restore, Release `-warnaserror`, and xUnit on PRs and `master`, excluding only the four `LinuxKnownFailure` cases listed in `CONTRIBUTING.md`.

Start the app with `dotnet run --project src/KanbanFlow/KanbanFlow.csproj --urls http://127.0.0.1:5123`. Smoke REST with `scripts/smoke-api.ps1` and MCP with `KANBANFLOW_API_URL=http://127.0.0.1:5123 node scripts/smoke-mcp.mjs 1`.

## Working agreements

These repository rules record the user's September 7, 2026 direction. Apply them with the user's local development agreements.

- Inspect the current PR head before validation. Bring in newer commits without losing unrelated local work.
- Rebuild the current application source and test the PR before reporting it ready. Use the existing `scripts/verify.ps1` gate before every push. A `--no-build` test run is valid only after rebuilding that same source; earlier artifacts and earlier PR results are not evidence for later code.
- Record the source commit, environment, commands, exit codes, and actual results. Run relevant API, native/stdio MCP and Playwright CLI checks when those surfaces change. Keep transient databases, logs and screenshots in an ignored directory within this repository.
- Keep requests, plans, work cards, progress, decisions and results in the existing KanbanFlow app. Read the latest request context before acting, acknowledge human decisions explicitly, and revise the brief/plan before continuing affected work. A saved board message is not proof that an agent read it or stopped a process.
- Log every saved change. Route board mutations through the established domain event methods or the shared audited save boundary; data and audit entries must commit together. Record development changes on their existing request/task with the reason, affected files/source commit, and actual verification results. Keep decisions, failed checks and remaining human review visible; do not claim unperformed work or backfill invented history.
- Preserve complete authored/source content. Never shorten stored requests, descriptions, comments, plans or evidence to fit a display or transport budget, or replace missing text with a link. Preserve meaningful Markdown whitespace. Handle limits with explicit failure, complete paging or reversible display disclosure; full text must remain accessible in the same board and MCP. Repair legacy incomplete imports through audited writes and retain differing board text. See [full-content recovery](docs/GITHUB-SYNC.md#complete-content-and-legacy-recovery).
- Preserve the current UI by default. A major UI change needs a bounded change description, verification of each affected interaction, and actual user testing with recorded feedback before adoption. Automated browser checks and agent review do not constitute human usability approval.
- Make human review concrete: show what changed, which task is active, what is waiting for a decision, how to redirect the work, and the resulting acknowledgement and revised plan. Keep unfinished human checks marked pending.

The [workflow operating guide](docs/request-workflow.md) owns the collaboration procedure. [TC-509](docs/test-cases/509-unified-workflow/README.md) owns the repeatable browser/MCP checks and human review checklist. Update those records rather than creating a competing plan.
