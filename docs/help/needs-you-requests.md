---
id: needs-you-requests
title: Approve, decline, defer, or roll back a Needs-you request
pages: [/needs-you]
audience: owner
status: planned
last_verified_build: mockup-r4
related_test_cases: [UT-030, UT-031, UT-032, UT-033]
---

# Approve, decline, defer, or roll back a Needs-you request

Help article `needs-you-requests` · Help index: [README.md](README.md) · Test cases: [UT-030](../user-tests/test-cases/UT-030-approve-prod-deploy.md), [UT-031](../user-tests/test-cases/UT-031-decline-prod-deploy.md), [UT-032](../user-tests/test-cases/UT-032-rollback-deploy.md), [UT-033](../user-tests/test-cases/UT-033-defer-request.md)

## What this does and when to use it
Handle a request that only you can answer: a production deploy, a gated spend, a secret or sign-in, an irreversible action, or an escalation. Approve, decline with a note, put it off until later, or roll back a deploy you just approved.

Needs you is human-only on the planned page. Reviews and stuck bots stay with the orchestrator. Every spend is logged. A spend reaches this list only when it is over $20, or when the day's spends have already passed $50. Stale cards are not requests here; planned cleanup moves them in logged, reversible batches.

This article describes the planned Needs-you redesign. Today's list is still [`needs-you`](needs-you.md).

## Who it's for and what you need first
- **Who:** The owner, as approver.
- **You need:** The Fleet redesign on this device, or the round-4 mockup while the page is planned. One open request.
- **Changes state?** Yes. On the live site, judge Approve, Decline, Not now and Roll back by sight unless the owner allowed a sandbox action.

## Steps
1. Open **Needs you** and read the request before acting.
   - **What you should see:** Why only you can approve, the recommendation, and the checks. A gated spend shows the amount and why it crossed $20, or why the day's total passed $50.
   - ![Needs-you request](../user-tests/runs/assets/2027-01-02-r4-mockup/after-ut-030-1-item.webp)
2. Approve a production deploy, or stop before approving on the live site.
   - **What you should see:** A message that it is deploying, with **Roll back**. The badge drops.
   - ![Deploy approved](../user-tests/runs/assets/2027-01-02-r4-mockup/after-ut-030-2-toast.webp)
3. To refuse, choose **Decline**, read the consequence, add a note, and confirm only if you mean it.
   - **What you should see:** The box says nothing goes to production. After a confirmed decline, the decision list shows that you declined, with your note.
   - ![Decline confirmation](../user-tests/runs/assets/2027-01-02-r4-mockup/after-ut-031-1-confirm.webp)
4. To wait, read the line under the buttons, then choose **Not now** only if you mean it.
   - **What you should see:** The outcome is stated before the tap. After deferring, the card shows a snoozed reminder time, and the badge stays.
   - ![Request snoozed](../user-tests/runs/assets/2027-01-02-r4-mockup/after-ut-033-1-snoozed.webp)
5. To undo an approval, dismiss the message and use **Roll back** on the decision row.
   - **What you should see:** Rollback is still there after the message is gone. The confirmation names the target build. After confirming, a message says rollback started. The orchestrator runs the rollback through the Hub, usually within a few minutes.
   - ![Rollback confirmation](../user-tests/runs/assets/2027-01-02-r4-mockup/after-ut-032-2-rollback.webp)

## How to check it worked
You saw why the request is yours, the recommendation, and a way to approve, decline, defer or roll back. The badge matches the open human requests.

## If it goes wrong
- **You approved by mistake.** Use Roll back on the decision row, even after the message is gone.
- **You declined by mistake.** The orchestrator asks again after fixes.
- **The request disappeared after Not now.** Reload. Snoozed items stay on the page.
- **There is no Roll back.** The deploy was declined, not approved.

## Known gaps
- Planned. Verified on the round-4 mockup on 2027-01-02. Mockup actions show a message and do not change real work.
- Rollback is not instant. The orchestrator runs it through Heystack Hub.
- Non-production deploy approvals stay with the orchestrator. Only production approval stays human-only.
- Spend thresholds default to $20 and $50 and are config values.

## For testers
Tester-only setup for repeating UT-030, UT-031, UT-032 and UT-033. Not shown to end users by default. Reset steps are in each test case.

**Setup from zero**

1. Until P7.1, open the round-4 mockup at 390 px.
2. In the yellow demo bar tap **Normal day**, then **1 deploy approval**.
3. After the redesign ships, use a sandbox production-deploy request. Do not approve, decline, defer or roll back on live projects unless the owner allowed it.

**Last verified:** mockup-r4, 2027-01-02, round-4 prototype with example data. Not verified on a live build.
