# UT-005 — Read the board

**Persona and goal:** First-time owner: "I want to open the KanbanFlow-v2 project and tell what is in progress right now, what's blocked, and what's done today."

**Preconditions:** Live site; the project has active, blocked and completed work; read-only; desktop browser.

**Starting point:** Home page of the site, https://kanbanflow.heystack.studio. Navigate only by visible UI.

**How to do the steps:** help article [`read-board`](../../help/read-board.md). Tester setup is in its "For testers" section.

## Steps
1. Open the KanbanFlow-v2 project.
   - **Expected:** The project is visible on the home page; one click opens its board within 3 seconds.
2. Read the board without changing anything.
   - **Expected:** Columns show stages with counts. In progress, blocked and completed-today items are distinguishable at a glance, with completion dates shown.
3. Assess visual density of each screen.
   - **Expected:** Important status stands out; few badges per card; one meaning per colour; one primary action; the same fact is shown consistently.
4. Try filters to narrow and then clear them.
   - **Expected:** Filters for blocked, in progress, date and bot exist, apply immediately, show the active filter and result count, and can be cleared in one click.

**Ideal path budget:** 1–2 clicks, 60 seconds.

## Pass/fail criteria
- Success: user answers every question in the goal correctly and confidently. Partial: answers some questions or needs uncertain guesses. Fail: cannot answer.
- Expected vs actual: each step matches its expected result; data agrees across views.
- User control: back/close and task-relevant stop, pause, retry, reassign, undo, approve and cancel controls are visible and clearly labelled (state-changing controls judged by sight only).
- Knows what to do next: user knows the goal, notices the control, recognises its purpose, and sees progress.
- Clutter: important information stands out; no competing or contradictory signals.
- Efficiency: within ideal path budget, no unexplained waits over ~1 second.

## Latest run
2027-01-02, build 3ea3529: Partial — ~61 s, 10 clicks/filter selections. See `../runs/2027-01-02-3ea3529.md`.

## Reset
Clear filters.
