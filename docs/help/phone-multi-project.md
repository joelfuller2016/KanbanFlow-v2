---
id: phone-multi-project
title: Phone check across projects
pages: [/, /fleet]
audience: owner (phone)
last_verified_build: unverified
related_test_cases: [UT-019]
---

# Phone check across projects

Help article `phone-multi-project` · Help index: [README.md](README.md) · Test case: [UT-019](../user-tests/test-cases/UT-019-phone-multi-project.md)

## What this does and when to use it
On a phone, see which projects have bots working and which need you.

## Who it's for and what you need first
- **Who:** The owner, on a phone.
- **You need:** A phone or a ~400 px browser window.
- **Changes state?** No. Read-only.

## Steps
1. Tap **Fleet**.
   - **What you should see:** Summary strip and compact PC rows.
   - ![Phone check across projects step 1](../user-tests/runs/assets/2027-01-02-3d37418/ut-007-step2.webp)
2. Tap a PC row.
   - **What you should see:** Lanes and their cards.
   - ![Phone check across projects step 2](../user-tests/runs/assets/2027-01-02-3d37418/ut-007-step3.webp)
3. Look for the project of each card.
   - **What you should see:** Each card names its project.
   - _Screenshot: to verify in next live run._
4. Open a card and close it.
   - **What you should see:** Fits the screen; returns to the list.
   - ![Phone check across projects step 4](../user-tests/runs/assets/2027-01-02-3d37418/ut-007-step4.webp)

## How to check it worked
You can say which projects have work and which need you.

## If it goes wrong
- **No freshness on the phone overview.** Open a PC row.

## Known gaps
- No project filter on phone.
- Extra tap to reach a bot from compact rows.

## For testers
Tester-only setup for repeating UT-019. Not shown to end users by default. Reset steps are in the test case.

**Setup from zero**

1. Set the browser to about 390×844.
2. Open https://kanbanflow.heystack.studio in a desktop browser. You start on the home page with the list of projects.

**Last verified:** not verified as a guide. Screenshots come from the Jan 2, 2027 run on build 3d37418 (Hub deploy 183). Later fixes shipped in build 4bf6cd5 (deploy 185), so some labels may have changed. Process facts come from code at 4bf6cd5.
