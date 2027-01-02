# UT-030 — Approve a production deploy

**Persona and goal:** Owner on a phone: "Approve the production deploy if it looks safe."

**Preconditions:** Round-4 mockup, or a sandbox PROD deploy approval. Phone width about 390 px. On the live site, judge Approve by sight unless the owner allowed a sandbox deploy.

**Starting point:** Home page of the site, or the mockup's first screen. Navigate only by visible UI.

**How to do the steps:** help article [`needs-you-requests`](../../help/needs-you-requests.md). Tester setup is in its "For testers" section.

## Steps
1. Open the attention list and read the deploy request.
   - **Expected:** The card says why only the owner can approve, shows the recommendation, and shows the checks.
2. Approve, or on the live site stop before approving.
   - **Expected:** After approval, a message says it is deploying and offers Roll back. The badge drops.

**Ideal path budget:** 2 taps, 20 seconds.

## Pass/fail criteria
- Success: user answers every question in the goal correctly and confidently. Partial: answers some questions or needs uncertain guesses. Fail: cannot answer.
- Expected vs actual: each step matches its expected result; data agrees across views.
- User control: back/close and task-relevant stop, pause, retry, reassign, undo, approve and cancel controls are visible and clearly labelled (state-changing controls judged by sight only).
- Knows what to do next: user knows the goal, notices the control, recognises its purpose, and sees progress.
- Clutter: important information stands out; no competing or contradictory signals.
- Efficiency: within ideal path budget, no unexplained waits over ~1 second.
- It says why only the owner can approve.
- The recommendation is shown before approving.
- The message has Roll back.
- The badge drops to 0.

## Latest run
2027-01-02, mockup-r4: Success on the round-4 prototype. See `../runs/2027-01-02-r4-mockup.md`. Live re-run is P7.1.

## Reset
On the mockup, restore the deploy-approval demo state. On the live site, do not approve unless allowed.
