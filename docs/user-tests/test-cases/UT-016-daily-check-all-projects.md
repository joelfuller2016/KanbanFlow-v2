# UT-016 — Daily check across all projects

**Persona and goal:** Owner: "Each morning I want to see what needs me across all my projects, then look at one project at a time."

**Preconditions:** Live site with items awaiting the owner in several projects. Read-only. Desktop browser.

**Starting point:** Home page of the site, https://kanbanflow.heystack.studio. Navigate only by visible UI.

**How to do the steps:** help article [`daily-check-all-projects`](../../help/daily-check-all-projects.md). Tester setup is in its "For testers" section.

## Steps
1. Open the list of things needing you.
   - **Expected:** The list is ranked and each item names its project.
2. Narrow the list to one project.
   - **Expected:** A project filter or grouping shows only that project's items, with a count.
3. Move to another project.
   - **Expected:** Switching projects takes one action and keeps the ranking.
4. See which projects have nothing waiting.
   - **Expected:** A per-project count shows which projects need nothing.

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
Nothing to reset.
