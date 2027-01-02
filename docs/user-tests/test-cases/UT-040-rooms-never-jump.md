# UT-040 — Rooms stay the same height and the grid never jumps

**Persona and goal:** Owner on a phone: "When I open a bot or things go wrong, I do not want the page to jump around."

**Preconditions:** Round-4 mockup or Fleet redesign opt-in. Phone width about 390 px. Read-only. All day types available.

**Starting point:** Fleet overview. Navigate only by visible UI.

**How to do the steps:** help article [`fleet-rooms`](../../help/fleet-rooms.md). Tester setup is in its "For testers" section.

## Steps
1. Compare room height across a normal day, a problem day, several problems in one room, and a silent PC.
   - **Expected:** Every room is the same height in every state. Banners, stats lines and overflow are never cut off.
2. Show offline PCs, open a bot, then close it.
   - **Expected:** Offline rooms are the same height too. Opening and closing the sheet leaves every room where it was.

**Ideal path budget:** 2 taps, 10 seconds.

## Pass/fail criteria
- Success: user answers every question in the goal correctly and confidently. Partial: answers some questions or needs uncertain guesses. Fail: cannot answer.
- Expected vs actual: each step matches its expected result; data agrees across views.
- User control: back/close and task-relevant stop, pause, retry, reassign, undo, approve and cancel controls are visible and clearly labelled (state-changing controls judged by sight only).
- Knows what to do next: user knows the goal, notices the control, recognises its purpose, and sees progress.
- Clutter: important information stands out; no competing or contradictory signals.
- Efficiency: within ideal path budget, no unexplained waits over ~1 second.
- All rooms have the same height in each of 4 states.
- Offline rooms have the same height.
- Opening a bot does not move the grid.
- Closing does not move the grid.
- Nothing is clipped.

## Latest run
2027-01-02, mockup-r4: Success on the round-4 prototype. See `../runs/2027-01-02-r4-mockup.md`. Live re-run is P7.1.

## Reset
Close the sheet. Hide offline PCs. On the mockup, restore the normal-day demo state.
