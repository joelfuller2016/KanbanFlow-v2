# Guide UT-016 — Daily check across all projects

Test case: [`../test-cases/UT-016-daily-check-all-projects.md`](../test-cases/UT-016-daily-check-all-projects.md) · Guide index: [README.md](README.md) · Process map: [`../../guides/fleet-multi-repo-process.md`](../../guides/fleet-multi-repo-process.md)

## 1. What this does and when to use it
See what needs you across all projects, then one project at a time.

## 2. Who it's for and what you need first
- **Who:** The owner, every morning.
- **You need:** Access to KanbanFlow.
- **Changes state?** No. Read-only.

## 3. Setup from zero
1. Open https://kanbanflow.heystack.studio in a desktop browser. You start on the home page with the list of projects.

## 4. Steps
1. Click **Needs you**.
   - **What you should see:** A ranked list across projects; each item shows its project name.
   - ![Daily check across all projects step 1](../runs/assets/2027-01-02-3d37418/ut-003-step1.webp)
2. Look for a way to narrow to one project.
   - **What you should see:** A project filter or grouping.
   - _Screenshot: to verify in next live run._
3. Open one project's board and use **Blocked or stuck**.
   - **What you should see:** That project's stuck cards.
   - _Screenshot: to verify in next live run._

## 5. How to check it worked
You can list what needs you per project.

## 6. If it goes wrong
- **No project filter.** Group by eye using the project name on each row.

## 7. Reset / clean up
Nothing to reset.

## 8. Known gaps
- Needs you has no project filter or search (severity 3 for multi-project owners).

**Last verified:** not verified as a guide. Screenshots come from the Jan 2, 2027 run on build 3d37418 (Hub deploy 183). Later fixes shipped in build 4bf6cd5 (deploy 185), so some labels may have changed. Process facts come from code at 4bf6cd5.
