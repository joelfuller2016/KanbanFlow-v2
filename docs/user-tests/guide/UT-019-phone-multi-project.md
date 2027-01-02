# Guide UT-019 — Phone check across projects

Test case: [`../test-cases/UT-019-phone-multi-project.md`](../test-cases/UT-019-phone-multi-project.md) · Guide index: [README.md](README.md) · Process map: [`../../guides/fleet-multi-repo-process.md`](../../guides/fleet-multi-repo-process.md)

## 1. What this does and when to use it
On a phone, see which projects have bots working and which need you.

## 2. Who it's for and what you need first
- **Who:** The owner, on a phone.
- **You need:** A phone or a ~400 px browser window.
- **Changes state?** No. Read-only.

## 3. Setup from zero
1. Set the browser to about 390×844.
2. Open https://kanbanflow.heystack.studio in a desktop browser. You start on the home page with the list of projects.

## 4. Steps
1. Tap **Fleet**.
   - **What you should see:** Summary strip and compact PC rows.
   - ![Phone check across projects step 1](../runs/assets/2027-01-02-3d37418/ut-007-step2.webp)
2. Tap a PC row.
   - **What you should see:** Lanes and their cards.
   - ![Phone check across projects step 2](../runs/assets/2027-01-02-3d37418/ut-007-step3.webp)
3. Look for the project of each card.
   - **What you should see:** Each card names its project.
   - _Screenshot: to verify in next live run._
4. Open a card and close it.
   - **What you should see:** Fits the screen; returns to the list.
   - ![Phone check across projects step 4](../runs/assets/2027-01-02-3d37418/ut-007-step4.webp)

## 5. How to check it worked
You can say which projects have work and which need you.

## 6. If it goes wrong
- **No freshness on the phone overview.** Open a PC row.

## 7. Reset / clean up
Nothing to reset.

## 8. Known gaps
- No project filter on phone.
- Extra tap to reach a bot from compact rows.

**Last verified:** not verified as a guide. Screenshots come from the Jan 2, 2027 run on build 3d37418 (Hub deploy 183). Later fixes shipped in build 4bf6cd5 (deploy 185), so some labels may have changed. Process facts come from code at 4bf6cd5.
