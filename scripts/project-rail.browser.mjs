import assert from "node:assert/strict";
import { fileURLToPath } from "node:url";

const views = ["fleet", "board", "team-map", "timeline", "calendar", "docs", "comms", "files", "system-map"];
const desktopPanels = ["toggle-project-outline-rail", "toggle-project-header-menu-button"];
const mobilePanels = ["toggle-project-outline-button", "mobile-toggle-project-header-menu-button"];
const sizes = [[320, 568], [390, 844], [568, 320], [844, 390], [768, 1024], [991, 560], [992, 561], [991, 768], [992, 768], [1280, 800]];
const artifact = name => fileURLToPath(new URL(`../ui-e2e-artifacts/project-rail/${name}.png`, import.meta.url));

// Playwright's click() can scroll a clipped button into view. Check the actual painted
// area and hit targets before the test has a chance to move anything.
async function checkRail(page, state) {
  const result = await page.getByTestId("project-left-rail").evaluate(rail => {
    const buttons = [...rail.querySelectorAll("button")].filter(button => button.getClientRects().length);
    const failures = [];
    const bounds = rail.getBoundingClientRect();
    for (const button of buttons) {
      const rect = button.getBoundingClientRect();
      const label = button.querySelector(".project-rail-label");
      const target = document.elementFromPoint(rect.x + rect.width / 2, rect.y + rect.height / 2);
      if (!button.checkVisibility({ checkOpacity: true, checkVisibilityCSS: true }) ||
          rect.width < 44 || rect.height < 44 || !button.contains(target) || button.disabled || button.tabIndex < 0 ||
          rect.left < 0 || rect.top < Math.max(0, bounds.top) - 0.5 ||
          rect.right > innerWidth || rect.bottom > Math.min(innerHeight, bounds.bottom) + 0.5 ||
          !label?.innerText.trim() || !label.getClientRects().length) {
        failures.push(button.dataset.testid);
      }
    }
    return { failures, ids: buttons.map(button => button.dataset.testid), overflow: document.documentElement.scrollWidth > innerWidth };
  });
  const controls = page.viewportSize().width < 992 ? mobilePanels : desktopPanels;
  assert.deepEqual(result.ids, [...controls, ...views.map(view => `rail-${view}-tab`)],
    `${state}: missing, reordered or duplicate actions`);
  assert.deepEqual(result.failures, [], `${state}: hidden, clipped or obstructed buttons: ${result.failures}`);
  assert.ok(!result.overflow, `${state}: page-wide horizontal overflow`);
}

export async function verifyProjectRail(browser, baseUrl, api) {
  const { default: AxeBuilder } = await import("@axe-core/playwright");
  const context = await browser.newContext({ viewport: { width: 320, height: 568 } });
  const page = await context.newPage();
  page.setDefaultTimeout(15000);
  const errors = [];
  page.on("pageerror", error => errors.push(error.message));
  const ready = () => page.locator('.project-shell[data-sidebar-hydrated="true"]').waitFor();
  const rail = page.getByTestId("project-left-rail");
  const fleet = rail.getByRole("button", { name: "Fleet dashboard", exact: true });
  const verifyFleet = async state => {
    await page.waitForURL(url => url.searchParams.get("view") === "fleet");
    await page.getByTestId("fleet-dashboard").waitFor();
    assert.equal(await fleet.getAttribute("aria-pressed"), "true", state);
    assert.equal(await rail.locator('[aria-pressed="true"]').count(), 1, state);
    for (const id of ["kanban-board", "team-map", "project-repo-banner", "project-velocity-banner"]) {
      assert.equal(await page.getByTestId(id).count(), 0, `${state}: unexpected ${id} in Fleet`);
    }
    await checkRail(page, state);
  };
  const shot = name => rail.screenshot({ path: artifact(name), animations: "disabled" });
  const panel = async (id, open) => {
    await rail.locator(`button[aria-controls="${id}"][aria-expanded="${open}"]:visible`).waitFor();
    await page.locator(open ? `#${id}:not([inert])` : `#${id}[inert]`).waitFor({ state: open ? "visible" : "attached" });
    await page.locator(`#${id}`).waitFor({ state: open ? "visible" : "hidden" });
  };
  const openRequests = async () => {
    await page.getByTestId("fleet-step-2").click();
    await page.getByTestId("fleet-requests").click();
    await panel("project-header-menu", true);
    assert.equal(await page.getByTestId("request-workspace").count(), 1);
    await page.locator('#project-header-menu [data-testid="request-workspace"][open] > summary:focus').waitFor();
  };

  let project;
  try {
    project = await api("POST", "/api/projects", { name: "Project rail regression" });
    await page.goto(`${baseUrl}/project/${project.id}`);
    await ready();
    for (const [width, height] of sizes) {
      await page.setViewportSize({ width, height });
      const size = `${width}x${height}`;
      await checkRail(page, size);
      await panel("project-outline", width >= 992);
      await panel("project-header-menu", false);
      await page.evaluate(() => document.fonts.ready.then(() => true));
      const before = await shot(size);
      if (width === 390 || width === 1280) {
        await page.reload();
        await ready();
        await panel("project-outline", width >= 992);
        await checkRail(page, `${size} reload`);
        assert.ok(before.equals(await shot(`${size}-reload`)), `${size}: rail changed visually on reload`);
        const audit = await new AxeBuilder({ page }).include('[data-testid="project-left-rail"]')
          .withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa"]).analyze();
        assert.deepEqual(audit.violations.map(v => [v.id, v.nodes.map(n => n.failureSummary)]), [], size);
      }
    }

    await rail.getByTestId(desktopPanels[0]).click();
    await panel("project-outline", false);
    await page.reload();
    await ready();
    await panel("project-outline", false);
    await checkRail(page, "desktop collapsed and reloaded");

    await rail.getByTestId(desktopPanels[1]).press("Enter");
    await panel("project-header-menu", true);
    await checkRail(page, "desktop menu open");
    await rail.getByTestId(desktopPanels[1]).press("Space");
    await panel("project-header-menu", false);
    await fleet.press("Enter");
    await verifyFleet("desktop Fleet");
    await page.reload();
    await ready();
    await verifyFleet("Fleet direct entry");
    await openRequests();
    await rail.getByTestId(desktopPanels[1]).click();
    await panel("project-header-menu", false);
    await rail.getByTestId("rail-team-map-tab").press("Enter");
    await page.getByTestId("team-map").waitFor();
    await checkRail(page, "desktop Team Map");
    await rail.getByTestId("rail-board-tab").click();
    await page.getByTestId("kanban-board").waitFor();

    await page.setViewportSize({ width: 390, height: 844 });
    const outline = rail.getByTestId(mobilePanels[0]);
    const menu = rail.getByTestId(mobilePanels[1]);
    await page.getByTestId("skip-to-board-search").press("Enter");
    await panel("project-header-menu", true);
    await page.locator("#board-filter-search:focus").waitFor();
    await checkRail(page, "mobile filters open");
    await outline.click();
    await panel("project-outline", true);
    await panel("project-header-menu", false);
    await checkRail(page, "mobile outline open");
    await menu.click();
    await panel("project-header-menu", true);
    await panel("project-outline", false);
    await menu.press("Space");
    await panel("project-header-menu", false);
    await outline.click();
    await panel("project-outline", true);
    await rail.getByTestId("rail-board-tab").click();
    await panel("project-outline", false);
    await checkRail(page, "current Board tab closes drawer");
    await menu.click();
    await panel("project-header-menu", true);
    await page.getByTestId("project-view-fleet-tab").click();
    await panel("project-header-menu", false);
    await verifyFleet("Fleet from menu");
    await openRequests();
    await page.getByRole("button", { name: "New request", exact: true }).click();
    await page.locator("#request-title").fill("Keep this unsaved draft");
    await menu.click();
    await panel("project-header-menu", false);
    await rail.getByTestId("rail-board-tab").click();
    await page.getByTestId("kanban-board").waitFor();
    await fleet.click();
    await openRequests();
    assert.equal(await page.locator("#request-title").inputValue(), "Keep this unsaved draft");
    await rail.getByTestId("rail-board-tab").click();
    await page.getByTestId("kanban-board").waitFor();
    await menu.click();
    await panel("project-header-menu", true);
    await menu.focus();

    // Navigate each view, then return to the Board. Check real keyboard order and routing.
    for (const view of [...views, "board"]) {
      const tab = rail.getByTestId(`rail-${view}-tab`);
      if (view === "fleet") {
        await page.keyboard.press("Tab");
        assert.ok(await tab.evaluate(el => el === document.activeElement), "Menu → Fleet tab order");
        await page.keyboard.press("Enter");
        await verifyFleet("mobile Fleet");
        await page.keyboard.press("Tab");
        assert.ok(await rail.getByTestId("rail-board-tab").evaluate(el => el === document.activeElement),
          "Fleet → Board tab order");
        await page.keyboard.press("Tab");
        assert.ok(await rail.getByTestId("rail-team-map-tab").evaluate(el => el === document.activeElement),
          "Board → Team tab order");
      } else {
        await tab.click();
      }
      await page.waitForURL(url => (url.searchParams.get("view") ?? "board") === view);
      await rail.locator(`[data-testid="rail-${view}-tab"][aria-pressed="true"]`).waitFor();
      await panel("project-header-menu", false);
      await checkRail(page, `mobile ${view}`);
    }
    await page.setViewportSize({ width: 1280, height: 800 });
    await panel("project-outline", false);
    await panel("project-header-menu", false);
    await checkRail(page, "desktop panel preferences after mobile navigation");

    // The board filter shortcut and task details also open drawers. Neither
    // action should persist a mobile choice over the two closed desktop panels.
    const feature = await api("POST", `/api/projects/${project.id}/features`, { name: "Rail shortcuts" });
    const task = await api("POST", `/api/features/${feature.id}/tasks`, { name: "Drawer target" });
    const savedPanels = () => page.evaluate(() => window.KanbanFlow.getProjectSidebarState());
    const closed = { outlineCollapsed: true, headerMenuOpen: false };
    assert.deepEqual(await savedPanels(), closed);
    await page.setViewportSize({ width: 390, height: 844 });
    await page.goto(`${baseUrl}/project/${project.id}`);
    await ready();
    await menu.click();
    await panel("project-header-menu", true);
    await page.getByTestId("board-filter-search").fill("Drawer");
    await page.waitForURL(url => url.searchParams.get("q") === "Drawer");
    assert.match(await page.locator("#mobile-filter-count").textContent(), /^\s*1\s+matching tasks\s*$/);
    await menu.click();
    await panel("project-header-menu", false);
    await page.getByTestId("board-header-open-filters").click();
    await panel("project-header-menu", true);
    await panel("project-outline", false);
    await page.getByTestId("close-project-header-menu-button").click();
    await panel("project-header-menu", false);
    await page.getByTestId("board-header-clear-filters").click();
    await page.waitForURL(url => !url.searchParams.has("q"));
    const afterFilters = await savedPanels();

    await page.getByTestId(`board-card-${task.id}-title`).click();
    await page.getByTestId("task-detail-show-in-outline-button").click();
    await panel("project-outline", true);
    await panel("project-header-menu", false);
    await page.locator("#project-outline .outline-item.is-selected").filter({ hasText: task.name }).waitFor();
    await page.getByTestId("close-project-outline-button").click();
    await panel("project-outline", false);
    assert.deepEqual({ afterFilters, afterReveal: await savedPanels() },
      { afterFilters: closed, afterReveal: closed }, "Mobile shortcuts must preserve desktop preferences");
    await page.setViewportSize({ width: 1280, height: 800 });
    await page.reload();
    await ready();
    await panel("project-outline", false);
    await panel("project-header-menu", false);

    // The panels' own close buttons must dismiss drawers without collapsing
    // the saved desktop panels, including after crossing the breakpoint.
    await rail.getByTestId(desktopPanels[0]).click();
    await panel("project-outline", true);
    await rail.getByTestId(desktopPanels[1]).click();
    await panel("project-header-menu", true);
    await page.setViewportSize({ width: 390, height: 844 });
    await outline.click();
    await panel("project-outline", true);
    await page.getByTestId("close-project-outline-button").click();
    await panel("project-outline", false);
    await menu.click();
    await panel("project-header-menu", true);
    await page.getByTestId("close-project-header-menu-button").click();
    await panel("project-header-menu", false);
    await page.setViewportSize({ width: 1280, height: 800 });
    await page.reload();
    await ready();
    await panel("project-outline", true);
    await panel("project-header-menu", true);
    await checkRail(page, "both desktop panels restored after closing drawers");
    assert.deepEqual(errors, []);
  } catch (error) {
    await page.screenshot({ path: artifact("failure") }).catch(() => {});
    throw error;
  } finally {
    await context.close();
    if (project) await api("DELETE", `/api/projects/${project.id}`);
  }
}
