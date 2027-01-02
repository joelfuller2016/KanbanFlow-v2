# UT-029 — See who worked on a card (handoff chain)

**Persona and goal:** Owner on a phone: "Who touched this card and how long did each take?"

**Preconditions:** Round-4 mockup or Fleet redesign opt-in. Phone width about 390 px. Read-only. Normal-day data. The bot may sit behind the room overflow.

**Starting point:** Fleet overview. Navigate only by visible UI.

**How to do the steps:** help article [`fleet-bot-sheet`](../../help/fleet-bot-sheet.md). Tester setup is in its "For testers" section.

## Steps
1. Open the bot that is working the card, including through the room overflow if needed.
   - **Expected:** The bot sheet lists who worked on the card, in order, with how long each took.
2. Open the card from that sheet.
   - **Expected:** The card shows the same chain.

**Ideal path budget:** 2–3 taps, 15 seconds.

## Pass/fail criteria
- Success: user answers every question in the goal correctly and confidently. Partial: answers some questions or needs uncertain guesses. Fail: cannot answer.
- Expected vs actual: each step matches its expected result; data agrees across views.
- User control: back/close and task-relevant stop, pause, retry, reassign, undo, approve and cancel controls are visible and clearly labelled (state-changing controls judged by sight only).
- Knows what to do next: user knows the goal, notices the control, recognises its purpose, and sees progress.
- Clutter: important information stands out; no competing or contradictory signals.
- Efficiency: within ideal path budget, no unexplained waits over ~1 second.
- The chain is in the bot sheet.
- The card shows the same chain.

## Latest run
2027-01-02, mockup-r4: Success on the round-4 prototype. See `../runs/2027-01-02-r4-mockup.md`. Live re-run is P7.1.

## Reset
Close the sheet and return to the fleet overview.
