# Guide UT-009 — Choose which PCs work on a project

Test case: [`../test-cases/UT-009-assign-pcs.md`](../test-cases/UT-009-assign-pcs.md) · Guide index: [README.md](README.md) · Process map: [`../../guides/fleet-multi-repo-process.md`](../../guides/fleet-multi-repo-process.md)

## 1. What this does and when to use it
See and change which computers work on a project.

## 2. Who it's for and what you need first
- **Who:** The owner.
- **You need:** Access to KanbanFlow; the project.
- **Changes state?** Saving changes state. Open and look only unless in the sandbox.

## 3. Setup from zero
1. Open https://kanbanflow.heystack.studio in a desktop browser. You start on the home page with the list of projects.
2. For saving, Use the sandbox project and throwaway repo described in the [guide index](README.md#sandbox-proposal). Do not use live projects for steps that change state.

## 4. Steps
1. Open the GSD project from the home page, then switch to its Fleet view.
   - **What you should see:** The project Fleet map.
   - _Screenshot: to verify in next live run._
2. Click **Classic layouts**.
   - **What you should see:** The classic project Fleet layout, which includes the "Fleet computers" panel.
   - _Screenshot: to verify in next live run._
3. Find the PC and click **Assign projects**.
   - **What you should see:** A list of projects with checkboxes, Lane cap, Priority, Enabled, Role and Preferred CLI.
   - _Screenshot: to verify in next live run._
4. Read the chips under each PC.
   - **What you should see:** Each assigned project with lanes, priority and role.
   - _Screenshot: to verify in next live run._
5. Do not click **Save assignments** unless in the sandbox.
   - **What you should see:** Nothing changes.
   - _Screenshot: to verify in next live run._

## 5. How to check it worked
You can say which PCs work on the project and with what limits.

## 6. If it goes wrong
- **Cannot find Assign projects on the Fleet map.** It is only in Classic layouts.

## 7. Reset / clean up
Close the panel without saving.

## 8. Known gaps
- Assignment is hidden behind Classic layouts (severity 3).
- Assignment is per PC, not per lane; lane roles are set in the PC's worker config file.

**Last verified:** not verified as a guide. Screenshots come from the Jan 2, 2027 run on build 3d37418 (Hub deploy 183). Later fixes shipped in build 4bf6cd5 (deploy 185), so some labels may have changed. Process facts come from code at 4bf6cd5.
