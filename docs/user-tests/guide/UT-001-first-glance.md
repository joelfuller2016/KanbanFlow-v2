# Guide UT-001 — First glance

Test case: [`../test-cases/UT-001-first-glance.md`](../test-cases/UT-001-first-glance.md) · Guide index: [README.md](README.md) · Process map: [`../../guides/fleet-multi-repo-process.md`](../../guides/fleet-multi-repo-process.md)

## 1. What this does and when to use it
Find out, from the first screens, what your bots are doing right now and whether anything needs you.

## 2. Who it's for and what you need first
- **Who:** The owner, at the start of a session.
- **You need:** Access to the live KanbanFlow site. Nothing else.
- **Changes state?** No. Read-only.

## 3. Setup from zero
1. Open https://kanbanflow.heystack.studio in a desktop browser. You start on the home page with the list of projects.
2. No data setup. The fleet should have at least one PC reporting.

## 4. Steps
1. Read the home page without clicking. Look at the **Needs you** count in the top bar.
   - **What you should see:** A count of items needing you. The home page lists projects and does not summarise bots.
   - ![First glance step 1](../runs/assets/2027-01-02-3d37418/ut-001-step1.webp)
2. Click **Fleet** in the top bar (the icon labelled "Fleet overview").
   - **What you should see:** The Fleet map: "N bots idle / N working", machines online, stuck cards, and one tile per PC with lanes busy and an "Up · Ns ago" time.
   - ![First glance step 2](../runs/assets/2027-01-02-3d37418/ut-001-step2.webp)
3. Check the time on each PC tile, and open a PC tile for detail if needed.
   - **What you should see:** Online PCs show a recent time; offline PCs show "last seen". A PC that stopped reporting is grey, not green.
   - ![First glance step 3](../runs/assets/2027-01-02-3d37418/ut-001-step3.webp)

## 5. How to check it worked
You can say how many bots are working, idle or stuck, and how many items need you, and the counts agree between the Fleet header and the tiles.

## 6. If it goes wrong
- **Home shows no bot summary.** Go to **Fleet**; this is a known gap.
- **Old page stays on screen after clicking Fleet.** Wait for the loading indicator; if it stays over a few seconds, reload.
- **A tile says "0 of 0 lanes busy".** Lane data may not have arrived yet after a restart; wait a minute and refresh.

## 7. Reset / clean up
Nothing to reset. Return to the home page.

## 8. Known gaps
- Home has no live bot summary (run 3d37418, F9).
- Home subtitle points to a project's Fleet rather than the all-projects Fleet.
- PC detail shows raw UTC times (F13).

**Last verified:** not verified as a guide. Screenshots come from the Jan 2, 2027 run on build 3d37418 (Hub deploy 183). Later fixes shipped in build 4bf6cd5 (deploy 185), so some labels may have changed. Process facts come from code at 4bf6cd5.
