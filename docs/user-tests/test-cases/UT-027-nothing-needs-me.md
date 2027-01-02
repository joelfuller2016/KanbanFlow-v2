# UT-027 — Check that nothing needs me

**Persona and goal:** Owner on a phone: "Do I need to do anything today, and can I trust that?"

**Preconditions:** Round-4 mockup or Fleet redesign opt-in. Phone width about 390 px. Read-only. Normal day with an empty Needs-you list.

**Starting point:** Home page of the site, or the mockup's first screen. Navigate only by visible UI.

**How to do the steps:** help article [`orchestrator-decisions`](../../help/orchestrator-decisions.md). Tester setup is in its "For testers" section.

## Steps
1. Open the attention list.
   - **Expected:** The empty state is above the fold and says the orchestrator handled a counted number of things today.
2. Read the recent orchestrator decisions.
   - **Expected:** Each decision says what, why and when, with a way to open the card and either Reverse or a reason it cannot be reversed.
3. Ask to see the rest of today's decisions.
   - **Expected:** More decisions appear.

**Ideal path budget:** 1 tap, 10 seconds.

## Pass/fail criteria
- Success: user answers every question in the goal correctly and confidently. Partial: answers some questions or needs uncertain guesses. Fail: cannot answer.
- Expected vs actual: each step matches its expected result; data agrees across views.
- User control: back/close and task-relevant stop, pause, retry, reassign, undo, approve and cancel controls are visible and clearly labelled (state-changing controls judged by sight only).
- Knows what to do next: user knows the goal, notices the control, recognises its purpose, and sees progress.
- Clutter: important information stands out; no competing or contradictory signals.
- Efficiency: within ideal path budget, no unexplained waits over ~1 second.
- The empty state is above the fold.
- Recent decisions each have Why and a way to open the card.
- Each has Reverse or a reason.

## Latest run
2027-01-02, mockup-r4: Success on the round-4 prototype. See `../runs/2027-01-02-r4-mockup.md`. Live re-run is P7.1.

## Reset
Nothing to reset.
