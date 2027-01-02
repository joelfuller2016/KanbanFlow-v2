# UT-013 — Free a card pinned to a lane that no longer exists

**Persona and goal:** Owner: "Some cards are queued but no bot picks them up. I want to find out why and let any free bot take them."

**Preconditions:** Live site; queued cards pinned to missing lanes (for example #3587, #3552, #3596, #3594, #3597 in BrewTopia and GSD). Read-only on live cards; actually unpin only in the sandbox. Desktop browser.

**Starting point:** Home page of the site, https://kanbanflow.heystack.studio. Navigate only by visible UI.

**How to do the steps:** help article [`dead-lane-pin`](../../help/dead-lane-pin.md). Tester setup is in its "For testers" section.

## Steps
1. Notice that queued cards are not being picked up.
   - **Expected:** The attention list shows these cards with a plain reason.
2. Open one such card.
   - **Expected:** The card names the lane it is pinned to and says that lane no longer exists.
3. Find the way to free it, by sight only.
   - **Expected:** A clearly labelled control frees the card for any matching bot, and says what it keeps (machine, engine, position).
4. Find how the pin happened.
   - **Expected:** When queueing, the owner picks a lane from a list of live lanes, or the field warns about unknown lanes.

**Ideal path budget:** 2–3 clicks, 2 minutes.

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
Remove the sandbox card from the queue.
