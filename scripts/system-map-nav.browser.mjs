import assert from "node:assert/strict";
import http from "node:http";

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

function startMockStudioServer() {
  const bundle = {
    slug: "demo-sys",
    title: "Demo Architecture",
    subtitle: "Mock studio workspace for E2E",
    defaultViewSlug: "overview",
    revision: 1,
    nodeW: 244,
    nodeH: 66,
    viewOrder: [
      {
        id: "overview",
        title: "System Overview",
        tabLabel: "Overview",
        viewKind: "graph",
        nodes: [
          {
            id: "api-svc",
            zone: "app",
            x: 60,
            y: 80,
            title: "Core API Service",
            sub: "Minimal API",
            type: "Service",
            status: "Live",
          },
          {
            id: "orders-db",
            zone: "data",
            x: 340,
            y: 80,
            title: "Orders Database",
            sub: "SQLite",
            type: "Database",
            status: "Live",
          },
        ],
      },
    ],
    views: {
      overview: {
        id: "overview",
        title: "System Overview",
        tabLabel: "Overview",
        nodes: [
          {
            id: "api-svc",
            zone: "app",
            x: 60,
            y: 80,
            title: "Core API Service",
            sub: "Minimal API",
            type: "Service",
            status: "Live",
          },
          {
            id: "orders-db",
            zone: "data",
            x: 340,
            y: 80,
            title: "Orders Database",
            sub: "SQLite",
            type: "Database",
            status: "Live",
          },
        ],
      },
    },
  };

  const server = http.createServer((req, res) => {
    const reqUrl = new URL(req.url || "/", "http://127.0.0.1");
    res.setHeader("Access-Control-Allow-Origin", "*");
    res.setHeader("Connection", "close");

    if (reqUrl.pathname === "/api/systems") {
      res.setHeader("Content-Type", "application/json");
      res.end(JSON.stringify([
        {
          slug: "demo-sys",
          title: "Demo Architecture",
          subtitle: "Mock studio",
          viewCount: 1,
          nodeCount: 2,
          revision: 1,
        },
      ]));
      return;
    }

    if (reqUrl.pathname === "/api/systems/demo-sys/bundle") {
      res.setHeader("Content-Type", "application/json");
      res.end(JSON.stringify(bundle));
      return;
    }

    res.setHeader("Content-Type", "text/html; charset=utf-8");
    res.end(`<!doctype html>
<html lang="en">
<head><meta charset="utf-8"><title>Mock System Map Studio</title></head>
<body>
  <div id="mock-hash"></div>
  <div id="mock-tickets"></div>
  <script>
    (async function () {
      const hashEl = document.getElementById("mock-hash");
      hashEl.textContent = location.hash || "";
      window.addEventListener("hashchange", () => { hashEl.textContent = location.hash || ""; });
      const params = new URLSearchParams(location.search);
      const kfOrigin = params.get("kfOrigin");
      const kfProject = params.get("kfProject");
      const wrap = document.getElementById("mock-tickets");
      if (!kfOrigin || !kfProject) return;
      try {
        const resp = await fetch(kfOrigin + "/api/projects/" + encodeURIComponent(kfProject) + "/system-map/tickets");
        if (!resp.ok) return;
        const data = await resp.json();
        for (const t of (data.tickets || [])) {
          const btn = document.createElement("button");
          btn.type = "button";
          btn.setAttribute("data-testid", "mock-open-ticket-" + t.id);
          btn.textContent = "#" + t.id + " " + t.name;
          btn.addEventListener("click", () => {
            window.parent.postMessage({ type: "systemmap:open-ticket", taskId: t.id }, kfOrigin || "*");
          });
          wrap.appendChild(btn);
        }
      } catch (err) {
        console.error(err);
      }
    })();
  </script>
</body>
</html>`);
  });

  return new Promise((resolve, reject) => {
    server.once("error", reject);
    server.listen(0, "127.0.0.1", () => {
      const addr = server.address();
      resolve({
        url: `http://127.0.0.1:${addr.port}`,
        close: () => new Promise((r) => {
          if (typeof server.closeAllConnections === "function") server.closeAllConnections();
          server.close(() => r());
        }),
      });
    });
  });
}

async function waitForTaskSystemMap(api, taskId, expectedNodeId, timeoutMs = 8000) {
  const deadline = Date.now() + timeoutMs;
  let last = null;
  do {
    last = await api("GET", `/api/tasks/${taskId}`);
    if ((last.systemMapNodeId ?? null) === expectedNodeId) return last;
    await sleep(150);
  } while (Date.now() < deadline);
  throw new Error(`Expected task ${taskId} systemMapNodeId='${expectedNodeId}', got '${last?.systemMapNodeId}'`);
}

export async function verifySystemMapNavigationAndLinking(page, api, clickUntil) {
  const stamp = Date.now();
  const origin = new URL(page.url()).origin;
  const mockStudio = await startMockStudioServer();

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
    name: `System Map Integration ${stamp}`,
    description: "Verify left-rail System Map view, task-node linking, card jump badge, and postMessage bridge.",
  });

  try {
    const feature = await api("POST", `/api/projects/${project.id}/features`, {
      name: "Architecture & Services",
    });
    const task = await api("POST", `/api/features/${feature.id}/tasks`, {
      name: `Harden Core API ${stamp}`,
      description: "Verify System Map item linking.",
      status: "Todo",
    });
    // Already linked to the other node, so section 3b can focus away from this task's node.
    const otherTask = await api("POST", `/api/features/${feature.id}/tasks`, {
      name: `Orders DB Index ${stamp}`,
      description: "Second linked node for repeated jump regression.",
      status: "Todo",
      systemMapViewSlug: "overview",
      systemMapNodeId: "orders-db",
    });

    await page.goto(`${origin}/project/${project.id}`);
    await page.locator('.project-shell[data-sidebar-hydrated="true"]').waitFor({ state: "attached" });

    // 1. Left-rail System Map tab opens unconfigured empty state and supports discovery quick-link
    await clickUntil(
      () => page.getByTestId("rail-system-map-tab").click(),
      page.getByTestId("project-system-map-empty"),
    );
    assert.ok(page.url().includes("view=system-map"), `Expected view=system-map in URL, got ${page.url()}`);

    await page.getByTestId("project-system-map-discover-url").fill(mockStudio.url);
    await clickUntil(
      () => page.getByTestId("project-system-map-discover-btn").click(),
      page.getByTestId("project-system-map-quick-link-demo-sys"),
    );
    await clickUntil(
      () => page.getByTestId("project-system-map-quick-link-demo-sys").click(),
      page.getByTestId("project-system-map-iframe"),
    );

    const initialSrc = await page.getByTestId("project-system-map-iframe").getAttribute("src");
    assert.ok(initialSrc?.startsWith(`${mockStudio.url}/?embed=1`), `Unexpected embed src: ${initialSrc}`);
    assert.ok(initialSrc?.includes("#/demo-sys"), `Expected #/demo-sys in iframe src: ${initialSrc}`);

    // 2. Switch back to Board, link task to overview / api-svc in TaskDetailPanel, reload and verify persistence
    await clickUntil(
      () => page.getByTestId("rail-board-tab").click(),
      page.getByTestId(`board-card-${task.id}-title`),
    );
    await clickUntil(
      () => page.getByTestId(`board-card-${task.id}-title`).click(),
      page.getByTestId("task-detail-panel"),
    );
    await clickUntil(
      () => page.getByTestId("task-detail-details-toggle").click(),
      page.getByTestId("task-detail-details-body"),
    );
    await page.getByTestId("task-detail-system-map-select").waitFor({ state: "visible" });
    await page.getByTestId("task-detail-system-map-select").selectOption("overview|api-svc");
    const linked = await waitForTaskSystemMap(api, task.id, "api-svc");
    assert.equal(linked.systemMapViewSlug, "overview");

    await page.getByTestId("task-detail-system-map-chip").waitFor({ state: "visible" });
    await page.getByTestId("task-detail-close-button").click();
    await page.getByTestId("task-detail-panel").waitFor({ state: "hidden" });
    await page.goto(`${origin}/project/${project.id}`);
    await page.locator('.project-shell[data-sidebar-hydrated="true"]').waitFor({ state: "attached" });
    await page.getByTestId("task-detail-panel").waitFor({ state: "hidden" });

    // 3. Board card System Map badge jumps straight to focused node in embedded System Map
    const cardBadge = page.getByTestId(`board-card-${task.id}-system-map`);
    await cardBadge.waitFor({ state: "visible" });
    await clickUntil(
      () => cardBadge.click(),
      page.getByTestId("project-system-map-iframe"),
    );
    assert.ok(page.url().includes("view=system-map"), `Expected view=system-map after badge jump: ${page.url()}`);
    assert.ok(page.url().includes("mapView=overview"), `Expected mapView=overview after badge jump: ${page.url()}`);
    assert.ok(page.url().includes("mapNode=api-svc"), `Expected mapNode=api-svc after badge jump: ${page.url()}`);

    const focusedSrc = await page.getByTestId("project-system-map-iframe").getAttribute("src");
    assert.ok(
      focusedSrc?.includes("#/demo-sys/overview?node=api-svc"),
      `Expected focused hash in iframe src, got: ${focusedSrc}`,
    );

    // 3b. Section 3 jumped to api-svc. Focus a different node from the Linked tickets drawer: a second
    // jump to api-svc must be reapplied, even though the page's own target has not changed.
    const focusBadge = page.getByTestId("project-system-map-focus-badge");
    await focusBadge.waitFor({ state: "visible" });
    assert.ok((await focusBadge.textContent())?.includes("api-svc"), "Expected initial focus on api-svc");

    await clickUntil(
      () => page.getByTestId("project-system-map-linked-count").click(),
      page.getByTestId(`project-system-map-linked-node-${otherTask.id}`),
    );
    await page.getByTestId(`project-system-map-linked-node-${otherTask.id}`).click();
    await page.waitForFunction(
      () => document.querySelector('[data-testid="project-system-map-focus-badge"]')?.textContent?.includes("orders-db"),
    );

    await clickUntil(
      () => page.getByTestId(`project-system-map-linked-task-${task.id}`).click(),
      page.getByTestId("task-detail-panel"),
    );
    const viewOnMap = page.getByTestId("task-detail-system-map-open");
    await clickUntil(
      () => page.getByTestId("task-detail-details-toggle").click(),
      viewOnMap,
    );
    await viewOnMap.click();
    // Section 4 proves that a message from the map opens this panel, so it has to be closed first.
    await page.getByTestId("task-detail-panel").waitFor({ state: "hidden" });
    await page.waitForFunction(
      () => document.querySelector('[data-testid="project-system-map-focus-badge"]')?.textContent?.includes("api-svc"),
    );
    const rejumpSrc = await page.getByTestId("project-system-map-iframe").getAttribute("src");
    assert.ok(
      rejumpSrc?.includes("#/demo-sys/overview?node=api-svc"),
      `Expected repeated jump to refocus api-svc, got: ${rejumpSrc}`,
    );

    // 4. Embedded System Map postMessage opens ticket detail panel in parent KanbanFlow
    const frame = page.frameLocator('[data-testid="project-system-map-iframe"]');
    const embedBtn = frame.getByTestId(`mock-open-ticket-${task.id}`);
    await embedBtn.waitFor({ state: "visible" });
    await clickUntil(
      () => embedBtn.click(),
      page.getByTestId("task-detail-panel"),
    );
    await page.getByTestId("task-detail-system-map-chip").waitFor({ state: "visible" });

    assert.deepEqual(runtimeErrors, [], `Unexpected browser/network errors:\n${runtimeErrors.join("\n")}`);
  } finally {
    page.off("console", onConsole);
    page.off("pageerror", onPageError);
    page.off("response", onResponse);
    await api("DELETE", `/api/projects/${project.id}`).catch(() => {});
    await mockStudio.close();
  }
}
