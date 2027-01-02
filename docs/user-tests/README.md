# User tests

Repeatable first-time-user tests for KanbanFlow. Each test case is a goal written in the user's words. A tester walks through the live site using only what is on screen (no APIs, no typed deep links, no source code, no insider knowledge) and judges whether a normal person can navigate, understand what is going on, and see what to do next.

This folder follows the team's "User walkthrough UI test" method. The method in plain words is summarised below.

## Layout

```
docs/user-tests/
  README.md                          this file
  test-cases/UT-<nnn>-<slug>.md      one user test case per file, stable ID (UT-001, UT-002, ...)
  runs/YYYY-MM-DD-<build>.md         one log per run
  runs/assets/<run>/                 screenshots for that run
```

Step-by-step help for each test case lives in the central help folder [`../help/`](../help/README.md), one article per test case. There is no separate guide folder.

## How to run

1. **Reuse the existing test cases.** Re-run the same IDs so runs compare over time. Never renumber a test case or change its goal between runs; add a new ID instead.
2. **Write expectations first.** Before opening the browser, read each step's expected result. Expectations written afterwards bend toward what happened.
3. **Be read-only on the live site** unless the owner explicitly allowed a state-changing action. Open pages, drawers, filters, menus and detail views. Never click queue, approve, deploy, move, save, delete or drag; judge those controls by sight and note "would change state".
4. **Play a harsh first-time user.** Before every click ask: "How would I know to click this without insider knowledge?" If it needs insider knowledge, log a finding and continue. Be candid. Label each note **defect** (breaks, misleads, blocks), **opportunity** (works, could be better) or **taste** (reasonable people differ; never above minor).
5. **Time and count.** For each test case record success / partial / fail, seconds, clicks, scrolls, back-tracks, dead ends, the click path, hesitations, jargon and contradictions. Take a screenshot at each key moment.
6. **Answer the five lenses** (below) for every test case and every main screen. Each answer needs evidence: a screenshot, a quoted label or a count.
7. **Keep a live feedback log** while walking, not at the end: what felt wrong or slow at that moment, the improvement idea it sparks (including removing a step or automating it), and impact (H/M/L) against effort (S/M/L).
8. **Write the run log** `runs/YYYY-MM-DD-<build>.md`: build and URL, results table per test case ID, lens answers, findings with severity, live feedback log, ranked opportunities, what works, screenshot paths, and the diff vs the previous run.
9. **Commit through a PR, never straight to master.** Update the "Latest run" line of each test case you ran.
10. **Close the loop.** Turn each real finding (severity 2 or higher) and each top opportunity into a board card with its test case ID and screenshot. Fix data-truth problems (wrong counts, stale or contradictory states) before cosmetic ones. After fixes ship, re-run the same IDs and compare.

Full run (all lenses, all test cases) for new apps, big UI changes and release checks. Quick run for small changes: only the affected IDs.

## How to add a test case

- Give it the next free ID (`UT-008`, ...) and a short slug. Never reuse or renumber an ID.
- Each file holds:
  - **Persona and goal** in the user's words, and **preconditions** (data state, device width).
  - **Starting point**: a visible entry only (the home page or a link a user would click), never a deep link.
  - **Steps**, numbered, each with its **expected result**.
  - **Ideal path budget**: minimum clicks and a time budget for a user who knows the way.
  - **Pass/fail criteria**, including a check for each of the five lenses.
- Write tasks as goals, not click instructions, and avoid the UI's own labels so the test shows whether those labels work.
- Add a test case for each new feature or each new friction point worth tracking. Keep run results in the run log, not inside the test case.
- If a feature changes so a test case no longer applies, note it in the run log and add a new ID rather than rewriting the old goal.

## Scenarios and central help articles (always)

Every test case links to a help article in [`../help/`](../help/README.md), which holds the step-by-step instructions. Before writing test cases, build a scenario matrix covering every project or repo type in use, adding a new one, each role, and each lifecycle stage (set up, day-to-day, hand-off, failure and recovery, retire), on desktop and phone. The matrix is in [`../help/README.md`](../help/README.md).

A test case keeps only the test-specific parts: persona and goal, preconditions, a link to its help article id, steps as goals with expected results, path budget, pass/fail criteria with the five lenses, and reset. The help article holds the how: what it does, who it is for, numbered steps with on-screen labels and screenshots, how to check it worked, if it goes wrong, known gaps, and a "For testers" setup section.

A step that cannot be done from the UI is a finding (severity 3 or higher when a normal user must do it). After each run, refresh the help articles and commit them with the test cases and run log.

## Five lenses

1. **Expected vs actual.** What did the user expect? What happened? Quote both.
2. **User control.** Inventory the controls for stop, pause, retry, reassign, undo, approve, cancel and back. For each: present? visible without hunting? labelled clearly?
3. **Knows what to do next.** At each step: does the user know the goal, notice the right control, recognise it does what they want, and see that progress was made? Name the first "no".
4. **Clutter.** Per screen count badges/chips, distinct status colours, competing calls to action, places showing the same item's status differently, and panels competing for attention. Flag competing signals or one fact shown with different values.
5. **Efficiency.** Clicks and seconds vs the ideal path budget; avoidable steps = actual clicks − ideal clicks; waits over about 1 second with no feedback; steps that repeat information the user already gave.

## Severity (0-4)

| Score | Meaning |
|---:|---|
| 4 | Catastrophe: blocks the task or badly misleads about data |
| 3 | Major usability problem |
| 2 | Minor usability problem |
| 1 | Cosmetic |
| 0 | Not a problem |

Weigh frequency, impact and persistence; a problem on a daily screen outranks one on a rare page. Rate by user consequence, not annoyance. (Scale from Nielsen Norman Group, "How to Rate the Severity of Usability Problems".)

## Privacy

Never put secrets, tokens or live personal/customer data in logs, screenshots or commits. Crop, blur or skip such screenshots. Keep screenshots reasonably small (WebP is fine).

## Current test cases

| ID | Goal | Help article |
|---|---|---|
| [UT-001](test-cases/UT-001-first-glance.md) | First glance: what are my bots doing, and does anything need me? | [`first-glance`](../help/first-glance.md) |
| [UT-002](test-cases/UT-002-find-card.md) | Find card #3617: stage, worker, next step | [`find-card`](../help/find-card.md) |
| [UT-003](test-cases/UT-003-needs-me.md) | What needs me, most important first, and why | [`needs-you`](../help/needs-you.md) |
| [UT-004](test-cases/UT-004-take-control.md) | Intervene in a bot's active work: stop, pause, retry, hand off, undo | [`take-control`](../help/take-control.md) |
| [UT-005](test-cases/UT-005-read-board.md) | Read the board: in progress, blocked, done today | [`read-board`](../help/read-board.md) |
| [UT-006](test-cases/UT-006-efficiency.md) | Efficiency of common jobs: fleet health, review a finished card, one bot's work | [`common-jobs`](../help/common-jobs.md) |
| [UT-007](test-cases/UT-007-phone.md) | Phone-width first glance and opening a card | [`phone-first-glance`](../help/phone-first-glance.md) |
| [UT-008](test-cases/UT-008-add-project.md) | Add a new repo to the fleet | [`add-repo-to-fleet`](../help/add-repo-to-fleet.md) |
| [UT-009](test-cases/UT-009-assign-pcs.md) | Choose which PCs and bots work on a project | [`assign-pcs-to-project`](../help/assign-pcs-to-project.md) |
| [UT-010](test-cases/UT-010-two-repos-at-once.md) | Watch work in two repos at the same time | [`two-repos-at-once`](../help/two-repos-at-once.md) |
| [UT-011](test-cases/UT-011-web-app-deploy-path.md) | Follow a web app card to deploy | [`web-app-deploy-path`](../help/web-app-deploy-path.md) |
| [UT-012](test-cases/UT-012-library-no-deploy.md) | Follow a library or CLI card that has no deploy | [`library-no-deploy-path`](../help/library-no-deploy-path.md) |
| [UT-013](test-cases/UT-013-dead-lane-pin.md) | Free a card pinned to a lane that no longer exists | [`dead-lane-pin`](../help/dead-lane-pin.md) |
| [UT-014](test-cases/UT-014-worker-offline.md) | Recover when a PC stops mid-card | [`worker-offline-recovery`](../help/worker-offline-recovery.md) |
| [UT-015](test-cases/UT-015-stop-reassign.md) | Stop a bot's work or hand it to another bot | [`stop-requeue-reassign`](../help/stop-requeue-reassign.md) |
| [UT-016](test-cases/UT-016-daily-check-all-projects.md) | Daily check across all projects | [`daily-check-all-projects`](../help/daily-check-all-projects.md) |
| [UT-017](test-cases/UT-017-qa-failure-retry.md) | Handle a QA failure in one project | [`qa-failure-retry`](../help/qa-failure-retry.md) |
| [UT-018](test-cases/UT-018-retire.md) | Retire a project or a computer | [`retire-project-or-machine`](../help/retire-project-or-machine.md) |
| [UT-019](test-cases/UT-019-phone-multi-project.md) | Phone check across projects | [`phone-multi-project`](../help/phone-multi-project.md) |

## Runs

| Run | Build | Log |
|---|---|---|
| 2027-01-02 (baseline) | 3ea3529 | [runs/2027-01-02-3ea3529.md](runs/2027-01-02-3ea3529.md) |
