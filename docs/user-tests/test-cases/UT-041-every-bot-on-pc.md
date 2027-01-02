# UT-041 — See every bot on a PC

**Persona and goal:** Owner on a phone: "This PC shows 3 bots. Show me all of them and its queue."

**Preconditions:** Round-4 mockup or Fleet redesign opt-in. Phone width about 390 px. Read-only. Normal-day data. The PC has more bots than the three visible rows.

**Starting point:** Fleet overview. Navigate only by visible UI.

**How to do the steps:** help article [`fleet-rooms`](../../help/fleet-rooms.md). Tester setup is in its "For testers" section.

## Steps
1. Open the rest of the bots on that PC.
   - **Expected:** A sheet lists bots on a card, idle bots, the queue, and PC details.
2. Open one bot from the list, then go back.
   - **Expected:** The bot sheet opens with a way back to the PC list, and back returns to the full list.

**Ideal path budget:** 1 tap, 10 seconds.

## Pass/fail criteria
- Success: user answers every question in the goal correctly and confidently. Partial: answers some questions or needs uncertain guesses. Fail: cannot answer.
- Expected vs actual: each step matches its expected result; data agrees across views.
- User control: back/close and task-relevant stop, pause, retry, reassign, undo, approve and cancel controls are visible and clearly labelled (state-changing controls judged by sight only).
- Knows what to do next: user knows the goal, notices the control, recognises its purpose, and sees progress.
- Clutter: important information stands out; no competing or contradictory signals.
- Efficiency: within ideal path budget, no unexplained waits over ~1 second.
- Overflow is visible.
- Every busy bot is listed.
- Idle and queue are in the same sheet.
- The bot sheet opens from the list.
- Back returns to the list.

## Latest run
2027-01-02, mockup-r4: Success on the round-4 prototype. See `../runs/2027-01-02-r4-mockup.md`. Live re-run is P7.1.

## Reset
Close the sheet.
