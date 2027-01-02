# UT-022 — Filter the Fleet by step

**Persona and goal:** Owner on a phone: "Show me only the work that is in Review."

**Preconditions:** Round-4 mockup or Fleet redesign opt-in. Phone width about 390 px. Read-only. Normal-day data.

**Starting point:** Fleet overview. Navigate only by visible UI.

**How to do the steps:** help article [`fleet-rooms`](../../help/fleet-rooms.md). Tester setup is in its "For testers" section.

## Steps
1. Find out whether the step strip can be used as a filter.
   - **Expected:** A visible hint says the strip can be tapped to filter.
2. Narrow the overview to one step.
   - **Expected:** Only bots in that step remain. A room with none says so in words. Rooms keep the same height.
3. Clear the filter.
   - **Expected:** The full overview returns.

**Ideal path budget:** 1 tap, 5 seconds.

## Pass/fail criteria
- Success: user answers every question in the goal correctly and confidently. Partial: answers some questions or needs uncertain guesses. Fail: cannot answer.
- Expected vs actual: each step matches its expected result; data agrees across views.
- User control: back/close and task-relevant stop, pause, retry, reassign, undo, approve and cancel controls are visible and clearly labelled (state-changing controls judged by sight only).
- Knows what to do next: user knows the goal, notices the control, recognises its purpose, and sees progress.
- Clutter: important information stands out; no competing or contradictory signals.
- Efficiency: within ideal path budget, no unexplained waits over ~1 second.
- The hint is visible.
- The filtered count equals the bots shown.
- An empty room says so in words.
- Clearing the filter restores every room.

## Latest run
2027-01-02, mockup-r4: Success on the round-4 prototype. See `../runs/2027-01-02-r4-mockup.md`. Live re-run is P7.1.

## Reset
Clear any step filter.
