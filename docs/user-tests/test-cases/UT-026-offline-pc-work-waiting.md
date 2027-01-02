# UT-026 — An offline PC has work waiting

**Persona and goal:** Owner on a phone: "Is any offline PC holding up work, and do I need to do something?"

**Preconditions:** Round-4 mockup or Fleet redesign opt-in. Phone width about 390 px. Read-only. Offline PC with waiting cards. Offline switch starts hidden.

**Starting point:** Fleet overview. Navigate only by visible UI.

**How to do the steps:** help article [`fleet-offline-pcs`](../../help/fleet-offline-pcs.md). Tester setup is in its "For testers" section.

## Steps
1. With offline PCs hidden, look for a warning that work is waiting.
   - **Expected:** An amber chip says offline PCs have cards waiting and offers a way to show them.
2. Show the offline PCs.
   - **Expected:** The PC with waiting cards is first, lists those cards, and states when the orchestrator will move them. There is no manual move button.

**Ideal path budget:** 1 tap, 10 seconds.

## Pass/fail criteria
- Success: user answers every question in the goal correctly and confidently. Partial: answers some questions or needs uncertain guesses. Fail: cannot answer.
- Expected vs actual: each step matches its expected result; data agrees across views.
- User control: back/close and task-relevant stop, pause, retry, reassign, undo, approve and cancel controls are visible and clearly labelled (state-changing controls judged by sight only).
- Knows what to do next: user knows the goal, notices the control, recognises its purpose, and sees progress.
- Clutter: important information stands out; no competing or contradictory signals.
- Efficiency: within ideal path budget, no unexplained waits over ~1 second.
- The chip says cards are waiting.
- The PC with waiting cards is first.
- The orchestrator's plan and time are on screen.
- There is no manual move button.
- Queued in the strip includes the waiting cards.

## Latest run
2027-01-02, mockup-r4: Success on the round-4 prototype. See `../runs/2027-01-02-r4-mockup.md`. Live re-run is P7.1.

## Reset
Hide offline PCs again if they were hidden at the start. On the mockup, tap Forget this device.
