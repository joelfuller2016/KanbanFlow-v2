# UT-025 — Find out why a PC is paused

**Persona and goal:** Owner on a phone: "Why did this PC stop taking work, and when will it start again?"

**Preconditions:** Round-4 mockup or Fleet redesign opt-in. Phone width about 390 px. Read-only. Problem-day data.

**Starting point:** Fleet overview. Navigate only by visible UI.

**How to do the steps:** help article [`orchestrator-decisions`](../../help/orchestrator-decisions.md). Tester setup is in its "For testers" section.

## Steps
1. Read the paused PC's room without opening it.
   - **Expected:** An amber banner gives the reason and the resume rule. Disk is marked with a warning sign as well as colour.
2. Open the PC.
   - **Expected:** A sheet shows the hostname, the full banner, the bots, the queue on hold, last-hour charts, and that the owner does not need to act.

**Ideal path budget:** 0–1 taps, 10 seconds.

## Pass/fail criteria
- Success: user answers every question in the goal correctly and confidently. Partial: answers some questions or needs uncertain guesses. Fail: cannot answer.
- Expected vs actual: each step matches its expected result; data agrees across views.
- User control: back/close and task-relevant stop, pause, retry, reassign, undo, approve and cancel controls are visible and clearly labelled (state-changing controls judged by sight only).
- Knows what to do next: user knows the goal, notices the control, recognises its purpose, and sees progress.
- Clutter: important information stands out; no competing or contradictory signals.
- Efficiency: within ideal path budget, no unexplained waits over ~1 second.
- Reason and resume rule are on screen.
- The banner is amber, not red.
- Disk shows a warning sign, not colour alone.
- The hostname is hidden until the PC is opened.
- The sheet says no action is needed.

## Latest run
2027-01-02, mockup-r4: Success on the round-4 prototype. See `../runs/2027-01-02-r4-mockup.md`. Live re-run is P7.1.

## Reset
Close the sheet.
