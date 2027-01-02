---
id: worker-offline-recovery
title: Recover when a PC stops mid-card
pages: [/fleet, /project/:id?view=board]
audience: owner, PC admin
last_verified_build: unverified
related_test_cases: [UT-014]
---

# Recover when a PC stops mid-card

Help article `worker-offline-recovery` · Help index: [README.md](README.md) · Test case: [UT-014](../user-tests/test-cases/UT-014-worker-offline.md)

Changing with the Fleet redesign: [`fleet-offline-pcs`](fleet-offline-pcs.md).

## What this does and when to use it
See a PC stop while building, and see the card recover.

## Who it's for and what you need first
- **Who:** The owner; a PC admin restarts the worker.
- **You need:** Sandbox project; permission to stop the sandbox worker lane.
- **Changes state?** Yes. Sandbox only.

## Steps
1. Stop the worker on the sandbox PC (PC admin).
   - **What you should see:** Within about two check-ins the PC tile turns grey: "Not reporting · last seen …".
   - _Screenshot: to verify in next live run._
2. Open the card.
   - **What you should see:** It shows the worker stopped.
   - _Screenshot: to verify in next live run._
3. Wait for the lease to expire (server default 10 minutes).
   - **What you should see:** The card returns to the top of the queue and another live lane takes it.
   - _Screenshot: to verify in next live run._
4. Restart the worker (PC admin).
   - **What you should see:** The PC tile shows "Up" again.
   - _Screenshot: to verify in next live run._

## How to check it worked
The card finishes on another lane or after the restart, and the history shows the requeue.

## If it goes wrong
- **Tile still looks healthy after the PC stopped.** Freshness bug; record it.
- **Card never requeues.** Record the lease state.

## Known gaps
- A worker can die silently (#3731).
- Restarting the worker is a PC admin step, not in the UI.

## For testers
Tester-only setup for repeating UT-014. Not shown to end users by default. Reset steps are in the test case.

**Setup from zero**

1. Use the sandbox project and throwaway repo described in the [sandbox proposal](README.md#sandbox-proposal). Do not use live projects for steps that change state.
2. Queue a sandbox card and wait until a lane is building it.

**Last verified:** not verified as a guide. Screenshots come from the Jan 2, 2027 run on build 3d37418 (Hub deploy 183). Later fixes shipped in build 4bf6cd5 (deploy 185), so some labels may have changed. Process facts come from code at 4bf6cd5.
