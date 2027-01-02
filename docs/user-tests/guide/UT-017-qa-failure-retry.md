# Guide UT-017 — Handle a QA failure in one project

Test case: [`../test-cases/UT-017-qa-failure-retry.md`](../test-cases/UT-017-qa-failure-retry.md) · Guide index: [README.md](README.md) · Process map: [`../../guides/fleet-multi-repo-process.md`](../../guides/fleet-multi-repo-process.md)

## 1. What this does and when to use it
See why a card failed QA and retry it.

## 2. Who it's for and what you need first
- **Who:** The owner.
- **You need:** A card with failed QA.
- **Changes state?** Retry changes state. Sandbox only.

## 3. Setup from zero
1. Open https://kanbanflow.heystack.studio in a desktop browser. You start on the home page with the list of projects.
2. For a retry, make a sandbox card whose tests fail.

## 4. Steps
1. Click **Needs you** and find a stuck item saying QA failed.
   - **What you should see:** "QA failed on TEST." with the project.
   - ![Handle a QA failure in one project step 1](../runs/assets/2027-01-02-3d37418/ut-003-step2.webp)
2. Open it and read the evidence.
   - **What you should see:** Failing tests and output, with date.
   - _Screenshot: to verify in next live run._
3. Check the test command belongs to this repo.
   - **What you should see:** The result names the command and repo.
   - _Screenshot: to verify in next live run._
4. Find **Retry**.
   - **What you should see:** "Release the current run and retry this stage."
   - _Screenshot: to verify in next live run._

## 5. How to check it worked
After retry the QA stage runs again and the result updates.

## 6. If it goes wrong
- **Same failure repeats.** Check for a flaky test or a missing per-repo QA command in the worker config (#3710).

## 7. Reset / clean up
Remove the sandbox card.

## 8. Known gaps
- Per-repo QA commands are set in the PC worker config file.
- QA can fail on known flaky tests (#3710).

**Last verified:** not verified as a guide. Screenshots come from the Jan 2, 2027 run on build 3d37418 (Hub deploy 183). Later fixes shipped in build 4bf6cd5 (deploy 185), so some labels may have changed. Process facts come from code at 4bf6cd5.
