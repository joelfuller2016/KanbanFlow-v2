---
id: daily-check-all-projects
title: Daily check across all projects
pages: [/needs-you, /]
audience: owner
last_verified_build: unverified
related_test_cases: [UT-016]
---

# Daily check across all projects

Help article `daily-check-all-projects` · Help index: [README.md](README.md) · Test case: [UT-016](../user-tests/test-cases/UT-016-daily-check-all-projects.md)

## What this does and when to use it
See what needs you across all projects, then one project at a time.

## Who it's for and what you need first
- **Who:** The owner, every morning.
- **You need:** Access to KanbanFlow.
- **Changes state?** No. Read-only.

## Steps
1. Click **Needs you**.
   - **What you should see:** A ranked list across projects; each item shows its project name. The default is **All projects**. The list stays sorted by urgency, then longest waiting, in the Stuck / Your turn / Blocked sections.
   - ![Daily check across all projects step 1](../user-tests/runs/assets/2027-01-02-3d37418/ut-003-step1.webp)
2. Use the **Filter by project** links above the list. Pick one project, or **All projects**.
   - **What you should see:** Only that project's items, with a count on each project link. The address bar keeps the choice as `?project=` so the filtered view can be shared or restored with the back button. Urgency sections and sort stay the same.
   - _Screenshot: to verify in next live run._
3. Optionally click **Group by project**.
   - **What you should see:** The same items under a heading per project, still split into the urgency sections and still sorted by urgency, then longest waiting. Click **Show urgency groups** to return to the combined list.
   - _Screenshot: to verify in next live run._
4. Open one project's board and use **Blocked or stuck**.
   - **What you should see:** That project's stuck cards.
   - _Screenshot: to verify in next live run._

## How to check it worked
You can list what needs you per project.

## If it goes wrong
- **The list is still mixed.** Confirm a project link is selected, or choose **All projects** to clear the filter.
- **A project is missing from the filter.** The filter lists projects that currently have Needs you items.

## Known gaps
- Needs you has no search (severity 3 for multi-project owners).

## For testers
Tester-only setup for repeating UT-016. Not shown to end users by default. Reset steps are in the test case.

**Setup from zero**

1. Open https://kanbanflow.heystack.studio in a desktop browser. You start on the home page with the list of projects.

**Last verified:** not verified as a guide. Screenshots come from the Jan 2, 2027 run on build 3d37418 (Hub deploy 183). Later fixes shipped in build 4bf6cd5 (deploy 185), so some labels may have changed. Process facts come from code at 4bf6cd5.
