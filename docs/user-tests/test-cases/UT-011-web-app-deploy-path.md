# UT-011 — Follow a web app card to deploy

**Persona and goal:** Owner: "A KanbanFlow-v2 card was built. I want to follow it through review, QA and deploy, and know what I must approve and who deploys."

**Preconditions:** Live site; a KanbanFlow-v2 card in Review, QA or awaiting deploy (for example #3617). Read-only; stop before approving. Desktop browser.

**Starting point:** Home page of the site, https://kanbanflow.heystack.studio. Navigate only by visible UI.

**How to do the steps:** help article [`web-app-deploy-path`](../../help/web-app-deploy-path.md). Tester setup is in its "For testers" section.

## Steps
1. Find a KanbanFlow-v2 card that has a pull request.
   - **Expected:** The card shows its stage and links its PR.
2. See the review and QA results.
   - **Expected:** Review verdict and QA result on TEST are visible with dates.
3. See what deploy needs.
   - **Expected:** The card says whether approval is needed, whether the PR is open and merged, and what happens after approval.
4. Find out who deploys and how the card learns it was deployed.
   - **Expected:** The card says the deploy is done through the Heystack Hub and shows the deploy result when it arrives.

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
Nothing to reset if you only looked.
