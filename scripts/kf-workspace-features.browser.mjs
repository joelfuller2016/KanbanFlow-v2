import assert from "node:assert/strict";

export async function verifyProjectRail(page) {
  const rail = page.getByTestId("project-left-rail");
  const visible = rail.locator("button:visible");
  const checkButtons = async () => {
    assert.equal(await visible.count(), 10, "Outline, Menu and all eight views must be visible");
    const covered = await visible.evaluateAll(buttons => buttons.filter(button => {
      const { x, y, width, height } = button.getBoundingClientRect();
      return x < 0 || y < 0 || x + width > innerWidth || y + height > innerHeight ||
        !button.contains(document.elementFromPoint(x + width / 2, y + height / 2));
    }).map(button => button.dataset.testid));
    assert.deepEqual(covered, [], "No project button should be clipped or covered");
  };
  const savedViewport = page.viewportSize();
  try {
    for (const [width, height] of [[320, 568], [390, 844], [844, 390], [991, 720], [992, 720], [1440, 900]]) {
      await page.setViewportSize({ width, height });
      await checkButtons();
    }
    await page.setViewportSize({ width: 390, height: 844 });
    const outline = page.getByTestId("project-outline");
    const menu = page.getByTestId("project-header-menu");
    await page.getByTestId("toggle-project-outline-button").click();
    await outline.waitFor({ state: "visible" });
    await checkButtons();
    await page.getByTestId("mobile-toggle-project-header-menu-button").click();
    await outline.waitFor({ state: "hidden" });
    await menu.waitFor({ state: "visible" });
    await checkButtons();
    await page.getByTestId("rail-team-map-tab").click();
    await menu.waitFor({ state: "hidden" });
    await page.getByTestId("team-map").waitFor();
    await checkButtons();
    await page.getByTestId("toggle-project-outline-button").click();
    await outline.waitFor({ state: "visible" });
    await page.getByTestId("rail-team-map-tab").click();
    await outline.waitFor({ state: "hidden" });
    await page.getByTestId("rail-board-tab").click();
    await page.getByTestId("kanban-board").waitFor();
  } finally {
    if (savedViewport) await page.setViewportSize(savedViewport);
  }
}

export async function verifyWorkspaceFeatures(page, api, clickUntil) {
  const stamp = Date.now();
  const origin = new URL(page.url()).origin;
  const savedViewport = page.viewportSize();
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
    name: `Workspace Feature E2E ${stamp}`,
    repositoryName: "joelfuller2016/KanbanFlow-v2",
    repositoryUrl: "https://github.com/joelfuller2016/KanbanFlow-v2",
  });

  try {
    const phase1 = await api("POST", `/api/projects/${project.id}/features`, { name: "Phase 1: Core Architecture" });
    const phase2 = await api("POST", `/api/projects/${project.id}/features`, { name: "Phase 2: Delivery" });

    const critTask = await api("POST", `/api/features/${phase1.id}/tasks`, {
      name: `Critical Foundation ${stamp}`, status: "Todo", priority: "Critical", storyPoints: 5,
    });
    const highTask = await api("POST", `/api/features/${phase1.id}/tasks`, {
      name: `High Validation ${stamp}`, status: "InProgress", priority: "High", storyPoints: 8,
    });
    const medTask = await api("POST", `/api/features/${phase2.id}/tasks`, {
      name: `Medium Docs ${stamp}`, status: "Review", priority: "Medium", storyPoints: 3,
    });
    const lowTask = await api("POST", `/api/features/${phase2.id}/tasks`, {
      name: `Low Polish ${stamp}`, status: "Done", priority: "Low", storyPoints: 3,
    });

    await api("POST", `/api/tasks/${critTask.id}/child-tasks`, {
      name: `Nested Explorer Child ${stamp}`, priority: "Medium", storyPoints: 3,
    });
    await api("POST", `/api/tasks/${critTask.id}/links`, {
      url: "https://example.com/runbook", title: "Architecture Runbook", actor: "ui-e2e",
    });

    const folder = await api("POST", `/api/projects/${project.id}/docs`, {
      title: `Design Folder ${stamp}`, isFolder: true,
    });
    await api("POST", `/api/projects/${project.id}/docs`, {
      title: `Architecture Overview ${stamp}`, category: "Architecture",
      content: "## Overview\nRunbook details", parentDocumentId: folder.id,
    });

    await page.setViewportSize({ width: 1440, height: 900 });
    await page.evaluate(() => {
      window.localStorage.removeItem("kanbanflow.projectSidebarState.v1");
    });
    await page.goto(`${origin}/project/${project.id}`);

    // Repository banner & link
    const repoBanner = page.getByTestId("project-repo-banner");
    await repoBanner.waitFor({ state: "visible" });
    assert.equal((await page.getByTestId("project-repo-name").innerText()).trim(), "joelfuller2016/KanbanFlow-v2");
    assert.equal(await page.getByTestId("project-repo-url").getAttribute("href"), "https://github.com/joelfuller2016/KanbanFlow-v2");

    // Wait for interactive circuit + SortableJS attachment & sidebar hydration
    await page.waitForFunction(() => window.KanbanFlow?._boardSortables?.some((s) => s.el?.isConnected));
    await page.locator('.project-shell[data-sidebar-hydrated="true"]').waitFor({ state: "attached" });

    // Collapsible secondary left header menu & outline rail toggle
    const menuToggle = page.getByTestId("toggle-project-header-menu-button");
    const headerMenu = page.getByTestId("project-header-menu");
    assert.equal(await menuToggle.getAttribute("aria-expanded"), "false");
    await menuToggle.click();
    await page.waitForFunction(() => document.querySelector('[data-testid="toggle-project-header-menu-button"]')?.getAttribute("aria-expanded") === "true");
    await page.getByTestId("close-project-header-menu-button").waitFor({ state: "visible" });
    await page.getByTestId("close-project-header-menu-button").click();
    await page.waitForFunction(() => document.querySelector('[data-testid="toggle-project-header-menu-button"]')?.getAttribute("aria-expanded") === "false");
    assert.ok(headerMenu);

    const outlineToggle = page.getByTestId("toggle-project-outline-rail");
    assert.equal(await outlineToggle.getAttribute("aria-expanded"), "true");
    await outlineToggle.click();
    await page.waitForFunction(() => document.querySelector('[data-testid="toggle-project-outline-rail"]')?.getAttribute("aria-expanded") === "false");
    await outlineToggle.click();
    await page.waitForFunction(() => document.querySelector('[data-testid="toggle-project-outline-rail"]')?.getAttribute("aria-expanded") === "true");

    await verifyProjectRail(page);

    // Sticky collapsible outline toggles (Phases / Tasks / Steps) & order mode
    await page.getByTestId(`outline-task-${critTask.id}`).waitFor({ state: "visible" });
    await page.getByTestId("outline-toggle-phases").click();
    await page.getByTestId(`outline-task-${critTask.id}`).waitFor({ state: "hidden" });
    await page.getByTestId("outline-toggle-phases").click();
    await page.getByTestId(`outline-task-${critTask.id}`).waitFor({ state: "visible" });

    // Severity pill colors & distinct phase left-border colors
    assert.match((await page.getByTestId(`board-card-${critTask.id}-priority`).getAttribute("class")) || "", /\bbg-danger\b/);
    assert.match((await page.getByTestId(`board-card-${highTask.id}-priority`).getAttribute("class")) || "", /\bbg-warning\b/);
    assert.match((await page.getByTestId(`board-card-${medTask.id}-priority`).getAttribute("class")) || "", /\bbg-primary\b/);
    assert.match((await page.getByTestId(`board-card-${lowTask.id}-priority`).getAttribute("class")) || "", /\bbg-secondary\b/);

    const phase1Color = await page.getByTestId(`board-card-${critTask.id}`).getAttribute("data-phase-color");
    const phase2Color = await page.getByTestId(`board-card-${lowTask.id}`).getAttribute("data-phase-color");
    assert.ok(phase1Color && phase2Color && phase1Color !== phase2Color, `expected distinct phase colors, got ${phase1Color} vs ${phase2Color}`);

    // Outline hover highlights matching board card cleanly
    await page.getByTestId(`outline-task-${critTask.id}`).hover();
    await page.locator(`[data-testid="board-card-${critTask.id}"].is-outline-linked`).waitFor({ state: "visible" });
    await repoBanner.hover();
    await page.waitForFunction((id) => !document.querySelector(`[data-testid="board-card-${id}"].is-outline-linked`), critTask.id);

    // Task detail panel: Task-as-Folder explorer + link badge + collapsible Comments & History
    await clickUntil(() => page.getByTestId(`board-card-${critTask.id}-title`).click(), page.getByTestId("task-detail-panel"));
    await clickUntil(() => page.getByTestId("task-subtasks-toggle").click(), page.getByTestId("task-explorer-tree"));
    await page.getByTestId("task-explorer-tree").getByText(`Nested Explorer Child ${stamp}`, { exact: true }).waitFor({ state: "visible" });
    const attText = (await page.getByTestId("task-subtasks-attachments-badge").innerText()).trim();
    assert.match(attText, /1 file/i);

    const subtaskInput = page.getByTestId("task-detail-add-subtask-input");
    await subtaskInput.fill(`Panel Child ${stamp}`);
    await page.getByTestId("task-detail-add-subtask-button").click();
    await page.getByTestId("task-explorer-tree").getByText(`Panel Child ${stamp}`, { exact: true }).waitFor({ state: "visible" });

    const commentsToggle = page.getByTestId("task-comments-toggle");
    const initialExpanded = await commentsToggle.getAttribute("aria-expanded");
    await commentsToggle.click();
    await page.waitForFunction(
      (prev) => document.querySelector('[data-testid="task-comments-toggle"]')?.getAttribute("aria-expanded") !== prev,
      initialExpanded,
    );
    await page.getByTestId("task-detail-close-button").click();
    await page.getByTestId("task-detail-panel").waitFor({ state: "hidden" });

    // Timeline / Story Points & Velocity view
    await clickUntil(() => page.getByTestId("rail-timeline-tab").click(), page.getByTestId("project-timeline-view"));
    assert.match((await page.getByTestId("velocity-kpi-points").innerText()).trim(), /\d+\s*\/\s*\d+/);
    assert.match((await page.getByTestId("velocity-kpi-remaining").innerText()).trim(), /\d+\s*pts/);

    // Calendar / Gantt view: working hours, US holidays toggle, add & delete time-off
    await clickUntil(() => page.getByTestId("rail-calendar-tab").click(), page.getByTestId("project-calendar-view"));
    await page.getByTestId("calendar-gantt-view").waitFor({ state: "visible" });
    const hoursVal = await page.getByTestId("calendar-working-hours-input").inputValue();
    assert.ok(Number(hoursVal) > 0, `expected positive working hours, got ${hoursVal}`);

    await clickUntil(() => page.getByTestId("calendar-add-timeoff-toggle").click(), page.getByTestId("calendar-timeoff-form"));
    await page.getByTestId("calendar-timeoff-title").fill(`E2E PTO ${stamp}`);
    await page.getByTestId("calendar-timeoff-start").fill("2026-12-22");
    await page.getByTestId("calendar-timeoff-end").fill("2026-12-22");
    await page.getByTestId("calendar-submit-timeoff-btn").click();
    const ptoChip = page.locator(".cal-chip-pto").filter({ hasText: `E2E PTO ${stamp}` });
    await ptoChip.waitFor({ state: "visible" });
    await ptoChip.locator('[data-testid^="calendar-delete-timeoff-"]').click();
    await ptoChip.waitFor({ state: "detached" });

    await page.getByTestId("calendar-mode-month").click();
    await page.getByTestId("calendar-month-view").waitFor({ state: "visible" });

    // Wiki / Docs tab shows seeded folder & expandable document
    await clickUntil(() => page.getByTestId("rail-docs-tab").click(), page.getByText(`Design Folder ${stamp}`, { exact: true }));
    await clickUntil(
      () => page.getByTestId("wiki-expand-all-button").click(),
      page.getByTestId("wiki-tree").getByText(`Architecture Overview ${stamp}`, { exact: true }),
    );

    assert.deepEqual(runtimeErrors, [], `Unexpected browser runtime/HTTP errors:\n${runtimeErrors.join("\n")}`);
  } finally {
    page.off("console", onConsole);
    page.off("pageerror", onPageError);
    page.off("response", onResponse);
    if (savedViewport) await page.setViewportSize(savedViewport).catch(() => {});
    await api("DELETE", `/api/projects/${project.id}`).catch(() => {});
  }
}
