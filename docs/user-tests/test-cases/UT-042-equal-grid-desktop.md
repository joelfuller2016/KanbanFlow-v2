# UT-042 — Equal-size grid on desktop

**Persona and goal:** Owner on a desktop: "On my PC, see every PC at the same size and use the width."

**Preconditions:** Round-4 mockup or Fleet redesign opt-in. Desktop width about 1440 px. Read-only. Offline PC has work. Offline switch on.

**Starting point:** Fleet overview. Navigate only by visible UI.

**How to do the steps:** help article [`fleet-rooms`](../../help/fleet-rooms.md). Tester setup is in its "For testers" section.

## Steps
1. Show offline PCs and look at the grid.
   - **Expected:** Tiles are equal size, at least three per row, and nothing is clipped. The retired row sits after the rooms.
2. Open a bot.
   - **Expected:** The side panel opens and no tile moves.

**Ideal path budget:** 1 tap, 10 seconds.

## Pass/fail criteria
- Success: user answers every question in the goal correctly and confidently. Partial: answers some questions or needs uncertain guesses. Fail: cannot answer.
- Expected vs actual: each step matches its expected result; data agrees across views.
- User control: back/close and task-relevant stop, pause, retry, reassign, undo, approve and cancel controls are visible and clearly labelled (state-changing controls judged by sight only).
- Knows what to do next: user knows the goal, notices the control, recognises its purpose, and sees progress.
- Clutter: important information stands out; no competing or contradictory signals.
- Efficiency: within ideal path budget, no unexplained waits over ~1 second.
- At least 3 tiles per row.
- All tiles the same size.
- Nothing clipped at 1440.
- The grid stays put when the drawer opens.

## Latest run
2027-01-02, mockup-r4: Success on the round-4 prototype. See `../runs/2027-01-02-r4-mockup.md`. Live re-run is P7.1.

## Reset
Close the side panel. Hide offline PCs if they were hidden at the start.
