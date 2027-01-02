# UT-001 — First glance

**Persona and goal:** First-time owner: "I want to know what my bots are doing right now, and whether anything needs me."

**Preconditions:** Live site with active work and items awaiting the owner; read-only; desktop browser.

**Starting point:** Home page of the site, https://kanbanflow.heystack.studio. Navigate only by visible UI.

**How to do the steps:** help article [`first-glance`](../../help/first-glance.md). Tester setup is in its "For testers" section.

## Steps
1. Open the home page and read it without clicking.
   - **Expected:** Within 3 seconds the page loads and shows a plain-language summary: how many bots are working, idle or stuck, what each active bot is working on, and a prominent count of items needing the owner (or a clear 'nothing needs you').
2. If the answer is not immediately visible, open the most obvious overview or activity view.
   - **Expected:** A clearly named navigation item leads to current bot activity and an attention list, with counts matching the home page.
3. Check how fresh the information is.
   - **Expected:** A visible 'updated' time or live indicator tells the user the information is current.

**Ideal path budget:** 0–1 clicks, 30 seconds.

## Pass/fail criteria
- Success: user answers every question in the goal correctly and confidently. Partial: answers some questions or needs uncertain guesses. Fail: cannot answer.
- Expected vs actual: each step matches its expected result; data agrees across views.
- User control: back/close and task-relevant stop, pause, retry, reassign, undo, approve and cancel controls are visible and clearly labelled (state-changing controls judged by sight only).
- Knows what to do next: user knows the goal, notices the control, recognises its purpose, and sees progress.
- Clutter: important information stands out; no competing or contradictory signals.
- Efficiency: within ideal path budget, no unexplained waits over ~1 second.

## Latest run
2027-01-02, build 3ea3529: Success — ~27 s, 1 click. See `../runs/2027-01-02-3ea3529.md`.

## Reset
Nothing to reset. Return to the home page.
