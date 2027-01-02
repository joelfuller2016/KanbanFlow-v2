# UT-012 — Follow a library or CLI card that has no deploy

**Persona and goal:** Owner: "A GSD card is a command-line tool change. Nothing gets deployed. I want to see it finish after it is merged, without being asked to approve a deploy."

**Preconditions:** Live site; a GSD (51) card with a PR. Read-only. Desktop browser.

**Starting point:** Home page of the site, https://kanbanflow.heystack.studio. Navigate only by visible UI.

**How to do the steps:** help article [`library-no-deploy-path`](../../help/library-no-deploy-path.md). Tester setup is in its "For testers" section.

## Steps
1. Open a GSD card that has a pull request.
   - **Expected:** The card shows its stage and PR.
2. See how this project finishes.
   - **Expected:** The card or project says whether it finishes at merge or needs a deploy, in plain words.
3. Check whether a deploy approval is asked for.
   - **Expected:** A project with no deployment never asks for deploy approval and never waits for a deploy result.
4. See the finished card.
   - **Expected:** After merge the card is Done with a date.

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
Nothing to reset.
