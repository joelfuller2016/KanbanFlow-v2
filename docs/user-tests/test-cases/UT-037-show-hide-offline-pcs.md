# UT-037 — Show or hide offline PCs

**Persona and goal:** Owner on a phone: "Hide the PCs that are off, but do not let me forget they have work assigned."

**Preconditions:** Round-4 mockup or Fleet redesign opt-in. Phone width about 390 px. Read-only. Normal-day data. Device preference cleared so the switch starts off.

**Starting point:** Fleet overview. Navigate only by visible UI.

**How to do the steps:** help article [`fleet-offline-pcs`](../../help/fleet-offline-pcs.md). Tester setup is in its "For testers" section.

## Steps
1. Find the offline switch and the reminder chip.
   - **Expected:** The switch is labelled with the offline count, starts off, and says the choice is saved on this device. An amber chip stays visible while offline PCs are hidden.
2. Turn the switch on.
   - **Expected:** Offline PCs appear in the same room frame, with no data and last seen. The chip disappears. Retired PCs stay collapsed after the rooms.
3. Reload, then open the retired list, then hide offline PCs again.
   - **Expected:** The switch is still on after reload. The retired sheet lists spare PCs. Hiding offline PCs brings the amber chip back.

**Ideal path budget:** 1 tap, 10 seconds.

## Pass/fail criteria
- Success: user answers every question in the goal correctly and confidently. Partial: answers some questions or needs uncertain guesses. Fail: cannot answer.
- Expected vs actual: each step matches its expected result; data agrees across views.
- User control: back/close and task-relevant stop, pause, retry, reassign, undo, approve and cancel controls are visible and clearly labelled (state-changing controls judged by sight only).
- Knows what to do next: user knows the goal, notices the control, recognises its purpose, and sees progress.
- Clutter: important information stands out; no competing or contradictory signals.
- Efficiency: within ideal path budget, no unexplained waits over ~1 second.
- The switch is labelled with the count.
- It starts off; the amber chip shows; no offline rooms.
- The saved-on-this-device note sits beside the switch.
- Offline PCs come first when shown, in the mockup's approved order.
- No data and last seen appear in the offline room.
- A collapsed retired row is present.
- The chip is gone when shown.
- The choice is remembered after reload.
- The retired sheet lists spare PCs.
- The chip returns when hidden.

## Latest run
2027-01-02, mockup-r4: Success on the round-4 prototype. See `../runs/2027-01-02-r4-mockup.md`. Live re-run is P7.1.

## Reset
Turn the switch off. On the mockup, tap Forget this device.
