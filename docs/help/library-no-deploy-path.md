---
id: library-no-deploy-path
title: Follow a library or CLI card with no deploy
pages: [/project/:id?view=board]
audience: owner
last_verified_build: unverified
related_test_cases: [UT-012]
---

# Follow a library or CLI card with no deploy

Help article `library-no-deploy-path` · Help index: [README.md](README.md) · Test case: [UT-012](../user-tests/test-cases/UT-012-library-no-deploy.md)

## What this does and when to use it
See a GSD card finish after merge without a deploy.

## Who it's for and what you need first
- **Who:** The owner.
- **You need:** A GSD (51) card with a PR.
- **Changes state?** No if you only look. Changing merged-is-enough is an API call.

## Steps
1. Open the GSD project and a card with a PR.
   - **What you should see:** The card with its stage and PR.
   - _Screenshot: to verify in next live run._
2. Look for how this project finishes.
   - **What you should see:** On this fleet project, the board, the open card, and Project Settings show **Finishes when merged**.
   - _Screenshot: to verify in next live run._
3. Check whether deploy approval is requested.
   - **What you should see:** For a no-deploy project, no deploy approval and no wait for a deploy result.
   - _Screenshot: to verify in next live run._
4. Look at a merged GSD card.
   - **What you should see:** Done, with a date, and **PR #N merged** when the linked pull request was merged.
   - _Screenshot: to verify in next live run._

## How to check it worked
A merged GSD card reaches Done without a deploy approval.

## If it goes wrong
- **Card waits for deploy approval.** The project is not marked merged-is-enough; that setting is API only.

## Known gaps
- Changing merged-is-enough is still an API call (severity 3). On a fleet-enabled project, the board, card, and Project Settings show the current finish rule.

## For testers
Tester-only setup for repeating UT-012. Not shown to end users by default. Reset steps are in the test case.

**Setup from zero**

1. Open https://kanbanflow.heystack.studio in a desktop browser. You start on the home page with the list of projects.

**Last verified:** not verified as a guide. Screenshots come from the Jan 2, 2027 run on build 3d37418 (Hub deploy 183). Later fixes shipped in build 4bf6cd5 (deploy 185), so some labels may have changed. Process facts come from code at 4bf6cd5.
