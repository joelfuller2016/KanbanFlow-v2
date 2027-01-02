---
id: help-index
title: KanbanFlow help center index
---

# KanbanFlow help center

This folder is the **one central place for help**. The in-app help and the AI help will both read these articles, so help text is not copied anywhere else. Every page in the app can open the articles for its route, or jump to an article here.

**Rules**
- One article per topic, with a stable `id` in its front matter. Never renumber or rename an id once published.
- Front matter on every article: `id`, `title`, `pages` (app routes it applies to), `audience`, `last_verified_build`, `related_test_cases`.
- User test cases in [`../user-tests/test-cases/`](../user-tests/README.md) link to the article id for their steps. They do not keep their own copies of the steps.
- Tester-only setup lives in the article's **For testers** section. Reset lives in the test case. Never both.
- Existing help elsewhere (in-app hints, tooltips, docs) is listed in [MIGRATION.md](MIGRATION.md). Nothing there is deleted or moved until its central copy is verified.
- Workflow and network diagrams belong in System Map Studio. The only diagram kept here is the stand-in mermaid block in `fleet-multi-repo-process`.
- After each user-test run, refresh screenshots, `last_verified_build` and Known gaps in the affected articles.

Route patterns use the app's real routes: `/project/:id` with `?view=board` or `?view=fleet`.

## Articles

| Id | Title | Pages | Test cases |
|---|---|---|---|
| `first-glance` | First glance | `/`, `/fleet` | UT-001 |
| `find-card` | Find a specific card | `/`, `/project/:id?view=board` | UT-002 |
| `needs-you` | What needs me | `/needs-you` | UT-003 |
| `take-control` | Take control | `/project/:id?view=board`, `/fleet` | UT-004 |
| `read-board` | Read the board | `/project/:id?view=board` | UT-005 |
| `common-jobs` | Efficiency of common jobs | `/`, `/fleet`, `/needs-you` | UT-006 |
| `phone-first-glance` | Phone first glance and card | `/`, `/fleet` | UT-007 |
| `add-repo-to-fleet` | Add a new repo to the fleet | `/`, `/project/:id?view=fleet` | UT-008 |
| `assign-pcs-to-project` | Choose which PCs work on a project | `/project/:id?view=fleet` | UT-009 |
| `two-repos-at-once` | Watch work in two repos at the same time | `/project/:id?view=board`, `/fleet` | UT-010 |
| `web-app-deploy-path` | Follow a web app card to deploy | `/needs-you`, `/project/:id?view=board` | UT-011 |
| `library-no-deploy-path` | Follow a library or CLI card with no deploy | `/project/:id?view=board` | UT-012 |
| `dead-lane-pin` | Free a card pinned to a missing lane | `/needs-you`, `/project/:id?view=board` | UT-013 |
| `worker-offline-recovery` | Recover when a PC stops mid-card | `/fleet`, `/project/:id?view=board` | UT-014 |
| `stop-requeue-reassign` | Stop a bot's work or hand it to another bot | `/project/:id?view=board` | UT-015 |
| `daily-check-all-projects` | Daily check across all projects | `/needs-you`, `/` | UT-016 |
| `qa-failure-retry` | Handle a QA failure in one project | `/needs-you`, `/project/:id?view=board` | UT-017 |
| `retire-project-or-machine` | Retire a project or a computer | `/fleet`, `/` | UT-018 |
| `phone-multi-project` | Phone check across projects | `/`, `/fleet` | UT-019 |
| `fleet-multi-repo-process` | Fleet across many repos, how the process works | `/fleet`, `/project/:id?view=fleet`, `/needs-you` | UT-008 to UT-019 |
| `fleet-rooms` | Fleet rooms, the step strip, and the desktop grid | `/fleet` | UT-021, UT-022, UT-023, UT-035, UT-040, UT-041, UT-042 |
| `fleet-bot-sheet` | Open a bot: Now, Next, handoff chain, and controls | `/fleet` | UT-020, UT-029, UT-034 |
| `fleet-offline-pcs` | Offline PCs, waiting work, and a silent PC | `/fleet` | UT-026, UT-037, UT-038 |
| `orchestrator-decisions` | What the orchestrator decided, and how to reverse it | `/fleet`, `/needs-you` | UT-024, UT-025, UT-027, UT-028 |
| `needs-you-requests` | Approve, decline, defer, or roll back a Needs-you request | `/needs-you` | UT-030, UT-031, UT-032, UT-033 |
| `fleet-colors` | Red only means needs you | `/fleet`, `/needs-you` | UT-039 |
| `fleet-problem-room` | Several problem bots in one room | `/fleet` | UT-036 |

## Route → help ids

| Route | Help ids |
|---|---|
| `/` (home, project list) | `first-glance`, `find-card`, `add-repo-to-fleet`, `daily-check-all-projects`, `phone-first-glance`, `phone-multi-project`, `retire-project-or-machine` |
| `/fleet` | `first-glance`, `common-jobs`, `take-control`, `two-repos-at-once`, `worker-offline-recovery`, `retire-project-or-machine`, `phone-first-glance`, `phone-multi-project`, `fleet-multi-repo-process`, `fleet-rooms`, `fleet-bot-sheet`, `fleet-offline-pcs`, `orchestrator-decisions`, `fleet-colors`, `fleet-problem-room` |
| `/needs-you` | `needs-you`, `common-jobs`, `web-app-deploy-path`, `dead-lane-pin`, `daily-check-all-projects`, `qa-failure-retry`, `fleet-multi-repo-process`, `orchestrator-decisions`, `needs-you-requests`, `fleet-colors` |
| `/project/:id?view=board` (and card detail) | `find-card`, `read-board`, `take-control`, `two-repos-at-once`, `web-app-deploy-path`, `library-no-deploy-path`, `dead-lane-pin`, `worker-offline-recovery`, `stop-requeue-reassign` |
| `/project/:id?view=fleet` | `add-repo-to-fleet`, `assign-pcs-to-project`, `fleet-multi-repo-process` |
| `/ideas`, `/ideas/board`, `/ideas/workspace/:kind/:id` | none yet |
| `/memory` | none yet |
| `/people`, `/people/:id`, `/companies`, `/companies/:id`, `/organizations` | none yet |
| `/settings` | none yet |
| `/Error` | none yet (not a help target) |

Routes marked "none yet" have no central article. Their existing help is inventoried in [MIGRATION.md](MIGRATION.md).

## Scenario matrix

| Scenario | Test case | Context (project / repo) | Role | Lifecycle / state | Help article |
|---|---|---|---|---|---|
| First glance at the fleet | UT-001 | All projects | Owner | Day-to-day, idle | [`first-glance`](first-glance.md) |
| Find one card end to end | UT-002 | GSD card #3617 | Owner | Day-to-day, stuck | [`find-card`](find-card.md) |
| What needs me | UT-003 | All projects | Owner / approver | Day-to-day, many items | [`needs-you`](needs-you.md) |
| Take control of a bot | UT-004 | GSD card #3617 | Owner | Failure | [`take-control`](take-control.md) |
| Read a project board | UT-005 | KanbanFlow-v2 | Owner | Day-to-day | [`read-board`](read-board.md) |
| Efficiency of common jobs | UT-006 | All projects | Owner | Day-to-day | [`common-jobs`](common-jobs.md) |
| Phone first glance | UT-007 | All projects | Owner | Phone | [`phone-first-glance`](phone-first-glance.md) |
| Add a brand-new repo/project | UT-008 | Sandbox repo | Owner + server admin | Set up | [`add-repo-to-fleet`](add-repo-to-fleet.md) |
| Assign PCs and bots to a project | UT-009 | GSD, KanbanFlow-v2 | Owner | Set up | [`assign-pcs-to-project`](assign-pcs-to-project.md) |
| Two repos at the same time | UT-010 | Two sandbox projects | Owner, worker bots | Busy | [`two-repos-at-once`](two-repos-at-once.md) |
| Web app path to deploy | UT-011 | KanbanFlow-v2 (Hub deploy) | Owner / approver, reviewer, QA | Hand-off | [`web-app-deploy-path`](web-app-deploy-path.md) |
| Library/CLI path with no deploy | UT-012 | GSD | Owner, reviewer, QA | Hand-off | [`library-no-deploy-path`](library-no-deploy-path.md) |
| Card pinned to a dead lane, unpin | UT-013 | BrewTopia, GSD (look); sandbox (unpin) | Owner | Failure and recovery | [`dead-lane-pin`](dead-lane-pin.md) |
| Worker offline mid-card | UT-014 | Sandbox | Owner, PC admin | Failure and recovery, stale | [`worker-offline-recovery`](worker-offline-recovery.md) |
| Stop & requeue and Reassign | UT-015 | Sandbox | Owner | Failure and recovery | [`stop-requeue-reassign`](stop-requeue-reassign.md) |
| Daily check across projects | UT-016 | All projects | Owner | Day-to-day, many items | [`daily-check-all-projects`](daily-check-all-projects.md) |
| Project QA failure and retry | UT-017 | GSD (look); sandbox (retry) | Owner, QA bot | Failure and recovery | [`qa-failure-retry`](qa-failure-retry.md) |
| Retire a project or machine | UT-018 | Sandbox | Owner | Tear-down | [`retire-project-or-machine`](retire-project-or-machine.md) |
| Phone check across projects | UT-019 | All projects | Owner | Phone | [`phone-multi-project`](phone-multi-project.md) |
| See what one bot is doing | UT-020 | Fleet redesign | Owner | Phone, planned | [`fleet-bot-sheet`](fleet-bot-sheet.md) |
| First glance at the redesigned Fleet | UT-021 | Fleet redesign | Owner | Phone, planned | [`fleet-rooms`](fleet-rooms.md) |
| Filter the Fleet by step | UT-022 | Fleet redesign | Owner | Phone, planned | [`fleet-rooms`](fleet-rooms.md) |
| Strip totals match the rooms | UT-023 | Fleet redesign | Owner | Phone, planned | [`fleet-rooms`](fleet-rooms.md) |
| Find a stalled bot and the orchestrator plan | UT-024 | Fleet redesign | Owner | Phone, problem day | [`orchestrator-decisions`](orchestrator-decisions.md) |
| Why a PC is paused | UT-025 | Fleet redesign | Owner | Phone, problem day | [`orchestrator-decisions`](orchestrator-decisions.md) |
| Offline PC has work waiting | UT-026 | Fleet redesign | Owner | Phone, planned | [`fleet-offline-pcs`](fleet-offline-pcs.md) |
| Nothing needs me | UT-027 | Fleet redesign | Owner | Phone, planned | [`orchestrator-decisions`](orchestrator-decisions.md) |
| Reverse an orchestrator decision | UT-028 | Fleet redesign | Owner | Phone, planned | [`orchestrator-decisions`](orchestrator-decisions.md) |
| Who worked on a card | UT-029 | Fleet redesign | Owner | Phone, planned | [`fleet-bot-sheet`](fleet-bot-sheet.md) |
| Approve a production deploy | UT-030 | Fleet redesign | Owner / approver | Phone, planned | [`needs-you-requests`](needs-you-requests.md) |
| Decline a production deploy | UT-031 | Fleet redesign | Owner / approver | Phone, planned | [`needs-you-requests`](needs-you-requests.md) |
| Roll back a deploy | UT-032 | Fleet redesign | Owner / approver | Phone, planned | [`needs-you-requests`](needs-you-requests.md) |
| Put a request off until later | UT-033 | Fleet redesign | Owner / approver | Phone, planned | [`needs-you-requests`](needs-you-requests.md) |
| Stop, reassign or retry a bot | UT-034 | Fleet redesign | Owner | Phone, planned | [`fleet-bot-sheet`](fleet-bot-sheet.md) |
| Fleet on desktop during a problem day | UT-035 | Fleet redesign | Owner | Desktop, planned | [`fleet-rooms`](fleet-rooms.md) |
| Four problem bots in one room | UT-036 | Fleet redesign | Owner | Phone, planned | [`fleet-problem-room`](fleet-problem-room.md) |
| Show or hide offline PCs | UT-037 | Fleet redesign | Owner | Phone, planned | [`fleet-offline-pcs`](fleet-offline-pcs.md) |
| A silent PC is never hidden | UT-038 | Fleet redesign | Owner | Phone, planned | [`fleet-offline-pcs`](fleet-offline-pcs.md) |
| Red only means needs you | UT-039 | Fleet redesign | Owner | Phone, planned | [`fleet-colors`](fleet-colors.md) |
| Rooms stay the same height | UT-040 | Fleet redesign | Owner | Phone, planned | [`fleet-rooms`](fleet-rooms.md) |
| See every bot on a PC | UT-041 | Fleet redesign | Owner | Phone, planned | [`fleet-rooms`](fleet-rooms.md) |
| Equal-size grid on desktop | UT-042 | Fleet redesign | Owner | Desktop, planned | [`fleet-rooms`](fleet-rooms.md) |

## Reading order for a newcomer
1. `first-glance` and `needs-you`: what is happening and what needs you.
2. `fleet-multi-repo-process`, `add-repo-to-fleet` and `assign-pcs-to-project`: how a repo joins the fleet and which PCs work on it.
3. `two-repos-at-once`, `web-app-deploy-path` and `library-no-deploy-path`: a card's path in each kind of repo.
4. `dead-lane-pin`, `worker-offline-recovery`, `stop-requeue-reassign` and `qa-failure-retry`: when things go wrong.
5. `daily-check-all-projects`, `retire-project-or-machine` and `phone-multi-project`: daily routine, retiring, phone.

## Next runs

| Test cases | Needs |
|---|---|
| UT-001 to UT-007, UT-009 (look only), UT-011, UT-012, UT-013 (look only), UT-016, UT-017 (look only), UT-019 | A live read-only run on build 4bf6cd5 or later, to verify article steps and take screenshots |
| UT-008, UT-010, UT-014, UT-015, UT-018, and the state-changing parts of UT-009, UT-013, UT-017 | The sandbox below |

## Sandbox proposal

Not created. Joel decides.

- **Two throwaway private GitHub repos:** `fleet-sandbox-web` (a tiny web app with one test, standing in for a Hub-deployed app) and `fleet-sandbox-cli` (a tiny Node CLI with one test, standing in for a library repo). Two repos are needed for UT-010.
- **Two KanbanFlow projects,** "Fleet Sandbox Web" and "Fleet Sandbox CLI", each linked to its repo. The CLI project gets merged-is-enough turned on, which is an API call today.
- **Server:** add both repos to the GitHub allowlist.
- **Workers:** assign one PC with dev, reviewer and QA lanes. Add `qaCommands` for both repos. Keep sandbox lanes separate from live lanes so a sandbox stop (UT-014) never touches live work.
- **Seed cards:** three small cards per project, including one whose test fails on purpose (UT-017) and one queued with a made-up lane name (UT-013). Every card needs a brief (Goal, Files to touch, Test, Done when) before it can be queued.
- **Clean-up:** close sandbox PRs without merging, remove cards from the queue, and delete the sandbox projects and repos when no longer needed.
- **Risk:** sandbox cards share the PCs with live work. Use a low lane cap for the sandbox assignment.
