# UT-002 — Find a specific card

**Persona and goal:** First-time owner: "Someone mentioned card #3617. I want to know what stage it's in, who is working on it, and what happens next."

**Preconditions:** Live site with active work and items awaiting the owner; read-only; desktop browser.

**Starting point:** Home page of the site, https://kanbanflow.heystack.studio. Navigate only by visible UI.

**How to do the steps:** help article [`find-card`](../../help/find-card.md). Tester setup is in its "For testers" section.

## Steps
1. From the home page, look for a way to find a known numbered item.
   - **Expected:** A visible search box, labelled as searching cards/tasks, is on the home page or in the global header.
2. Search for card 3617 or locate it by browsing visible navigation.
   - **Expected:** Searching by number returns exactly that card within 2 seconds, showing its title and current stage.
3. Open the card.
   - **Expected:** A full detail view opens close to the result and states the current stage, who or what is assigned, and the next step in plain language.
4. Check the same card on its work overview and in the view of the worker doing the job.
   - **Expected:** A link goes from the card to its position on the board and to the assigned worker. All three places show the same stage, assignee and next step.
5. Close the detail and return to where you started.
   - **Expected:** A visible close control or Back returns to the previous view with search or position preserved.

**Ideal path budget:** 2 clicks plus typing the card number, 60 seconds.

## Pass/fail criteria
- Success: user answers every question in the goal correctly and confidently. Partial: answers some questions or needs uncertain guesses. Fail: cannot answer.
- Expected vs actual: each step matches its expected result; data agrees across views.
- User control: back/close and task-relevant stop, pause, retry, reassign, undo, approve and cancel controls are visible and clearly labelled (state-changing controls judged by sight only).
- Knows what to do next: user knows the goal, notices the control, recognises its purpose, and sees progress.
- Clutter: important information stands out; no competing or contradictory signals.
- Efficiency: within ideal path budget, no unexplained waits over ~1 second.

## Latest run
2027-01-02, build 3ea3529: Partial — ~32 s, 5 clicks plus setup. See `../runs/2027-01-02-3ea3529.md`.

## Reset
Nothing to reset.
