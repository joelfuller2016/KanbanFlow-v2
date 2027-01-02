# UT-014 — Recover when a PC stops mid-card

**Persona and goal:** Owner: "One of my computers stopped while a bot was working on a card. I want to see that, know what happens to the card, and get the work going again."

**Preconditions:** Sandbox only for stopping a worker. On the live site, read-only: look at how offline PCs are shown. Desktop browser.

**Starting point:** Home page of the site, https://kanbanflow.heystack.studio. Navigate only by visible UI.

**How to do the steps:** help article [`worker-offline-recovery`](../../help/worker-offline-recovery.md). Tester setup is in its "For testers" section.

## Steps
1. See that a PC stopped reporting.
   - **Expected:** The fleet map shows the PC as not reporting or offline, using the PC's own last sample time, and never as healthy.
2. Find the card the PC was working on.
   - **Expected:** The card shows its worker stopped and what happens next (lease expiry, back to queue).
3. See the card picked up again.
   - **Expected:** After the lease expires the card is queued again and another live lane can take it, and the card history says so.
4. Find how to bring the PC back.
   - **Expected:** The UI says the worker must be restarted on that PC and by whom, or offers a restart.

**Ideal path budget:** 2–4 clicks, 5 minutes plus lease expiry.

## Pass/fail criteria
- Success: user answers every question in the goal correctly and confidently. Partial: answers some questions or needs uncertain guesses. Fail: cannot answer.
- Expected vs actual: each step matches its expected result; data agrees across views.
- User control: back/close and task-relevant stop, pause, retry, reassign, undo, approve and cancel controls are visible and clearly labelled (state-changing controls judged by sight only).
- Knows what to do next: user knows the goal, notices the control, recognises its purpose, and sees progress.
- Clutter: important information stands out; no competing or contradictory signals.
- Efficiency: within ideal path budget, no unexplained waits over ~1 second.
- Multi-repo: every step the owner must do is possible from the UI, or the screen says plainly who does it and how. A step that needs a config file, API call or server change without saying so is a finding (severity 3 or higher).

## Latest run
Not run yet. Written Jan 2, 2027 against build 4bf6cd5.

## Reset
Make sure the worker is running again.
