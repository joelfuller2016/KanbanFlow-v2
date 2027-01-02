---
id: web-app-deploy-path
title: Follow a web app card to deploy
pages: [/needs-you, /project/:id?view=board]
audience: owner, approver
last_verified_build: 4bf6cd5
related_test_cases: [UT-011]
---

# Follow a web app card to deploy

Help article `web-app-deploy-path` · Help index: [README.md](README.md) · Test case: [UT-011](../user-tests/test-cases/UT-011-web-app-deploy-path.md)

## What this does and when to use it
Follow a KanbanFlow-v2 card through review, QA and deploy approval, and see who deploys.

## Who it's for and what you need first
- **Who:** The owner, who approves deploys. Deploys go through the Heystack Hub.
- **You need:** A KanbanFlow-v2 card with a PR.
- **Changes state?** Approving changes state. Look only.

## Steps
1. Find a KanbanFlow-v2 card with a PR, through **Needs you** or search.
   - **What you should see:** The card with its stage and PR link and PR state. On this fleet project the board and card show **Needs deploy approval**.
   - ![Follow a web app card to deploy step 1](../user-tests/runs/assets/2027-01-02-3d37418/ut-004-step5-deploy.webp)
2. Read the review and QA results, or open the card's **⋯** menu and click **View evidence**.
   - **What you should see:** Review verdict and QA result on TEST with dates.
   - _Screenshot: to verify in next live run._
3. Look at the approval area.
   - **What you should see:** **Approve deploy to PROD** only if the PR is open or merged; otherwise the reason, for example "PR #738 was closed without merging".
   - ![Follow a web app card to deploy step 3](../user-tests/runs/assets/2027-01-02-3d37418/ut-006-step2-card.webp)
4. After approval (sandbox or a real approved card), look for the deploy result.
   - **What you should see:** A deploy receipt from the Hub; the card becomes Done. A Done card whose linked PR merged shows **PR #N merged**.
   - _Screenshot: to verify in next live run._

## How to check it worked
The card shows one status, the PR state, and whether it is waiting for your approval or for the Hub deploy.

## If it goes wrong
- **Approved but not deployed.** No lane deploys; the Hub deploy is manual.

## Known gaps
- No deployer lane; deploys are manual.
- Card does not say who performs the deploy; to verify.

## For testers
Tester-only setup for repeating UT-011. Not shown to end users by default. Reset steps are in the test case.

**Setup from zero**

1. Open https://kanbanflow.heystack.studio in a desktop browser. You start on the home page with the list of projects.

**Last verified:** numbered steps 1–3 checked on build 4bf6cd5 (Jan 2, 2027). Step 4 was not verified because approving a deploy changes data. Screenshots for steps 1 and 3 come from the Jan 2, 2027 run on build 3d37418 (Hub deploy 183).
