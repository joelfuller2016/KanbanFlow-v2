# UT-039 — Red only means "needs you"

**Persona and goal:** Owner on a phone: "If I see red, I must act. If I do not, I can relax."

**Preconditions:** Round-4 mockup or Fleet redesign opt-in. Phone width about 390 px. Read-only. Problem day, then four problems including one needs-you bot.

**Starting point:** Fleet overview. Navigate only by visible UI.

**How to do the steps:** help article [`fleet-colors`](../../help/fleet-colors.md). Tester setup is in its "For testers" section.

## Steps
1. On a problem day, scan the fleet overview and open an error bot.
   - **Expected:** No red appears. Paused, quiet and error states are amber, because the orchestrator is handling them.
2. Switch to the state that includes a needs-you bot.
   - **Expected:** Red appears only on needs-you items: that bot, its room chip and frame, the banner, and the Needs-you badge.
3. Follow the red banner.
   - **Expected:** Needs you shows the matching human item.

**Ideal path budget:** 1–3 taps, 15 seconds.

## Pass/fail criteria
- Success: user answers every question in the goal correctly and confidently. Partial: answers some questions or needs uncertain guesses. Fail: cannot answer.
- Expected vs actual: each step matches its expected result; data agrees across views.
- User control: back/close and task-relevant stop, pause, retry, reassign, undo, approve and cancel controls are visible and clearly labelled (state-changing controls judged by sight only).
- Knows what to do next: user knows the goal, notices the control, recognises its purpose, and sees progress.
- Clutter: important information stands out; no competing or contradictory signals.
- Efficiency: within ideal path budget, no unexplained waits over ~1 second.
- Problem day: no red on the Fleet page.
- Problem day: no red in an Error bot sheet.
- When a needs-you bot exists, red appears only on needs-you items.
- The Needs-you badge matches.
- The red banner leads to the matching item.

## Latest run
2027-01-02, mockup-r4: Success on the round-4 prototype. See `../runs/2027-01-02-r4-mockup.md`. Live re-run is P7.1.

## Reset
Close any sheet. On the mockup, restore the problem-day demo state.
