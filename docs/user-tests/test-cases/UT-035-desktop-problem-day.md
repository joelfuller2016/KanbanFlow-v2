# UT-035 — Fleet on desktop during a problem day

**Persona and goal:** Owner on a desktop: "On my PC, find the paused PC and open the stuck bot."

**Preconditions:** Round-4 mockup or Fleet redesign opt-in. Desktop width about 1440 px. Read-only. Problem-day data. Offline PCs hidden.

**Starting point:** Fleet overview. Navigate only by visible UI.

**How to do the steps:** help article [`fleet-rooms`](../../help/fleet-rooms.md). Tester setup is in its "For testers" section.

## Steps
1. Look at the desktop grid.
   - **Expected:** Rooms sit side by side in equal tiles, and the problem room is first.
2. Open the stuck bot.
   - **Expected:** A full-height side panel opens. The grid does not move.

**Ideal path budget:** 1 tap, 10 seconds.

## Pass/fail criteria
- Success: user answers every question in the goal correctly and confidently. Partial: answers some questions or needs uncertain guesses. Fail: cannot answer.
- Expected vs actual: each step matches its expected result; data agrees across views.
- User control: back/close and task-relevant stop, pause, retry, reassign, undo, approve and cancel controls are visible and clearly labelled (state-changing controls judged by sight only).
- Knows what to do next: user knows the goal, notices the control, recognises its purpose, and sees progress.
- Clutter: important information stands out; no competing or contradictory signals.
- Efficiency: within ideal path budget, no unexplained waits over ~1 second.
- The problem room is first.
- Rooms sit side by side.
- The drawer is a full-height side panel.

## Latest run
2027-01-02, mockup-r4: Success on the round-4 prototype. See `../runs/2027-01-02-r4-mockup.md`. Live re-run is P7.1.

## Reset
Close the side panel.
