---
id: orchestrator-decisions
title: What the orchestrator decided, and how to reverse it
pages: [/fleet, /needs-you]
audience: owner
status: planned
last_verified_build: mockup-r4
related_test_cases: [UT-024, UT-025, UT-027, UT-028]
---

# What the orchestrator decided, and how to reverse it

Help article `orchestrator-decisions` · Help index: [README.md](README.md) · Test cases: [UT-024](../user-tests/test-cases/UT-024-stalled-bot-orchestrator.md), [UT-025](../user-tests/test-cases/UT-025-why-pc-paused.md), [UT-027](../user-tests/test-cases/UT-027-nothing-needs-me.md), [UT-028](../user-tests/test-cases/UT-028-reverse-decision.md)

## What this does and when to use it
See which bot or PC needs a look, what the orchestrator will do and when, and the day's automatic decisions. On a normal day Needs you can honestly say that nothing needs you, because reviews, stuck bots and similar work sit with the orchestrator. You can reverse a reversible decision.

Spends are logged in this feed at every size. A spend goes to Needs you only when it is over $20, or when the day's spends have already passed $50. Those two amounts are config, not fixed in the page. Stale cards stay off Needs you; the planned cleanup moves them in logged, reversible batches.

This article describes the planned Fleet redesign. Today's attention list is still [`needs-you`](needs-you.md).

## Who it's for and what you need first
- **Who:** The owner.
- **You need:** The Fleet redesign on this device, or the round-4 mockup while the page is planned.
- **Changes state?** Reading is read-only. Reverse changes state. On the live site, judge Reverse by sight unless the owner allowed a sandbox reverse.

## Steps
1. On a problem day, look at the rooms, then narrow to the quiet or problem bots.
   - **What you should see:** The paused PC is first, in amber. Problem rows show a status word and icon, a short reason, and the orchestrator's next action with a time. Nothing is red while the orchestrator is handling it.
   - ![Problem day rooms](../user-tests/runs/assets/2027-01-02-r4-mockup/after-ut-024-1-problem-top.webp)
2. Open the paused PC.
   - **What you should see:** The reason and the resume rule on the room. Disk is marked with a warning sign as well as colour. The sheet shows the hostname, the full banner, the bots, the queue on hold, last-hour charts, and that you do not need to do anything.
   - ![Paused PC sheet](../user-tests/runs/assets/2027-01-02-r4-mockup/after-ut-025-1-room-sheet.webp)
3. Open **Needs you** on a normal day.
   - **What you should see:** **Nothing needs you**, and how many things the orchestrator handled today. Recent decisions say what, why and when, with **Open card** and either **Reverse** or a reason it cannot be reversed. **Show all** reveals the rest of the day's log, including spends of every size and planned stale-card cleanup rows.
   - ![Nothing needs you](../user-tests/runs/assets/2027-01-02-r4-mockup/after-ut-027-1-empty.webp)
4. Reverse a reassignment you disagree with, or stop at the confirmation on the live site.
   - **What you should see:** A box explains the outcome and offers **Keep it** and **Reverse**. After a confirmed reverse, the row says it was reversed by you, with a time.
   - ![Reverse confirmation](../user-tests/runs/assets/2027-01-02-r4-mockup/after-ut-028-1-confirm.webp)

## How to check it worked
You can name the problem bot or PC, say what the orchestrator will do and when, and trust an empty Needs you because the day's decisions are listed with a reason.

## If it goes wrong
- **A plan is missing on the row.** Open the bot. The sheet shows the full next step.
- **The banner looks cut off.** Open the PC. The full text is in the sheet.
- **The handled-today count looks wrong.** The Fleet **Auto-decided today** link reads the same log.
- **You reversed by mistake.** The orchestrator will not redo it on its own. Say so on the card.

## Known gaps
- Planned. Verified on the round-4 mockup on 2027-01-02.
- The decision log, spend gate and stale-card cleanup are not in the current build.
- A spend of $20.00 stays with the orchestrator; $20.01 goes to Needs you. A day whose earlier spends total $50.00 does not gate the next spend; $50.01 does. Declined spends do not count toward the daily total.
- Stale-card cleanup is planned as batches, dry-run by default, each card logged with Reverse.

## For testers
Tester-only setup for repeating UT-024, UT-025, UT-027 and UT-028. Not shown to end users by default. Reset steps are in each test case.

**Setup from zero**

1. Until P7.1, open the round-4 mockup at 390 px.
2. For UT-024 and UT-025, tap **Problem day**, then **Empty**, in the yellow demo bar.
3. For UT-027 and UT-028, tap **Normal day**, then **Empty**.
4. After the redesign ships, start from the live home page with the new Fleet and Needs you on. Do not confirm Reverse unless the owner allowed a sandbox reverse.

**Last verified:** mockup-r4, 2027-01-02, round-4 prototype with example data. Not verified on a live build.
