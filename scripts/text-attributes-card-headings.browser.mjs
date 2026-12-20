import assert from "node:assert/strict";

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

async function defaultClickUntil(opener, expected, attempts = 6) {
  for (let i = 0; i < attempts; i++) {
    if (await expected.isVisible().catch(() => false)) return;
    try { await opener(); } catch { /* wait for the Blazor circuit */ }
    try { await expected.waitFor({ state: "visible", timeout: 2500 }); return; }
    catch { await sleep(400); }
  }
  if (await expected.isVisible().catch(() => false)) return;
  await opener();
  await expected.waitFor({ state: "visible", timeout: 5000 });
}

/**
 * KF-51 and KF-53 in a real browser.
 * - The task panel's Plan box and the docs filter show a plain "&" in their placeholders. Blazor
 *   sets an element attribute to the value as written, so an "&amp;" in the source reached the page
 *   as text.
 * - A Markdown heading at the start of a project description shows at the card's text size on Home,
 *   not at page-heading size inside the two-line card.
 */
export async function verifyTextAttributesAndCardHeadings(page, api, clickUntil = defaultClickUntil) {
  const stamp = Date.now();
  const origin = new URL(page.url()).origin;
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
    if (res.status() >= 400) runtimeErrors.push(`http ${res.status()}: ${res.request().method()} ${res.url()}`);
  };
  page.on("console", onConsole);
  page.on("pageerror", onPageError);
  page.on("response", onResponse);

  try {
    const project = await api("POST", "/api/projects", {
      name: `E2E Card Heading ${stamp}`,
      description: "### Purpose of this board\nChecks the card text and the placeholders of KF-51 and KF-53.",
    });
    createdIds.push(project.id);
    const feature = await api("POST", `/api/projects/${project.id}/features`, { name: "Text checks" });
    const task = await api("POST", `/api/features/${feature.id}/tasks`, {
      name: `Placeholder check ${stamp}`,
      status: "Todo",
    });

    // KF-53: the heading in the card's description is the size of the card's text.
    await page.goto(`${origin}/`);
    await page.locator('[data-testid="home-toolbar"][data-portfolio-hydrated="true"]').waitFor({ state: "attached" });
    const description = page.locator(
      `[data-testid="project-card"][data-project-id="${project.id}"] .project-card-description`);
    await description.waitFor({ state: "visible" });
    const sizes = await description.evaluate((el) => {
      const heading = el.querySelector("h3");
      return {
        text: getComputedStyle(el).fontSize,
        heading: heading ? getComputedStyle(heading).fontSize : null,
        headingMargin: heading ? getComputedStyle(heading).marginBottom : null,
      };
    });
    assert.ok(sizes.heading, "the card's description renders no h3 for the '###' line");
    assert.equal(sizes.heading, sizes.text,
      `the description heading is ${sizes.heading} while the card's text is ${sizes.text}`);
    assert.equal(sizes.headingMargin, "0px", `the description heading keeps a ${sizes.headingMargin} margin`);

    // KF-51: the Plan box in the task panel.
    await page.goto(`${origin}/project/${project.id}?task=${task.id}`);
    const planBox = page.locator('[data-testid="task-detail-plan-input"]');
    await planBox.waitFor({ state: "attached" });
    assert.equal(await planBox.getAttribute("placeholder"),
      "Step-by-step execution & verification plan (reference AC-1, AC-2)...");

    // KF-51: the docs filter. The page opens the docs view from its address, so no rail or tab button
    // has to be visible at this viewport.
    await page.goto(`${origin}/project/${project.id}?view=docs`);
    const docsFilter = page.locator('[data-testid="wiki-search-input"]');
    await docsFilter.waitFor({ state: "attached" });
    assert.equal(await docsFilter.getAttribute("placeholder"), "Filter pages, folders & links\u2026");

    assert.deepEqual(runtimeErrors, [], `Unexpected browser errors:\n${runtimeErrors.join("\n")}`);
  } finally {
    page.off("console", onConsole);
    page.off("pageerror", onPageError);
    page.off("response", onResponse);
    for (const id of createdIds) {
      await api("DELETE", `/api/projects/${id}`).catch(() => {});
    }
  }
}
