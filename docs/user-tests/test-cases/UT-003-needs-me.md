# UT-003 — What needs me

**Persona and goal:** First-time owner: "I want to see what needs my attention, starting with the most important thing, and understand why it's flagged and what I should do. I also want to check card #1790 if it needs me." (Do not perform any state-changing action.)

**Preconditions:** Live site with active work and items awaiting the owner; read-only; desktop browser.

**Starting point:** Home page of the site, https://kanbanflow.heystack.studio. Navigate only by visible UI.

**How to do the steps:** help article [`needs-you`](../../help/needs-you.md). Tester setup is in its "For testers" section.

## Steps
1. From the home page, find the list of things needing your attention.
   - **Expected:** A prominent, clearly named entry shows a count matching the list.
2. Identify the most important item.
   - **Expected:** The list is visibly ordered or explains priority. Each item has a one-line reason, how long it has waited, and the type of decision needed.
3. Open the top item.
   - **Expected:** Details explain why it was flagged, with concrete evidence (error, review, failed check) and when it happened. The recommended action is clear, with consequences explained.
4. Open card #1790 if it is present.
   - **Expected:** The stated reason for needing the owner is supported by specific, recent evidence visible in the same view; the user can tell whether acting is necessary.
5. Review available decision controls by sight only.
   - **Expected:** Approve, reject, retry, reassign, dismiss/snooze and back are clearly labelled. Destructive actions are distinct. Do not click state-changing controls.

**Ideal path budget:** 2 clicks, 90 seconds.

## Pass/fail criteria
- Success: user answers every question in the goal correctly and confidently. Partial: answers some questions or needs uncertain guesses. Fail: cannot answer.
- Expected vs actual: each step matches its expected result; data agrees across views.
- User control: back/close and task-relevant stop, pause, retry, reassign, undo, approve and cancel controls are visible and clearly labelled (state-changing controls judged by sight only).
- Knows what to do next: user knows the goal, notices the control, recognises its purpose, and sees progress.
- Clutter: important information stands out; no competing or contradictory signals.
- Efficiency: within ideal path budget, no unexplained waits over ~1 second.

## Latest run
2027-01-02, build 3ea3529: Partial — ~40 s, 7 clicks plus setup. See `../runs/2027-01-02-3ea3529.md`.

## Reset
Nothing to reset.
