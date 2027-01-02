---
id: add-repo-to-fleet
title: Add a new repo to the fleet
pages: [/, /project/:id?view=fleet]
audience: owner, server admin
last_verified_build: unverified
related_test_cases: [UT-008]
---

# Add a new repo to the fleet

Help article `add-repo-to-fleet` · Help index: [README.md](README.md) · Test case: [UT-008](../user-tests/test-cases/UT-008-add-project.md)

## What this does and when to use it
Put a new GitHub repo on the fleet so bots can build its cards, and know when it is ready.

## Who it's for and what you need first
- **Who:** The owner. Some steps need a server admin and a PC admin.
- **You need:** A GitHub repo the worker PCs can read and push to; access to KanbanFlow; a server admin for the GitHub allowlist.
- **Changes state?** Yes. Sandbox only.

## Steps
1. On the home page, click **New Project**.
   - **What you should see:** A "New Project" dialog with Name, Organization, Description, Goals, **Repository** (`owner/repo`) and **Repository URL**.
   - _Screenshot: to verify in next live run._
2. Fill in the name and the sandbox repo as `owner/repo`, then click **Create & open Fleet**.
   - **What you should see:** The new project's Fleet view opens.
   - _Screenshot: to verify in next live run._
3. Ask the server admin to add the repo to the board's GitHub allowlist (**not possible from the UI**).
   - **What you should see:** Later, the card's PR and checks show instead of "GitHub reads are limited to repositories on the server allowlist."
   - _Screenshot: to verify in next live run._
4. If the repo's main branch is not `master`, ask for the default branch to be set (**API only**: project fleet-queue settings).
   - **What you should see:** Cards build from the right branch.
   - _Screenshot: to verify in next live run._
5. On the project's Fleet view, click **Classic layouts**, find the PC under "Fleet computers", click **Assign projects**, tick this project, and click **Save assignments** (sandbox only).
   - **What you should see:** The PC appears as assigned to this project.
   - _Screenshot: to verify in next live run._
6. Create a small card on the project's board, select it, and click **Send to fleet**. Leave **Machine (optional)** and **Lane (optional)** empty. If a "Brief required for card #…" form appears, fill in **Goal**, **Files to touch**, **Test** and **Done when**, then click **Save brief and queue**.
   - **What you should see:** A bot claims it and later a PR appears in the sandbox repo.
   - _Screenshot: to verify in next live run._

## How to check it worked
A sandbox card is claimed by a bot, a PR opens in the sandbox repo, and the card shows the PR and its checks.

## If it goes wrong
- **"GitHub reads are limited to repositories on the server allowlist."** The repo is not on the allowlist; a server admin must add it.
- **Card stays queued.** No PC is assigned to the project, the card is pinned, or the PC's disk is low.
- **Bot fails to clone.** The PC's git credentials cannot read the repo.

## Known gaps
- Allowlist is server config (severity 3).
- Default branch and merged-is-enough are API only (severity 3). PR #725 would add a settings dialog; it is unmerged.
- The UI does not list the remaining setup steps.

## For testers
Tester-only setup for repeating UT-008. Not shown to end users by default. Reset steps are in the test case.

**Setup from zero**

1. Get a throwaway GitHub repo that the worker PCs can read and push to (see the [sandbox proposal](README.md#sandbox-proposal)). Do not use a live repo. If no sandbox exists yet, open the screens below but do not save.
2. Have a server admin ready to add the repo to the board's GitHub allowlist, and know which PC should work on it.
3. Open https://kanbanflow.heystack.studio in a desktop browser. You start on the home page with the list of projects.

**Last verified:** not verified as a guide. Screenshots come from the Jan 2, 2027 run on build 3d37418 (Hub deploy 183). Later fixes shipped in build 4bf6cd5 (deploy 185), so some labels may have changed. Process facts come from code at 4bf6cd5.
