import assert from "node:assert/strict";

export async function verifyProjectRail(page) {
  const rail = page.getByTestId("project-left-rail");
  const named = name => rail.getByRole("button", { name, exact: true });
  const outline = named(/^(Show|Hide) project outline$/);
  const menu = named(/^(Show|Hide) workspace menu and filters$/);
  // Start away from Board so every activation must change the rendered view.
  const views = [
    ["Fleet dashboard", "fleet-dashboard"],
    ["GSD control center · Team Map", "team-map"],
    ["Timeline and velocity", "project-timeline-view"],
    ["Project schedule calendar", "project-calendar-view"],
    [/^(?:Documentation|Docs) \(\d+\)$/, "project-docs-wiki"],
    [/^(?:Communication|Comms \(Communication\))$/, "comms-view"],
    ["Files", "files-view"],
    ["System Map", "project-system-map-view"],
    ["Board view", "kanban-board"],
  ];

  async function checkButtons() {
    const { width, height } = page.viewportSize();
    const size = `${width}×${height}`;
    const buttons = await rail.locator("button:visible").evaluateAll(elements => elements.map(button => {
      const { x, y, width, height, right, bottom } = button.getBoundingClientRect();
      const bounds = button.closest("aside").getBoundingClientRect();
      return {
        id: button.dataset.testid, x, width, height,
        inside: x >= Math.max(0, bounds.left) && y >= Math.max(0, bounds.top) &&
          right <= Math.min(innerWidth, bounds.right) && bottom <= Math.min(innerHeight, bounds.bottom),
        // Probe one pixel inside the middle of each edge. The center alone
        // misses partial overlap, and the rounded corners are outside the target.
        hit: [[x + width / 2, y + height / 2], [x + 1, y + height / 2],
          [right - 1, y + height / 2], [x + width / 2, y + 1], [x + width / 2, bottom - 1]]
          .every(([px, py]) => button.contains(document.elementFromPoint(px, py))),
      };
    }));
    assert.equal(buttons.length, views.length + 2, `${size} expected two panel toggles and nine views`);
    for (const button of buttons) {
      const target = `${size} ${button.id}`;
      assert.ok(button.width >= 44 && button.height >= 44, `${target} smaller than 44×44`);
      assert.ok(button.inside && button.hit, `${target} clipped or covered`);
    }
    assert.equal(new Set(buttons.map(b => b.x)).size, height <= 560 ? 2 : 1, `${size} rail columns`);
    for (const control of [outline, menu, ...views.map(([name]) => named(name))]) {
      assert.ok(await control.isVisible(), `${size} missing ${control}`);
    }
  }

  async function checkPanels(outlineOpen, menuOpen) {
    await page.getByTestId("project-outline").waitFor({ state: outlineOpen ? "visible" : "hidden" });
    await page.getByTestId("project-header-menu").waitFor({ state: menuOpen ? "visible" : "hidden" });
    assert.equal(await outline.getAttribute("aria-expanded"), String(outlineOpen));
    assert.equal(await menu.getAttribute("aria-expanded"), String(menuOpen));
    await checkButtons();
  }

  async function reload() {
    await page.reload();
    await page.locator('.project-shell[data-sidebar-hydrated="true"]').waitFor();
  }

  async function keyboard(button) {
    await button.focus();
    await page.keyboard.press("Shift+Tab");
    await page.keyboard.press("Tab");
    assert.ok(await button.evaluate(el => el === document.activeElement), `Cannot tab to ${button}`);
    await page.keyboard.press("Enter");
  }

  async function visitViews(activate) {
    for (const [name, destination] of views) {
      const button = named(name);
      await activate(button);
      await page.getByTestId(destination).waitFor({ state: "visible" });
      assert.equal(await button.getAttribute("aria-pressed"), "true", `Expected ${name}`);
      assert.equal(await rail.locator('[aria-pressed="true"]').count(), 1);
    }
  }

  const savedViewport = page.viewportSize();
  try {
    for (const [width, height] of [[320, 568], [390, 844], [844, 390], [991, 720], [992, 720], [1440, 900]]) {
      await page.setViewportSize({ width, height });
      await checkButtons();
    }

    // Save the opposite of the desktop defaults. Mobile drawers must neither
    // inherit nor overwrite these preferences, including across a reload.
    for (const width of [992, 991]) {
      const desktop = width === 992;
      await page.setViewportSize({ width, height: 561 });
      await checkPanels(desktop, false);
      if (!desktop) {
        await outline.click();
        await checkPanels(true, false);
      }
      await page.setViewportSize({ width, height: 560 });
      await checkPanels(true, false);
      if (desktop) {
        await outline.click();
        await checkPanels(false, false);
      }
      await menu.click();
      await checkPanels(false, true);
      await page.setViewportSize({ width, height: 561 });
      await checkPanels(false, true);
      await reload();
      await checkPanels(false, desktop);
      await visitViews(button => button.click());

      await page.setViewportSize({ width, height: 560 });
      await checkPanels(false, desktop);
      if (desktop) {
        await keyboard(menu);
        await checkPanels(false, false);
      }
      await keyboard(outline);
      await checkPanels(true, false);
      if (desktop) {
        await keyboard(outline);
        await checkPanels(false, false);
      }
      await keyboard(menu);
      await checkPanels(false, true);
      await visitViews(keyboard);
      await checkPanels(false, desktop);
    }

    // Cross to desktop with the opposite drawers showing. The saved menu
    // must win both immediately and when a new circuit hydrates after reload.
    await outline.click();
    await checkPanels(true, false);
    await page.setViewportSize({ width: 992, height: 561 });
    await checkPanels(false, true);
    await reload();
    await checkPanels(false, true);
    await menu.click();
    await checkPanels(false, false);
    await outline.click();
    await checkPanels(true, false);

    // Selecting an already-active mobile view must also close the drawer.
    await page.setViewportSize({ width: 390, height: 844 });
    await outline.click();
    await checkPanels(true, false);
    await menu.click();
    await checkPanels(false, true);
    await named("GSD control center · Team Map").click();
    await page.getByTestId("team-map").waitFor();
    await checkPanels(false, false);
    await outline.click();
    await checkPanels(true, false);
    await named("GSD control center · Team Map").click();
    await checkPanels(false, false);
    await named("Board view").click();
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
