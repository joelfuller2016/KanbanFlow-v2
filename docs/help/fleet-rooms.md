---
id: fleet-rooms
title: Fleet rooms, the step strip, and the desktop grid
pages: [/fleet]
audience: owner
status: planned
last_verified_build: mockup-r4
related_test_cases: [UT-021, UT-022, UT-023, UT-035, UT-040, UT-041, UT-042]
---

# Fleet rooms, the step strip, and the desktop grid

Help article `fleet-rooms` · Help index: [README.md](README.md) · Test cases: [UT-021](../user-tests/test-cases/UT-021-fleet-first-glance.md), [UT-022](../user-tests/test-cases/UT-022-filter-fleet-by-step.md), [UT-023](../user-tests/test-cases/UT-023-strip-totals-match.md), [UT-035](../user-tests/test-cases/UT-035-desktop-problem-day.md), [UT-040](../user-tests/test-cases/UT-040-rooms-never-jump.md), [UT-041](../user-tests/test-cases/UT-041-every-bot-on-pc.md), [UT-042](../user-tests/test-cases/UT-042-equal-grid-desktop.md)

## What this does and when to use it
See, at a glance, whether the fleet is working and whether anything is waiting on you. Each PC is a room of fixed height. The strip at the top counts work by step and filters the rooms. On a wide screen the rooms sit in an equal-size grid.

This article describes the planned Fleet redesign. Until that page is the default, the live site still shows the classic Fleet map.

## Who it's for and what you need first
- **Who:** The owner, on a phone or a desktop, at the start of a session or when checking one step of the work.
- **You need:** The Fleet redesign switched on for this device, or the round-4 mockup while the page is still planned.
- **Changes state?** No for looking and filtering. Opening a bot is covered in [`fleet-bot-sheet`](fleet-bot-sheet.md).

## Steps
1. Open **Fleet** and read the summary without scrolling.
   - **What you should see:** How many PCs are up and offline, how many bots are on a card, and a **for you** link. On a normal day that link reads **0 for you**.
   - ![Fleet rooms first glance](../user-tests/runs/assets/2027-01-02-r4-mockup/after-ut-021-1-first-glance.webp)
2. Read the first room.
   - **What you should see:** The PC name, one state chip such as **Up · 4s ago**, a stats line of busy, idle and queued, then CPU, RAM and Disk in grey. The hostname is not in the header. Idle bots are counted in the stats line.
3. Use the strip to narrow the rooms to one step, then clear it.
   - **What you should see:** A hint that a step can be tapped. After a tap, a bar names the filter and the total. A room with none of that step says so in words. Rooms keep their height. Clearing the filter restores every room.
   - ![Fleet rooms review filter](../user-tests/runs/assets/2027-01-02-r4-mockup/after-ut-022-1-review-filter.webp)
4. Check that the strip numbers match the rooms.
   - **What you should see:** Queued in the strip equals the queued counts in the rooms, including cards waiting on an offline PC. For a busy step, bots shown plus the overflow count equals the strip number, and the overflow label names the filter.
   - ![Fleet rooms build filter](../user-tests/runs/assets/2027-01-02-r4-mockup/after-ut-023-1-build-filter.webp)
5. When a room shows only three bots, open the overflow to see the rest.
   - **What you should see:** A sheet listing bots on a card, idle bots, the queue on that PC, and PC details. Opening a bot from the list offers a way back to the list.
   - ![Fleet rooms full list](../user-tests/runs/assets/2027-01-02-r4-mockup/after-ut-041-1-room-list.webp)
6. On a desktop, look at the grid, including on a problem day.
   - **What you should see:** Equal tiles, several across. The problem room is first when offline PCs are hidden. Opening a bot uses a side panel and does not move the tiles.
   - ![Fleet rooms desktop problem day](../user-tests/runs/assets/2027-01-02-r4-mockup/after-ut-035-1-desktop.webp)
   - ![Fleet rooms desktop grid](../user-tests/runs/assets/2027-01-02-r4-mockup/after-ut-042-1-desktop-grid.webp)
7. Switch day states, open a bot, and close it.
   - **What you should see:** Every room stays the same height. Banners, stats and overflow are not cut off. The grid does not jump.

## How to check it worked
You can say how many bots are on a card, whether anything needs you, and whether the strip totals match the rooms. Filtering, overflow and opening a bot leave the rooms the same height.

## If it goes wrong
- **The first room is below the fold.** The summary is tall on a phone. Scroll once; the first room should be the one that needs attention when offline PCs are hidden.
- **Queued does not match.** Cards waiting on an offline PC still count in Queued. Show offline PCs to see them. See [`fleet-offline-pcs`](fleet-offline-pcs.md).
- **A filter tap does nothing.** Tap the step number, not the gap between steps.
- **Only two tiles fit on a desktop.** The window is narrower than about 1400 px.

## Known gaps
- Planned. Verified on the round-4 mockup on 2027-01-02, not on a live build.
- The summary block is about 300 px tall on a 390 px phone, which is the main fold cost.
- The mockup chip still says offline PCs "have work assigned". The planned copy is "are assigned to projects".
- Live data for Now, Next and waiting-card counts is not in the current build. See [`../plans/fleet-redesign-2027-01.md`](../plans/fleet-redesign-2027-01.md).

## For testers
Tester-only setup for repeating UT-021, UT-022, UT-023, UT-035, UT-040, UT-041 and UT-042. Not shown to end users by default. Reset steps are in each test case.

**Setup from zero**

1. Until P7.1, open the round-4 mockup. Phone cases use 390 px; UT-035 and UT-042 use 1440 px.
2. In the yellow demo bar, pick the day named in the test case, then **Empty**. UT-042 uses **Offline PC has work**.
3. After the redesign ships, start from the live home page, turn on the new Fleet for this device, and use live data. Replace this mockup setup in P7.1.

**Last verified:** mockup-r4, 2027-01-02, round-4 prototype with example data. Not verified on a live build.
