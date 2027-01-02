# UT-019 — Phone check across projects

**Persona and goal:** Owner on a phone: "I'm away from my desk. I want to see which projects have bots working, which need me, and open one card."

**Preconditions:** Live site; viewport about 400px wide. Read-only.

**Starting point:** Home page of the site, https://kanbanflow.heystack.studio. Navigate only by visible UI.

**How to do the steps:** help article [`phone-multi-project`](../../help/phone-multi-project.md). Tester setup is in its "For testers" section.

## Steps
1. See fleet status across projects.
   - **Expected:** A summary shows PCs up, lanes busy and items needing you, with freshness.
2. See which project each busy bot is working in.
   - **Expected:** Each bot or card names its project.
3. Narrow to one project.
   - **Expected:** One tap filters to a project.
4. Open a card and return.
   - **Expected:** The card fits the screen and closing returns to the same list.

**Ideal path budget:** 3–4 taps, 90 seconds.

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
