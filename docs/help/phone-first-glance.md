---
id: phone-first-glance
title: Phone first glance and card
pages: [/, /fleet]
audience: owner (phone)
last_verified_build: unverified
related_test_cases: [UT-007]
---

# Phone first glance and card

Help article `phone-first-glance` · Help index: [README.md](README.md) · Test case: [UT-007](../user-tests/test-cases/UT-007-phone.md)

## What this does and when to use it
On a phone, see what the bots are doing, whether anything needs you, and open one card.

## Who it's for and what you need first
- **Who:** The owner, away from the desk.
- **You need:** A phone or a browser window about 400 px wide.
- **Changes state?** No. Read-only.

## Steps
1. Read the home page.
   - **What you should see:** Projects and the **Needs you** count; navigation icons with labels (added in #751).
   - ![Phone first glance and card step 1](../user-tests/runs/assets/2027-01-02-3d37418/ut-007-step1.webp)
2. Tap **Fleet**.
   - **What you should see:** A summary strip ("N PCs up · N of N lanes busy · N needs you") and compact PC rows.
   - ![Phone first glance and card step 2](../user-tests/runs/assets/2027-01-02-3d37418/ut-007-step2.webp)
3. Tap a PC row.
   - **What you should see:** PC detail with lanes and freshness.
   - ![Phone first glance and card step 3](../user-tests/runs/assets/2027-01-02-3d37418/ut-007-step3.webp)
4. Open a card, then close it.
   - **What you should see:** The card fits the screen; close returns to the previous view.
   - ![Phone first glance and card step 4](../user-tests/runs/assets/2027-01-02-3d37418/ut-007-step4.webp)

## How to check it worked
You can answer what bots are doing and what needs you, and open and close a card.

## If it goes wrong
- **Closing goes to the board instead of Fleet.** Known gap.

## Known gaps
- Phone Fleet rows add a tap to reach a bot.
- Phone card close target and return view (F20).

## For testers
Tester-only setup for repeating UT-007. Not shown to end users by default. Reset steps are in the test case.

**Setup from zero**

1. Set the browser to about 390×844.
2. Open https://kanbanflow.heystack.studio in a desktop browser. You start on the home page with the list of projects.

**Last verified:** not verified as a guide. Screenshots come from the Jan 2, 2027 run on build 3d37418 (Hub deploy 183). Later fixes shipped in build 4bf6cd5 (deploy 185), so some labels may have changed. Process facts come from code at 4bf6cd5.
