# UT-036 — Four problem bots in one room

**Persona and goal:** Owner on a phone: "This PC has several problems. Does anything get hidden?"

**Preconditions:** Round-4 mockup or Fleet redesign opt-in. Phone width about 390 px. Read-only. Four problems in one room, including one needs-you bot.

**Starting point:** Fleet overview. Navigate only by visible UI.

**How to do the steps:** help article [`fleet-problem-room`](../../help/fleet-problem-room.md). Tester setup is in its "For testers" section.

## Steps
1. Look at the first room.
   - **Expected:** The problem room is first. The header shows the worst state. All three visible rows are problems.
2. Read the overflow and the banner.
   - **Expected:** The overflow names how many hidden bots still need a look. The banner names the needs-you bot and links to Needs you. Reasons and plans are not cut off.
3. Open the overflow list, then the hidden problem bot, then go back.
   - **Expected:** The list shows every problem bot first. The hidden bot says what happens next. Back returns to the room list.

**Ideal path budget:** 2–3 taps, 20 seconds.

## Pass/fail criteria
- Success: user answers every question in the goal correctly and confidently. Partial: answers some questions or needs uncertain guesses. Fail: cannot answer.
- Expected vs actual: each step matches its expected result; data agrees across views.
- User control: back/close and task-relevant stop, pause, retry, reassign, undo, approve and cancel controls are visible and clearly labelled (state-changing controls judged by sight only).
- Knows what to do next: user knows the goal, notices the control, recognises its purpose, and sees progress.
- Clutter: important information stands out; no competing or contradictory signals.
- Efficiency: within ideal path budget, no unexplained waits over ~1 second.
- The problem room is first.
- The header shows the worst state.
- All 3 slots are problems.
- Overflow carries the hidden problem count.
- Reasons and plans are not cut off.
- The sheet lists all 4 problems.
- The hidden bot says what happens next.
- Back to the room works.

## Latest run
2027-01-02, mockup-r4: Success on the round-4 prototype. See `../runs/2027-01-02-r4-mockup.md`. Live re-run is P7.1.

## Reset
Close any sheet. On the mockup, restore the four-problems demo state.
