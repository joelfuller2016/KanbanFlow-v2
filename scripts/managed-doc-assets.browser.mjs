import assert from "node:assert/strict";

function buildSyntheticMapScript(stamp) {
  const payload = {
    statusMeta: {
      Live: { bg: "#10b98122", fg: "#10b981" },
      Planned: { bg: "#94a3b822", fg: "#94a3b8" },
    },
    edgeStyle: {
      deploy: { color: "#2563eb", dash: "", label: "Deploy" },
    },
    nodeW: 244,
    nodeH: 66,
    views: {
      envsql: {
        id: "envsql",
        edgeFlow: "layered",
        showEdgeLabels: true,
        worldW: 900,
        worldH: 400,
        zones: [
          {
            id: "zone-dev",
            x: 20,
            y: 20,
            w: 400,
            h: 200,
            accent: "#059669",
            title: "DEV TIER",
            sub: "Dev environment",
          },
        ],
        highlights: [],
        nodes: [
          {
            id: "env-dev-web",
            zone: "zone-dev",
            x: 40,
            y: 60,
            title: `webapp-e2e-dev-${stamp}`,
            sub: "App Service",
            type: "Web App",
            status: "Live",
            summary: "E2E managed map node.",
          },
        ],
        edges: [],
      },
      dbmigration: {
        id: "dbmigration",
        edgeFlow: "layered",
        showEdgeLabels: true,
        worldW: 900,
        worldH: 400,
        zones: [
          {
            id: "zone-db",
            x: 20,
            y: 20,
            w: 400,
            h: 200,
            accent: "#2563eb",
            title: "DB TIER",
            sub: "SQL MI",
          },
        ],
        highlights: [],
        nodes: [
          {
            id: "mig-db",
            zone: "zone-db",
            x: 40,
            y: 60,
            title: `db-e2e-dev-${stamp}`,
            sub: "SQL Database",
            type: "SQL DB",
            status: "Live",
            summary: "E2E managed database node.",
          },
        ],
        edges: [],
      },
    },
  };
  return `window.SYSTEM_MAP_DATA = ${JSON.stringify(payload, null, 2)};\n`;
}

export async function verifyManagedDocAssetsAndExportMap(page, api, clickUntil) {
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
    name: `Managed Assets E2E ${stamp}`,
    description: "Verify uploaded wiki assets and system map export without LocalDocsRootPath.",
  });

  try {
    const feature = await api("POST", `/api/projects/${project.id}/features`, {
      name: "Phase 1: Cloud Docs",
    });
    await api("POST", `/api/features/${feature.id}/tasks`, {
      name: `Milestone ${stamp}`,
      status: "Done",
      priority: "High",
      storyPoints: 5,
    });

    await page.goto(`${origin}/project/${project.id}`);
    await page.locator('.project-shell[data-sidebar-hydrated="true"]').waitFor({ state: "attached" });

    // 1. Switch to Wiki / Docs tab & test managed asset upload/serve/delete without LocalDocsRootPath
    await clickUntil(() => page.getByTestId("rail-docs-tab").click(), page.getByTestId("wiki-assets-section"));
    await page.getByTestId("wiki-assets-empty").waitFor({ state: "visible" });

    const folderInput = page.getByLabel("Subfolder (optional)");
    await folderInput.fill("Documentation/architecture");

    const mdContent = `# Architecture Note ${stamp}\nServed from managed doc storage.\n`;
    await page.getByTestId("wiki-asset-upload-input").setInputFiles({
      name: "architecture-note.md",
      mimeType: "text/markdown",
      buffer: Buffer.from(mdContent, "utf8"),
    });

    const assetLink = page.getByTestId("wiki-asset-link-0");
    await assetLink.waitFor({ state: "visible" });
    assert.equal((await assetLink.innerText()).trim(), "Documentation/architecture/architecture-note.md");
    const assetHref = await assetLink.getAttribute("href");
    assert.equal(assetHref, `/api/projects/${project.id}/docs/assets/Documentation/architecture/architecture-note.md`);

    const fetchedAsset = await fetch(`${origin}${assetHref}`);
    assert.equal(fetchedAsset.status, 200);
    assert.equal(await fetchedAsset.text(), mdContent);

    await page.getByRole("button", { name: "Delete asset Documentation/architecture/architecture-note.md" }).click();
    await page.getByTestId("wiki-assets-empty").waitFor({ state: "visible" });

    // 2. Open Export Plan modal & upload a synthetic *-map-data.js without LocalDocsRootPath
    await clickUntil(() => page.getByTestId("export-plan-button").click(), page.getByTestId("export-plan-modal"));
    const statusBadge = page.getByTestId("export-sysmap-status-badge");
    await statusBadge.waitFor({ state: "visible" });
    assert.equal((await statusBadge.innerText()).trim(), "Not Configured");
    assert.equal(await page.getByTestId("export-opt-system-map").isDisabled(), true);

    await page.getByTestId("export-upload-map-input").setInputFiles({
      name: "sbe-map-data.js",
      mimeType: "application/javascript",
      buffer: Buffer.from(buildSyntheticMapScript(stamp), "utf8"),
    });

    await page.waitForFunction(
      () => document.querySelector('[data-testid="export-sysmap-status-badge"]')?.textContent?.trim() === "Map Data Connected",
    );
    await page.getByTestId("export-map-upload-status").waitFor({ state: "visible" });
    assert.equal(await page.getByTestId("export-opt-system-map").isDisabled(), false);
    assert.equal(await page.getByTestId("export-opt-system-map").isChecked(), true);

    const previewHref = await page.getByTestId("export-preview-link").getAttribute("href");
    assert.ok(previewHref && previewHref.includes("systemMap=true"), `Expected systemMap=true in preview href: ${previewHref}`);
    const exportResp = await fetch(`${origin}${previewHref}`);
    assert.equal(exportResp.status, 200);
    const exportHtml = await exportResp.text();
    assert.ok(exportHtml.includes("<svg"), "Expected SVG diagram in exported HTML");
    assert.ok(exportHtml.includes(`webapp-e2e-dev-${stamp}`), "Expected main diagram node in exported HTML");
    assert.ok(exportHtml.includes(`db-e2e-dev-${stamp}`), "Expected DB migration node in exported HTML");

    await page.getByTestId("export-plan-close-button").click();
    await page.getByTestId("export-plan-modal").waitFor({ state: "hidden" });

    assert.deepEqual(runtimeErrors, [], `Unexpected browser runtime/HTTP errors:\n${runtimeErrors.join("\n")}`);
  } finally {
    page.off("console", onConsole);
    page.off("pageerror", onPageError);
    page.off("response", onResponse);
    await api("DELETE", `/api/projects/${project.id}`).catch(() => {});
  }
}

