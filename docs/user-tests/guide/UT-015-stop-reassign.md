# Guide UT-015 — Stop a bot's work or hand it to another bot

Test case: [`../test-cases/UT-015-stop-reassign.md`](../test-cases/UT-015-stop-reassign.md) · Guide index: [README.md](README.md) · Process map: [`../../guides/fleet-multi-repo-process.md`](../../guides/fleet-multi-repo-process.md)

## 1. What this does and when to use it
Stop a running card and requeue it, or move it to another lane.

## 2. Who it's for and what you need first
- **Who:** The owner.
- **You need:** A sandbox card being built.
- **Changes state?** Yes. Sandbox only.

## 3. Setup from zero
1. Use the sandbox project and throwaway repo described in the [guide index](README.md#sandbox-proposal). Do not use live projects for steps that change state.
2. Queue a sandbox card and wait until it is building.

## 4. Steps
1. Open the card.
   - **What you should see:** The Worker bar shows the bot and **Stop & requeue**.
   - ![Stop a bot's work or hand it to another bot step 1](../runs/assets/2027-01-02-3d37418/ut-004-step2.webp)
2. Click **Stop & requeue** and read the confirmation sheet.
   - **What you should see:** It says the lease is revoked and the stage is queued again.
   - _Screenshot: to verify in next live run._
3. Confirm, then open **Reassign to lane…** on a queued card.
   - **What you should see:** A list of live lanes on PCs assigned to this project.
   - _Screenshot: to verify in next live run._
4. Look for undo.
   - **What you should see:** An undo where the action can be undone.
   - _Screenshot: to verify in next live run._

## 5. How to check it worked
The card is queued again, or held by the chosen lane.

## 6. If it goes wrong
- **Reassign list is empty.** No live lanes on PCs assigned to this project.

## 7. Reset / clean up
Remove the sandbox card from the queue.

## 8. Known gaps
- No Pause (#3729).

**Last verified:** not verified as a guide. Screenshots come from the Jan 2, 2027 run on build 3d37418 (Hub deploy 183). Later fixes shipped in build 4bf6cd5 (deploy 185), so some labels may have changed. Process facts come from code at 4bf6cd5.
