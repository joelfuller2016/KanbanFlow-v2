# UT-009 — Choose which PCs and bots work on a project

**Persona and goal:** Owner: "I want to decide which of my computers and bots work on the GSD project, and see which ones do now."

**Preconditions:** Live site; projects GSD (51) and KanbanFlow-v2 (2) exist; read-only (open the assignment panel but do not save). Desktop browser.

**Starting point:** Home page of the site, https://kanbanflow.heystack.studio. Navigate only by visible UI.

**How to do the steps:** help article [`assign-pcs-to-project`](../../help/assign-pcs-to-project.md). Tester setup is in its "For testers" section.

## Steps
1. Open the GSD project and find where computers are connected to it.
   - **Expected:** The project's fleet view shows which PCs work on this project, and a clearly named control to change that.
2. See which PCs and bots are connected, and with what limits.
   - **Expected:** Each PC shows whether it is connected, how many lanes it may use, its role and whether it is enabled.
3. Find how to add or remove a PC for this project, by sight only.
   - **Expected:** The control is visible without switching to a hidden layout, and explains what saving will change.
4. Compare with the KanbanFlow-v2 project.
   - **Expected:** The same place and labels work for the other project.

**Ideal path budget:** 3 clicks, 2 minutes.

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
Close the panel without saving.
