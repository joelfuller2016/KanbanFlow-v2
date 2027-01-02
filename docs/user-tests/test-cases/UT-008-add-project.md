# UT-008 — Add a new repo to the fleet

**Persona and goal:** Owner with many projects: "I have a new GitHub repo. I want the fleet to be able to work on it, and I want to know when it is ready."

**Preconditions:** A sandbox project and throwaway repo (see the sandbox proposal in [`../../help/README.md`](../../help/README.md)). Until the sandbox exists, walk the setup screens read-only on the live site and stop before saving. Desktop browser.

**Starting point:** Home page of the site, https://kanbanflow.heystack.studio. Navigate only by visible UI.

**How to do the steps:** help article [`add-repo-to-fleet`](../../help/add-repo-to-fleet.md). Tester setup is in its "For testers" section.

## Steps
1. Find how to start a new project.
   - **Expected:** A clearly named control on the home page opens a form for a new project.
2. See what the new project needs, especially how it is linked to its repo.
   - **Expected:** The form asks for the repo in a way a newcomer understands (`owner/repo` or a GitHub URL) and says what happens next.
3. Find out what else must happen before bots can pick up work in this project: repo access for the board, default branch, which PCs work on it.
   - **Expected:** The UI lists the remaining setup steps, or links to them, and says which ones the owner cannot do alone.
4. Check whether the project is ready for the fleet.
   - **Expected:** The project's fleet view says plainly whether a PC is assigned, whether the repo can be read, and what is missing.

**Ideal path budget:** 3–5 clicks, 3 minutes.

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
Remove the sandbox card from the queue. Keep the sandbox project for the next run.
