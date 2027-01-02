# UT-032 — Roll back a deploy I just approved

**Persona and goal:** Owner on a phone: "I approved, then changed my mind."

**Preconditions:** Round-4 mockup, or a sandbox deploy the owner just approved. Phone width about 390 px. On the live site, judge Roll back by sight unless the owner allowed a sandbox rollback.

**Starting point:** Needs you, after a deploy was approved. Navigate only by visible UI.

**How to do the steps:** help article [`needs-you-requests`](../../help/needs-you-requests.md). Tester setup is in its "For testers" section.

## Steps
1. Dismiss the approval message and find rollback on the decision row.
   - **Expected:** Rollback is still reachable after the message is gone.
2. Start rollback, or on the live site stop at the confirmation.
   - **Expected:** The confirmation names the target build. After confirming, a message says rollback started.

**Ideal path budget:** 4–5 taps, 20 seconds.

## Pass/fail criteria
- Success: user answers every question in the goal correctly and confidently. Partial: answers some questions or needs uncertain guesses. Fail: cannot answer.
- Expected vs actual: each step matches its expected result; data agrees across views.
- User control: back/close and task-relevant stop, pause, retry, reassign, undo, approve and cancel controls are visible and clearly labelled (state-changing controls judged by sight only).
- Knows what to do next: user knows the goal, notices the control, recognises its purpose, and sees progress.
- Clutter: important information stands out; no competing or contradictory signals.
- Efficiency: within ideal path budget, no unexplained waits over ~1 second.
- Rollback is reachable after the message is gone.
- The confirm names the target build.
- The rollback message appears.

## Latest run
2027-01-02, mockup-r4: Success on the round-4 prototype. See `../runs/2027-01-02-r4-mockup.md`. Live re-run is P7.1.

## Reset
On the mockup, restore the deploy-approval demo state. On the live site, do not roll back unless allowed.
