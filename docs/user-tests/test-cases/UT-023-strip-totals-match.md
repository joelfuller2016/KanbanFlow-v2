# UT-023 — Strip totals match what the rooms show

**Persona and goal:** Owner on a phone: "Check that the queued and build numbers in the strip are real."

**Preconditions:** Round-4 mockup or Fleet redesign opt-in. Phone width about 390 px. Read-only. Normal-day data.

**Starting point:** Fleet overview. Navigate only by visible UI.

**How to do the steps:** help article [`fleet-rooms`](../../help/fleet-rooms.md). Tester setup is in its "For testers" section.

## Steps
1. Compare the queued total in the strip with the queued counts in the rooms.
   - **Expected:** The strip queued number equals the sum of the rooms' queued counts, including cards waiting on an offline PC.
2. Filter to one busy step and count the bots, including any overflow.
   - **Expected:** Bots shown plus the overflow count equals the strip number for that step, and the overflow label names the filter.

**Ideal path budget:** 1 tap, 15 seconds.

## Pass/fail criteria
- Success: user answers every question in the goal correctly and confidently. Partial: answers some questions or needs uncertain guesses. Fail: cannot answer.
- Expected vs actual: each step matches its expected result; data agrees across views.
- User control: back/close and task-relevant stop, pause, retry, reassign, undo, approve and cancel controls are visible and clearly labelled (state-changing controls judged by sight only).
- Knows what to do next: user knows the goal, notices the control, recognises its purpose, and sees progress.
- Clutter: important information stands out; no competing or contradictory signals.
- Efficiency: within ideal path budget, no unexplained waits over ~1 second.
- Strip queued equals the sum of the rooms' queued counts.
- Strip build equals bots shown plus overflow.
- The overflow label names the filter.

## Latest run
2027-01-02, mockup-r4: Success on the round-4 prototype. See `../runs/2027-01-02-r4-mockup.md`. Live re-run is P7.1.

## Reset
Clear any step filter.
