# UT-020 — See what one bot is doing right now

**Persona and goal:** Owner on a phone: "I want to know what one named bot is working on, what it is doing right now, and what it does next."

**Preconditions:** Round-4 mockup or, after P4.1, the Fleet redesign opt-in. Phone width about 390 px. Read-only. Normal-day data.

**Starting point:** Home page of the site, or the mockup's first screen. Navigate only by visible UI.

**How to do the steps:** help article [`fleet-bot-sheet`](../../help/fleet-bot-sheet.md). Tester setup is in its "For testers" section.

## Steps
1. Open the fleet overview and find the named bot.
   - **Expected:** The overview lists PCs as rooms, and the named bot appears as a row with a status word.
2. Open that bot.
   - **Expected:** A sheet or side panel shows the card, the current step, what it is doing now, what it does next, and who worked on the card. The room behind it does not move.
3. Read the current step and the next step.
   - **Expected:** Both are written in plain language, without a worktree path.

**Ideal path budget:** 1 tap, 10 seconds.

## Pass/fail criteria
- Success: user answers every question in the goal correctly and confidently. Partial: answers some questions or needs uncertain guesses. Fail: cannot answer.
- Expected vs actual: each step matches its expected result; data agrees across views.
- User control: back/close and task-relevant stop, pause, retry, reassign, undo, approve and cancel controls are visible and clearly labelled (state-changing controls judged by sight only).
- Knows what to do next: user knows the goal, notices the control, recognises its purpose, and sees progress.
- Clutter: important information stands out; no competing or contradictory signals.
- Efficiency: within ideal path budget, no unexplained waits over ~1 second.
- Now and Next are readable within 1 tap of the Fleet page.
- The sheet is light, with no worktree path.
- The step rail shows the current stage of the card.

## Latest run
2027-01-02, mockup-r4: Success on the round-4 prototype. See `../runs/2027-01-02-r4-mockup.md`. Live re-run is P7.1.

## Reset
Close the sheet. On the mockup, restore the normal-day demo state.
