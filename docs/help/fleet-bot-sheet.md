---
id: fleet-bot-sheet
title: Open a bot: Now, Next, handoff chain, and controls
pages: [/fleet]
audience: owner
status: planned
last_verified_build: mockup-r4
related_test_cases: [UT-020, UT-029, UT-034]
---

# Open a bot: Now, Next, handoff chain, and controls

Help article `fleet-bot-sheet` · Help index: [README.md](README.md) · Test cases: [UT-020](../user-tests/test-cases/UT-020-see-bot-now.md), [UT-029](../user-tests/test-cases/UT-029-handoff-chain.md), [UT-034](../user-tests/test-cases/UT-034-stop-reassign-retry.md)

## What this does and when to use it
Open one bot and read what it is working on, what it is doing now, what it does next, who already worked on the card, and the controls to stop, reassign or retry. On a phone the details open as a bottom sheet. On a desktop they open as a side panel. The rooms behind stay put.

This article describes the planned Fleet redesign. The classic Fleet drawer stays until cutover. Stopping a bot on today's board is still [`stop-requeue-reassign`](stop-requeue-reassign.md).

## Who it's for and what you need first
- **Who:** The owner.
- **You need:** The Fleet redesign on this device, or the round-4 mockup while the page is planned. A bot that is on a card.
- **Changes state?** Looking is read-only. Stop, Reassign and Retry change state. On the live site, judge those controls by sight unless the owner allowed a sandbox action.

## Steps
1. On **Fleet**, tap the bot row.
   - **What you should see:** A sheet or side panel with the card, a step rail, **Now**, **Next** and **Last**, who worked on the card, and **Worker controls**. The room behind does not move. The hostname is in the sheet header, not on the room.
   - ![Bot sheet](../user-tests/runs/assets/2027-01-02-r4-mockup/after-ut-020-2-sheet.webp)
2. If the bot is not in the three visible rows, open the room overflow first, then the bot.
   - **What you should see:** The same sheet, with **Who worked on this card** in order and how long each handoff took.
   - ![Bot sheet handoff chain](../user-tests/runs/assets/2027-01-02-r4-mockup/after-ut-029-1-bot-sheet.webp)
3. Open the card from the sheet.
   - **What you should see:** The card shows the same handoff chain.
   - ![Card sheet handoff chain](../user-tests/runs/assets/2027-01-02-r4-mockup/after-ut-029-2-card-sheet.webp)
4. To move the card, use **Reassign**, read the idle lanes, then cancel unless you mean to move it.
   - **What you should see:** **Stop & requeue**, **Reassign** and **Retry** are in the first sheet. Reassign lists idle lanes. Cancel leaves the card where it was. Close returns to Fleet.
   - ![Bot sheet reassign](../user-tests/runs/assets/2027-01-02-r4-mockup/after-ut-034-2-reassign.webp)

## How to check it worked
Now and Next are readable in one tap from Fleet. The chain on the bot matches the chain on the card. The three worker controls are in the first sheet.

## If it goes wrong
- **No sheet opens.** Tap the bot row, not the PC name. The PC name opens the room list.
- **Now or Next is empty.** The lane is not reporting its step yet.
- **The chain is empty.** The card has had no handoffs yet.
- **The controls are greyed out.** The bot is idle, so there is nothing to stop.

## Known gaps
- Planned. Verified on the round-4 mockup on 2027-01-02. Mockup actions show a message and do not change real work.
- Now text stays short until workers send a real step detail.
- There is still no Pause.

## For testers
Tester-only setup for repeating UT-020, UT-029 and UT-034. Not shown to end users by default. Reset steps are in each test case.

**Setup from zero**

1. Until P7.1, open the round-4 mockup at 390 px.
2. In the yellow demo bar tap **Normal day**, then **Empty**.
3. After the redesign ships, start from the live home page with the new Fleet on. For UT-034 on the live site, use a sandbox card and do not confirm Stop, Reassign or Retry unless the owner allowed it.

**Last verified:** mockup-r4, 2027-01-02, round-4 prototype with example data. Not verified on a live build.
