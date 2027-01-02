---
id: fleet-colors
title: Red only means needs you
pages: [/fleet, /needs-you]
audience: owner
status: planned
last_verified_build: mockup-r4
related_test_cases: [UT-039]
---

# Red only means needs you

Help article `fleet-colors` · Help index: [README.md](README.md) · Test case: [UT-039](../user-tests/test-cases/UT-039-red-only-needs-you.md)

## What this does and when to use it
Use colour as a rule: red means you must act. Amber means the orchestrator is handling it. Everything else is neutral. If you see no red, you can relax.

This article describes the planned Fleet redesign.

## Who it's for and what you need first
- **Who:** The owner.
- **You need:** The Fleet redesign on this device, or the round-4 mockup while the page is planned.
- **Changes state?** No. Read-only.

## Steps
1. On a problem day, scan **Fleet** and open an error bot.
   - **What you should see:** No red. A paused PC, a quiet bot and an error bot are amber, because the orchestrator is handling them. Avatar colours are not red.
   - ![Problem day no red](../user-tests/runs/assets/2027-01-02-r4-mockup/after-ut-024-1-problem-top.webp)
2. Open a state that includes a bot only you can help, such as an expired sign-in.
   - **What you should see:** Red only on that bot, its room chip and frame, the red banner, and the Needs-you badge.
   - ![Needs-you red](../user-tests/runs/assets/2027-01-02-r4-mockup/after-ut-039-1-four-red.webp)
3. Open the needs-you banner from the room.
   - **What you should see:** Needs you shows the matching human item, such as signing the bot back in.
   - ![Needs-you sign-in item](../user-tests/runs/assets/2027-01-02-r4-mockup/after-ut-039-2-needs-item.webp)

## How to check it worked
Red and the Needs-you badge agree. Amber problems do not ask you to act.

## If it goes wrong
- **You see red and Needs you is empty.** That is a bug. Record it.
- **An avatar looks red.** Avatar colours must stay off the needs-you red. Record it.

## Known gaps
- Planned. Verified on the round-4 mockup on 2027-01-02, after avatar colours that read as red were changed.
- The live page needs an automated red scan so a stray red cannot ship unnoticed.

## For testers
Tester-only setup for repeating UT-039. Not shown to end users by default. Reset steps are in the test case.

**Setup from zero**

1. Until P7.1, open the round-4 mockup at 390 px.
2. In the yellow demo bar tap **Problem day**, then **Empty**. After the first scan, tap **4 problems in TDesk**.
3. After the redesign ships, use live data: a problem the orchestrator is handling, then a human-only item such as an expired sign-in.

**Last verified:** mockup-r4, 2027-01-02, round-4 prototype with example data. Not verified on a live build.
