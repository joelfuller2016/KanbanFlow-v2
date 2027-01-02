---
id: qa-failure-retry
title: Handle a QA failure in one project
pages: [/needs-you, /project/:id?view=board]
audience: owner
last_verified_build: unverified
related_test_cases: [UT-017]
---

# Handle a QA failure in one project

Help article `qa-failure-retry` · Help index: [README.md](README.md) · Test case: [UT-017](../user-tests/test-cases/UT-017-qa-failure-retry.md)

## What this does and when to use it
See why a card failed QA, and see it get fixed and tested again.

## Who it's for and what you need first
- **Who:** The owner.
- **You need:** A card with failed QA.
- **Changes state?** Retrying or letting the fix loop run changes state. Sandbox only.

## Steps
1. Click **Needs you** and find a stuck item saying QA failed.
   - **What you should see:** "QA failed on TEST." with the project.
   - ![Handle a QA failure in one project step 1](../user-tests/runs/assets/2027-01-02-3d37418/ut-003-step2.webp)
2. Open it and read the evidence.
   - **What you should see:** Failing tests and output, with date. The QA failure result names the command and the repository (`owner/repo`). Older events recorded without a repository still show the command.
   - _Screenshot: to verify in next live run._
3. Check the test command belongs to this repo.
   - **What you should see:** The result names the command and repo, for example `QA failed on TEST: joelfuller2016/gsd-workflow: npm test in apps\gsd, exit 1, …`.
   - _Screenshot: to verify in next live run._
4. Watch the card go back to Build, be fixed, and pass through Review and QA again. Look for **Retry** only if the card is Stalled or in Error.
   - **What you should see:** The card shows it is back in Build ("Fleet reworking: QA failed" or similar). **Retry** ("Release the current run and retry this stage.") appears only for Stalled or Error states, and retries the current stage.
   - _Screenshot: to verify in next live run._

## How to check it worked
After the fix, the card passes Review and QA again and moves on to deploy approval (or Done for a no-deploy project).

## If it goes wrong
- **Same failure repeats.** Check for a flaky test or a missing per-repo QA command in the worker config (#3710).

## Known gaps
- A failed QA card has no Retry; recovery is automatic through Build. Retry is only for stalled or errored runs.
- Per-repo QA commands are set in the PC worker config file.
- QA can fail on known flaky tests (#3710).

## For testers
Tester-only setup for repeating UT-017. Not shown to end users by default. Reset steps are in the test case.

**Setup from zero**

1. Open https://kanbanflow.heystack.studio in a desktop browser. You start on the home page with the list of projects.
2. For the full loop, make a sandbox card whose first build fails its tests. A recorded QA failure sends the card back to Build automatically; it does not wait in QA.

**Last verified:** not verified as a guide. Screenshots come from the Jan 2, 2027 run on build 3d37418 (Hub deploy 183). Later fixes shipped in build 4bf6cd5 (deploy 185), so some labels may have changed. Process facts come from code at 4bf6cd5.
