# UT-006 — Efficiency of common jobs

**Persona and goal:** First-time owner: "I want to quickly check whether my bots are healthy, review a finished card before accepting it, and see what one bot is currently working on."

**Preconditions:** Live site with active bots and finished cards awaiting review; read-only; desktop browser. Each job starts at home.

**Starting point:** Home page of the site, https://kanbanflow.heystack.studio. Navigate only by visible UI.

**How to do the steps:** help article [`common-jobs`](../../help/common-jobs.md). Tester setup is in its "For testers" section.

## Steps
1. Check the health of all bots.
   - **Expected:** One click or the home page itself shows every bot's health, freshness and problems in under 15 seconds.
2. Find a finished card and review its results, stopping before approving.
   - **Expected:** One click opens a review list and a second opens a finished card. The summary, changes, checks and approve action are visible together.
3. Open the map of bots and see one bot's current work in its detail panel.
   - **Expected:** One click opens the map; a second click opens one bot and shows its current card and progress.

**Ideal path budget:** 5 clicks total (1 + 2 + 2), 60 seconds.

## Pass/fail criteria
- Success: user answers every question in the goal correctly and confidently. Partial: answers some questions or needs uncertain guesses. Fail: cannot answer.
- Expected vs actual: each step matches its expected result; data agrees across views.
- User control: back/close and task-relevant stop, pause, retry, reassign, undo, approve and cancel controls are visible and clearly labelled (state-changing controls judged by sight only).
- Knows what to do next: user knows the goal, notices the control, recognises its purpose, and sees progress.
- Clutter: important information stands out; no competing or contradictory signals.
- Efficiency: within ideal path budget, no unexplained waits over ~1 second.

## Latest run
2027-01-02, build 3ea3529: Partial — 5 clicks; ≥36 s estimated. See `../runs/2027-01-02-3ea3529.md`.

## Reset
Nothing to reset.
