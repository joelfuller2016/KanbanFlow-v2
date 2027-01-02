---
id: find-card
title: Find a specific card
pages: [/, /project/:id?view=board]
audience: owner
last_verified_build: unverified
related_test_cases: [UT-002]
---

# Find a specific card

Help article `find-card` · Help index: [README.md](README.md) · Test case: [UT-002](../user-tests/test-cases/UT-002-find-card.md)

## What this does and when to use it
Find one numbered card (for example #3617) and learn its stage, who is working on it, and what happens next.

## Who it's for and what you need first
- **Who:** The owner, when someone mentions a card number.
- **You need:** Access to the live site and the card number.
- **Changes state?** No. Read-only.

## Steps
1. Use the search box on the home page and type the card number.
   - **What you should see:** A result with that card number, its title and stage.
   - ![Find a specific card step 1](../user-tests/runs/assets/2027-01-02-3d37418/ut-002-step1.webp)
2. Open the result.
   - **What you should see:** The card detail: stage, assignee, and a "Next" line saying what happens next.
   - ![Find a specific card step 2](../user-tests/runs/assets/2027-01-02-3d37418/ut-002-step2.webp)
3. Compare with the board and the bot working on it: open **Fleet**, then the worker chip or PC lane.
   - **What you should see:** The same stage and worker as on the card.
   - ![Find a specific card step 3](../user-tests/runs/assets/2027-01-02-3d37418/ut-002-step4-worker.webp)
4. Close the card with **×**.
   - **What you should see:** You return to where you were.
   - ![Find a specific card step 4](../user-tests/runs/assets/2027-01-02-3d37418/ut-002-step5.webp)

## How to check it worked
Stage, worker and next step read the same on the card, the board, the Fleet map and Needs you.

## If it goes wrong
- **Card takes several seconds to open.** A loading indicator should appear (added in #751). If it takes over 5 s, note it.
- **Different next steps on different screens.** Record each screen's wording; this was fixed in #752 but re-check.
- **Browser Back lands somewhere unexpected.** Use the visible close control instead.

## Known gaps
- Card has no direct link to its worker; closing returns to the board with the card partly off screen (F10).
- Search text is not kept (F10).

## For testers
Tester-only setup for repeating UT-002. Not shown to end users by default. Reset steps are in the test case.

**Setup from zero**

1. Open https://kanbanflow.heystack.studio in a desktop browser. You start on the home page with the list of projects.
2. Pick a card number that exists. The test case uses #3617.

**Last verified:** not verified as a guide. Screenshots come from the Jan 2, 2027 run on build 3d37418 (Hub deploy 183). Later fixes shipped in build 4bf6cd5 (deploy 185), so some labels may have changed. Process facts come from code at 4bf6cd5.
