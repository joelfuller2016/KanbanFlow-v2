# UT-038 — A silent PC is never hidden

**Persona and goal:** Owner on a phone: "This PC stopped reporting a few minutes ago. Will hiding offline PCs hide it?"

**Preconditions:** Round-4 mockup or Fleet redesign opt-in. Phone width about 390 px. Read-only. A PC went silent a few minutes ago.

**Starting point:** Fleet overview. Navigate only by visible UI.

**How to do the steps:** help article [`fleet-offline-pcs`](../../help/fleet-offline-pcs.md). Tester setup is in its "For testers" section.

## Steps
1. Look at the first room.
   - **Expected:** The silent PC is first, marked not reporting, with last-known counts and the orchestrator's plan and time.
2. Turn the offline switch on, then off.
   - **Expected:** The silent PC stays visible both times.

**Ideal path budget:** 2 taps, 10 seconds.

## Pass/fail criteria
- Success: user answers every question in the goal correctly and confidently. Partial: answers some questions or needs uncertain guesses. Fail: cannot answer.
- Expected vs actual: each step matches its expected result; data agrees across views.
- User control: back/close and task-relevant stop, pause, retry, reassign, undo, approve and cancel controls are visible and clearly labelled (state-changing controls judged by sight only).
- Knows what to do next: user knows the goal, notices the control, recognises its purpose, and sees progress.
- Clutter: important information stands out; no competing or contradictory signals.
- Efficiency: within ideal path budget, no unexplained waits over ~1 second.
- The silent PC is visible with the switch off.
- The chip says Not reporting.
- Last-known numbers are labelled.
- The orchestrator's plan is shown.
- Still visible with the switch on and after switching off.

## Latest run
2027-01-02, mockup-r4: Success on the round-4 prototype. See `../runs/2027-01-02-r4-mockup.md`. Live re-run is P7.1.

## Reset
Turn the offline switch off.
