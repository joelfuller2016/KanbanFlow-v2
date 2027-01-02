# UT-004 — Take control

**Persona and goal:** First-time owner: "One of my bots is working on a card and I want to intervene. How do I stop, pause, retry or hand off its work, and how do I undo that or cancel?"

**Preconditions:** Live site with an active card such as #3617; read-only; desktop browser.

**Starting point:** Home page of the site, https://kanbanflow.heystack.studio. Navigate only by visible UI.

**How to do the steps:** help article [`take-control`](../../help/take-control.md). Tester setup is in its "For testers" section.

## Steps
1. Find an active piece of bot work.
   - **Expected:** Finding the active card takes at most 2 clicks through search or the board.
2. Look inside that card for ways to intervene.
   - **Expected:** Near the top, beside the current worker, there are clearly labelled Pause, Stop and Retry controls and a way to assign another bot. Each states what happens to existing work.
3. Look at the assigned bot for the same controls.
   - **Expected:** The bot view offers the same or complementary controls, scoped clearly to the bot or to the card.
4. Check other plausible surfaces and read-only menus to complete the inventory.
   - **Expected:** Any control found is consistent across locations, and no menu needs guessing to reveal essential controls.
5. Determine how each action is undone or cancelled, by sight only.
   - **Expected:** Each action explains whether it is reversible; an Undo or Resume control is visible, and destructive actions are visually distinct.

**Ideal path budget:** 2 clicks, 60 seconds.

## Pass/fail criteria
- Success: user answers every question in the goal correctly and confidently. Partial: answers some questions or needs uncertain guesses. Fail: cannot answer.
- Expected vs actual: each step matches its expected result; data agrees across views.
- User control: back/close and task-relevant stop, pause, retry, reassign, undo, approve and cancel controls are visible and clearly labelled (state-changing controls judged by sight only).
- Knows what to do next: user knows the goal, notices the control, recognises its purpose, and sees progress.
- Clutter: important information stands out; no competing or contradictory signals.
- Efficiency: within ideal path budget, no unexplained waits over ~1 second.

## Latest run
2027-01-02, build 3ea3529: Partial — ≥87 s estimated, 19 clicks. See `../runs/2027-01-02-3ea3529.md`.

## Reset
If you stopped a sandbox card, check it is back in the queue.
