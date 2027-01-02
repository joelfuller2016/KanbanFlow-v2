# Guide UT-005 — Read the board

Test case: [`../test-cases/UT-005-read-board.md`](../test-cases/UT-005-read-board.md) · Guide index: [README.md](README.md) · Process map: [`../../guides/fleet-multi-repo-process.md`](../../guides/fleet-multi-repo-process.md)

## 1. What this does and when to use it
Open a project board and tell what is in progress, what is blocked, and what was done today.

## 2. Who it's for and what you need first
- **Who:** The owner or a reviewer.
- **You need:** Access to the live site.
- **Changes state?** No. Read-only.

## 3. Setup from zero
1. Open https://kanbanflow.heystack.studio in a desktop browser. You start on the home page with the list of projects.

## 4. Steps
1. On the home page, click **Open** on the KanbanFlow-v2 project.
   - **What you should see:** The board with columns and counts.
   - ![Read the board step 1](../runs/assets/2027-01-02-3d37418/ut-005-step1.webp)
2. Read the columns.
   - **What you should see:** Stages with counts; Done cards show their completion date (added in #751).
   - ![Read the board step 2](../runs/assets/2027-01-02-3d37418/ut-005-step2.webp)
3. Look at card density.
   - **What you should see:** Each card shows title, one status and assignee.
   - ![Read the board step 3](../runs/assets/2027-01-02-3d37418/ut-005-step3.webp)
4. Open the filters and try **Blocked or stuck**, then clear.
   - **What you should see:** Stuck cards appear; clearing restores all cards.
   - ![Read the board step 4](../runs/assets/2027-01-02-3d37418/ut-005-step4.webp)

## 5. How to check it worked
You can answer in progress, blocked and done today from the board.

## 6. If it goes wrong
- **Counts disagree between toolbar and columns.** Note both numbers.

## 7. Reset / clean up
Clear filters.

## 8. Known gaps
- Filters sit under a generic Menu (F22).
- Cards carry two ID systems and "Board only" labels (F25).

**Last verified:** not verified as a guide. Screenshots come from the Jan 2, 2027 run on build 3d37418 (Hub deploy 183). Later fixes shipped in build 4bf6cd5 (deploy 185), so some labels may have changed. Process facts come from code at 4bf6cd5.
