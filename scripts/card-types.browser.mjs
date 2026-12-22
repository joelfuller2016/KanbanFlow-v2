import assert from "node:assert/strict";

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

/** Card types: defined in Project Settings, chosen in every card dropdown, shown on the board. */
export async function verifyCardTypes(page, api, clickUntil, { screenshotDir } = {}) {
  const stamp = Date.now();
  const origin = new URL(page.url()).origin;
  const runtimeErrors = [];
  const onConsole = (msg) => { if (msg.type() === "error") runtimeErrors.push(`console.error: ${msg.text()}`); };
  const onPageError = (err) => runtimeErrors.push(`pageerror: ${err?.message || err}`);
  page.on("console", onConsole);
  page.on("pageerror", onPageError);

  const shot = async (name) => {
    if (screenshotDir) await page.screenshot({ path: `${screenshotDir}/${name}.png` });
  };
  const options = (testId) => page.getByTestId(testId).locator("option").allTextContents()
    .then((texts) => texts.map((t) => t.trim()));
  const waitForType = async (taskId, expected) => {
    const deadline = Date.now() + 8000;
    let last;
    do {
      last = (await api("GET", `/api/tasks/${taskId}`)).cardType ?? null;
      if (last === expected) return;
      await sleep(100);
    } while (Date.now() < deadline);
    throw new Error(`Expected cardType '${expected}', got '${last}'`);
  };
  const openSettings = async () => {
    const button = page.getByTestId("project-settings-button");
    if (!await button.isVisible())
      await clickUntil(() => page.getByTestId("toggle-project-header-menu-button").click(), button);
    await clickUntil(() => button.click(), page.getByTestId("edit-project-card-types"));
  };
  const saveModal = async () => {
    await page.getByTestId("edit-item-save-button").click();
    await page.getByTestId("edit-item-modal").waitFor({ state: "hidden" });
  };

  const project = await api("POST", "/api/projects", { name: `Card Types E2E ${stamp}` });
  try {
    const feature = await api("POST", `/api/projects/${project.id}/features`, { name: "Phase 1" });
    await page.goto(`${origin}/project/${project.id}`);
    await page.locator('.project-shell[data-sidebar-hydrated="true"]').waitFor({ state: "attached" });

    // 1. Settings start from the defaults and save the project's own list.
    await openSettings();
    const settings = page.getByTestId("edit-project-card-types");
    assert.equal(await settings.inputValue(), "Task\nBug\nEnhancement\nChore");
    await settings.fill("Bug\nTask\nIncident\nIncident");
    await page.getByTestId("edit-item-save-button").click();
    await page.getByTestId("edit-item-modal").getByText("listed more than once").waitFor({ state: "visible" });
    await settings.fill("Bug\nTask\nIncident");
    await shot("1-project-settings");
    await saveModal();

    // 2. The add dialog offers that list and the new card shows its type on the board.
    await clickUntil(() => page.locator('[data-testid="add-task-Todo-button"]').click(), page.locator("#add-item-name"));
    assert.deepEqual(await options("add-item-card-type"), ["No type", "Bug", "Task", "Incident"]);
    await page.locator("#add-item-name").fill(`Typed card ${stamp}`);
    await page.getByTestId("add-item-card-type").selectOption("Incident");
    await shot("2-add-dialog");
    await page.getByTestId("add-item-create-button").click();
    await page.getByTestId("add-item-modal").waitFor({ state: "hidden" });
    const [card] = await api("GET", `/api/features/${feature.id}/tasks`);
    assert.equal(card.cardType, "Incident");
    const badge = page.getByTestId(`board-card-${card.id}-card-type`);
    await badge.waitFor({ state: "visible" });
    assert.equal((await badge.innerText()).trim(), "Incident");

    // 3. The task panel changes the type.
    await clickUntil(() => page.getByTestId(`board-card-${card.id}-title`).click(), page.getByTestId("task-detail-panel"));
    await clickUntil(() => page.getByTestId("task-detail-details-toggle").click(), page.getByTestId("task-detail-card-type"));
    assert.equal(await page.getByTestId("task-detail-card-type").inputValue(), "Incident");
    await page.getByTestId("task-detail-card-type").selectOption("Bug");
    await waitForType(card.id, "Bug");
    await page.getByTestId("task-detail-card-type-pill").getByText("Bug", { exact: true }).waitFor({ state: "visible" });
    await shot("3-task-panel");

    // 4. A type removed elsewhere while the panel is open is refused, and the dropdown goes back.
    await api("PUT", `/api/projects/${project.id}`, { cardTypes: ["Bug", "Task"] });
    await page.getByTestId("task-detail-card-type").selectOption("Incident");
    await page.getByTestId("task-detail-card-type-error").waitFor({ state: "visible" });
    await page.waitForFunction(() => document.querySelector('[data-testid="task-detail-card-type"]')?.value === "Bug");
    await waitForType(card.id, "Bug");
    await page.getByTestId("task-detail-close-button").click();
    await page.getByTestId("task-detail-panel").waitFor({ state: "hidden" });

    // 5. The edit dialog keeps a type that left the list, and can clear it.
    await api("PUT", `/api/projects/${project.id}`, { cardTypes: ["Task"] });
    await page.reload();
    await page.locator('.project-shell[data-sidebar-hydrated="true"]').waitFor({ state: "attached" });
    const openEdit = () => clickUntil(
      () => page.getByTestId(`outline-task-${card.id}-edit-button`).click(), page.getByTestId("edit-item-card-type"));
    await openEdit();
    assert.deepEqual(await options("edit-item-card-type"), ["No type", "Task", "Bug"]);
    assert.equal(await page.getByTestId("edit-item-card-type").inputValue(), "Bug");
    await saveModal();
    await waitForType(card.id, "Bug");
    await openEdit();
    await page.getByTestId("edit-item-card-type").selectOption("");
    await saveModal();
    await waitForType(card.id, null);
    await badge.waitFor({ state: "detached" });

    // 6. The longest allowed name stays clear of every other part of a blocked, critical card in
    //    the narrowest column the board allows (220px, saved the way a column resize saves it).
    const longName = "Customer-reported production regression!";
    assert.equal(longName.length, 40);
    await api("PUT", `/api/projects/${project.id}`, { cardTypes: [longName] });
    await api("PUT", `/api/tasks/${card.id}`, { name: card.name, cardType: longName, storyPoints: 13, priority: "Critical" });
    const blocker = await api("POST", `/api/features/${feature.id}/tasks`, { name: "Blocker" });
    await api("POST", `/api/tasks/${card.id}/dependencies`, { dependsOnTaskItemId: blocker.id, type: "DependsOn" });
    await page.evaluate(() => localStorage.setItem(`kf:board-layout:${location.pathname}`,
      JSON.stringify({ widths: { Todo: 220 }, order: [] })));
    await page.reload();
    await page.locator('.project-shell[data-sidebar-hydrated="true"]').waitFor({ state: "attached" });
    await page.waitForFunction((testId) =>
      document.querySelector(`[data-testid="${testId}"]`)?.getBoundingClientRect().width < 220, `board-card-${card.id}`);
    const layout = await badge.evaluate((el) => {
      const cardEl = el.closest(".board-card");
      const box = (node) => {
        const r = node.getBoundingClientRect();
        return { left: r.left, right: r.right, top: r.top, bottom: r.bottom, name: node.className };
      };
      const others = [...cardEl.querySelectorAll(".badge, .board-card-phase-row > *, .board-card-title")]
        .filter((node) => node !== el).map(box);
      const type = box(el);
      return {
        type, card: box(cardEl), blocked: Boolean(cardEl.querySelector(".board-card-blocked-badge")),
        overlaps: others.filter((o) => type.left < o.right && o.left < type.right && type.top < o.bottom && o.top < type.bottom),
      };
    });
    assert.ok(layout.blocked, "The layout check needs the Blocked badge on the card");
    assert.ok(layout.overlaps.length === 0 && layout.type.right <= layout.card.right && layout.type.right - layout.type.left >= 80,
      `A long card type is hidden, overlaps, or leaves the card: ${JSON.stringify(layout)}`);
    await shot("4-board-long-type");

    assert.deepEqual(runtimeErrors, [], `Unexpected console/page errors:\n${runtimeErrors.join("\n")}`);
  } finally {
    page.off("console", onConsole);
    page.off("pageerror", onPageError);
    await api("DELETE", `/api/projects/${project.id}`).catch(() => {});
  }
}
