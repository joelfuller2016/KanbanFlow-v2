#!/usr/bin/env node
import assert from "node:assert/strict";
import { spawn, execSync } from "node:child_process";
import { existsSync, mkdirSync, mkdtempSync, rmSync } from "node:fs";
import net from "node:net";
import os from "node:os";
import path from "node:path";
import { fileURLToPath } from "node:url";

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

function getFreePort() {
  return new Promise((resolve, reject) => {
    const srv = net.createServer();
    srv.unref();
    srv.on("error", reject);
    srv.listen(0, "127.0.0.1", () => {
      const addr = srv.address();
      const port = typeof addr === "object" && addr ? addr.port : 0;
      srv.close((err) => (err ? reject(err) : resolve(port)));
    });
  });
}

async function defaultClickUntil(opener, expected, attempts = 6) {
  for (let i = 0; i < attempts; i++) {
    if (await expected.isVisible().catch(() => false)) return;
    try { await opener(); } catch { /* wait for Blazor circuit */ }
    try { await expected.waitFor({ state: "visible", timeout: 2500 }); return; }
    catch { await sleep(400); }
  }
  if (await expected.isVisible().catch(() => false)) return;
  await opener();
  await expected.waitFor({ state: "visible", timeout: 5000 });
}

export async function verifyHomeCompanyCards(page, api, clickUntil = defaultClickUntil, screenshotDir = null) {
  const stamp = Date.now();
  const origin = new URL(page.url()).origin;
  const initialViewport = page.viewportSize();
  const initialTheme = await page.evaluate(() => document.documentElement.getAttribute("data-bs-theme")).catch(() => null);
  const createdIds = [];
  const runtimeErrors = [];

  const isDotnetHotReloadProbe = (url) =>
    typeof url === "string" && url.includes("/_framework/dotnet-browser-tools/hot-reload-settings.json");

  const onConsole = (msg) => {
    if (msg.type() !== "error") return;
    if (isDotnetHotReloadProbe(msg.location()?.url)) return;
    runtimeErrors.push(`console.error: ${msg.text()}`);
  };
  const onPageError = (err) => runtimeErrors.push(`pageerror: ${err?.message || err}`);
  const onResponse = (res) => {
    if (res.status() === 404 && isDotnetHotReloadProbe(res.url())) return;
    if (res.status() >= 400) {
      runtimeErrors.push(`http ${res.status()}: ${res.request().method()} ${res.url()}`);
    }
  };

  page.on("console", onConsole);
  page.on("pageerror", onPageError);
  page.on("response", onResponse);

  async function saveShot(name) {
    if (!screenshotDir) return;
    mkdirSync(screenshotDir, { recursive: true });
    await page.screenshot({ path: path.join(screenshotDir, name), fullPage: true });
  }

  // Organizations this run creates (KF-44) are removed afterwards; ones that existed are kept.
  let organizationIdsBefore = null;

  try {
    organizationIdsBefore = new Set((await api("GET", "/api/organizations")).map((o) => o.id));
    const brewA = await api("POST", "/api/projects", {
      name: `BrewTopia Payroll Core ${stamp}`,
      company: "BrewTopia",
      description: "Core payroll integration engine syncing Paylocity and Genius time clocks across all store groups.",
      repositoryName: "joelfuller2016/brewtopia-payroll",
      repositoryUrl: "https://github.com/joelfuller2016/brewtopia-payroll",
    });
    createdIds.push(brewA.id);
    const featA = await api("POST", `/api/projects/${brewA.id}/features`, { name: "Phase A: Cutover" });
    const tDone = await api("POST", `/api/features/${featA.id}/tasks`, { name: `Verify store mapping ${stamp}`, status: "Done" });
    const tCrit = await api("POST", `/api/features/${featA.id}/tasks`, { name: `Approve TEST batch ${stamp}`, status: "Todo", priority: "Critical" });
    const tInProg = await api("POST", `/api/features/${featA.id}/tasks`, { name: `Run dry-run sync ${stamp}`, status: "InProgress", priority: "High" });
    await api("POST", `/api/tasks/${tInProg.id}/claim`, { actor: "Joel Fuller" });
    assert.ok(tDone.id && tCrit.id);

    const brewB = await api("POST", "/api/projects", {
      name: `BrewTopia Fleet View ${stamp}`,
      company: "brewtopia",
      description: "Fleet orchestration dashboard and queue monitor.",
    });
    createdIds.push(brewB.id);

    const brewC = await api("POST", "/api/projects", {
      name: `BrewTopia Quick Config Target ${stamp}`,
      company: "BrewTopia",
    });
    createdIds.push(brewC.id);

    const sbeSolo = await api("POST", "/api/projects", {
      name: `SBE Public Website Modernization ${stamp}`,
      company: "SBE",
      description: "Sitefinity 15.4 CMS + .NET 10 Renderer rollout.",
      repositoryName: "sbe/public-website",
      repositoryUrl: "https://github.com/sbe/public-website",
    });
    createdIds.push(sbeSolo.id);
    const featSbe = await api("POST", `/api/projects/${sbeSolo.id}/features`, { name: "Phase 1" });
    await api("POST", `/api/features/${featSbe.id}/tasks`, { name: `Configure Front Door WAF ${stamp}`, status: "Todo", priority: "High" });

    const unassignedProj = await api("POST", "/api/projects", {
      name: `Personal Scratchpad ${stamp}`,
    });
    createdIds.push(unassignedProj.id);

    const waitForHomeHydrated = async () => {
      await page.locator('[data-testid="home-toolbar"][data-portfolio-hydrated="true"]').waitFor({ state: "attached" });
    };

    // Ensure fresh localStorage state
    await page.setViewportSize({ width: 1440, height: 900 });
    await page.goto(`${origin}/`);
    await page.evaluate(() => window.localStorage.removeItem("kanbanflow.homePortfolioState.v1"));
    await page.reload();
    await waitForHomeHydrated();
    await page.locator(`[data-testid="project-card"][data-project-id="${brewA.id}"]`).waitFor({ state: "visible" });

    // Wait for Blazor circuit so interactive buttons work reliably
    await page.waitForFunction(() => Boolean(window.KanbanFlow?.getHomePortfolioState));

    // 1. Organization sections: alphabetical order with "No organization" last, the words the
    //    Organization dropdown uses for a project with none (KF-44).
    const sectionKeys = await page.evaluate(() =>
      [...document.querySelectorAll('[data-testid="company-section"]')].map((el) => ({
        key: el.getAttribute("data-company") ?? "",
        title: el.querySelector(".kf-company-title")?.textContent?.trim() ?? "",
      }))
    );
    const titles = sectionKeys.map((s) => s.title);
    const brewIdx = titles.indexOf("BrewTopia");
    const sbeIdx = titles.indexOf("SBE");
    const unIdx = titles.indexOf("No organization");
    assert.ok(brewIdx >= 0 && sbeIdx > brewIdx && unIdx > sbeIdx,
      `Expected alphabetical organization order BrewTopia -> SBE -> No organization, got: ${JSON.stringify(titles)}`);
    assert.ok(!titles.includes("Unassigned"), `Expected no "Unassigned" section, got: ${JSON.stringify(titles)}`);
    const noOrganizationPill = await page.locator('[data-testid="company-filter-bar"] [data-company="__unassigned__"]').innerText();
    assert.match(noOrganizationPill, /^No organization\s*\d+$/, `Expected the "No organization" filter pill, got: ${JSON.stringify(noOrganizationPill)}`);

    // 2. Strict uniform card sizes across rich, sparse, 3-card group, and 1-card group at 1440x900
    const geometry = await page.evaluate(() => {
      const cards = [...document.querySelectorAll('[data-testid="project-card"]')];
      return cards.map((card) => {
        const cr = card.getBoundingClientRect();
        const openBtn = [...card.querySelectorAll("button")].find((b) => b.textContent?.trim() === "Open");
        const br = openBtn?.getBoundingClientRect();
        return {
          id: Number(card.getAttribute("data-project-id")),
          company: card.getAttribute("data-company"),
          width: cr.width,
          height: cr.height,
          top: cr.top,
          bottom: cr.bottom,
          openBottomOffset: br ? cr.bottom - br.bottom : null,
        };
      });
    });

    assert.ok(geometry.length >= 5, `Expected at least 5 visible cards, got ${geometry.length}`);
    const widths = geometry.map((g) => g.width);
    const heights = geometry.map((g) => g.height);
    const offsets = geometry.map((g) => g.openBottomOffset).filter((v) => v !== null);
    assert.ok(Math.max(...widths) - Math.min(...widths) <= 1.5,
      `Card widths are not uniform: ${JSON.stringify(geometry)}`);
    assert.ok(Math.max(...heights) - Math.min(...heights) <= 1.5,
      `Card heights are not uniform: ${JSON.stringify(geometry)}`);
    assert.ok(Math.max(...offsets) - Math.min(...offsets) <= 1.5,
      `Open button bottom alignments drifted: ${JSON.stringify(offsets)}`);

    await saveShot("home-desktop-light.png");

    // 3. Dark theme screenshot & computed contrast/background check (allow 120ms CSS transition to settle)
    await page.evaluate(() => document.documentElement.setAttribute("data-bs-theme", "dark"));
    await page.waitForTimeout(250);
    const darkPalette = await page.evaluate(() => {
      const pill = document.querySelector('.kf-company-pill:not(.is-active)');
      const next = document.querySelector('.kf-next-task');
      const cfgBtn = document.querySelector('[data-testid="project-card-config-toggle"]');
      return {
        pillBg: pill ? getComputedStyle(pill).backgroundColor : null,
        nextBg: next ? getComputedStyle(next).backgroundColor : null,
        cfgColor: cfgBtn ? getComputedStyle(cfgBtn).color : null,
      };
    });
    assert.notEqual(darkPalette.pillBg, "rgb(255, 255, 255)", `Pill background stayed white in dark mode: ${JSON.stringify(darkPalette)}`);
    assert.notEqual(darkPalette.nextBg, "rgb(248, 249, 250)", `Next task background stayed light in dark mode: ${JSON.stringify(darkPalette)}`);
    await saveShot("home-desktop-dark.png");
    await page.evaluate(() => document.documentElement.setAttribute("data-bs-theme", "light"));
    await page.waitForTimeout(250);

    // 4. Dropdown menu is NOT clipped by card bounds
    const brewACard = page.locator(`[data-testid="project-card"][data-project-id="${brewA.id}"]`);
    const menuToggle = brewACard.getByTestId("project-card-menu-toggle");
    const menu = brewACard.getByTestId("project-card-menu");
    await clickUntil(() => menuToggle.click(), menu);
    const menuBox = await menu.boundingBox();
    const cardBox = await brewACard.boundingBox();
    assert.ok(menuBox && cardBox && menuBox.height >= 40, `Dropdown menu box invalid: ${JSON.stringify(menuBox)}`);
    // Close dropdown via Escape
    await page.keyboard.press("Escape");

    // 5. Collapse company section persists across reload
    const sbeSection = page.locator('[data-testid="company-section"][data-company="SBE"]');
    const sbeToggle = sbeSection.getByTestId("company-section-toggle");
    await clickUntil(
      () => sbeToggle.click(),
      page.locator('[data-testid="company-section"][data-company="SBE"] [data-testid="company-section-toggle"][aria-expanded="false"]'),
    );
    await page.waitForFunction(() => {
      const raw = window.localStorage.getItem("kanbanflow.homePortfolioState.v1");
      return Boolean(raw && JSON.parse(raw).collapsedCompanies?.includes("SBE"));
    });
    await page.reload();
    await waitForHomeHydrated();
    await page.locator('[data-testid="company-section"][data-company="SBE"]').waitFor({ state: "visible" });
    assert.equal(await sbeToggle.getAttribute("aria-expanded"), "false", "SBE collapsed state did not survive reload");
    await clickUntil(
      () => sbeToggle.click(),
      page.locator('[data-testid="company-section"][data-company="SBE"] [data-testid="company-section-toggle"][aria-expanded="true"]'),
    );

    // 6. Company filter pills & search
    const sbePill = page.locator('[data-testid="company-filter-pill"][data-company="SBE"]');
    await sbePill.click();
    await page.waitForFunction(() => document.querySelectorAll('[data-testid="company-section"]').length === 0);
    const filteredCards = await page.locator('[data-testid="project-card"]').count();
    assert.equal(filteredCards, 1, `Expected 1 card when filtering by SBE, got ${filteredCards}`);
    assert.equal((await page.getByTestId("project-card-company").innerText()).trim(), "SBE");

    await page.locator('[data-testid="company-filter-pill"][data-company="__all__"]').click();
    await page.locator('[data-testid="company-section"][data-company="SBE"]').waitFor({ state: "visible" });

    // 6b. KF-44: with the SBE filter on, New Project starts in SBE; the dropdown lists the
    // organizations, and the saved project joins SBE.
    const sbeOrg = (await api("GET", "/api/organizations")).find((o) => o.name === "SBE");
    assert.ok(sbeOrg, "The SBE organization was not created from the company field");
    await sbePill.click();
    await page.waitForFunction(() => document.querySelectorAll('[data-testid="company-section"]').length === 0);
    const orgSelect = page.getByTestId("project-modal-organization");
    await clickUntil(() => page.getByRole("button", { name: "New Project" }).first().click(), orgSelect);
    assert.equal(await orgSelect.inputValue(), String(sbeOrg.id), "New Project did not start in the filtered organization");
    const optionTexts = (await orgSelect.locator("option").allInnerTexts()).map((t) => t.trim());
    assert.ok(optionTexts.includes("BrewTopia") && optionTexts.includes("SBE") && optionTexts.includes("No organization"),
      `Unexpected organization options: ${JSON.stringify(optionTexts)}`);
    const dropdownProjectName = `SBE Dropdown Project ${stamp}`;
    await page.locator("#project-name").fill(dropdownProjectName);
    await page.locator('.modal-footer button[type="submit"]').click();
    await orgSelect.waitFor({ state: "detached" });
    const createdViaDropdown = (await api("GET", `/api/projects?organizationId=${sbeOrg.id}`))
      .find((p) => p.name === dropdownProjectName);
    assert.ok(createdViaDropdown, "The project saved from the dropdown is not in SBE");
    createdIds.push(createdViaDropdown.id);
    assert.equal(createdViaDropdown.organizationName, "SBE");
    await page.locator('[data-testid="company-filter-pill"][data-company="__all__"]').click();
    await page.locator('[data-testid="company-section"][data-company="SBE"]').waitFor({ state: "visible" });

    // Grouped / All toggle persists across reload
    const groupToggle = page.getByTestId("home-group-toggle");
    await groupToggle.click();
    await page.waitForFunction(() => document.querySelectorAll('[data-testid="company-section"]').length === 0);
    await page.waitForFunction(() => {
      const raw = window.localStorage.getItem("kanbanflow.homePortfolioState.v1");
      return Boolean(raw && JSON.parse(raw).groupByCompany === false);
    });
    await page.reload();
    await waitForHomeHydrated();
    await page.locator(`[data-testid="project-card"][data-project-id="${brewA.id}"]`).waitFor({ state: "visible" });
    assert.equal(await page.locator('[data-testid="company-section"]').count(), 0, "Flat mode did not survive reload");
    await groupToggle.click();
    await page.locator('[data-testid="company-section"][data-company="BrewTopia"]').waitFor({ state: "visible" });

    // Search filter + empty state + clear filters
    const search = page.getByTestId("home-project-search");
    await search.fill("no-such-company-or-project-xyz");
    await page.getByTestId("home-filter-empty").waitFor({ state: "visible" });
    await page.getByTestId("home-clear-filters").click();
    await page.locator(`[data-testid="project-card"][data-project-id="${brewC.id}"]`).waitFor({ state: "visible" });

    // 7. Inline Quick-Configuration panel on Brew C
    const brewCCard = page.locator(`[data-testid="project-card"][data-project-id="${brewC.id}"]`);
    const beforeBox = await brewCCard.boundingBox();
    assert.ok(beforeBox);

    const cfgBtn = brewCCard.getByTestId("project-card-config-toggle");
    const cfgOverlay = brewCCard.getByTestId("project-card-config");
    await clickUntil(() => cfgBtn.click(), cfgOverlay);

    const duringBox = await brewCCard.boundingBox();
    assert.ok(duringBox);
    assert.ok(Math.abs(duringBox.width - beforeBox.width) <= 1, "Quick-config changed card width");
    assert.ok(Math.abs(duringBox.height - beforeBox.height) <= 1, "Quick-config changed card height");

    await saveShot("home-quick-config.png");

    // Underlying card body is inert while quick-config dialog is open
    assert.equal(await brewCCard.locator(".kf-project-card-body").getAttribute("inert"), "", "Card body should be inert behind quick-config overlay");

    // Validation errors keep overlay open (invalid URL + tiny velocity rounding to 0)
    await cfgOverlay.getByTestId("card-config-velocity").fill("0.004");
    await cfgOverlay.getByTestId("card-config-save").click();
    await cfgOverlay.getByTestId("card-config-error").waitFor({ state: "visible" });
    await cfgOverlay.getByTestId("card-config-velocity").fill("");

    await cfgOverlay.getByTestId("card-config-repo-url").fill("javascript:alert(1)");
    await cfgOverlay.getByTestId("card-config-save").click();
    await cfgOverlay.getByTestId("card-config-error").waitFor({ state: "visible" });
    assert.ok(await cfgOverlay.isVisible(), "Quick-config closed on validation error");

    // Valid quick-config edit -> moves card to a new Heystack organization & persists (KF-44:
    // the organization is chosen from a dropdown; "New organization…" names a new one)
    await cfgOverlay.getByTestId("card-config-organization").selectOption("new");
    await cfgOverlay.getByTestId("card-config-organization-new-name").fill("Heystack");
    await cfgOverlay.getByTestId("card-config-repo-name").fill("joelfuller2016/brew-c");
    await cfgOverlay.getByTestId("card-config-repo-url").fill("https://github.com/joelfuller2016/brew-c");
    await cfgOverlay.getByTestId("card-config-velocity").fill("15.5");
    await cfgOverlay.getByTestId("card-config-weekends").check();
    await cfgOverlay.getByTestId("card-config-holidays").uncheck();
    await cfgOverlay.getByTestId("card-config-save").click();
    await cfgOverlay.waitFor({ state: "detached" });

    const persisted = await api("GET", `/api/projects/${brewC.id}`);
    assert.equal(persisted.company, "Heystack");
    assert.equal(persisted.organizationName, "Heystack");
    const heystackOrg = (await api("GET", "/api/organizations")).find((o) => o.name === "Heystack");
    assert.ok(heystackOrg, "Quick-config did not create the Heystack organization");
    assert.equal(persisted.organizationId, heystackOrg.id);
    assert.equal(persisted.repositoryName, "joelfuller2016/brew-c");
    assert.equal(persisted.repositoryUrl, "https://github.com/joelfuller2016/brew-c");
    assert.equal(persisted.targetVelocityPointsPerDay, 15.5);
    assert.equal(persisted.includeWeekendsInForecast, true);
    assert.equal(persisted.excludeUsHolidaysInForecast, false);

    // Card should now sit inside Heystack company section across reload
    await page.reload();
    await waitForHomeHydrated();
    const heystackCard = page.locator(`[data-testid="company-section"][data-company="Heystack"] [data-testid="project-card"][data-project-id="${brewC.id}"]`);
    await heystackCard.waitFor({ state: "visible" });

    // Partial save integrity: concurrent REST change to RepositoryName is NOT overwritten by a Company-only save
    const heystackOverlay = heystackCard.getByTestId("project-card-config");
    await clickUntil(() => heystackCard.getByTestId("project-card-config-toggle").click(), heystackOverlay);
    await api("PUT", `/api/projects/${brewC.id}`, { repositoryName: "joelfuller2016/brew-c-concurrent" });
    await heystackOverlay.getByTestId("card-config-organization").selectOption("new");
    await heystackOverlay.getByTestId("card-config-organization-new-name").fill("Heystack Labs");
    await heystackOverlay.getByTestId("card-config-save").click();
    await heystackOverlay.waitFor({ state: "detached" });
    const afterConcurrent = await api("GET", `/api/projects/${brewC.id}`);
    assert.equal(afterConcurrent.company, "Heystack Labs");
    assert.equal(afterConcurrent.repositoryName, "joelfuller2016/brew-c-concurrent", "Company-only save overwrote concurrent repositoryName");
    await api("PUT", `/api/projects/${brewC.id}`, { company: "Heystack", repositoryName: "joelfuller2016/brew-c" });
    await page.reload();
    await waitForHomeHydrated();

    // More... carries unsaved quick-config draft into full Edit modal
    const reHeystackCard = page.locator(`[data-testid="company-section"][data-company="Heystack"] [data-testid="project-card"][data-project-id="${brewC.id}"]`);
    await reHeystackCard.waitFor({ state: "visible" });
    await clickUntil(() => reHeystackCard.getByTestId("project-card-config-toggle").click(), reHeystackCard.getByTestId("project-card-config"));
    await reHeystackCard.getByTestId("card-config-organization").selectOption("new");
    await reHeystackCard.getByTestId("card-config-organization-new-name").fill("Draft Carried Forward");
    await reHeystackCard.getByTestId("card-config-more").click();
    await page.getByTestId("project-modal-organization").waitFor({ state: "visible" });
    assert.equal(await page.getByTestId("project-modal-organization").inputValue(), "new");
    assert.equal(await page.getByTestId("project-modal-organization-new-name").inputValue(), "Draft Carried Forward");
    await page.getByRole("button", { name: "Close project dialog" }).click();
    await page.getByTestId("project-modal-organization").waitFor({ state: "detached" });
    assert.equal((await api("GET", "/api/organizations")).some((o) => o.name === "Draft Carried Forward"), false,
      "Closing the dialog without saving must not create the drafted organization");

    // Escape cancels open quick-config cleanly and restores focus to the card's gear button
    await clickUntil(() => reHeystackCard.getByTestId("project-card-config-toggle").click(), reHeystackCard.getByTestId("project-card-config"));
    await page.keyboard.press("Escape");
    await reHeystackCard.getByTestId("project-card-config").waitFor({ state: "detached" });
    const focusedToggle = await page.evaluate((id) => {
      const card = document.querySelector(`[data-testid="project-card"][data-project-id="${id}"] [data-testid="project-card-config-toggle"]`);
      return document.activeElement === card;
    }, brewC.id);
    assert.equal(focusedToggle, true, "Escape should restore focus to the project card gear toggle");

    // Verify ProjectView shows project-header-company badge
    await page.goto(`${origin}/project/${brewA.id}`);
    await page.getByTestId("project-header-company").waitFor({ state: "visible" });
    assert.equal((await page.getByTestId("project-header-company").innerText()).trim(), "BrewTopia");

    // 8. Mobile 390x844 single-column + zero overflow
    await page.setViewportSize({ width: 390, height: 844 });
    await page.goto(`${origin}/`);
    await waitForHomeHydrated();
    await page.locator(`[data-testid="project-card"][data-project-id="${brewA.id}"]`).waitFor({ state: "visible" });
    const mobileGeom = await page.evaluate(() => {
      const cards = [...document.querySelectorAll('[data-testid="project-card"]')];
      return {
        scrollWidth: document.documentElement.scrollWidth,
        innerWidth: window.innerWidth,
        widths: cards.map((c) => c.getBoundingClientRect().width),
      };
    });
    assert.ok(mobileGeom.scrollWidth <= mobileGeom.innerWidth,
      `Mobile horizontal overflow: ${mobileGeom.scrollWidth} > ${mobileGeom.innerWidth}`);
    assert.ok(Math.max(...mobileGeom.widths) <= 390,
      `Mobile card exceeded 390px: ${JSON.stringify(mobileGeom.widths)}`);
    await saveShot("home-mobile-390.png");

    assert.deepEqual(runtimeErrors, [], `Unexpected browser errors:\n${runtimeErrors.join("\n")}`);
  } finally {
    page.off("console", onConsole);
    page.off("pageerror", onPageError);
    page.off("response", onResponse);
    await page.evaluate((theme) => {
      window.localStorage.removeItem("kanbanflow.homePortfolioState.v1");
      if (theme === null) document.documentElement.removeAttribute("data-bs-theme");
      else document.documentElement.setAttribute("data-bs-theme", theme);
    }, initialTheme).catch(() => {});
    if (initialViewport) {
      await page.setViewportSize(initialViewport).catch(() => {});
    }
    for (const id of createdIds) {
      await api("DELETE", `/api/projects/${id}`).catch(() => {});
    }
    if (organizationIdsBefore) {
      const organizationsAfter = await api("GET", "/api/organizations").catch(() => []);
      for (const organization of organizationsAfter) {
        if (!organizationIdsBefore.has(organization.id)) {
          await api("DELETE", `/api/organizations/${organization.id}`).catch(() => {});
        }
      }
    }
  }
}

async function runStandalone() {
  const args = process.argv.slice(2);
  let screenshotDir = null;
  const idx = args.indexOf("--screenshots-dir");
  if (idx >= 0 && args[idx + 1]) screenshotDir = args[idx + 1];

  const { chromium } = await import("playwright");
  const scriptDir = path.dirname(fileURLToPath(import.meta.url));
  const repoRoot = path.resolve(scriptDir, "..");
  const dll = path.join(repoRoot, "src", "KanbanFlow", "bin", "Debug", "net10.0", "KanbanFlow.dll");
  assert.ok(existsSync(dll), `Build KanbanFlow first (${dll} missing)`);

  const port = process.env.HOME_CARDS_E2E_PORT ? Number(process.env.HOME_CARDS_E2E_PORT) : await getFreePort();
  const baseUrl = `http://127.0.0.1:${port}`;
  const tempDir = mkdtempSync(path.join(os.tmpdir(), "kf-homecards-"));
  const dbPath = path.join(tempDir, "homecards.db");

  let earlyExit = null;
  let stderrTail = "";
  const proc = spawn("dotnet", [dll, "--urls", baseUrl], {
    env: { ...process.env, KANBANFLOW_DB_PATH: dbPath, ASPNETCORE_ENVIRONMENT: "Development" },
    stdio: ["ignore", "ignore", "pipe"],
  });
  proc.stderr?.on("data", (d) => { stderrTail = (stderrTail + d.toString()).slice(-800); });
  proc.on("exit", (code, signal) => { earlyExit = `App exited early (code=${code}, signal=${signal})${stderrTail ? `\n${stderrTail}` : ""}`; });

  try {
    const deadline = Date.now() + 60_000;
    let healthy = false;
    while (Date.now() < deadline) {
      if (earlyExit) throw new Error(earlyExit);
      try {
        const res = await fetch(`${baseUrl}/api/admin/health`, { signal: AbortSignal.timeout(3000) });
        if (res.ok) {
          const health = await res.json();
          const reportedDb = health?.db?.path;
          if (reportedDb && path.resolve(reportedDb) !== path.resolve(dbPath)) {
            throw new Error(`Refusing to run against wrong database on port ${port}: expected ${dbPath}, got ${reportedDb}`);
          }
          if (reportedDb && (health?.status === "ok" || health?.status === "degraded")) {
            healthy = true;
            break;
          }
        }
      } catch (e) {
        if (String(e?.message || "").startsWith("Refusing to run")) throw e;
      }
      await sleep(250);
    }
    assert.ok(healthy, `Standalone KanbanFlow did not become healthy on ${baseUrl} within 60s`);

    const api = async (method, p, body) => {
      const res = await fetch(`${baseUrl}${p}`, {
        method,
        headers: body ? { "content-type": "application/json" } : undefined,
        body: body ? JSON.stringify(body) : undefined,
      });
      const text = await res.text();
      if (!res.ok) throw new Error(`${method} ${p} -> ${res.status}: ${text.slice(0, 200)}`);
      return text ? JSON.parse(text) : null;
    };

    const browser = await chromium.launch();
    try {
      const page = await browser.newPage();
      page.setDefaultTimeout(15_000);
      await page.goto(`${baseUrl}/`);
      await verifyHomeCompanyCards(page, api, defaultClickUntil, screenshotDir);
      console.log("PASS verifyHomeCompanyCards");
    } finally {
      await browser.close();
    }
  } finally {
    if (proc.pid) {
      if (process.platform === "win32") {
        try { execSync(`taskkill /pid ${proc.pid} /T /F`, { stdio: "ignore" }); } catch { }
      } else {
        proc.kill("SIGKILL");
      }
    }
    try { rmSync(tempDir, { recursive: true, force: true }); } catch { }
  }
}

if (process.argv[1] && path.resolve(process.argv[1]) === path.resolve(fileURLToPath(import.meta.url))) {
  runStandalone().catch((err) => {
    console.error(err);
    process.exit(1);
  });
}
