# User guide: step by step, one page per test case

Each page here explains exactly how a person does one user test case, so anyone can repeat it, review it, or learn the flow without the author. A test case says *what must work*; its guide says *how*.

**Rules**
- Every test case has a guide page. When a test case is added or a run changes the UI, add or refresh its guide in the same PR.
- Each guide stands alone: its "Setup from zero" creates the starting state, so it never depends on another guide.
- Steps that cannot be done from the UI (config file, API call, server change, PC admin) are marked in bold and listed under Known gaps. They are findings.
- Steps without a verified screenshot say "to verify in next live run".
- Refresh screenshots, the last-verified build and known gaps after every run.

Process map for multi-repo use: [`../../guides/fleet-multi-repo-process.md`](../../guides/fleet-multi-repo-process.md).

## Scenario matrix

| Scenario | Test case | Context (project / repo) | Role | Lifecycle / state | Guide |
|---|---|---|---|---|---|
| First glance at the fleet | [UT-001](../test-cases/UT-001-first-glance.md) | All projects | Owner | Day-to-day, idle | [Guide](UT-001-first-glance.md) |
| Find one card end to end | [UT-002](../test-cases/UT-002-find-card.md) | GSD card #3617 | Owner | Day-to-day, stuck | [Guide](UT-002-find-card.md) |
| What needs me | [UT-003](../test-cases/UT-003-needs-me.md) | All projects | Owner / approver | Day-to-day, many items | [Guide](UT-003-needs-me.md) |
| Take control of a bot | [UT-004](../test-cases/UT-004-take-control.md) | GSD card #3617 | Owner | Failure | [Guide](UT-004-take-control.md) |
| Read a project board | [UT-005](../test-cases/UT-005-read-board.md) | KanbanFlow-v2 | Owner | Day-to-day | [Guide](UT-005-read-board.md) |
| Efficiency of common jobs | [UT-006](../test-cases/UT-006-efficiency.md) | All projects | Owner | Day-to-day | [Guide](UT-006-efficiency.md) |
| Phone first glance | [UT-007](../test-cases/UT-007-phone.md) | All projects | Owner | Phone | [Guide](UT-007-phone.md) |
| Add a brand-new repo/project | [UT-008](../test-cases/UT-008-add-project.md) | Sandbox repo | Owner + server admin | Set up | [Guide](UT-008-add-project.md) |
| Assign PCs and bots to a project | [UT-009](../test-cases/UT-009-assign-pcs.md) | GSD, KanbanFlow-v2 | Owner | Set up | [Guide](UT-009-assign-pcs.md) |
| Two repos at the same time | [UT-010](../test-cases/UT-010-two-repos-at-once.md) | Two sandbox projects | Owner, worker bots | Busy | [Guide](UT-010-two-repos-at-once.md) |
| Web app path to deploy | [UT-011](../test-cases/UT-011-web-app-deploy-path.md) | KanbanFlow-v2 (Hub deploy) | Owner / approver, reviewer, QA | Hand-off | [Guide](UT-011-web-app-deploy-path.md) |
| Library/CLI path with no deploy | [UT-012](../test-cases/UT-012-library-no-deploy.md) | GSD | Owner, reviewer, QA | Hand-off | [Guide](UT-012-library-no-deploy.md) |
| Card pinned to a dead lane, unpin | [UT-013](../test-cases/UT-013-dead-lane-pin.md) | BrewTopia, GSD (look); sandbox (unpin) | Owner | Failure and recovery | [Guide](UT-013-dead-lane-pin.md) |
| Worker offline mid-card | [UT-014](../test-cases/UT-014-worker-offline.md) | Sandbox | Owner, PC admin | Failure and recovery, stale | [Guide](UT-014-worker-offline.md) |
| Stop & requeue and Reassign | [UT-015](../test-cases/UT-015-stop-reassign.md) | Sandbox | Owner | Failure and recovery | [Guide](UT-015-stop-reassign.md) |
| Daily check across projects | [UT-016](../test-cases/UT-016-daily-check-all-projects.md) | All projects | Owner | Day-to-day, many items | [Guide](UT-016-daily-check-all-projects.md) |
| Project QA failure and retry | [UT-017](../test-cases/UT-017-qa-failure-retry.md) | GSD (look); sandbox (retry) | Owner, QA bot | Failure and recovery | [Guide](UT-017-qa-failure-retry.md) |
| Retire a project or machine | [UT-018](../test-cases/UT-018-retire.md) | Sandbox | Owner | Tear-down | [Guide](UT-018-retire.md) |
| Phone check across projects | [UT-019](../test-cases/UT-019-phone-multi-project.md) | All projects | Owner | Phone | [Guide](UT-019-phone-multi-project.md) |

## Reading order for a newcomer
1. UT-001 and UT-003: what is happening and what needs you.
2. UT-008 and UT-009: how a repo joins the fleet and which PCs work on it.
3. UT-010, UT-011 and UT-012: a card's path in each kind of repo.
4. UT-013, UT-014, UT-015 and UT-017: when things go wrong.
5. UT-016, UT-018 and UT-019: daily routine, retiring, phone.

## Next runs

| Test cases | Needs |
|---|---|
| UT-001 to UT-007, UT-009 (look only), UT-011, UT-012, UT-013 (look only), UT-016, UT-017 (look only), UT-019 | A live read-only run on build 4bf6cd5 or later, to verify guide steps and take screenshots |
| UT-008, UT-010, UT-014, UT-015, UT-018, and the state-changing parts of UT-009, UT-013, UT-017 | The sandbox below |

## Sandbox proposal

Not created. Joel decides.

- **Two throwaway GitHub repos**, private: `fleet-sandbox-web` (a tiny web app with one test, standing in for a Hub-deployed app) and `fleet-sandbox-cli` (a tiny Node CLI with one test, standing in for a library repo). Two repos are needed for UT-010.
- **Two KanbanFlow projects**, "Fleet Sandbox Web" and "Fleet Sandbox CLI", each linked to its repo. The CLI project gets merged-is-enough turned on, which is an API call today.
- **Server:** add both repos to the GitHub allowlist.
- **Workers:** assign one PC with a dev, a reviewer and a QA lane, for example T00FJLE's two lanes plus a reviewer/QA lane if available. Add `qaCommands` for both repos. Keep sandbox lanes separate from live lanes so a sandbox stop (UT-014) never touches live work.
- **Seed cards:** three small cards per project, including one that fails its test on purpose (UT-017) and one queued with a made-up lane name (UT-013).
- **Clean-up:** close sandbox PRs without merging, remove cards from the queue, and delete the sandbox projects and repos when no longer needed.
- **Risk:** sandbox cards share the PCs with live work. Use a low lane cap for the sandbox assignment.
