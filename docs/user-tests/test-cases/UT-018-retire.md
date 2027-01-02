# UT-018 — Retire a project or a computer

**Persona and goal:** Owner: "I no longer use one project, and one old computer is gone. I want them out of the fleet without losing history or stopping other work."

**Preconditions:** Sandbox project and a spare machine entry only. On the live site, judge by sight. Desktop browser.

**Starting point:** Home page of the site, https://kanbanflow.heystack.studio. Navigate only by visible UI.

**How to do the steps:** help article [`retire-project-or-machine`](../../help/retire-project-or-machine.md). Tester setup is in its "For testers" section.

## Steps
1. Find how to retire a computer.
   - **Expected:** A clearly named control retires a machine and explains what retiring does.
2. Check what retiring a computer changes.
   - **Expected:** The machine leaves the map and totals, stops receiving work, and can be restored.
3. Find how to retire a project.
   - **Expected:** A project can be archived or hidden from the fleet without deleting its cards.
4. Check undo.
   - **Expected:** Retiring can be reversed; deleting is separate and clearly destructive.

**Ideal path budget:** 3 clicks, 3 minutes.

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
Restore any retired machine.
