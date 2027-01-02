---
id: take-control
title: Take control
pages: [/project/:id?view=board, /fleet]
audience: owner
last_verified_build: unverified
related_test_cases: [UT-004]
---

# Take control

Help article `take-control` · Help index: [README.md](README.md) · Test case: [UT-004](../user-tests/test-cases/UT-004-take-control.md)

## What this does and when to use it
Find how to stop, pause, retry or hand off a bot's work, and how to undo it.

## Who it's for and what you need first
- **Who:** The owner, when a bot is doing the wrong thing.
- **You need:** Access to the live site; a card in progress. To actually press a control, use the sandbox.
- **Changes state?** Yes if you press a control. On the live site, look only.

## Steps
1. Find an active card, for example search #3617.
   - **What you should see:** The card with its worker.
   - ![Take control step 1](../user-tests/runs/assets/2027-01-02-3d37418/ut-004-step1.webp)
2. Look at the Worker bar at the top of the card and its **⋯** menu.
   - **What you should see:** The primary action for this state, and more actions such as **Stop & requeue**, **Reassign to lane…**, **Unpin lane**, each with a line saying what it does.
   - ![Take control step 2](../user-tests/runs/assets/2027-01-02-3d37418/ut-004-step2.webp)
3. Open the bot from **Fleet** and look for the same controls.
   - **What you should see:** The bot drawer shows its state and last card.
   - ![Take control step 3](../user-tests/runs/assets/2027-01-02-3d37418/ut-004-step3.webp)
4. Check the board card menu and the project Fleet view.
   - **What you should see:** The same actions as on the card.
   - ![Take control step 4](../user-tests/runs/assets/2027-01-02-3d37418/ut-004-step4.webp)
5. Read whether each action can be undone.
   - **What you should see:** Only truly irreversible actions say "Can't be undone"; read-only ones say "Read-only".
   - ![Take control step 5](../user-tests/runs/assets/2027-01-02-3d37418/ut-004-step5.webp)

## How to check it worked
You can point to Stop & requeue and Reassign for a running card, and say what each does.

## If it goes wrong
- **No Pause.** There is no pause control (#3729).
- **No controls on a queued or review card.** Some states offer fewer actions.

## Known gaps
- No Pause (#3729).
- Running-bot controls were not exercised in the last run because all bots were idle.

## For testers
Tester-only setup for repeating UT-004. Not shown to end users by default. Reset steps are in the test case.

**Setup from zero**

1. Open https://kanbanflow.heystack.studio in a desktop browser. You start on the home page with the list of projects.
2. For a real press, use a sandbox card being built (see the [sandbox proposal](README.md#sandbox-proposal)).

**Last verified:** not verified as a guide. Screenshots come from the Jan 2, 2027 run on build 3d37418 (Hub deploy 183). Later fixes shipped in build 4bf6cd5 (deploy 185), so some labels may have changed. Process facts come from code at 4bf6cd5.
