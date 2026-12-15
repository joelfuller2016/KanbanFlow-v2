import assert from "node:assert/strict";

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

async function waitForExecutiveSummary(api, taskId, expected, timeoutMs = 8000) {
  const deadline = Date.now() + timeoutMs;
  let last;
  do {
    last = (await api("GET", `/api/tasks/${taskId}`)).executiveSummary ?? null;
    if (last === expected) return;
    await sleep(150);
  } while (Date.now() < deadline);
  throw new Error(`Expected executiveSummary '${expected}', got '${last}'`);
}

export async function verifyTaskExecutiveSummary(page, api, clickUntil) {
  const stamp = Date.now();
  const origin = new URL(page.url()).origin;
  const runtimeErrors = [];
  const onConsole = (msg) => {
    if (msg.type() === "error") runtimeErrors.push(`console.error: ${msg.text()}`);
  };
  const onPageError = (err) => runtimeErrors.push(`pageerror: ${err?.message || err}`);
  const onResponse = (res) => {
    if (res.status() >= 400) {
      runtimeErrors.push(`http ${res.status()}: ${res.request().method()} ${res.url()}`);
    }
  };

  page.on("console", onConsole);
  page.on("pageerror", onPageError);
  page.on("response", onResponse);

  const project = await api("POST", "/api/projects", {
    name: `Exec Summary E2E ${stamp}`,
    description: "Verify Short Summary creation, inline edit, Edit modal, and Executive export.",
  });

  try {
    const feature = await api("POST", `/api/projects/${project.id}/features`, {
      name: "Phase 1: Launch Readiness",
    });

    await page.goto(`${origin}/project/${project.id}`);
    await page.locator('.project-shell[data-sidebar-hydrated="true"]').waitFor({ state: "attached" });

    // 1. Create task via AddItemModal with Short Summary + technical Description
    const taskName = `Launch Sign-Off ${stamp}`;
    const initialSummary = `Plain-English leadership summary ${stamp}.`;
    const techSecret = `kubectl apply --namespace prod-sql-10.0.1.50 --force-${stamp}`;
    const techDescription = `### Overview\nTechnical text in description that executiveSummary overrides (${techSecret}).\n\n### Technical Details & Workflow\nRun \`${techSecret}\`.`;

    await clickUntil(
      () => page.locator('[data-testid="add-task-Todo-button"]').click(),
      page.locator("#add-item-name"),
    );
    await page.locator("#add-item-name").fill(taskName);
    await page.getByTestId("add-item-executive-summary").fill(initialSummary);
    await page.locator("#add-item-description").fill(techDescription);
    await page.getByTestId("add-item-create-button").click();
    await page.getByTestId("add-item-modal").waitFor({ state: "hidden" });

    const tasks = await api("GET", `/api/features/${feature.id}/tasks`);
    const created = tasks.find((t) => t.name === taskName);
    assert.ok(created, "Created task not found via API");
    assert.equal(created.executiveSummary, initialSummary);

    // 2. Open TaskDetailPanel, assert initial summary, edit inline + blur, reload and verify persistence
    await clickUntil(
      () => page.getByTestId(`board-card-${created.id}-title`).click(),
      page.getByTestId("task-detail-panel"),
    );

    const detailSummary = page.getByTestId("task-detail-executive-summary");
    await detailSummary.waitFor({ state: "visible" });
    assert.equal(await detailSummary.inputValue(), initialSummary);

    const updatedSummary = `Updated executive summary: readiness verified ${stamp}.`;
    await detailSummary.fill(updatedSummary);
    await detailSummary.blur();
    await waitForExecutiveSummary(api, created.id, updatedSummary);

    await page.reload();
    await page.locator('.project-shell[data-sidebar-hydrated="true"]').waitFor({ state: "attached" });
    await clickUntil(
      () => page.getByTestId(`board-card-${created.id}-title`).click(),
      page.getByTestId("task-detail-panel"),
    );
    assert.equal(await page.getByTestId("task-detail-executive-summary").inputValue(), updatedSummary);
    await page.getByTestId("task-detail-close-button").click();
    await page.getByTestId("task-detail-panel").waitFor({ state: "hidden" });

    // 3. Edit via EditItemModal and verify persistence
    await clickUntil(
      () => page.getByTestId(`outline-task-${created.id}-edit-button`).click(),
      page.getByTestId("edit-item-executive-summary"),
    );
    const modalSummary = page.getByTestId("edit-item-executive-summary");
    assert.equal(await modalSummary.inputValue(), updatedSummary);

    const modalEditedSummary = `Modal-saved plain summary for executives ${stamp}.`;
    await modalSummary.fill(modalEditedSummary);
    await page.getByTestId("edit-item-save-button").click();
    await page.getByTestId("edit-item-modal").waitFor({ state: "hidden" });
    await waitForExecutiveSummary(api, created.id, modalEditedSummary);

    // 4. Open Executive HTML report in browser and assert clean summary + zero technical leak
    await page.goto(`${origin}/api/projects/${project.id}/export-plan?format=html&detail=executive`);
    const summaryEl = page.getByTestId(`report-task-summary-${created.id}`);
    await summaryEl.waitFor({ state: "visible" });
    const renderedText = (await summaryEl.innerText()).trim();
    assert.equal(renderedText, modalEditedSummary);
    const fullBody = await page.locator("body").innerText();
    assert.ok(!fullBody.includes(techSecret), "Executive report leaked technical Description jargon");

    assert.deepEqual(runtimeErrors, [], `Unexpected console/page/HTTP errors:\n${runtimeErrors.join("\n")}`);
  } finally {
    page.off("console", onConsole);
    page.off("pageerror", onPageError);
    page.off("response", onResponse);
    await api("DELETE", `/api/projects/${project.id}`).catch(() => {});
  }
}
