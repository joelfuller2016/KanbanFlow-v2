// After the Debug build, run from the repository root:
// node scripts/fleet-journey.browser.mjs --screenshots [--executable <path-to-Edge>]
// An external fixture must explicitly opt in with --url <loopback-origin> --disposable.
import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { once } from "node:events";
import { existsSync, mkdirSync, mkdtempSync, rmSync } from "node:fs";
import { createRequire } from "node:module";
import { join, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { parseArgs } from "node:util";

const root = fileURLToPath(new URL("../", import.meta.url));
const sandbox = join(root, "_sandbox");
const pictures = join(root, "ui-e2e-artifacts", "fleet-journey");

function fixtureOrigin(value) {
  const url = new URL(value);
  assert.ok(url.protocol === "http:" && ["localhost", "127.0.0.1", "[::1]"].includes(url.hostname)
    && Number(url.port) > 1024 && url.port !== "5123" && url.href === url.origin + "/",
  "Use only a disposable loopback fixture. Port 5123 belongs to the live app.");
  return url.origin;
}

export async function verifyFleetJourney(browser, baseUrl, { screenshots = false } = {}) {
  const origin = fixtureOrigin(baseUrl);
  const context = await browser.newContext({ viewport: { width: 1440, height: 960 }, reducedMotion: "reduce" });
  const page = await context.newPage();
  page.setDefaultTimeout(25000);
  const errors = [];
  page.on("pageerror", error => errors.push(error.message));
  page.on("response", response => {
    if (response.status() >= 500) errors.push(`${response.status()} ${new URL(response.url()).pathname}`);
  });
  const by = id => page.getByTestId(id);
  const ready = () => page.locator('.project-shell[data-sidebar-hydrated="true"]').waitFor();
  const home = () => page.locator('[data-testid="home-toolbar"][data-portfolio-hydrated="true"]').waitFor();
  const recommended = step => page.locator(`[data-testid="fleet-step-${step}"][aria-current="step"]`).waitFor();
  const selected = step => page.locator(`[data-testid="fleet-step-${step}"][aria-pressed="true"]`).waitFor();
  const rack = async () => {
    await by("fleet-assign-work").waitFor();
    await by("fleet-more").waitFor();
    await by("fleet-pc-tiles").waitFor();
    await by("fleet-ready-strip").waitFor();
  };
  const openMore = async () => {
    if (await by("fleet-more-menu").count() === 0) await by("fleet-more").click();
    await by("fleet-more-menu").waitFor();
  };
  const guided = async id => {
    await page.goto(origin + "/project/" + id + "?view=fleet&fleetLayout=guided");
    await view(id, "fleet");
  };
  const shot = async name => {
    if (!screenshots) return;
    await page.evaluate(() => document.fonts.ready.then(() => true));
    await page.screenshot({ path: join(pictures, name + ".png"), animations: "disabled" });
  };
  const view = async (id, name) => {
    await page.waitForURL(url => url.origin === origin && url.pathname === "/project/" + id
      && (url.searchParams.get("view") || "board") === name);
    await ready();
    await page.locator(`[data-testid="rail-${name}-tab"][aria-pressed="true"]`).waitFor();
    await by({ board: "kanban-board", "team-map": "team-map", fleet: "fleet-dashboard" }[name]).waitFor();
    if (name === "fleet") assert.equal(await by("fleet-dashboard").getAttribute("data-project"), String(id));
  };
  const post = async (path, data) => {
    const response = await page.request.post(origin + path, { data, maxRedirects: 0 });
    assert.ok(response.ok(), `${path} returned ${response.status()}`);
    return response.json();
  };
  const stamp = Date.now();
  const idea = "Branching a new idea " + stamp;
  const project = "Customer support " + stamp;
  try {
    // Capture the actual idea, promote its documents and open the associated board.
    await page.goto(origin);
    await by("home-start-idea").click();
    await page.waitForURL(origin + "/ideas?start=idea");
    await page.locator('[data-testid="workspace-gallery"][data-ready="true"]').waitFor();
    await by("workspace-create-title").fill(idea);
    await by("workspace-create-body").fill("Add a searchable knowledge base for support agents.");
    await by("workspace-create-submit").click();
    await page.locator('[data-testid="workspace-shell"][data-ready="true"]').waitFor();
    const ideapath = new URL(page.url()).pathname;
    assert.match(ideapath, /^\/ideas\/workspace\/idea\/\d+$/);
    assert.equal(await by("workspace-fleet-link").count(), 0);
    await by("workspace-setup-project").click();
    await by("delivery-project-name").fill(idea);
    await by("delivery-create-project").click();
    const open = by("workspace-fleet-link");
    await open.waitFor();
    const href = await open.getAttribute("href");
    assert.match(href, /^\/project\/\d+\?view=fleet$/);
    const linked = Number(href.split("/")[2].split("?")[0]);
    await open.click();
    await view(linked, "fleet");
    await rack();
    await guided(linked);
    await recommended(2);
    await by("fleet-action").waitFor();
    await shot("idea-project");
    await page.goBack();
    if (new URL(page.url()).pathname !== ideapath) await page.goBack();
    await page.waitForURL(url => url.pathname === ideapath);
    await open.waitFor();
    assert.equal(await open.getAttribute("href"), href);
    await page.goto(origin + "/ideas");
    await page.locator('[data-testid="workspace-gallery"][data-ready="true"]').waitFor();
    await by("workspace-search").fill(idea);
    await by("workspace-search-submit").click();
    const galleryLink = by("gallery-fleet-idea:" + ideapath.split("/").at(-1));
    assert.equal(await galleryLink.getAttribute("href"), href);
    await galleryLink.click();
    await view(linked, "fleet");
    console.log("PASS idea capture, promotion, Back and saved gallery link");

    // A project made directly from Home has a different identity.
    await page.goto(origin);
    await home();
    await page.getByRole("button", { name: "New Project", exact: true }).first().click();
    await by("home-open-fleet").click();
    await page.getByRole("alert").filter({ hasText: "Name is required" }).waitFor();
    await page.locator("#project-name").fill(project);
    await by("home-open-fleet").click();
    await page.waitForURL(url => /^\/project\/\d+$/.test(url.pathname) && url.searchParams.get("view") === "fleet");
    const id = Number(new URL(page.url()).pathname.split("/").at(-1));
    assert.notEqual(id, linked);
    await view(id, "fleet");
    await rack();
    await guided(id);
    await recommended(2);
    await selected(2);
    const modal = by("add-item-modal");
    const add = async name => {
      await page.locator("#add-item-name").fill(name);
      await by("add-item-create-button").click();
      await modal.waitFor({ state: "hidden" });
    };
    await by("fleet-action").click();
    await modal.waitFor();
    assert.ok(await page.locator("#add-item-type-feature").isChecked());
    await add("Support history");
    await by("fleet-action").click();
    await modal.waitFor();
    assert.ok(await page.locator("#add-item-type-task").isChecked());
    const feature = Number(await page.locator("#add-item-feature").inputValue());
    assert.ok(feature > 0);
    await add("Save support answers");
    await by("fleet-board").click();
    await view(id, "board");
    await by("kanban-board").getByText("Save support answers", { exact: true }).first().waitFor();
    await by("rail-fleet-tab").press("Enter");
    await view(id, "fleet");
    await rack();
    await openMore();
    await by("fleet-team").click();
    await view(id, "team-map");
    await by("rail-fleet-tab").click();
    await view(id, "fleet");
    await rack();
    console.log("PASS project creation, board, Fleet and Team Map navigation");

    const review = await post(`/api/features/${feature}/tasks`,
      { name: "Check conversation history", priority: "High", status: "Review" });
    await page.goto(origin);
    await home();
    const card = page.locator(`[data-testid="project-card"][data-project-id="${id}"]`);
    const link = card.getByTestId("project-card-fleet");
    assert.equal(await link.getAttribute("href"), `/project/${id}?view=fleet`);
    await link.click();
    await view(id, "fleet");
    await rack();
    await guided(id);
    await recommended(5);
    await selected(5);
    await page.goBack();
    if (new URL(page.url()).pathname !== "/") await page.goBack();
    await home();
    assert.equal(new URL(page.url()).pathname, "/");
    await card.getByRole("button", { name: "Open", exact: true }).click();
    await view(id, "board");
    await by(`board-card-${review.id}`).waitFor();
    await by("rail-fleet-tab").click();
    await view(id, "fleet");
    await rack();
    console.log("PASS existing project card, Back to Home and original Open action");

    await guided(id);
    const ticket = by(`fleet-card-${review.id}`);
    await ticket.waitFor();
    await by("fleet-search").fill("Missing ticket " + stamp);
    await ticket.waitFor({ state: "hidden" });
    await by("fleet-search").fill("#" + review.id);
    await ticket.click();
    await by("task-detail-panel").waitFor();
    await by("task-detail-close-button").click();
    await by("task-detail-panel").waitFor({ state: "hidden" });
    await by("fleet-requests").click();
    await page.locator('#project-header-menu:not([inert]) [data-testid="request-workspace"][open]').waitFor();
    await by("toggle-project-header-menu-button").click();
    await page.locator("#project-header-menu").waitFor({ state: "hidden" });
    console.log("PASS review search, task detail and request drawer");

    for (const [width, height] of [[1440, 960], [390, 844], [320, 568], [844, 390]]) {
      await page.setViewportSize({ width, height });
      await page.goto(origin + "/project/" + id + "?view=fleet");
      await page.reload();
      await view(id, "fleet");
      const size = width + "x" + height;
      await rack();
      await shot("fleet-" + size);
      await guided(id);
      await by("fleet-action").waitFor();
      await recommended(5);
      await selected(5);
      for (const step of [1, 2, 3, 4, 5]) {
        const button = by("fleet-step-" + step);
        await button.focus();
        await button.press("Enter");
        await selected(step);
        await recommended(5);
        await by("fleet-action").waitFor();
        if (step === 4) {
          const gsd = new URL(await by("fleet-action").getAttribute("href"));
          assert.equal(gsd.hash, "#kanban/" + id, "GSD must open the displayed project's board");
        }
        assert.equal(new URL(page.url()).pathname, "/project/" + id);
        assert.equal(await page.evaluate(() => {
          const fleet = document.querySelector('[data-testid="fleet-dashboard"]');
          return fleet ? fleet.scrollWidth > fleet.clientWidth + 1 : document.documentElement.scrollWidth > innerWidth;
        }), false, size + " page overflow at step " + step);
      }
      await page.goto(origin + "/project/" + id + "?view=fleet");
      await view(id, "fleet");
      await rack();
      await openMore();
      await by("fleet-board").click();
      await view(id, "board");
      await by("rail-fleet-tab").click();
      await view(id, "fleet");
      await rack();
      console.log("PASS", size, "Fleet controls and reload");
    }
    await page.goto(origin + "/project/" + id + "?view=fleet&fleetLayout=compact");
    await view(id, "fleet");
    await by("fleet-machine-table").waitFor();
    assert.equal(await page.locator('[data-testid^="fleet-step-"]').count(), 0, "compact Fleet still shows the guided steps");
    await by("fleet-guided-toggle").click();
    await by("fleet-step-1").waitFor();
    await page.goto(origin + "/project/" + id + "?view=fleet");
    await view(id, "fleet");
    await rack();
    assert.equal(await page.locator('[data-testid="fleet-registry"]').count(), 0, "legacy registry stays behind More");
    console.log("PASS compact Fleet stays behind fleetLayout=compact");
    assert.deepEqual(errors, []);
  } catch (error) {
    await shot("failure").catch(() => {});
    throw error;
  } finally {
    await context.close();
  }
}

async function run() {
  const { values } = parseArgs({ options: {
    executable: { type: "string" }, screenshots: { type: "boolean" },
    rail: { type: "boolean" }, url: { type: "string" }, disposable: { type: "boolean" },
  } });
  if (values.url) assert.ok(values.disposable, "--url needs --disposable. The test creates fixture records.");
  const require = createRequire(join(sandbox, "fleet-journey.cjs"));
  const { chromium } = require("playwright-core");
  let child, browser, scratch;
  try {
    let url = values.url;
    if (!url) {
      mkdirSync(sandbox, { recursive: true });
      scratch = mkdtempSync(join(sandbox, "fleet-journey-"));
      const cwd = join(root, "src", "KanbanFlow");
      const dll = join(cwd, "bin", "Debug", "net10.0", "KanbanFlow.dll");
      assert.ok(existsSync(dll), "Build KanbanFlow in Debug first.");
      const db = join(scratch, "kanbanflow.db");
      child = spawn("dotnet", [dll, "--urls", "http://127.0.0.1:0"], {
        cwd, windowsHide: true, stdio: ["ignore", "pipe", "inherit"],
        env: { ...process.env, KANBANFLOW_DB_PATH: db, ASPNETCORE_ENVIRONMENT: "Development",
          DOTNET_ENVIRONMENT: "Development", Workflow__ProjectsRoot: scratch, Sync__BackgroundEnabled: "false",
          Mail__BackgroundEnabled: "false", Mail__AiReadingEnabled: "false", Azure__VmDiscoveryEnabled: "false", "Logging__LogLevel__Microsoft.Hosting.Lifetime": "Information" },
      });
      url = await new Promise((accept, reject) => {
        const timer = setTimeout(() => reject(new Error("KanbanFlow fixture startup timed out")), 90000);
        let log = "";
        child.stdout.on("data", data => {
          log = (log + data).slice(-1500);
          const ready = /Now listening on: (http:\/\/127\.0\.0\.1:\d+)\s/.exec(log);
          if (ready) { clearTimeout(timer); accept(ready[1]); }
        });
        child.once("error", error => { clearTimeout(timer); reject(error); });
        child.once("exit", code => { clearTimeout(timer); reject(new Error("Fixture exited " + code)); });
      });
      assert.ok(existsSync(db), "The app must open the isolated fixture database before testing.");
    }
    browser = await chromium.launch({ headless: true,
      ...(values.executable ? { executablePath: resolve(values.executable) } : {}) });
    if (values.rail) {
      const { verifyProjectRail } = await import("./project-rail.browser.mjs");
      const origin = fixtureOrigin(url);
      await verifyProjectRail(browser, origin, async (method, path, body) => {
        const r = await fetch(origin + path, { method, redirect: "error",
          headers: { "content-type": "application/json" }, body: JSON.stringify(body) });
        assert.ok(r.ok, method + " " + path + " returned " + r.status);
        return method === "DELETE" ? null : r.json();
      });
      console.log("PASS project rail visibility, keyboard, accessibility, request draft and routing");
    } else {
      await verifyFleetJourney(browser, url, values);
    }
  } finally {
    await browser?.close();
    if (child?.pid && child.exitCode === null && !child.signalCode) {
      const exit = once(child, "exit");
      child.kill();
      await exit;
    }
    if (scratch) rmSync(scratch, { recursive: true, force: true, maxRetries: 5 });
  }
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) await run();
