---
id: fleet-offline-pcs
title: Offline PCs, waiting work, and a silent PC
pages: [/fleet]
audience: owner
status: planned
last_verified_build: mockup-r4
related_test_cases: [UT-026, UT-037, UT-038]
---

# Offline PCs, waiting work, and a silent PC

Help article `fleet-offline-pcs` · Help index: [README.md](README.md) · Test cases: [UT-026](../user-tests/test-cases/UT-026-offline-pc-work-waiting.md), [UT-037](../user-tests/test-cases/UT-037-show-hide-offline-pcs.md), [UT-038](../user-tests/test-cases/UT-038-silent-pc-never-hidden.md)

## What this does and when to use it
Hide PCs that are fully offline, still see that some of them are assigned to projects, and never lose a PC that has only gone silent. If an offline PC has cards waiting, the room says when the orchestrator will move them. There is no manual "move them now" button.

This article describes the planned Fleet redesign. Today's recovery path is still [`worker-offline-recovery`](worker-offline-recovery.md).

## Who it's for and what you need first
- **Who:** The owner.
- **You need:** The Fleet redesign on this device, or the round-4 mockup while the page is planned.
- **Changes state?** The offline switch is a per-device display choice. It does not start or stop a PC.

## Steps
1. Leave offline PCs hidden and read the switch and the amber chip.
   - **What you should see:** **Show offline PCs** with the count, starting Off, and **Saved on this device** beside it. While they are hidden, an amber chip stays visible. When cards are waiting, the chip says so and offers **Show**.
   - ![Offline PCs hidden](../user-tests/runs/assets/2027-01-02-r4-mockup/after-ut-037-1-hidden.webp)
2. Turn the offline switch on.
   - **What you should see:** Offline rooms use the same frame, with **No data** and last seen. The chip disappears. A collapsed retired row sits after the rooms. Reload keeps the switch on, because the choice is saved on this device.
   - ![Offline PCs shown](../user-tests/runs/assets/2027-01-02-r4-mockup/after-ut-037-2-shown.webp)
3. When an offline PC has cards waiting, read that room.
   - **What you should see:** The PC is first, lists the waiting cards, and states when the orchestrator will move them if the PC stays offline. Queued in the strip includes those cards.
   - ![Offline PC with waiting cards](../user-tests/runs/assets/2027-01-02-r4-mockup/after-ut-026-2-shown.webp)
4. When a PC has only gone silent, hide offline PCs and then show them.
   - **What you should see:** The silent PC stays visible both times. Its chip says **Not reporting**. Last-known counts are labelled. The banner says what the orchestrator will do and when.
   - ![Silent PC never hidden](../user-tests/runs/assets/2027-01-02-r4-mockup/after-ut-038-1-silent.webp)
5. Open the retired row.
   - **What you should see:** Spare PCs and old CI or test boxes, separate from assigned offline PCs.
   - ![Retired PCs sheet](../user-tests/runs/assets/2027-01-02-r4-mockup/after-ut-037-3-retired.webp)

## How to check it worked
You can hide offline PCs without forgetting assigned ones, see waiting cards and the orchestrator's plan, and confirm a silent PC is never hidden by the switch.

## If it goes wrong
- **The switch forgets after reload.** The setting is per device. Another phone or browser has its own.
- **A silent PC disappeared.** It has been silent long enough to count as offline. The planned rule keeps not-reporting PCs visible; offline means the longer cutoff.
- **You want waiting cards moved sooner.** Open the card and reassign. The room itself does not offer a manual move.

## Known gaps
- Planned. Verified on the round-4 mockup on 2027-01-02.
- The mockup chip says "have work assigned". The planned copy is "are assigned to projects".
- Showing idle offline PCs first can push a problem room down the page. The plan shows an offline PC first only when cards are waiting on it, pending the owner's OK.
- Restarting a worker is still a PC admin step.

## For testers
Tester-only setup for repeating UT-026, UT-037 and UT-038. Not shown to end users by default. Reset steps are in each test case.

**Setup from zero**

1. Until P7.1, open the round-4 mockup at 390 px.
2. For UT-026 and UT-037, tap **Forget this device** in the yellow demo bar so the switch starts off. Then pick **Offline PC has work** or **Normal day**, then **Empty**.
3. For UT-038, tap **A PC went silent**, then **Empty**.
4. After the redesign ships, start from the live home page with the new Fleet on, and clear this device's offline switch before UT-037.

**Last verified:** mockup-r4, 2027-01-02, round-4 prototype with example data. Not verified on a live build.
