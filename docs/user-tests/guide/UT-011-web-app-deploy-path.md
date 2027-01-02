# Guide UT-011 — Follow a web app card to deploy

Test case: [`../test-cases/UT-011-web-app-deploy-path.md`](../test-cases/UT-011-web-app-deploy-path.md) · Guide index: [README.md](README.md) · Process map: [`../../guides/fleet-multi-repo-process.md`](../../guides/fleet-multi-repo-process.md)

## 1. What this does and when to use it
Follow a KanbanFlow-v2 card through review, QA and deploy approval, and see who deploys.

## 2. Who it's for and what you need first
- **Who:** The owner, who approves deploys. Deploys go through the Heystack Hub.
- **You need:** A KanbanFlow-v2 card with a PR.
- **Changes state?** Approving changes state. Look only.

## 3. Setup from zero
1. Open https://kanbanflow.heystack.studio in a desktop browser. You start on the home page with the list of projects.

## 4. Steps
1. Find a KanbanFlow-v2 card with a PR, through **Needs you** or search.
   - **What you should see:** The card with its stage and PR link and PR state.
   - ![Follow a web app card to deploy step 1](../runs/assets/2027-01-02-3d37418/ut-004-step5-deploy.webp)
2. Read the review and QA results, or open **View evidence**.
   - **What you should see:** Review verdict and QA result on TEST with dates.
   - _Screenshot: to verify in next live run._
3. Look at the approval area.
   - **What you should see:** **Approve deploy to PROD** only if the PR is open or merged; otherwise the reason, for example "PR #738 was closed without merging".
   - ![Follow a web app card to deploy step 3](../runs/assets/2027-01-02-3d37418/ut-006-step2-card.webp)
4. After approval (sandbox or a real approved card), look for the deploy result.
   - **What you should see:** A deploy receipt from the Hub; the card becomes Done.
   - _Screenshot: to verify in next live run._

## 5. How to check it worked
The card shows one status, the PR state, and whether it is waiting for your approval or for the Hub deploy.

## 6. If it goes wrong
- **Approved but not deployed.** No lane deploys; the Hub deploy is manual.

## 7. Reset / clean up
Nothing to reset if you only looked.

## 8. Known gaps
- No deployer lane; deploys are manual.
- Card does not say who performs the deploy; to verify.

**Last verified:** not verified as a guide. Screenshots come from the Jan 2, 2027 run on build 3d37418 (Hub deploy 183). Later fixes shipped in build 4bf6cd5 (deploy 185), so some labels may have changed. Process facts come from code at 4bf6cd5.
