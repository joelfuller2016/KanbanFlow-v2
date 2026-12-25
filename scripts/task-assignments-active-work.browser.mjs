import assert from "node:assert/strict";

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

async function waitForTask(api, taskId, predicate, timeoutMs = 8000) {
  const deadline = Date.now() + timeoutMs;
  let last;
  do {
    last = await api("GET", `/api/tasks/${taskId}`);
    if (predicate(last)) return last;
    await sleep(150);
  } while (Date.now() < deadline);
  throw new Error(`Timed out waiting for task ${taskId} state; last=${JSON.stringify(last)}`);
}

export async function verifyTaskAssignmentAndActiveWork(page, api, clickUntil, nativeMcpTool) {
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
    name: `Assignment ActiveWork E2E ${stamp}`,
    description: "Verify worker assignment, active claim badges, Active Work panel, and query API/MCP.",
  });

  try {
    const feature = await api("POST", `/api/projects/${project.id}/features`, {
      name: "Phase 1: Worker Ownership",
    });
    const task = await api("POST", `/api/features/${feature.id}/tasks`, {
      name: `Worker Handoff Task ${stamp}`,
      description: `### Overview\nTrack active AI/human worker for Fleet (${stamp}).`,
      status: "Todo",
      priority: "High",
    });

    await page.goto(`${origin}/project/${project.id}`);
    await page.locator('.project-shell[data-sidebar-hydrated="true"]').waitFor({ state: "attached" });

    // A model preference changes just the assignee. A manual board claim is separate.
    await clickUntil(
      () => page.getByTestId(`board-card-${task.id}-title`).click(),
      page.getByTestId("task-detail-panel"),
    );

    await clickUntil(
      () => page.getByTestId("task-detail-details-toggle").click(),
      page.getByTestId("task-detail-claim-section"),
    );

    const model = page.getByTestId("task-detail-gsd-worker");
    const assignee = page.locator("#task-detail-assignee");
    const startButton = page.getByTestId("task-detail-start-work-button");
    const rejectTypedPin = async (input, reason, savedOwner) => {
      await assignee.fill(input);
      await assignee.press("Tab");
      await page.getByTestId("task-detail-assignment-error").filter({ hasText: reason }).waitFor();
      assert.equal((await api("GET", `/api/tasks/${task.id}`)).assignee, savedOwner);
    };
    assert.equal((await startButton.innerText()).trim(), "Claim & mark In Progress");
    assert.match(await page.getByTestId("task-detail-claim-note").innerText(), /does not launch an agent/);
    await model.selectOption("codex");
    await waitForTask(api, task.id, t => t.status === "Todo" && t.assignee === "GSD · codex" && !t.claimedBy);
    await page.getByTestId("task-detail-assignee-pill").filter({ hasText: "GSD · codex" }).waitFor();
    await assignee.fill("GSD · Codex @ Birch");
    await assignee.press("Tab");
    await waitForTask(api, task.id, t => t.assignee === "GSD · codex @ Birch");
    await page.getByTestId("task-detail-assignee-pill").filter({ hasText: "@ Birch" }).waitFor();
    const alternative = (await model.locator("option").evaluateAll(options => options.map(o => o.value)))
      .find(value => value && value !== "codex");
    assert.ok(alternative, "A second GSD model is available");
    await model.selectOption(alternative);
    const pinned = `GSD · ${alternative} @ Birch`;
    await waitForTask(api, task.id, t => t.status === "Todo" && t.assignee === pinned && !t.claimedBy);
    await page.getByTestId("task-detail-assignee-pill").filter({ hasText: pinned }).waitFor();
    await rejectTypedPin("GSD · unknown-model", /Unknown GSD model/, pinned);
    assert.equal(await assignee.inputValue(), pinned);

    // A competing edit in the open drawer must survive a text-field model change.
    await api("PATCH", `/api/tasks/${task.id}/assignee`, { assignee: "GSD · codex @ Birch", actor: "other-editor" });
    await rejectTypedPin("GSD · Opus @ Dell", /This ticket changed/, "GSD · codex @ Birch");
    await page.getByTestId("task-detail-close-button").click();
    await page.getByTestId(`board-card-${task.id}-assignee`).filter({ hasText: "GSD · codex @ Birch" }).waitFor();
    await clickUntil(
      () => page.getByTestId(`board-card-${task.id}-title`).click(),
      page.getByTestId("task-detail-panel"),
    );
    if (!await assignee.isVisible()) {
      await clickUntil(() => page.getByTestId("task-detail-details-toggle").click(), assignee);
    }
    await assignee.fill("External owner");
    await assignee.press("Tab");
    await page.getByTestId("task-detail-assignee-pill").filter({ hasText: "External owner" }).waitFor();
    assert.equal(await model.isDisabled(), true);
    await waitForTask(api, task.id, t => t.assignee === "External owner" && !t.claimedBy);
    await rejectTypedPin("GSD · Codex", /outside the model list/, "External owner");
    assert.equal(await assignee.inputValue(), "External owner");

    const workerName = `claude-session-${stamp}`;
    const workerInput = page.getByTestId("task-detail-worker-input");
    await workerInput.fill(workerName);
    await startButton.click();

    await waitForTask(
      api,
      task.id,
      (t) => t.status === "InProgress" && t.assignee === workerName && t.claimedBy === workerName,
    );

    // Verify pills + board card active worker badge + WCAG contrast
    await page.getByTestId("task-detail-claimed-pill").waitFor({ state: "visible" });
    assert.equal((await page.getByTestId("task-detail-status-pill").innerText()).trim(), "In Progress");
    assert.equal((await page.getByTestId("task-detail-assignee-pill").innerText()).trim(), workerName);
    assert.ok((await page.getByTestId("task-detail-claimed-pill").innerText()).includes(`Claimed: ${workerName}`));
    await rejectTypedPin("GSD · Codex", /Backlog or To Do/, workerName);
    assert.equal(await assignee.inputValue(), workerName);

    const cardClaimed = page.getByTestId(`board-card-${task.id}-claimed`);
    await cardClaimed.waitFor({ state: "visible" });
    assert.ok((await cardClaimed.innerText()).includes(`Claimed: ${workerName}`));

    const contrastRatio = await cardClaimed.evaluate((el) => {
      const parseRgb = (css) => {
        const m = css.match(/\d+/g)?.map(Number) ?? [0, 0, 0];
        const lum = m.slice(0, 3).map((v) => {
          const s = v / 255;
          return s <= 0.03928 ? s / 12.92 : ((s + 0.055) / 1.055) ** 2.4;
        });
        return 0.2126 * lum[0] + 0.7152 * lum[1] + 0.0722 * lum[2];
      };
      const st = getComputedStyle(el);
      const l1 = parseRgb(st.color);
      const l2 = parseRgb(st.backgroundColor);
      return (Math.max(l1, l2) + 0.05) / (Math.min(l1, l2) + 0.05);
    });
    assert.ok(contrastRatio >= 4.5, `Expected WCAG AA >= 4.5 contrast on claimed badge, got ${contrastRatio.toFixed(2)}`);

    // 2. Reload page and verify persistence + AI tools -> Active Work panel
    await page.reload();
    await page.locator('.project-shell[data-sidebar-hydrated="true"]').waitFor({ state: "attached" });
    assert.ok((await page.getByTestId(`board-card-${task.id}-claimed`).innerText()).includes(`Claimed: ${workerName}`));

    await clickUntil(
      () => page.getByTestId("ai-tools-toggle").click(),
      page.getByTestId("ai-active-work-button"),
    );
    await page.getByTestId("ai-active-work-button").click();
    const activePanel = page.getByTestId("ai-active-work-panel");
    await activePanel.waitFor({ state: "visible" });
    assert.ok((await activePanel.innerText()).includes(workerName));
    assert.ok((await activePanel.innerText()).includes(task.name));

    // 3. Verify REST /api/tasks & native /mcp query_tasks + get_active_work
    const restQuery = await api("GET", `/api/tasks?worker=${encodeURIComponent(workerName)}&status=InProgress`);
    assert.equal(restQuery.total, 1);
    assert.equal(restQuery.items[0].id, task.id);
    assert.equal(restQuery.items[0].activeWorker, workerName);

    const mcpQueryRes = await nativeMcpTool("query_tasks", { projectId: project.id, worker: workerName, status: "InProgress" });
    const mcpQueryJson = JSON.parse(mcpQueryRes.content[0].text);
    assert.equal(mcpQueryJson.total, 1);
    assert.equal(mcpQueryJson.items[0].id, task.id);

    const mcpActiveRes = await nativeMcpTool("get_active_work", { projectId: project.id });
    const mcpActiveJson = JSON.parse(mcpActiveRes.content[0].text);
    assert.equal(mcpActiveJson.totals.activeClaimCount, 1);
    assert.equal(mcpActiveJson.workers[0].worker, workerName);

    // 4. Open task detail, release claim, and confirm claim clears while Assignee stays intact
    await clickUntil(
      () => page.getByTestId(`board-card-${task.id}-title`).click(),
      page.getByTestId("task-detail-panel"),
    );
    await clickUntil(
      () => page.getByTestId("task-detail-details-toggle").click(),
      page.getByTestId("task-detail-release-button"),
    );
    await page.getByTestId("task-detail-release-button").click();

    await waitForTask(api, task.id, (t) => t.claimedBy === null && t.assignee === workerName);
    await page.getByTestId(`board-card-${task.id}-assignee`).waitFor({ state: "visible" });
    await page.getByTestId(`board-card-${task.id}-unclaimed`).waitFor({ state: "visible" });
    assert.equal(await page.getByTestId(`board-card-${task.id}-claimed`).count(), 0);

    assert.deepEqual(runtimeErrors, [], `Unexpected console/page/HTTP errors:\n${runtimeErrors.join("\n")}`);
  } finally {
    page.off("console", onConsole);
    page.off("pageerror", onPageError);
    page.off("response", onResponse);
    await api("DELETE", `/api/projects/${project.id}`).catch(() => {});
  }
}
