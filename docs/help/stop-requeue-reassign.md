---
id: stop-requeue-reassign
title: Stop a bot's work or hand it to another bot
pages: [/project/:id?view=board]
audience: owner
last_verified_build: unverified
related_test_cases: [UT-015]
---

# Stop a bot's work or hand it to another bot

Help article `stop-requeue-reassign` · Help index: [README.md](README.md) · Test case: [UT-015](../user-tests/test-cases/UT-015-stop-reassign.md)

Changing with the Fleet redesign: [`fleet-bot-sheet`](fleet-bot-sheet.md).

## What this does and when to use it
Stop a running card and requeue it, or move it to another lane.

## Who it's for and what you need first
- **Who:** The owner.
- **You need:** A sandbox card being built.
- **Changes state?** Yes. Sandbox only.

## Steps
1. Open the card.
   - **What you should see:** The Worker bar shows the bot and **Stop & requeue**.
   - ![Stop a bot's work or hand it to another bot step 1](../user-tests/runs/assets/2027-01-02-3d37418/ut-004-step2.webp)
2. Click **Stop & requeue** and read the confirmation sheet.
   - **What you should see:** It says the lease is revoked and the stage is queued again.
   - _Screenshot: to verify in next live run._
3. Confirm, then open **Reassign to lane…** on a queued card.
   - **What you should see:** A list of live lanes on PCs assigned to this project.
   - _Screenshot: to verify in next live run._
4. Look for undo.
   - **What you should see:** An undo where the action can be undone.
   - _Screenshot: to verify in next live run._

## How to check it worked
The card is queued again, or held by the chosen lane.

## If it goes wrong
- **Reassign list is empty.** No live lanes on PCs assigned to this project.

## Known gaps
- No Pause (#3729).

## For testers
Tester-only setup for repeating UT-015. Not shown to end users by default. Reset steps are in the test case.

**Setup from zero**

1. Use the sandbox project and throwaway repo described in the [sandbox proposal](README.md#sandbox-proposal). Do not use live projects for steps that change state.
2. Queue a sandbox card and wait until it is building.

**Last verified:** not verified as a guide. Screenshots come from the Jan 2, 2027 run on build 3d37418 (Hub deploy 183). Later fixes shipped in build 4bf6cd5 (deploy 185), so some labels may have changed. Process facts come from code at 4bf6cd5.
