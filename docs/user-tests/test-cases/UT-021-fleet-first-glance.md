# UT-021 — First glance: is the fleet OK and is anything waiting on me?

**Persona and goal:** Owner on a phone: "In 5 seconds, tell how many bots are working and whether anything needs me."

**Preconditions:** Round-4 mockup or Fleet redesign opt-in. Phone width about 390 px. Read-only. Normal-day data.

**Starting point:** Home page of the site, or the mockup's first screen. Navigate only by visible UI.

**How to do the steps:** help article [`fleet-rooms`](../../help/fleet-rooms.md). Tester setup is in its "For testers" section.

## Steps
1. Look at the top of the fleet overview without scrolling.
   - **Expected:** A summary says how many PCs are up and offline and how many bots are on a card, and a link shows whether anything needs the owner.
2. Look at the first PC room.
   - **Expected:** The room shows the PC name, one state chip, busy/idle/queued counts, and CPU/RAM/Disk. Hostnames stay hidden.

**Ideal path budget:** 0 taps, 5 seconds.

## Pass/fail criteria
- Success: user answers every question in the goal correctly and confidently. Partial: answers some questions or needs uncertain guesses. Fail: cannot answer.
- Expected vs actual: each step matches its expected result; data agrees across views.
- User control: back/close and task-relevant stop, pause, retry, reassign, undo, approve and cancel controls are visible and clearly labelled (state-changing controls judged by sight only).
- Knows what to do next: user knows the goal, notices the control, recognises its purpose, and sees progress.
- Clutter: important information stands out; no competing or contradictory signals.
- Efficiency: within ideal path budget, no unexplained waits over ~1 second.
- The bots-on-a-card count and the owner-attention link are above the fold.
- Every bot row has a status word.
- The idle count is in the stats line, not in a bot slot.
- No hostname in the room header.
- The first room header is above the fold.

## Latest run
2027-01-02, mockup-r4: Success on the round-4 prototype. See `../runs/2027-01-02-r4-mockup.md`. Live re-run is P7.1.

## Reset
Nothing to reset. Return to the fleet overview.
