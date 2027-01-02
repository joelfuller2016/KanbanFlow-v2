---
id: dead-lane-pin
title: Free a card pinned to a missing lane
pages: [/needs-you, /project/:id?view=board]
audience: owner
last_verified_build: unverified
related_test_cases: [UT-013]
---

# Free a card pinned to a missing lane

Help article `dead-lane-pin` · Help index: [README.md](README.md) · Test case: [UT-013](../user-tests/test-cases/UT-013-dead-lane-pin.md)

## What this does and when to use it
Find queued cards pinned to lanes that no longer exist and let any matching bot take them.

## Who it's for and what you need first
- **Who:** The owner.
- **You need:** Access to KanbanFlow.
- **Changes state?** Unpinning changes the queue. On live cards look only; unpin only in the sandbox or with the owner's OK.

## Steps
1. Click **Needs you**.
   - **What you should see:** Stuck items include "Pinned to lane X, which no longer exists. Unpin or reassign."
   - _Screenshot: to verify in next live run._
2. Open one such card.
   - **What you should see:** The card names the pinned lane.
   - _Screenshot: to verify in next live run._
3. Open **⋯** on the Worker bar.
   - **What you should see:** **Unpin lane**: "Keep the machine, engine and queue position. Allow any matching lane."
   - _Screenshot: to verify in next live run._
4. Look at the board's queue controls.
   - **What you should see:** **Lane (optional)** is a free-text field.
   - _Screenshot: to verify in next live run._

## How to check it worked
After unpinning, the card is claimed by a live lane.

## If it goes wrong
- **Card still waits after unpin.** No PC is assigned to the project, or the pinned engine or machine still restricts it.

## Known gaps
- Free-text lane field allows dead pins (severity 3).
- Live dead-pin cards (#3587, #3552, #3596, #3594, #3597) are waiting for the owner's decision.

## For testers
Tester-only setup for repeating UT-013. Not shown to end users by default. Reset steps are in the test case.

**Setup from zero**

1. Open https://kanbanflow.heystack.studio in a desktop browser. You start on the home page with the list of projects.
2. To unpin for real, create a sandbox card and queue it with **Lane (optional)** set to a lane name that does not exist. If a "Brief required for card #…" form appears, fill in **Goal**, **Files to touch**, **Test** and **Done when**, then click **Save brief and queue**.

**Last verified:** not verified as a guide. Screenshots come from the Jan 2, 2027 run on build 3d37418 (Hub deploy 183). Later fixes shipped in build 4bf6cd5 (deploy 185), so some labels may have changed. Process facts come from code at 4bf6cd5.
