# Guide UT-003 — What needs me

Test case: [`../test-cases/UT-003-needs-me.md`](../test-cases/UT-003-needs-me.md) · Guide index: [README.md](README.md) · Process map: [`../../guides/fleet-multi-repo-process.md`](../../guides/fleet-multi-repo-process.md)

## 1. What this does and when to use it
See what needs your attention, most important first, and understand why and what to do.

## 2. Who it's for and what you need first
- **Who:** The owner, daily.
- **You need:** Access to the live site.
- **Changes state?** No. Read-only; do not approve or send anything.

## 3. Setup from zero
1. Open https://kanbanflow.heystack.studio in a desktop browser. You start on the home page with the list of projects.

## 4. Steps
1. Click **Needs you** in the top bar.
   - **What you should see:** A ranked list, "Sorted by urgency, then longest waiting.", grouped by kind, each item naming its project.
   - ![What needs me step 1](../runs/assets/2027-01-02-3d37418/ut-003-step1.webp)
2. Read the top item's reason and waiting time.
   - **What you should see:** A one-line reason and how long it has waited.
   - ![What needs me step 2](../runs/assets/2027-01-02-3d37418/ut-003-step2.webp)
3. Open the top item.
   - **What you should see:** The card explains why it was flagged, with evidence.
   - ![What needs me step 3](../runs/assets/2027-01-02-3d37418/ut-003-step3.webp)
4. Look for card #1790, and expand the grouped pull requests if present.
   - **What you should see:** The reason is backed by evidence; grouped PR reviews are under one expandable row.
   - ![What needs me step 4](../runs/assets/2027-01-02-3d37418/ut-003-step4.webp)
5. Open **More worker actions** (⋯) and read the choices without clicking them.
   - **What you should see:** Actions with a line saying what each does.
   - ![What needs me step 5](../runs/assets/2027-01-02-3d37418/ut-003-step5.webp)

## 5. How to check it worked
You can name the most important item, why it is flagged, and the action to take.

## 6. If it goes wrong
- **The list is very long (200+).** Most are old reviews; scroll to the grouped PR row.
- **"GSD read failed" on a card.** The board could not read GitHub for that repo; see the process map, step 3.

## 7. Reset / clean up
Nothing to reset.

## 8. Known gaps
- No search or project filter in Needs you (F7, F26).
- #1790 has no Accept or Request changes action (F5).
- Top item may lack evidence (F3).

**Last verified:** not verified as a guide. Screenshots come from the Jan 2, 2027 run on build 3d37418 (Hub deploy 183). Later fixes shipped in build 4bf6cd5 (deploy 185), so some labels may have changed. Process facts come from code at 4bf6cd5.
