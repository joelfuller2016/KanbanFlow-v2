---
id: read-board
title: Read the board
pages: [/project/:id?view=board]
audience: owner, reviewer
last_verified_build: unverified
related_test_cases: [UT-005]
---

# Read the board

Help article `read-board` · Help index: [README.md](README.md) · Test case: [UT-005](../user-tests/test-cases/UT-005-read-board.md)

## What this does and when to use it
Open a project board and tell what is in progress, what is blocked, and what was done today.

## Who it's for and what you need first
- **Who:** The owner or a reviewer.
- **You need:** Access to the live site.
- **Changes state?** No. Read-only.

## Steps
1. On the home page, click **Open** on the KanbanFlow-v2 project.
   - **What you should see:** The board with columns and counts.
   - ![Read the board step 1](../user-tests/runs/assets/2027-01-02-3d37418/ut-005-step1.webp)
2. Read the columns.
   - **What you should see:** Stages with counts. On a fleet-enabled project the board header shows **Finishes when merged** or **Needs deploy approval**; a project with no fleet PC assignment hides that label. Done cards show their completion date (added in #751). A Done card whose linked PR merged also shows **PR #N merged**.
   - ![Read the board step 2](../user-tests/runs/assets/2027-01-02-3d37418/ut-005-step2.webp)
3. Look at card density.
   - **What you should see:** Each card shows title, one status and assignee.
   - ![Read the board step 3](../user-tests/runs/assets/2027-01-02-3d37418/ut-005-step3.webp)
4. Open the filters and try **Blocked or stuck**, then clear.
   - **What you should see:** Stuck cards appear; clearing restores all cards.
   - ![Read the board step 4](../user-tests/runs/assets/2027-01-02-3d37418/ut-005-step4.webp)

## How to check it worked
You can answer in progress, blocked and done today from the board.

## If it goes wrong
- **Counts disagree between toolbar and columns.** Note both numbers.

## Known gaps
- Filters sit under a generic Menu (F22).
- Cards carry two ID systems and "Board only" labels (F25).

## For testers
Tester-only setup for repeating UT-005. Not shown to end users by default. Reset steps are in the test case.

**Setup from zero**

1. Open https://kanbanflow.heystack.studio in a desktop browser. You start on the home page with the list of projects.

**Last verified:** not verified as a guide. Screenshots come from the Jan 2, 2027 run on build 3d37418 (Hub deploy 183). Later fixes shipped in build 4bf6cd5 (deploy 185), so some labels may have changed. Process facts come from code at 4bf6cd5.
