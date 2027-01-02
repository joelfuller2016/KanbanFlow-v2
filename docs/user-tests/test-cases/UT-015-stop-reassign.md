# UT-015 — Stop a bot's work or hand it to another bot

**Persona and goal:** Owner: "A bot is building the wrong thing in one of my projects. I want to stop it and put the card back in the queue, or hand it to another bot."

**Preconditions:** Sandbox card being built. On live cards, judge controls by sight only. Desktop browser.

**Starting point:** Home page of the site, https://kanbanflow.heystack.studio. Navigate only by visible UI.

**How to do the steps:** help article [`stop-requeue-reassign`](../../help/stop-requeue-reassign.md). Tester setup is in its "For testers" section.

## Steps
1. Find a card a bot is building.
   - **Expected:** The card shows which bot is building it and in which project.
2. Find the stop control.
   - **Expected:** A clearly labelled stop control says what happens to the work and the card.
3. Find the hand-off control.
   - **Expected:** A control offers a list of live lanes that can take this stage, limited to PCs assigned to this project.
4. Check undo.
   - **Expected:** Each action says whether it can be undone, and an undo is offered where it can.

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
