# UT-010 — Watch work in two repos at the same time

**Persona and goal:** Owner: "I sent one card to the bots in KanbanFlow-v2 and one in GSD. I want to watch both and tell which bot is working in which repo."

**Preconditions:** Sandbox: one queued card in each of two sandbox projects. Read-only observation on live projects if the sandbox does not exist. Desktop browser.

**Starting point:** Home page of the site, https://kanbanflow.heystack.studio. Navigate only by visible UI.

**How to do the steps:** help article [`two-repos-at-once`](../../help/two-repos-at-once.md). Tester setup is in its "For testers" section.

## Steps
1. Send one card to the fleet in project A and one in project B (sandbox only).
   - **Expected:** Each card shows it is queued, in its own project, with its place in that project's queue.
2. Watch both from one place.
   - **Expected:** One overview shows both cards, each labelled with its project and repo, and the bot working on it.
3. Open each card and check the repo it is being built in.
   - **Expected:** The card names its repo, branch and later its PR, and they belong to the right repo.
4. Check that one project's queue does not hide or delay the other without explanation.
   - **Expected:** If a card waits, the reason is shown (no PC assigned, pinned, review cap, disk low).

**Ideal path budget:** 4–6 clicks, 4 minutes.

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
Close the sandbox PRs without merging; remove the cards from the queue.
