# Guide UT-012 — Follow a library or CLI card with no deploy

Test case: [`../test-cases/UT-012-library-no-deploy.md`](../test-cases/UT-012-library-no-deploy.md) · Guide index: [README.md](README.md) · Process map: [`../../guides/fleet-multi-repo-process.md`](../../guides/fleet-multi-repo-process.md)

## 1. What this does and when to use it
See a GSD card finish after merge without a deploy.

## 2. Who it's for and what you need first
- **Who:** The owner.
- **You need:** A GSD (51) card with a PR.
- **Changes state?** No if you only look. Changing merged-is-enough is an API call.

## 3. Setup from zero
1. Open https://kanbanflow.heystack.studio in a desktop browser. You start on the home page with the list of projects.

## 4. Steps
1. Open the GSD project and a card with a PR.
   - **What you should see:** The card with its stage and PR.
   - _Screenshot: to verify in next live run._
2. Look for how this project finishes.
   - **What you should see:** Plain words saying whether it finishes at merge or needs a deploy.
   - _Screenshot: to verify in next live run._
3. Check whether deploy approval is requested.
   - **What you should see:** For a no-deploy project, no deploy approval and no wait for a deploy result.
   - _Screenshot: to verify in next live run._
4. Look at a merged GSD card.
   - **What you should see:** Done, with a date.
   - _Screenshot: to verify in next live run._

## 5. How to check it worked
A merged GSD card reaches Done without a deploy approval.

## 6. If it goes wrong
- **Card waits for deploy approval.** The project is not marked merged-is-enough; that setting is API only.

## 7. Reset / clean up
Nothing to reset.

## 8. Known gaps
- merged-is-enough is API only (severity 3).
- The UI does not show the project's finish rule; to verify.

**Last verified:** not verified as a guide. Screenshots come from the Jan 2, 2027 run on build 3d37418 (Hub deploy 183). Later fixes shipped in build 4bf6cd5 (deploy 185), so some labels may have changed. Process facts come from code at 4bf6cd5.
