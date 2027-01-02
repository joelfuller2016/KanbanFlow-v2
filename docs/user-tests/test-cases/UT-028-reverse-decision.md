# UT-028 — Reverse an orchestrator decision

**Persona and goal:** Owner on a phone: "I do not like that it moved a card to another bot."

**Preconditions:** Round-4 mockup or Fleet redesign opt-in. Phone width about 390 px. On the live site, judge Reverse by sight unless the owner allowed a sandbox reverse. Normal day, empty Needs-you list.

**Starting point:** Needs you. Navigate only by visible UI.

**How to do the steps:** help article [`orchestrator-decisions`](../../help/orchestrator-decisions.md). Tester setup is in its "For testers" section.

## Steps
1. Find a reversible reassignment and start reversing it.
   - **Expected:** A confirmation explains the outcome and offers Keep it as well as Reverse.
2. Confirm the reverse, or on the live site stop at the confirmation.
   - **Expected:** After a confirmed reverse, the row says it was reversed by the owner, with a time.

**Ideal path budget:** 3 taps, 15 seconds.

## Pass/fail criteria
- Success: user answers every question in the goal correctly and confidently. Partial: answers some questions or needs uncertain guesses. Fail: cannot answer.
- Expected vs actual: each step matches its expected result; data agrees across views.
- User control: back/close and task-relevant stop, pause, retry, reassign, undo, approve and cancel controls are visible and clearly labelled (state-changing controls judged by sight only).
- Knows what to do next: user knows the goal, notices the control, recognises its purpose, and sees progress.
- Clutter: important information stands out; no competing or contradictory signals.
- Efficiency: within ideal path budget, no unexplained waits over ~1 second.
- The confirm explains the outcome.
- Cancel (Keep it) is there.
- The row shows it was reversed.

## Latest run
2027-01-02, mockup-r4: Success on the round-4 prototype. See `../runs/2027-01-02-r4-mockup.md`. Live re-run is P7.1.

## Reset
On the mockup, restore the normal-day demo state. On the live site, do not reverse unless allowed.
