# UT-033 — Put a request off until later

**Persona and goal:** Owner on a phone: "Not now, remind me."

**Preconditions:** Round-4 mockup, or a sandbox PROD deploy approval. Phone width about 390 px. On the live site, judge Not now by sight unless the owner allowed a sandbox defer.

**Starting point:** Needs you. Navigate only by visible UI.

**How to do the steps:** help article [`needs-you-requests`](../../help/needs-you-requests.md). Tester setup is in its "For testers" section.

## Steps
1. Read what happens if the request is put off.
   - **Expected:** The outcome is stated before the tap: the item stays, and a reminder comes later.
2. Put the request off, or on the live site stop before tapping.
   - **Expected:** The card shows a snoozed reminder time, and the badge stays.

**Ideal path budget:** 2 taps, 10 seconds.

## Pass/fail criteria
- Success: user answers every question in the goal correctly and confidently. Partial: answers some questions or needs uncertain guesses. Fail: cannot answer.
- Expected vs actual: each step matches its expected result; data agrees across views.
- User control: back/close and task-relevant stop, pause, retry, reassign, undo, approve and cancel controls are visible and clearly labelled (state-changing controls judged by sight only).
- Knows what to do next: user knows the goal, notices the control, recognises its purpose, and sees progress.
- Clutter: important information stands out; no competing or contradictory signals.
- Efficiency: within ideal path budget, no unexplained waits over ~1 second.
- The outcome is stated before the tap.
- The snoozed label shows.
- The badge stays 1.

## Latest run
2027-01-02, mockup-r4: Success on the round-4 prototype. See `../runs/2027-01-02-r4-mockup.md`. Live re-run is P7.1.

## Reset
On the mockup, restore the deploy-approval demo state. On the live site, do not defer unless allowed.
