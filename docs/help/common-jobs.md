---
id: common-jobs
title: Efficiency of common jobs
pages: [/, /fleet, /needs-you]
audience: owner
last_verified_build: unverified
related_test_cases: [UT-006]
---

# Efficiency of common jobs

Help article `common-jobs` · Help index: [README.md](README.md) · Test case: [UT-006](../user-tests/test-cases/UT-006-efficiency.md)

## What this does and when to use it
Do three common jobs quickly: check bot health, review a finished card, and see one bot's work.

## Who it's for and what you need first
- **Who:** The owner.
- **You need:** Access to the live site.
- **Changes state?** No. Stop before approving.

## Steps
1. Click **Fleet**.
   - **What you should see:** PC tiles with lanes, meters and freshness.
   - ![Efficiency of common jobs step 1](../user-tests/runs/assets/2027-01-02-3d37418/ut-006-step1.webp)
2. Go back home, click **Needs you**, and open a card waiting for deploy approval.
   - **What you should see:** Review, QA and PR state beside the approval; no approval offered if the PR was closed without merging.
   - ![Efficiency of common jobs step 2](../user-tests/runs/assets/2027-01-02-3d37418/ut-006-step2-card.webp)
3. Open **Fleet** and click a bot chip.
   - **What you should see:** The bot drawer with its current or last card.
   - ![Efficiency of common jobs step 3](../user-tests/runs/assets/2027-01-02-3d37418/ut-006-step3.webp)

## How to check it worked
Each job takes about the ideal clicks (1, 2, 2) and under a minute.

## If it goes wrong
- **Slow card open.** Note the wait and whether a loading indicator shows.

## Known gaps
- Review does not put summary, changes, checks and approval together.

## For testers
Tester-only setup for repeating UT-006. Not shown to end users by default. Reset steps are in the test case.

**Setup from zero**

1. Open https://kanbanflow.heystack.studio in a desktop browser. You start on the home page with the list of projects.

**Last verified:** not verified as a guide. Screenshots come from the Jan 2, 2027 run on build 3d37418 (Hub deploy 183). Later fixes shipped in build 4bf6cd5 (deploy 185), so some labels may have changed. Process facts come from code at 4bf6cd5.
