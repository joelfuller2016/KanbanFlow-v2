# UT-024 — Find a stalled bot and what the orchestrator will do

**Persona and goal:** Owner on a phone: "Something looks wrong. Which bot, and is anyone handling it?"

**Preconditions:** Round-4 mockup or Fleet redesign opt-in. Phone width about 390 px. Read-only. Problem-day data.

**Starting point:** Fleet overview. Navigate only by visible UI.

**How to do the steps:** help article [`orchestrator-decisions`](../../help/orchestrator-decisions.md). Tester setup is in its "For testers" section.

## Steps
1. Look at the rooms on a problem day.
   - **Expected:** The paused PC is first. Problem rooms are amber, not red, because the orchestrator is handling them.
2. Find the bots that need a look, and read what happens next.
   - **Expected:** Each problem row shows a status word and icon, a short reason, and the orchestrator's next action with a time. The plan is not cut off.

**Ideal path budget:** 1 tap, 10 seconds.

## Pass/fail criteria
- Success: user answers every question in the goal correctly and confidently. Partial: answers some questions or needs uncertain guesses. Fail: cannot answer.
- Expected vs actual: each step matches its expected result; data agrees across views.
- User control: back/close and task-relevant stop, pause, retry, reassign, undo, approve and cancel controls are visible and clearly labelled (state-changing controls judged by sight only).
- Knows what to do next: user knows the goal, notices the control, recognises its purpose, and sees progress.
- Clutter: important information stands out; no competing or contradictory signals.
- Efficiency: within ideal path budget, no unexplained waits over ~1 second.
- The paused PC room is first.
- The problem bots are shown.
- Each row has word, icon, reason, and a plan with a time.
- Reason and plan are not cut off on the row.

## Latest run
2027-01-02, mockup-r4: Success on the round-4 prototype. See `../runs/2027-01-02-r4-mockup.md`. Live re-run is P7.1.

## Reset
Clear any filter. On the mockup, restore the problem-day demo state.
