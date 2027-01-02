---
id: two-repos-at-once
title: Watch work in two repos at the same time
pages: [/project/:id?view=board, /fleet]
audience: owner
last_verified_build: unverified
related_test_cases: [UT-010]
---

# Watch work in two repos at the same time

Help article `two-repos-at-once` · Help index: [README.md](README.md) · Test case: [UT-010](../user-tests/test-cases/UT-010-two-repos-at-once.md)

## What this does and when to use it
Queue a card in each of two projects and follow both.

## Who it's for and what you need first
- **Who:** The owner.
- **You need:** Two sandbox projects linked to two throwaway repos, each with a PC assigned.
- **Changes state?** Yes. Sandbox only.

## Steps
1. On project A's board, select the card and click **Send to fleet**. Leave Machine and Lane empty. If a "Brief required for card #…" form appears, fill in **Goal**, **Files to touch**, **Test** and **Done when**, then click **Save brief and queue**.
   - **What you should see:** The card shows as queued for project A.
   - _Screenshot: to verify in next live run._
2. Do the same on project B's board, including the brief if asked.
   - **What you should see:** The card shows as queued for project B.
   - _Screenshot: to verify in next live run._
3. Open **Fleet**.
   - **What you should see:** Both cards appear with their bots, labelled so you can tell the projects apart.
   - _Screenshot: to verify in next live run._
4. Open each card.
   - **What you should see:** Each names its own repo, branch `fleet/<card>` and later its PR in the right repo.
   - _Screenshot: to verify in next live run._

## How to check it worked
Two PRs exist, one in each sandbox repo, and neither card was built in the other repo.

## If it goes wrong
- **A card waits with no reason.** Check assignment (UT-009), pins (UT-013) and disk warnings on the PC tiles.

## Known gaps
- Fleet chips show card numbers, not project names, on some tiles; to verify.

## For testers
Tester-only setup for repeating UT-010. Not shown to end users by default. Reset steps are in the test case.

**Setup from zero**

1. Use the sandbox project and throwaway repo described in the [sandbox proposal](README.md#sandbox-proposal). Do not use live projects for steps that change state.
2. Create one small card in each sandbox project.

**Last verified:** not verified as a guide. Screenshots come from the Jan 2, 2027 run on build 3d37418 (Hub deploy 183). Later fixes shipped in build 4bf6cd5 (deploy 185), so some labels may have changed. Process facts come from code at 4bf6cd5.
