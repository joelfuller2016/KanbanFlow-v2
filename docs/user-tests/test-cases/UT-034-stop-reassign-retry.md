# UT-034 — Stop, reassign or retry a bot

**Persona and goal:** Owner on a phone: "Move this bot's card to another bot."

**Preconditions:** Round-4 mockup, or a sandbox card being built. Phone width about 390 px. On the live site, judge Stop, Reassign and Retry by sight unless the owner allowed a sandbox action.

**Starting point:** Fleet overview. Navigate only by visible UI.

**How to do the steps:** help article [`fleet-bot-sheet`](../../help/fleet-bot-sheet.md). Tester setup is in its "For testers" section.

## Steps
1. Open the working bot.
   - **Expected:** The first sheet shows Stop and requeue, Reassign, and Retry, and the hostname is in the sheet header.
2. Open Reassign and read the targets, then cancel.
   - **Expected:** Idle lanes are listed. Cancel leaves the card where it was. Close returns to the fleet overview.

**Ideal path budget:** 2 taps to the choice, 15 seconds.

## Pass/fail criteria
- Success: user answers every question in the goal correctly and confidently. Partial: answers some questions or needs uncertain guesses. Fail: cannot answer.
- Expected vs actual: each step matches its expected result; data agrees across views.
- User control: back/close and task-relevant stop, pause, retry, reassign, undo, approve and cancel controls are visible and clearly labelled (state-changing controls judged by sight only).
- Knows what to do next: user knows the goal, notices the control, recognises its purpose, and sees progress.
- Clutter: important information stands out; no competing or contradictory signals.
- Efficiency: within ideal path budget, no unexplained waits over ~1 second.
- The three controls are in the first sheet.
- The hostname is in the sheet.
- Targets are listed.
- Closing returns to the Fleet page.

## Latest run
2027-01-02, mockup-r4: Success on the round-4 prototype. See `../runs/2027-01-02-r4-mockup.md`. Live re-run is P7.1.

## Reset
Cancel any open confirmation. Close the sheet. On the live site, do not reassign unless allowed.
