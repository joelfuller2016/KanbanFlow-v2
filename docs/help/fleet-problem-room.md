---
id: fleet-problem-room
title: Several problem bots in one room
pages: [/fleet]
audience: owner
status: planned
last_verified_build: mockup-r4
related_test_cases: [UT-036]
---

# Several problem bots in one room

Help article `fleet-problem-room` · Help index: [README.md](README.md) · Test case: [UT-036](../user-tests/test-cases/UT-036-four-problem-bots.md)

## What this does and when to use it
When one PC has more problems than the three visible rows, see that nothing is hidden. The room keeps its height, shows the worst state in the header, and puts the hidden problem count on the overflow.

This article describes the planned Fleet redesign.

## Who it's for and what you need first
- **Who:** The owner, on a phone.
- **You need:** The Fleet redesign on this device, or the round-4 mockup while the page is planned. One room with several problem bots, including one that needs you.
- **Changes state?** No. Read-only.

## Steps
1. Scan the top room on the Fleet page.
   - **What you should see:** The problem room is first. The header chip is the worst state inside, such as **Needs you**. All three visible rows are problems, problems first. Idle bots do not take a slot while work exists.
   - ![Four problems in one room](../user-tests/runs/assets/2027-01-02-r4-mockup/after-ut-036-1-four.webp)
2. Check the overflow label and the needs-you banner.
   - **What you should see:** Overflow names how many more bots there are and how many of those still need a look, in amber. A needs-you banner names the bot and links to Needs you. Reasons and plans on the rows are not cut off.
3. Open the overflow, then a hidden problem bot, then go back.
   - **What you should see:** The room sheet lists every problem bot first. The hidden bot says what happens next and when the orchestrator checks again. Back returns to the room list.
   - ![Room sheet lists problems](../user-tests/runs/assets/2027-01-02-r4-mockup/after-ut-036-2-room-sheet.webp)
   - ![Hidden problem bot](../user-tests/runs/assets/2027-01-02-r4-mockup/after-ut-036-3-hidden-bot.webp)

## How to check it worked
You can see every problem bot, including ones past the three visible rows, and you can get back to the room list.

## If it goes wrong
- **Overflow has no amber count.** Nothing hidden needs a look.
- **A reason is cut off.** Open the bot. The sheet has the full text. A cut-off row on the room is still a finding.

## Known gaps
- Planned. Verified on the round-4 mockup on 2027-01-02, after short row text kept the plan time visible.
- Three coloured rows plus a banner is the busiest state. It is dense and should stay readable.

## For testers
Tester-only setup for repeating UT-036. Not shown to end users by default. Reset steps are in the test case.

**Setup from zero**

1. Until P7.1, open the round-4 mockup at 390 px.
2. In the yellow demo bar tap **4 problems in TDesk**, then **Empty**.
3. After the redesign ships, use a live or sandbox PC with several problem bots, including one needs-you bot.

**Last verified:** mockup-r4, 2027-01-02, round-4 prototype with example data. Not verified on a live build.
