# UT-007 — Phone first glance and card

**Persona and goal:** First-time owner on a phone: "I want to know what my bots are doing right now, whether anything needs me, and then open one card."

**Preconditions:** Live site with active work and items awaiting the owner; read-only; viewport about 400px wide.

**Starting point:** Home page of the site, https://kanbanflow.heystack.studio. Navigate only by visible UI.

**How to do the steps:** help article [`phone-first-glance`](../../help/phone-first-glance.md). Tester setup is in its "For testers" section.

## Steps
1. Open the home page and read it without clicking.
   - **Expected:** Within 3 seconds the page loads and shows a plain-language summary of working, idle and stuck bots, their work, and items needing the owner. All navigation is reachable and labelled.
2. If needed, open the most obvious overview of bot activity.
   - **Expected:** A clearly named navigation item leads to current bot activity and an attention list, with matching counts. No horizontal overflow.
3. Check how fresh the information is.
   - **Expected:** A visible updated time or live indicator shows the information is current.
4. Open one card and close it.
   - **Expected:** Tapping a card opens readable details in one tap; content fits the screen; a clearly visible close control returns to the previous view. Tap targets are at least 44×44 px.

**Ideal path budget:** 2–3 clicks, 60 seconds.

## Pass/fail criteria
- Success: user answers every question in the goal correctly and confidently. Partial: answers some questions or needs uncertain guesses. Fail: cannot answer.
- Expected vs actual: each step matches its expected result; data agrees across views.
- User control: back/close and task-relevant stop, pause, retry, reassign, undo, approve and cancel controls are visible and clearly labelled (state-changing controls judged by sight only).
- Knows what to do next: user knows the goal, notices the control, recognises its purpose, and sees progress.
- Clutter: important information stands out; no competing or contradictory signals.
- Efficiency: within ideal path budget, no unexplained waits over ~1 second.

## Latest run
2027-01-02, build 3ea3529: Success, with mobile friction — ~37 s, 3 clicks to open card plus 1 to close. See `../runs/2027-01-02-3ea3529.md`.

## Reset
Nothing to reset.
