---
id: fleet-multi-repo-process
title: Fleet across many repos, how the process works
pages: [/fleet, /project/:id?view=fleet, /needs-you]
audience: owner, server admin, PC admin
last_verified_build: 4bf6cd5 (read from code; not walked in the UI)
related_test_cases: [UT-008, UT-009, UT-010, UT-011, UT-012, UT-013, UT-014, UT-015, UT-016, UT-017, UT-018, UT-019]
related_maps: ["https://systemmap.heystack.studio/#/kanbanflow-fleet/workflow", "https://systemmap.heystack.studio/#/kanbanflow-fleet/network"]
---

# Fleet across many repos: how the process works

This page maps how a project (one KanbanFlow project linked to one GitHub repo) gets onto the KanbanFlow + GSD fleet, and how one of its cards travels from Queued to Done. For every step it says whether a normal owner can do it from the KanbanFlow UI, or whether it needs a config file, an API call, a script on a PC, or a server change.

- **Read from code at:** KanbanFlow-v2 `4bf6cd5` (live build on Jan 2, 2027) and gsd-workflow `cb5932d` (the version both workers run).
- **Written:** Jan 2, 2027. Docs only; nothing here was run against the live queue.
- **Used by:** the multi-repo test cases UT-008 to UT-019 and their help articles (see [README.md](README.md)).

## Words used here

| Word | Meaning |
|---|---|
| Project | A KanbanFlow project (for example 2 = KanbanFlow-v2, 10 = BrewTopia, 51 = GSD). It points at one GitHub repo. |
| Machine / PC | A computer that runs a fleet worker, for example TDesk or T00FJLE. |
| Lane / bot | One worker slot on a PC, for example `tdesk-codex-1`. A lane has an engine (Claude or Codex) and a role (dev, reviewer or qa). |
| Assignment | A link between one machine and one project. A machine only picks up cards from projects it is assigned to. |
| Pin | A queued card that names a target lane, machine or engine. Only that target may take it. |
| Lease | The time-limited hold a lane has on a card while it works. |

## The flow

**Canonical maps:** System Map Studio. Both maps sit behind Cloudflare Access, so sign-in is required.
- Workflow: https://systemmap.heystack.studio/#/kanbanflow-fleet/workflow
- Network: https://systemmap.heystack.studio/#/kanbanflow-fleet/network

The diagram below is the offline fallback.

```mermaid
flowchart TD
  A[GitHub repo exists] --> B[Create KanbanFlow project with Repository owner/repo<br/>UI: New Project]
  B --> C{Repo on server GitHub allowlist?<br/>GitHub:AllowedRepositories}
  C -- no --> C1[Board cannot read PRs or checks<br/>SERVER CONFIG]
  C -- yes --> D[Set default branch, review cap,<br/>merged-is-enough<br/>API ONLY]
  D --> E[Assign a PC to the project<br/>UI: Classic layouts, Assign projects]
  E --> F[Worker config on each PC: lanes and roles,<br/>qaCommands per repo<br/>CONFIG FILE]
  F --> G[Owner queues a card<br/>UI: Send to fleet]
  G --> H{Card pinned to a lane?}
  H -- pinned to a live lane --> I[Only that lane claims it]
  H -- pinned to a lane that no longer exists --> H1[Card waits forever<br/>Needs you flags it: Unpin or Reassign]
  H -- not pinned --> I
  I --> J[Worker clones or updates a bare mirror<br/>repoRoot/github.com/owner/repo]
  J --> K[Worktree on branch fleet/cardId<br/>bot builds, commits, pushes, opens PR]
  K --> L[Review lane reviews the PR]
  L -- changes requested --> K
  L -- approved --> M[QA lane runs the repo's tests on TEST]
  M -- failed --> K
  M -- passed --> N{Project type}
  N -- web app --> O[Owner approves deploy<br/>UI: Approve deploy]
  O --> P[Deploy through Heystack Hub<br/>manual, no deployer lane]
  P --> Q[Hub sends a deploy receipt<br/>card becomes Done]
  N -- library or CLI, merged-is-enough --> R[PR merged<br/>card becomes Done]
```

## Step by step: UI or not

| # | Step | How it works (evidence) | Who can do it | UI? |
|---:|---|---|---|---|
| 1 | Have a GitHub repo | The worker clones `https://github.com/<owner>/<repo>.git` (`fleet-worker/git.mjs`, `cloneUrl`). The PC's git credentials must be able to read and push to it. | Owner on GitHub; PC admin for credentials | Outside KanbanFlow |
| 2 | Create the KanbanFlow project and link the repo | Home page **New Project** dialog has **Repository** (`owner/repo`) and **Repository URL**, plus **Create & open Fleet** (`Components/Pages/Home.razor`). The gear on a project card edits the same fields. | Owner | **Yes** |
| 3 | Let the board read that repo on GitHub | The board reads PRs, reviews and checks with a server credential, only for repos in `GitHub:AllowedRepositories` or `KANBANFLOW_GITHUB_ALLOWED_REPOS` (`Services/GitHubRepoAllowlist.cs`, `Services/FleetWorkerOptions.cs`). Otherwise the card shows "GitHub reads are limited to repositories on the server allowlist." (`Services/FleetBoardGitHubStatus.cs`). Project fields do not grant approval. | Server admin | **No: server config** |
| 4 | Set the default branch | `Project.FleetDefaultBranch`; null means `master` (`Models/Project.cs`). Written by `PUT /api/projects/{id}/fleet-queue/settings` (`FleetQueueEndpoints.cs`). No UI calls it. Open PR #725 would add a settings dialog but is unmerged and conflicting. | Someone with API access | **No: API only** |
| 5 | Choose how the project finishes | `Project.FleetMergedIsEnough`: when true, a confirmed merge is enough and no deploy approval or deploy receipt is needed (`Services/FleetHandoffPipelineGates.cs`). Set only by the same settings API with `mergedIsEnough` (`docs/fleet-api.md`). On a fleet-enabled project (an enabled PC assignment with a lane), the board, card panel, and Project Settings show **Finishes when merged** or **Needs deploy approval**. Projects that are not on the fleet hide the label. | Someone with API access to change it; anyone can read the label | **Read: yes. Change: API only** |
| 6 | Limit builds while reviews pile up | `Project.FleetMaxInReview` (default 20) holds back new builds for that project. Same settings API. | Someone with API access | **No: API only** |
| 7 | Assign a PC to the project | A machine claims only from projects it is assigned to and enabled for (`FleetWorkQueueStore.AssignedProjectIdsAsync`). The **Assign projects** panel sets projects, lane cap, priority, providers, role and preferred CLI per machine (`Components/Shared/FleetRegistry.razor`). It sits in the classic project Fleet layouts, reached by **Classic layouts** on the project Fleet view (`Components/Shared/FleetDashboard.razor`). | Owner | **Yes, but hidden** behind Classic layouts |
| 8 | Define lanes and their roles on a PC | `lanes` in the worker's JSON config on the PC, for example `D:\rt29\fleet-worker.json` on TDesk: `{laneId, engine, role}` with role dev, reviewer or qa (`gsd apps/gsd/docs/fleet-worker.md`). Changing it means editing the file and restarting the worker. | PC admin | **No: config file** |
| 9 | Give a repo its QA command | `qaCommands` in the same worker config, keyed by `owner/repo`. Without it the worker guesses from root `.slnx`/`.sln` or `package.json` test scripts. | PC admin | **No: config file** |
| 10 | Repo mirrors | On first claim the worker makes a bare mirror at `{repoRoot}/github.com/<owner>/<repo>` and fetches the default branch and `fleet/<cardId>`. Nothing to pre-create. | Automatic | Automatic |
| 11 | Queue a card | Select cards on the board and press **Send to fleet** (or **Queue N for Fleet**). Optional **Any engine**/**Claude**/**Codex**, **Machine (optional)** and **Lane (optional)** fields pin the card (`ProjectView.razor`, `FleetTargetControls`). The lane field is free text, so a typo or an old lane name creates a dead pin. | Owner | **Yes** |
| 12 | Claim | `POST /api/fleet/next` with machine, lane, engine and role. The board matches queued cards in assigned projects, honours pins, role and stage, skips a PC whose disk is low, and holds builds at the review cap (`FleetWorkQueueService`, `FleetWorkQueueStore.TryTakeMatchingAsync`, `Matches`). | Automatic | Automatic |
| 13 | Build, branch, PR | Worktree on `fleet/<cardId>`; the bot commits, pushes normally (force push refused) and opens a PR; the worker posts a handoff packet (`fleet-worker.md`, steps 5–8). | Automatic | Automatic |
| 14 | Review | A reviewer lane takes only the review stage, reads the PR diff read-only, and posts approved (advance to QA) or changes (back to Build). After two change rounds it asks for a human. | Automatic, if a reviewer lane exists | Automatic |
| 15 | QA | A QA lane runs the repo's tests on TEST. Markdown-only changes pass as "QA not applicable". A failure returns the card to Build. After two infrastructure failures it asks for human QA. | Automatic, if a QA lane exists | Automatic |
| 16 | Owner retry after QA failure | **Retry** on the Worker bar for Stalled/Error states; **Stop & requeue** and **Reassign to lane…** (`Services/WorkerActionRegistry.cs`). | Owner | **Yes** |
| 17 | Deploy approval (web app) | **Approve deploy to PROD** on the card. Since #750 it is hidden when the PR is closed or missing. | Owner | **Yes** |
| 18 | Deploy | Deploys go through the Heystack Hub by hand. No lane has the deployer role, so nothing deploys on its own. Hub then calls `POST /api/fleet/cards/{id}/deploy` with a callback token, and the card becomes Done once the receipt contains the merge commit. | Hub operator (Joel) | **Outside KanbanFlow** |
| 19 | Finish a library or CLI repo | With merged-is-enough on, the card becomes Done after review approval, TEST QA pass and a confirmed merge. | Automatic once step 5 is set | Depends on step 5 |
| 20 | Dead pin | Needs you lists "Pinned to lane X, which no longer exists. Unpin or reassign." (`Services/NeedsYouService.cs`). **Unpin lane** keeps machine, engine and position and lets any matching lane take it. | Owner | **Yes** |
| 21 | Worker dies mid-card | The lease stops being renewed and expires (server default 10 minutes, `Fleet:LeaseTtlMinutes`). The card goes back to the top of the queue for another lane (`docs/fleet-api.md`). Nothing restarts the worker by itself (#3731). | Automatic requeue; PC admin restarts the worker | Partly |
| 22 | Retire a machine | **Manage machines** on the Fleet map, then **Retire**. This hides the machine from the map. It does not remove its project assignments or stop it claiming, as far as the code shows. | Owner | **Yes (display only)** |
| 23 | Retire a project | There is no archive flag. The home page project menu offers **Delete**, which removes the project and all its cards. | Owner | **Only by deleting** |
| 24 | Daily check across projects | **Needs you** is ranked across all projects and shows each item's project name, but it can only filter to stuck items (`Components/Pages/NeedsYou.razor`, query `kind`). There is no project filter or search. | Owner | **Partly** |

## Summary

- **From the UI:** create a project with its repo, queue a card (with optional pin), Unpin, Reassign, Stop & requeue, Retry, Approve deploy, retire a machine (display only), delete a project.
- **UI but hard to find:** assign a PC to a project (Classic layouts → Assign projects).
- **Config file on a PC:** lanes and roles, per-repo QA commands, worker restart.
- **API only:** default branch, merged-is-enough, review cap, a card's repo override.
- **Server config:** GitHub allowlist for the new repo.
- **Outside KanbanFlow:** creating the GitHub repo, PC git credentials, the Hub deploy.

## Known gaps that affect multi-repo use

1. A new repo silently fails GitHub reads until a server admin adds it to the allowlist (step 3).
2. Library and CLI repos wait for a deploy approval they never need unless merged-is-enough is set through the API (step 5).
3. The free-text lane field lets a card be pinned to a lane that does not exist (step 11).
4. Needs you cannot be filtered by project (step 24).
5. No way to retire a project without deleting it (step 23).
6. Retiring a machine only hides it (step 22).
7. No deployer lane, so every deploy is manual (step 18).
8. A worker can die without an alert (#3731).
