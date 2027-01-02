# UT-017 — Handle a QA failure in one project

**Persona and goal:** Owner: "A card in one project failed its tests. I want to see why, tell a real failure from a flaky test, and retry it."

**Preconditions:** Live site; a card whose QA failed (for example #3617 earlier). Retry only in the sandbox. Desktop browser.

**Starting point:** Home page of the site, https://kanbanflow.heystack.studio. Navigate only by visible UI.

**How to do the steps:** help article [`qa-failure-retry`](../../help/qa-failure-retry.md). Tester setup is in its "For testers" section.

## Steps
1. Find cards whose tests failed.
   - **Expected:** The attention list shows failed QA with the project name.
2. Open one and read why it failed.
   - **Expected:** The failing test names and output excerpt are visible, with the date and the repo.
3. Tell whether the failure belongs to this repo's tests.
   - **Expected:** The result names the test command and repo, so a missing or wrong test command is visible.
4. Find retry, by sight only.
   - **Expected:** A retry control is visible and says which stage will run again.

**Ideal path budget:** 2–3 clicks, 3 minutes.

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
Remove the sandbox card.
