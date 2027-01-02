# Guide UT-007 — Phone first glance and card

Test case: [`../test-cases/UT-007-phone.md`](../test-cases/UT-007-phone.md) · Guide index: [README.md](README.md) · Process map: [`../../guides/fleet-multi-repo-process.md`](../../guides/fleet-multi-repo-process.md)

## 1. What this does and when to use it
On a phone, see what the bots are doing, whether anything needs you, and open one card.

## 2. Who it's for and what you need first
- **Who:** The owner, away from the desk.
- **You need:** A phone or a browser window about 400 px wide.
- **Changes state?** No. Read-only.

## 3. Setup from zero
1. Set the browser to about 390×844.
2. Open https://kanbanflow.heystack.studio in a desktop browser. You start on the home page with the list of projects.

## 4. Steps
1. Read the home page.
   - **What you should see:** Projects and the **Needs you** count; navigation icons with labels (added in #751).
   - ![Phone first glance and card step 1](../runs/assets/2027-01-02-3d37418/ut-007-step1.webp)
2. Tap **Fleet**.
   - **What you should see:** A summary strip ("N PCs up · N of N lanes busy · N needs you") and compact PC rows.
   - ![Phone first glance and card step 2](../runs/assets/2027-01-02-3d37418/ut-007-step2.webp)
3. Tap a PC row.
   - **What you should see:** PC detail with lanes and freshness.
   - ![Phone first glance and card step 3](../runs/assets/2027-01-02-3d37418/ut-007-step3.webp)
4. Open a card, then close it.
   - **What you should see:** The card fits the screen; close returns to the previous view.
   - ![Phone first glance and card step 4](../runs/assets/2027-01-02-3d37418/ut-007-step4.webp)

## 5. How to check it worked
You can answer what bots are doing and what needs you, and open and close a card.

## 6. If it goes wrong
- **Closing goes to the board instead of Fleet.** Known gap.

## 7. Reset / clean up
Nothing to reset.

## 8. Known gaps
- Phone Fleet rows add a tap to reach a bot.
- Phone card close target and return view (F20).

**Last verified:** not verified as a guide. Screenshots come from the Jan 2, 2027 run on build 3d37418 (Hub deploy 183). Later fixes shipped in build 4bf6cd5 (deploy 185), so some labels may have changed. Process facts come from code at 4bf6cd5.
