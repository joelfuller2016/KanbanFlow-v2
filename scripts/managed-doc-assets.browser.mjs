import assert from "node:assert/strict";
import http from "node:http";

function buildSyntheticMapPayload(prefix, stamp, extraExecSummary) {
  return {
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
        highlights: null,
        nodes: [
          {
            id: "env-dev-web",
            zone: "zone-dev",
            x: 40,
            y: 60,
            title: `${prefix}-node-${stamp}`,
            sub: "App Service",
            type: "Web App",
            status: "Live",
            summary: "E2E managed map node.",
            extra: extraExecSummary ? { executiveSummary: extraExecSummary } : undefined,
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
            title: `${prefix}-db-${stamp}`,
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
}

function buildSyntheticMapScript(stamp, prefix = "webapp-e2e-dev") {
  const payload = buildSyntheticMapPayload(prefix, stamp);
  return `window.SYSTEM_MAP_DATA = ${JSON.stringify(payload, null, 2)};\n`;
}

async function startStubStudioServer(stamp) {
  const studioBundle = buildSyntheticMapPayload("studio-e2e", stamp, "Studio E2E executive summary text");
  const customScript = buildSyntheticMapScript(stamp, "custom-url");
  const server = http.createServer((req, res) => {
    const reqPath = (req.url || "/").split("?")[0];
    if (reqPath === "/api/systems") {
      res.writeHead(200, { "content-type": "application/json" });
      res.end(JSON.stringify([
        {
          slug: "sbe-e2e",
          title: "SBE Studio Live",
          subtitle: "E2E Stub Studio",
          viewCount: 2,
          nodeCount: 2,
          revision: 7,
        },
      ]));
      return;
    }
    if (reqPath === "/api/systems/sbe-e2e/bundle") {
      res.writeHead(200, { "content-type": "application/json" });
      res.end(JSON.stringify(studioBundle));
      return;
    }
    if (reqPath === "/custom/custom-map-data.js") {
      res.writeHead(200, { "content-type": "application/javascript" });
      res.end(customScript);
      return;
    }
    res.writeHead(404);
    res.end("Not found");
  });

  await new Promise((resolve) => server.listen(0, "127.0.0.1", resolve));
  const addr = server.address();
  return { server, baseUrl: `http://127.0.0.1:${addr.port}` };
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

  const stubStudio = await startStubStudioServer(stamp);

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

    // 2. Export modal: connect live System Map Studio URL + discover system slug + verify hydrated SVG/executive copy
    await clickUntil(() => page.getByTestId("export-plan-button").click(), page.getByTestId("export-plan-modal"));
    const statusBadge = page.getByTestId("export-sysmap-status-badge");
    await statusBadge.waitFor({ state: "visible" });
    assert.equal((await statusBadge.innerText()).trim(), "Not Configured");
    assert.equal(await page.getByTestId("export-opt-system-map").isDisabled(), true);

    await page.getByTestId("export-map-config-panel").waitFor({ state: "visible" });
    await page.getByTestId("export-sysmap-studio-url").fill(stubStudio.baseUrl);
    await page.getByTestId("export-sysmap-discover-button").click();
    const slugSelect = page.getByTestId("export-sysmap-slug-select");
    await slugSelect.waitFor({ state: "visible" });
    await slugSelect.selectOption("sbe-e2e");
    await page.waitForFunction(
      () => document.querySelector('[data-testid="export-sysmap-slug"]')?.value === "sbe-e2e",
    );
    assert.equal(await page.getByTestId("export-sysmap-slug").inputValue(), "sbe-e2e");

    await page.getByTestId("export-sysmap-save-button").click();
    await page.waitForFunction(
      () => document.querySelector('[data-testid="export-sysmap-status-badge"]')?.textContent?.trim() === "Map Data Connected",
    );
    const sourceInfo = await page.getByTestId("export-sysmap-source-info").innerText();
    assert.match(sourceInfo, /System Map Studio \(sbe-e2e\)/);
    assert.equal(await page.getByTestId("export-opt-system-map").isEnabled(), true);
    assert.equal(await page.getByTestId("export-opt-system-map").isChecked(), true);

    const studioPreviewHref = await page.getByTestId("export-preview-link").getAttribute("href");
    assert.ok(studioPreviewHref && studioPreviewHref.includes("systemMap=true"), `Expected systemMap=true: ${studioPreviewHref}`);
    const studioHtml = await (await fetch(`${origin}${studioPreviewHref}`)).text();
    assert.ok(studioHtml.includes("<svg"), "Expected SVG diagram from Studio bundle");
    assert.ok(studioHtml.includes(`studio-e2e-node-${stamp}`), "Expected Studio node in exported HTML");
    assert.ok(studioHtml.includes(`studio-e2e-db-${stamp}`), "Expected Studio DB migration node in exported HTML");
    assert.ok(studioHtml.includes("Studio E2E executive summary text"), "Expected Extra executiveSummary hydrated in HTML");

    await page.getByTestId("export-plan-close-button").click();
    await page.getByTestId("export-plan-modal").waitFor({ state: "hidden" });

    // 3. Project Settings (EditItemModal): inspect Studio config, switch to Custom remote URL, verify export
    if (!(await page.getByTestId("project-settings-button").isVisible())) {
      await clickUntil(() => page.getByTestId("toggle-project-header-menu-button").click(), page.getByTestId("project-settings-button"));
    }
    await clickUntil(() => page.getByTestId("project-settings-button").click(), page.getByTestId("project-system-map-settings"));
    assert.equal(await page.getByTestId("edit-project-sysmap-studio-url").inputValue(), stubStudio.baseUrl);
    assert.equal(await page.getByTestId("edit-project-sysmap-slug").inputValue(), "sbe-e2e");

    await page.getByTestId("edit-project-sysmap-studio-url").fill("");
    await page.getByTestId("edit-project-sysmap-slug").fill("");
    await page.getByTestId("edit-project-sysmap-source-path").fill(`${stubStudio.baseUrl}/custom/custom-map-data.js`);
    await page.getByTestId("edit-item-save-button").click();
    await page.getByTestId("edit-item-modal").waitFor({ state: "hidden" });

    await clickUntil(() => page.getByTestId("export-plan-button").click(), page.getByTestId("export-plan-modal"));
    await page.waitForFunction(
      () => document.querySelector('[data-testid="export-sysmap-status-badge"]')?.textContent?.trim() === "Map Data Connected",
    );
    const customSourceInfo = await page.getByTestId("export-sysmap-source-info").innerText();
    assert.match(customSourceInfo, /Remote URL/);
    const customPreviewHref = await page.getByTestId("export-preview-link").getAttribute("href");
    const customHtml = await (await fetch(`${origin}${customPreviewHref}`)).text();
    assert.ok(customHtml.includes(`custom-url-node-${stamp}`), "Expected custom URL map node in exported HTML");

    // 4. Clear configured source -> upload *-map-data.js fallback -> verify uploaded asset export
    await page.getByTestId("export-configure-map-button").click();
    await page.getByTestId("export-sysmap-clear-button").click();
    await page.waitForFunction(
      () => document.querySelector('[data-testid="export-sysmap-status-badge"]')?.textContent?.trim() === "Not Configured",
    );

    await page.getByTestId("export-upload-map-input").setInputFiles({
      name: "sbe-map-data.js",
      mimeType: "application/javascript",
      buffer: Buffer.from(buildSyntheticMapScript(stamp), "utf8"),
    });

    await page.waitForFunction(
      () => document.querySelector('[data-testid="export-sysmap-status-badge"]')?.textContent?.trim() === "Map Data Connected",
    );
    await page.getByTestId("export-map-upload-status").waitFor({ state: "visible" });
    const uploadSourceInfo = await page.getByTestId("export-sysmap-source-info").innerText();
    assert.match(uploadSourceInfo, /Uploaded file \(data\/sbe-map-data\.js\)/);

    const previewHref = await page.getByTestId("export-preview-link").getAttribute("href");
    assert.ok(previewHref && previewHref.includes("systemMap=true"), `Expected systemMap=true in preview href: ${previewHref}`);
    const exportResp = await fetch(`${origin}${previewHref}`);
    assert.equal(exportResp.status, 200);
    const exportHtml = await exportResp.text();
    assert.ok(exportHtml.includes("<svg"), "Expected SVG diagram in exported HTML");
    assert.ok(exportHtml.includes(`webapp-e2e-dev-node-${stamp}`), "Expected uploaded map node in exported HTML");
    assert.ok(exportHtml.includes(`webapp-e2e-dev-db-${stamp}`), "Expected uploaded DB migration node in exported HTML");

    await page.getByTestId("export-plan-close-button").click();
    await page.getByTestId("export-plan-modal").waitFor({ state: "hidden" });

    assert.deepEqual(runtimeErrors, [], `Unexpected browser runtime/HTTP errors:\n${runtimeErrors.join("\n")}`);
  } finally {
    page.off("console", onConsole);
    page.off("pageerror", onPageError);
    page.off("response", onResponse);
    await new Promise((resolve) => stubStudio.server.close(resolve));
    await api("DELETE", `/api/projects/${project.id}`).catch(() => {});
  }
}

