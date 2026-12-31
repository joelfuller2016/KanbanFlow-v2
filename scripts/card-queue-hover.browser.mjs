import assert from "node:assert/strict";

const almostEqual = (a, b, tolerance = 0.5) => Math.abs(a - b) <= tolerance;

const boxOf = async (locator) => {
  const box = await locator.boundingBox();
  assert.ok(box, "expected a rendered bounding box");
  return box;
};

const waitForStableCard = async (card) => {
  let last = await boxOf(card);
  for (let i = 0; i < 20; i++) {
    await card.page().waitForTimeout(100);
    const next = await boxOf(card);
    if (almostEqual(last.height, next.height, 0.5) && almostEqual(last.y, next.y, 0.5)) return next;
    last = next;
  }
  return last;
};

const assertSameBox = (before, after, label, yTolerance = 1.5) => {
  assert.ok(almostEqual(before.x, after.x), `${label}: x moved ${before.x} -> ${after.x}`);
  assert.ok(almostEqual(before.width, after.width), `${label}: width changed ${before.width} -> ${after.width}`);
  assert.ok(almostEqual(before.height, after.height), `${label}: height changed ${before.height} -> ${after.height}`);
  // The existing 1px hover-lift (`.board-card:hover { transform: translateY(-1px) }`) is allowed.
  // Anything larger is the footer jumping because the card grew.
  assert.ok(
    Math.abs(before.y - after.y) <= yTolerance,
    `${label}: y moved ${before.y} -> ${after.y} (allowed ${yTolerance}px for the hover lift)`,
  );
};

/** Queue-for-Fleet stays put; the card expands only when the description is hovered. */
export async function verifyCardQueueHover(page, api) {
  const stamp = Date.now();
  const origin = new URL(page.url()).origin;
  const project = await api("POST", "/api/projects", { name: `Queue hover ${stamp}` });
  const feature = await api("POST", `/api/projects/${project.id}/features`, { name: "Hover fixture" });
  const description =
    "QUEUE-HOVER-START. This description wraps across more than two lines so the overlay has text to show when hovered.";
  const task = await api("POST", `/api/features/${feature.id}/tasks`, {
    name: "Queue hover card with a title long enough to wrap onto a second line of the board card",
    description,
    status: "Todo",
    priority: "High",
    actor: "card-queue-hover",
  });
  await api("POST", `/api/features/${feature.id}/tasks`, {
    name: "Neighbor under the hovered card",
    description: "Neighbor stays put.",
    status: "Todo",
    actor: "card-queue-hover",
  });

  await page.setViewportSize({ width: 1440, height: 1000 });
  await page.goto(`${origin}/project/${project.id}`);
  const card = page.locator(`[data-testid="board-card-${task.id}"]`);
  const button = page.locator(`[data-testid="board-card-${task.id}-queue-fleet-btn"]`);
  const descriptionTarget = page.locator(`[data-testid="board-card-${task.id}-description"]`);
  const excerpt = page.locator(`[data-testid="board-card-${task.id}-excerpt"]`);
  const overlay = page.locator(`[data-testid="board-card-${task.id}"] .board-card-excerpt-full`);
  await card.waitFor({ state: "visible" });
  await descriptionTarget.waitFor({ state: "visible" });
  await page.mouse.move(1, 1);
  await page.evaluate(() => document.activeElement?.blur());
  await waitForStableCard(card);

  const restingButton = await boxOf(button);
  const restingCard = await boxOf(card);
  const restingExcerpt = await excerpt.evaluate((el) => ({
    clamp: getComputedStyle(el).webkitLineClamp,
    position: getComputedStyle(el).position,
    height: el.getBoundingClientRect().height,
  }));
  const restingOverlay = await overlay.evaluate((el) => getComputedStyle(el).display);
  assert.equal(restingExcerpt.clamp, "2", "description starts clamped to two lines");
  assert.notEqual(restingExcerpt.position, "absolute", "description is in flow at rest");
  assert.equal(restingOverlay, "none", "full overlay stays hidden at rest");

  await card.hover({ position: { x: 48, y: 16 } });
  await page.waitForTimeout(250);
  const bodyHoverButton = await boxOf(button);
  const bodyHoverCard = await boxOf(card);
  const bodyHoverOverlay = await overlay.evaluate((el) => getComputedStyle(el).display);
  assertSameBox(restingButton, bodyHoverButton, "Queue-for-Fleet after hovering the card body");
  assert.ok(
    almostEqual(restingCard.height, bodyHoverCard.height, 1.5),
    `card height changed on body hover ${restingCard.height} -> ${bodyHoverCard.height}`,
  );
  assert.equal(bodyHoverOverlay, "none", "hovering the card body must not expand the description");

  await descriptionTarget.hover();
  await page.waitForTimeout(250);
  const descHoverButton = await boxOf(button);
  const descHoverCard = await boxOf(card);
  const descHoverOverlay = await overlay.evaluate((el) => ({
    display: getComputedStyle(el).display,
    position: getComputedStyle(el).position,
    text: el.textContent,
  }));
  assertSameBox(restingButton, descHoverButton, "Queue-for-Fleet after hovering the description");
  assert.ok(
    almostEqual(restingCard.height, descHoverCard.height, 1.5),
    `card height changed on description hover ${restingCard.height} -> ${descHoverCard.height}`,
  );
  assert.equal(descHoverOverlay.display, "block", "hovering the description must show the overlay");
  assert.equal(descHoverOverlay.position, "absolute", "hovering the description must overlay the excerpt");
  assert.match(descHoverOverlay.text ?? "", /QUEUE-HOVER-START/);
  assert.equal(await overlay.getAttribute("aria-hidden"), null, "expanded overlay must stay in the accessibility tree");
  assert.match(
    (await descriptionTarget.getAttribute("aria-describedby")) ?? "",
    /excerpt-full/,
    "the description control must name the overlay as its description",
  );

  await descriptionTarget.click();
  await descriptionTarget.click();
  await page.waitForTimeout(150);
  const dismissedWhileHovered = await overlay.evaluate((el) => getComputedStyle(el).display);
  assert.equal(dismissedWhileHovered, "none", "a second click must collapse the overlay while the pointer stays on the description");
  const dismissedButton = await boxOf(button);
  assertSameBox(restingButton, dismissedButton, "Queue-for-Fleet after dismissing the hovered description");

  await page.evaluate(() => document.activeElement?.blur());
  await page.mouse.move(1, 1);
  await page.waitForTimeout(100);
  await descriptionTarget.hover();
  await page.waitForTimeout(150);
  const reopened = await overlay.evaluate((el) => getComputedStyle(el).display);
  assert.equal(reopened, "block", "leaving and hovering the description again must reopen the overlay");

  await descriptionTarget.focus();
  await page.keyboard.press("Escape");
  await page.waitForTimeout(100);
  const escaped = await overlay.evaluate((el) => getComputedStyle(el).display);
  assert.equal(escaped, "none", "Escape must collapse the overlay even while the description is hovered or focused");

  const descBox = await boxOf(descriptionTarget);
  await page.mouse.move(descBox.x + descBox.width / 2, descBox.y + descBox.height / 2);
  await page.mouse.down();
  await page.mouse.move(descBox.x + descBox.width / 2 + 40, descBox.y + descBox.height / 2 + 30, { steps: 8 });
  await page.waitForTimeout(80);
  const ghostDuringDescriptionDrag = await page.locator(".kanban-ghost").count();
  await page.mouse.up();
  assert.equal(ghostDuringDescriptionDrag, 0, "pressing and moving on the description must not start a card drag");
  assert.equal(
    await page.getByTestId("task-detail-panel").isVisible(),
    false,
    "interacting with the description must not open the card",
  );

  await page.evaluate(() => document.activeElement?.blur());
  await page.mouse.move(1, 1);
  await descriptionTarget.focus();
  await page.waitForTimeout(150);
  const focusedOverlay = await overlay.evaluate((el) => getComputedStyle(el).position);
  const focusedButton = await boxOf(button);
  assert.equal(focusedOverlay, "absolute", "keyboard focus on the description must expand the overlay");
  assertSameBox(restingButton, focusedButton, "Queue-for-Fleet after focusing the description", 0.5);

  const touch = await page.context().browser().newContext({
    hasTouch: true,
    viewport: { width: 1440, height: 1000 },
  });
  try {
    const touchPage = await touch.newPage();
    await touchPage.goto(`${origin}/project/${project.id}`);
    const touchCard = touchPage.locator(`[data-testid="board-card-${task.id}"]`);
    const touchDesc = touchPage.locator(`[data-testid="board-card-${task.id}-description"]`);
    const touchExcerpt = touchPage.locator(`[data-testid="board-card-${task.id}-excerpt"]`);
    const touchOverlay = touchPage.locator(`[data-testid="board-card-${task.id}"] .board-card-excerpt-full`);
    const touchButton = touchPage.locator(`[data-testid="board-card-${task.id}-queue-fleet-btn"]`);
    await touchCard.waitFor({ state: "visible" });
    await waitForStableCard(touchCard);
    const noHover = await touchPage.evaluate(() => matchMedia("(hover: none)").matches);
    assert.equal(noHover, true, "touch case must run in a no-hover media context");
    const touchResting = await touchOverlay.evaluate((el) => getComputedStyle(el).display);
    assert.equal(touchResting, "none", "touch cards keep the excerpt clamped until tapped");
    const touchButtonBefore = await boxOf(touchButton);
    const touchCardBefore = await boxOf(touchCard);
    await touchDesc.tap();
    await touchPage.waitForTimeout(200);
    assert.equal(
      await touchPage.getByTestId("task-detail-panel").isVisible(),
      false,
      "tapping the description must not open the card",
    );
    const touchExpanded = await touchOverlay.evaluate((el) => getComputedStyle(el).position);
    assert.equal(touchExpanded, "absolute", "tapping the description must expand the overlay");
    const touchButtonAfter = await boxOf(touchButton);
    const touchCardAfter = await boxOf(touchCard);
    assertSameBox(touchButtonBefore, touchButtonAfter, "Queue-for-Fleet after tapping the description", 1.5);
    assert.ok(
      almostEqual(touchCardBefore.height, touchCardAfter.height, 1.5),
      `touch tap changed card height ${touchCardBefore.height} -> ${touchCardAfter.height}`,
    );
    await touchDesc.tap();
    await touchPage.waitForTimeout(200);
    const touchCollapsed = await touchOverlay.evaluate((el) => getComputedStyle(el).display);
    assert.equal(touchCollapsed, "none", "a second tap must collapse the overlay");
  } finally {
    await touch.close();
  }

  return {
    projectId: project.id,
    taskId: task.id,
    restingButton,
    bodyHoverButton,
    descHoverButton,
  };
}
