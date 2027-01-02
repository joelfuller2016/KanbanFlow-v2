---
id: retire-project-or-machine
title: Retire a project or a computer
pages: [/fleet, /]
audience: owner
last_verified_build: unverified
related_test_cases: [UT-018]
---

# Retire a project or a computer

Help article `retire-project-or-machine` · Help index: [README.md](README.md) · Test case: [UT-018](../user-tests/test-cases/UT-018-retire.md)

## What this does and when to use it
Take an unused computer or project out of the fleet without losing history.

## Who it's for and what you need first
- **Who:** The owner.
- **You need:** Sandbox project or spare machine entry.
- **Changes state?** Yes. Sandbox only.

## Steps
1. Open **Fleet** and click **Manage machines**.
   - **What you should see:** Each machine shows **Retire**.
   - _Screenshot: to verify in next live run._
2. Retire a spare machine (sandbox).
   - **What you should see:** It moves under "Show N retired machines" and leaves the totals.
   - _Screenshot: to verify in next live run._
3. Look for a way to retire a project on the home page project menu.
   - **What you should see:** An archive or hide option.
   - _Screenshot: to verify in next live run._
4. Restore the machine.
   - **What you should see:** It returns to the map.
   - _Screenshot: to verify in next live run._

## How to check it worked
The retired machine is hidden and can be restored; the project is hidden without deletion.

## If it goes wrong
- **Only Delete is offered for a project.** There is no archive.

## Known gaps
- No project archive; only Delete (severity 3).
- Retiring a machine appears to hide it only; it may keep its assignments and keep claiming (to verify).

## For testers
Tester-only setup for repeating UT-018. Not shown to end users by default. Reset steps are in the test case.

**Setup from zero**

1. Use the sandbox project and throwaway repo described in the [sandbox proposal](README.md#sandbox-proposal). Do not use live projects for steps that change state.

**Last verified:** not verified as a guide. Screenshots come from the Jan 2, 2027 run on build 3d37418 (Hub deploy 183). Later fixes shipped in build 4bf6cd5 (deploy 185), so some labels may have changed. Process facts come from code at 4bf6cd5.
