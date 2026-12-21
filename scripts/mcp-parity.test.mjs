import test from "node:test";
import assert from "node:assert/strict";
import { createServer } from "node:http";
import { spawn } from "node:child_process";
import { once } from "node:events";
import { fileURLToPath } from "node:url";

// Regression coverage for the wrapper/native parity review of master @ 1589e43 (findings
// F2-F4 = #537, F5-F7 = #538): actor-attribution parity (create_task, delete_task, the idea tools)
// and wrapper-vs-native contract drift (limit clamping, two stale tool/doc descriptions).
//
// Real stdio JSON-RPC and a real HTTP adapter; the fixture replaces only the REST server. This is
// a LOCAL COPY of the `withTransport` helper in atomic-projection-mcp.test.mjs (not exported
// there), extended to tolerate bodyless requests (GET/DELETE) — the original throws on those
// because `JSON.parse("")` is invalid for a request with no body.
async function withTransport(status, response, check) {
  const requests = [];
  const api = createServer(async (req, res) => {
    let raw = "";
    for await (const chunk of req) raw += chunk;
    requests.push({ method: req.method, url: req.url, headers: req.headers, body: raw.length ? JSON.parse(raw) : undefined });
    res.writeHead(status, { "Content-Type": "application/json" });
    res.end(response === undefined ? undefined : JSON.stringify(response));
  });
  api.listen(0, "127.0.0.1");
  await once(api, "listening");
  const child = spawn(process.execPath, [fileURLToPath(new URL("./mcp-server.mjs", import.meta.url))], {
    windowsHide: true,
    env: { ...process.env, KANBANFLOW_API_URL: `http://127.0.0.1:${api.address().port}`, KANBANFLOW_USAGE_LOG: "off" },
    stdio: ["pipe", "pipe", "pipe"],
  });
  const pending = new Map();
  let buffer = "";
  let nextId = 0;
  child.stdout.setEncoding("utf8");
  child.stdout.on("data", data => {
    buffer += data;
    let boundary;
    while ((boundary = buffer.indexOf("\n")) >= 0) {
      const message = JSON.parse(buffer.slice(0, boundary));
      buffer = buffer.slice(boundary + 1);
      const request = pending.get(message.id);
      if (request) { clearTimeout(request.timeout); pending.delete(message.id); request.resolve(message); }
    }
  });
  child.stderr.resume();
  child.on("exit", code => {
    for (const request of pending.values()) {
      clearTimeout(request.timeout);
      request.reject(new Error(`MCP fixture exited ${code}`));
    }
    pending.clear();
  });
  const rpc = (method, params) => new Promise((resolve, reject) => {
    const id = ++nextId;
    const timeout = setTimeout(() => { pending.delete(id); reject(new Error(`Timed out: ${method}`)); }, 10000);
    pending.set(id, { resolve, reject, timeout });
    child.stdin.write(JSON.stringify({ jsonrpc: "2.0", id, method, params }) + "\n");
  });
  try {
    const initialized = await rpc("initialize", { protocolVersion: "2024-11-05", capabilities: {}, clientInfo: { name: "mcp-parity-test", version: "1" } });
    assert.equal(initialized.error, undefined);
    child.stdin.write(JSON.stringify({ jsonrpc: "2.0", method: "notifications/initialized" }) + "\n");
    await check(rpc, requests);
  } finally {
    child.stdin.end();
    if (child.exitCode === null) child.kill();
    await new Promise(resolve => api.close(resolve));
  }
}

async function callTool(rpc, name, args) {
  const call = await rpc("tools/call", { name, arguments: args });
  assert.equal(call.error, undefined, `tools/call ${name} unexpectedly errored: ${JSON.stringify(call.error)}`);
  return call;
}

async function toolDescription(rpc, name) {
  const listing = await rpc("tools/list", {});
  const tool = listing.result.tools.find(t => t.name === name);
  assert.ok(tool, `tool ${name} not found in tools/list`);
  return tool;
}

function queryOf(url) {
  return new URL(url, "http://x").searchParams;
}

// ── F2: create_task actor parity ────────────────────────────────────────────

test("stdio create_task forwards an explicit actor (F2)", async () => {
  await withTransport(201, { id: 9, featureId: 3, name: "actor-passthrough-test" }, async (rpc, requests) => {
    await callTool(rpc, "create_task", { featureId: 3, name: "actor-passthrough-test", actor: "explicit-actor" });
    assert.equal(requests.length, 1);
    assert.equal(requests[0].method, "POST");
    assert.equal(requests[0].body.actor, "explicit-actor");
  });
});

test("stdio create_task defaults actor to mcp-agent when omitted (F2)", async () => {
  await withTransport(201, { id: 8 }, async (rpc, requests) => {
    await callTool(rpc, "create_task", { featureId: 3, name: "no-actor-test" });
    assert.equal(requests[0].body.actor, "mcp-agent");
  });
});

test("stdio create_task treats a whitespace-only actor as absent (F2)", async () => {
  await withTransport(201, { id: 10 }, async (rpc, requests) => {
    await callTool(rpc, "create_task", { featureId: 3, name: "whitespace-actor-test", actor: "   " });
    assert.equal(requests[0].body.actor, "mcp-agent");
  });
});

// ── F3: delete_task actor parity (wrapper half; the REST half is covered by
// tests/KanbanFlow.Tests/TaskDeleteActorEndpointTests.cs against the real route) ─────────────────

test("stdio delete_task forwards an explicit actor as a query parameter (F3)", async () => {
  await withTransport(204, undefined, async (rpc, requests) => {
    await callTool(rpc, "delete_task", { taskId: 8, actor: "explicit-actor" });
    assert.equal(requests.length, 1);
    assert.equal(requests[0].method, "DELETE");
    const url = new URL(requests[0].url, "http://x");
    assert.equal(url.pathname, "/api/tasks/8");
    assert.equal(url.searchParams.get("actor"), "explicit-actor");
  });
});

test("stdio delete_task defaults actor to mcp-agent when omitted (F3)", async () => {
  await withTransport(204, undefined, async (rpc, requests) => {
    await callTool(rpc, "delete_task", { taskId: 8 });
    assert.equal(queryOf(requests[0].url).get("actor"), "mcp-agent");
  });
});

test("stdio delete_task treats a whitespace-only actor as absent (F3)", async () => {
  await withTransport(204, undefined, async (rpc, requests) => {
    await callTool(rpc, "delete_task", { taskId: 8, actor: "   " });
    assert.equal(queryOf(requests[0].url).get("actor"), "mcp-agent");
  });
});

// ── F4: idea-tool actor defaults ────────────────────────────────────────────

test("stdio create_idea defaults actor to mcp-agent when omitted (F4)", async () => {
  await withTransport(201, { id: 1 }, async (rpc, requests) => {
    await callTool(rpc, "create_idea", { title: "idea-no-actor" });
    assert.equal(requests[0].body.actor, "mcp-agent");
  });
});

test("stdio create_idea treats a whitespace-only actor as absent (F4)", async () => {
  await withTransport(201, { id: 1 }, async (rpc, requests) => {
    await callTool(rpc, "create_idea", { title: "idea-ws-actor", actor: "  " });
    assert.equal(requests[0].body.actor, "mcp-agent");
  });
});

test("stdio create_idea forwards an explicit actor unchanged (F4 control)", async () => {
  await withTransport(201, { id: 1 }, async (rpc, requests) => {
    await callTool(rpc, "create_idea", { title: "idea-explicit-actor", actor: "explicit-actor" });
    assert.equal(requests[0].body.actor, "explicit-actor");
  });
});

test("stdio update_idea defaults actor to mcp-agent when omitted (F4)", async () => {
  await withTransport(200, { id: 1 }, async (rpc, requests) => {
    // expectedWorkflowVersion is ignored by this tool on master; included so this test keeps
    // passing unmodified if a future merge (e.g. #511) makes it required.
    await callTool(rpc, "update_idea", { ideaId: 1, priority: "Low", expectedWorkflowVersion: 0 });
    assert.equal(requests[0].body.actor, "mcp-agent");
  });
});

// Each handler trims on its own line, so whitespace handling and explicit forwarding are proven per
// tool: a default-only test cannot tell "defaults when omitted" from "always sends mcp-agent".
test("stdio update_idea treats a whitespace-only actor as absent (F4)", async () => {
  await withTransport(200, { id: 1 }, async (rpc, requests) => {
    await callTool(rpc, "update_idea", { ideaId: 1, priority: "Low", expectedWorkflowVersion: 0, actor: "   " });
    assert.equal(requests[0].body.actor, "mcp-agent");
  });
});

test("stdio update_idea forwards an explicit actor unchanged (F4 control)", async () => {
  await withTransport(200, { id: 1 }, async (rpc, requests) => {
    await callTool(rpc, "update_idea", { ideaId: 1, priority: "Low", expectedWorkflowVersion: 0, actor: "explicit-actor" });
    assert.equal(requests[0].body.actor, "explicit-actor");
  });
});

// promote_idea was left "PLAUSIBLE — NOT SHOWN" by the review (same code shape, not independently
// driven live). This is the first live exercise of it.
test("stdio promote_idea defaults actor to mcp-agent when omitted (F4)", async () => {
  await withTransport(200, { ideaId: 1, projectId: 2 }, async (rpc, requests) => {
    await callTool(rpc, "promote_idea", { ideaId: 1 });
    assert.equal(requests[0].body.actor, "mcp-agent");
  });
});

test("stdio promote_idea treats a whitespace-only actor as absent (F4)", async () => {
  await withTransport(200, { ideaId: 1, projectId: 2 }, async (rpc, requests) => {
    await callTool(rpc, "promote_idea", { ideaId: 1, actor: "   " });
    assert.equal(requests[0].body.actor, "mcp-agent");
  });
});

test("stdio promote_idea forwards an explicit actor unchanged (F4 control)", async () => {
  await withTransport(200, { ideaId: 1, projectId: 2 }, async (rpc, requests) => {
    await callTool(rpc, "promote_idea", { ideaId: 1, actor: "explicit-actor" });
    assert.equal(requests[0].body.actor, "explicit-actor");
  });
});

// ── F5: get_next_tasks / list_ideas clamp `limit` instead of rejecting it ───────────────────────

test("stdio get_next_tasks clamps an out-of-range limit instead of rejecting it (F5)", async () => {
  await withTransport(200, { projectId: 1, recommendations: [] }, async (rpc, requests) => {
    await callTool(rpc, "get_next_tasks", { projectId: 1, limit: 999 });
    assert.equal(queryOf(requests[0].url).get("limit"), "50");
    await callTool(rpc, "get_next_tasks", { projectId: 1, limit: -5 });
    assert.equal(queryOf(requests[1].url).get("limit"), "1");
  });
});

// Out-of-range-only values (999, -5 above) can't distinguish a real clamp from a mutant that
// always returns `min` regardless of input — every one of those cases wants `min` anyway. These
// in-range and exact-boundary pairs close that gap (a mutant turning `return value` into
// `return min` in optionalClampedInt survived the tests above unnoticed).
test("stdio get_next_tasks passes an in-range limit through unchanged (F5 boundary)", async () => {
  await withTransport(200, { projectId: 1, recommendations: [] }, async (rpc, requests) => {
    await callTool(rpc, "get_next_tasks", { projectId: 1, limit: 7 });
    assert.equal(queryOf(requests[0].url).get("limit"), "7", "an in-range value must pass through unchanged, not collapse to min");
    await callTool(rpc, "get_next_tasks", { projectId: 1, limit: 50 });
    assert.equal(queryOf(requests[1].url).get("limit"), "50", "the max itself is in-range and must not be altered");
    await callTool(rpc, "get_next_tasks", { projectId: 1, limit: 0 });
    assert.equal(queryOf(requests[2].url).get("limit"), "1", "one below min must clamp to min exactly");
    await callTool(rpc, "get_next_tasks", { projectId: 1, limit: 51 });
    assert.equal(queryOf(requests[3].url).get("limit"), "50", "one above max must clamp to max exactly");
  });
});

test("stdio get_next_tasks still rejects a non-integer limit (F5 control)", async () => {
  await withTransport(200, {}, async (rpc, requests) => {
    const call = await rpc("tools/call", { name: "get_next_tasks", arguments: { projectId: 1, limit: "abc" } });
    assert.equal(call.error?.code, -32602);
    assert.equal(requests.length, 0);
  });
});

// A safe-integer-but-not-Int32 limit must be REJECTED, not silently clamped: native's `int`
// parameter fails to bind it and REST's `int?` query binding answers 400 — clamping it here would
// hide a malformed request behind three different outcomes for the same input.
test("stdio get_next_tasks rejects a limit outside the Int32 range instead of clamping it (F5)", async () => {
  await withTransport(200, {}, async (rpc, requests) => {
    const call = await rpc("tools/call", { name: "get_next_tasks", arguments: { projectId: 1, limit: 3000000000 } });
    assert.equal(call.error?.code, -32602, `expected a -32602 rejection, got: ${JSON.stringify(call)}`);
    assert.equal(requests.length, 0, "an out-of-Int32-range limit must never reach REST, clamped or otherwise");
  });
});

// Both halves of the Int32 guard, at their exact edges. The case above only exercises the upper
// half, so a guard reduced to `value > INT32_MAX` (or an off-by-one `>=`) still passed every
// assertion in this file. One past each bound is rejected; each bound itself is
// accepted and then clamped like any other out-of-range limit.
test("stdio get_next_tasks accepts both Int32 extremes and rejects one past each (F5 boundary)", async () => {
  await withTransport(200, { projectId: 1, recommendations: [] }, async (rpc, requests) => {
    for (const limit of [2147483648, -2147483649]) {
      const call = await rpc("tools/call", { name: "get_next_tasks", arguments: { projectId: 1, limit } });
      assert.equal(call.error?.code, -32602, `limit ${limit}: expected a -32602 rejection, got: ${JSON.stringify(call)}`);
    }
    assert.equal(requests.length, 0, "a limit one past either Int32 bound must never reach REST");
    await callTool(rpc, "get_next_tasks", { projectId: 1, limit: 2147483647 });
    assert.equal(queryOf(requests[0].url).get("limit"), "50", "INT32_MAX itself is accepted, then clamped to max");
    await callTool(rpc, "get_next_tasks", { projectId: 1, limit: -2147483648 });
    assert.equal(queryOf(requests[1].url).get("limit"), "1", "INT32_MIN itself is accepted, then clamped to min");
  });
});

test("stdio list_ideas clamps an out-of-range limit instead of rejecting it (F5)", async () => {
  await withTransport(200, [], async (rpc, requests) => {
    await callTool(rpc, "list_ideas", { limit: 99999 });
    assert.equal(queryOf(requests[0].url).get("limit"), "500");
    await callTool(rpc, "list_ideas", { limit: -1 });
    assert.equal(queryOf(requests[1].url).get("limit"), "1");
  });
});

test("stdio list_ideas passes an in-range limit through unchanged (F5 boundary)", async () => {
  await withTransport(200, [], async (rpc, requests) => {
    await callTool(rpc, "list_ideas", { limit: 7 });
    assert.equal(queryOf(requests[0].url).get("limit"), "7", "an in-range value must pass through unchanged, not collapse to min");
    await callTool(rpc, "list_ideas", { limit: 500 });
    assert.equal(queryOf(requests[1].url).get("limit"), "500", "the max itself is in-range and must not be altered");
    await callTool(rpc, "list_ideas", { limit: 0 });
    assert.equal(queryOf(requests[2].url).get("limit"), "1", "one below min must clamp to min exactly");
    await callTool(rpc, "list_ideas", { limit: 501 });
    assert.equal(queryOf(requests[3].url).get("limit"), "500", "one above max must clamp to max exactly");
  });
});

// list_ideas shares optionalClampedInt with get_next_tasks; this pins that its call site actually goes
// through the Int32 guard rather than a plain clamp.
test("stdio list_ideas rejects a limit one past either Int32 bound instead of clamping it (F5)", async () => {
  await withTransport(200, [], async (rpc, requests) => {
    for (const limit of [2147483648, -2147483649]) {
      const call = await rpc("tools/call", { name: "list_ideas", arguments: { limit } });
      assert.equal(call.error?.code, -32602, `limit ${limit}: expected a -32602 rejection, got: ${JSON.stringify(call)}`);
    }
    assert.equal(requests.length, 0, "a limit one past either Int32 bound must never reach REST");
  });
});

// ── F6: reassign_task description no longer claims the (fixed) #83 gap ─────────────────────────

test("stdio reassign_task description no longer claims cross-project moves are permitted (F6)", async () => {
  await withTransport(200, {}, async (rpc) => {
    const tool = await toolDescription(rpc, "reassign_task");
    assert.ok(
      !tool.description.includes("the API today permits cross-project moves"),
      `reassign_task description still claims the fixed #83 gap: ${tool.description}`);
  });
});

// ── F7: read_graph description states the real 900-entity cap ──────────────────────────────────

test("stdio read_graph description states the real 900 cap, not 1000 (F7)", async () => {
  await withTransport(200, {}, async (rpc) => {
    const tool = await toolDescription(rpc, "read_graph");
    assert.ok(tool.description.includes("900"), `read_graph description missing the real cap: ${tool.description}`);
    assert.ok(!tool.description.includes("1000"), `read_graph description still claims the wrong cap: ${tool.description}`);
  });
});

// ── Onboarding instructions, guide resources, get_kanbanflow_guide, and wiki/sync parity ────────

test("stdio initialize returns server instructions and resources capability", async () => {
  await withTransport(200, {}, async (rpc) => {
    const init = await rpc("initialize", {
      protocolVersion: "2025-06-18",
      capabilities: {},
      clientInfo: { name: "onboarding-probe", version: "1.0" }
    });
    assert.equal(init.error, undefined);
    assert.ok(init.result.capabilities.resources, "expected capabilities.resources");
    assert.equal(typeof init.result.instructions, "string");
    for (const expected of ["list_projects", "get_project_context", "create_project_doc", "sync_project", "get_workspace_capabilities", "workflow_command", "Alex Rivera"]) {
      assert.ok(init.result.instructions.includes(expected), `initialize instructions missing '${expected}'`);
    }
  });
});

test("stdio resources/list, resources/read, and get_kanbanflow_guide return complete guide and docs section", async () => {
  await withTransport(200, {}, async (rpc, requests) => {
    const listed = await rpc("resources/list", {});
    for (const uri of ["kanbanflow://guide", "kanbanflow://docs/app", "kanbanflow://docs/tasks", "kanbanflow://docs/planning"]) {
      assert.ok(listed.result.resources.some(r => r.uri === uri), `resources/list missing '${uri}'`);
    }

    const templates = await rpc("resources/templates/list", {});
    assert.ok(templates.result.resourceTemplates.some(t => t.uriTemplate === "kanbanflow://guide/{topic}"));

    const readAll = await rpc("resources/read", { uri: "kanbanflow://guide" });
    assert.ok(readAll.result.contents[0].text.includes("# KanbanFlow MCP Server Guide"));

    const readWiki = await rpc("resources/read", { uri: "kanbanflow://guide/wiki" });
    assert.ok(readWiki.result.contents[0].text.includes("outline format"));

    const readDocsApp = await rpc("resources/read", { uri: "kanbanflow://docs/app" });
    assert.ok(readDocsApp.result.contents[0].text.includes("Task-as-Folder"));

    const readDocsTasks = await rpc("resources/read", { uri: "kanbanflow://docs/tasks" });
    assert.ok(readDocsTasks.result.contents[0].text.includes("### Overview"));
    assert.ok(readDocsTasks.result.contents[0].text.includes("### Technical Details & Workflow"));

    const readDocsPlanning = await rpc("resources/read", { uri: "kanbanflow://docs/planning" });
    assert.ok(readDocsPlanning.result.contents[0].text.includes("Project Charter"));
    assert.ok(readDocsPlanning.result.contents[0].text.includes("Executive Export"));

    const toolRes = await callTool(rpc, "get_kanbanflow_guide", { topic: "wiki" });
    const parsed = JSON.parse(toolRes.result.content[0].text);
    assert.equal(parsed.topic, "wiki");
    assert.ok(parsed.guide.includes("/api/projects/{projectId}/docs/assets/"));

    for (const docTopic of ["app", "tasks", "planning"]) {
      const topicRes = await callTool(rpc, "get_kanbanflow_guide", { topic: docTopic });
      const topicParsed = JSON.parse(topicRes.result.content[0].text);
      assert.equal(topicParsed.topic, docTopic);
      assert.ok(topicParsed.availableTopics.includes("planning"));
      assert.ok(topicParsed.guide.length > 100);
    }

    const invalid = await rpc("tools/call", { name: "get_kanbanflow_guide", arguments: { topic: "invalid-topic" } });
    assert.equal(invalid.error?.code, -32602);
    const invalidDocsUri = await rpc("resources/read", { uri: "kanbanflow://docs/unknown" });
    assert.equal(invalidDocsUri.error?.code, -32602);
    const malformedUri = await rpc("resources/read", { uri: "kanbanflow://guide/%E0%A4%A" });
    assert.equal(malformedUri.error?.code, -32602);
    assert.equal(requests.length, 0, "local guide calls must not hit REST");
  });
});

test("stdio wiki docs and sync_project tools route cleanly through REST", async () => {
  await withTransport(200, { id: 12, title: "Folder A", isFolder: true }, async (rpc, requests) => {
    await callTool(rpc, "list_project_docs", { projectId: 2 });
    assert.equal(requests[0].method, "GET");
    assert.equal(requests[0].url, "/api/projects/2/docs");

    await callTool(rpc, "create_project_doc", { projectId: 2, title: "Folder A", isFolder: true, actor: "Alex Rivera" });
    assert.equal(requests[1].method, "POST");
    assert.equal(requests[1].url, "/api/projects/2/docs");
    assert.equal(requests[1].body.isFolder, true);

    await callTool(rpc, "sync_project", { projectId: 2, actor: "Alex Rivera" });
    assert.equal(requests[2].method, "POST");
    assert.equal(requests[2].url, "/api/projects/2/sync");
  });
});

test("stdio create_task forwards parentTaskId for nested child subtasks", async () => {
  await withTransport(201, { id: 44, featureId: 3, parentTaskId: 12 }, async (rpc, requests) => {
    await callTool(rpc, "create_task", { featureId: 3, name: "nested-child", parentTaskId: 12 });
    assert.equal(requests.length, 1);
    assert.equal(requests[0].method, "POST");
    assert.equal(requests[0].body.parentTaskId, 12);
  });
});

test("stdio create_project and update_project forward repositoryName and repositoryUrl", async () => {
  await withTransport(200, { id: 5, name: "Repo Demo", repositoryName: "owner/repo", repositoryUrl: "https://github.com/owner/repo" }, async (rpc, requests) => {
    await callTool(rpc, "create_project", {
      name: "Repo Demo",
      repositoryName: "owner/repo",
      repositoryUrl: "https://github.com/owner/repo"
    });
    assert.equal(requests[0].method, "POST");
    assert.equal(requests[0].url, "/api/projects");
    assert.equal(requests[0].body.repositoryName, "owner/repo");
    assert.equal(requests[0].body.repositoryUrl, "https://github.com/owner/repo");

    await callTool(rpc, "update_project", {
      projectId: 5,
      name: "Repo Demo",
      repositoryName: "owner/updated",
      repositoryUrl: "https://github.com/owner/updated"
    });
    assert.equal(requests[1].method, "PUT");
    assert.equal(requests[1].url, "/api/projects/5");
    assert.equal(requests[1].body.repositoryName, "owner/updated");
    assert.equal(requests[1].body.repositoryUrl, "https://github.com/owner/updated");
  });
});

test("stdio create_project and update_project forward System Map settings", async () => {
  await withTransport(
    200,
    {
      id: 6,
      name: "Mapped Project",
      systemMapStudioUrl: "http://127.0.0.1:5130",
      systemMapSlug: "sbe",
      systemMapSourcePath: "https://example.com/sbe-map-data.js"
    },
    async (rpc, requests) => {
      await callTool(rpc, "create_project", {
        name: "Mapped Project",
        systemMapStudioUrl: "http://127.0.0.1:5130",
        systemMapSlug: "sbe",
        systemMapSourcePath: "https://example.com/sbe-map-data.js"
      });
      assert.equal(requests[0].method, "POST");
      assert.equal(requests[0].url, "/api/projects");
      assert.equal(requests[0].body.systemMapStudioUrl, "http://127.0.0.1:5130");
      assert.equal(requests[0].body.systemMapSlug, "sbe");
      assert.equal(requests[0].body.systemMapSourcePath, "https://example.com/sbe-map-data.js");

      await callTool(rpc, "update_project", {
        projectId: 6,
        name: "Mapped Project",
        systemMapStudioUrl: " ",
        systemMapSlug: "",
        systemMapSourcePath: "https://example.com/updated-map-data.js"
      });
      assert.equal(requests[1].method, "PUT");
      assert.equal(requests[1].url, "/api/projects/6");
      assert.equal(requests[1].body.systemMapStudioUrl, " ");
      assert.equal(requests[1].body.systemMapSlug, "");
      assert.equal(requests[1].body.systemMapSourcePath, "https://example.com/updated-map-data.js");
    }
  );
});

test("stdio claim_task advertises renewal, expiry, and audited takeover", async () => {
  await withTransport(500, undefined, async (rpc, requests) => {
    const claim = await toolDescription(rpc, "claim_task");
    assert.match(claim.description, /renew/i);
    assert.match(claim.description, /fresh claim/i);
    assert.match(claim.description, /\bTTL\b/);
    assert.match(claim.description, /TaskClaimStolen/);
    assert.deepEqual(requests, []);
  });
});

test("stdio create_task and update_task forward executiveSummary and clearExecutiveSummary", async () => {
  await withTransport(200, { id: 77, featureId: 3, name: "Exec Sum Task", executiveSummary: "Short summary" }, async (rpc, requests) => {
    await callTool(rpc, "create_task", {
      featureId: 3,
      name: "Exec Sum Task",
      description: "Technical steps",
      executiveSummary: "Plain leadership summary."
    });
    assert.equal(requests[0].method, "POST");
    assert.equal(requests[0].body.executiveSummary, "Plain leadership summary.");

    await callTool(rpc, "update_task", {
      taskId: 77,
      name: "Exec Sum Task",
      executiveSummary: "Updated leadership summary."
    });
    assert.equal(requests[1].method, "PUT");
    assert.equal(requests[1].body.executiveSummary, "Updated leadership summary.");
    assert.equal(requests[1].body.clearExecutiveSummary, undefined);

    await callTool(rpc, "update_task", {
      taskId: 77,
      name: "Exec Sum Task",
      clearExecutiveSummary: true
    });
    assert.equal(requests[2].method, "PUT");
    assert.equal(requests[2].body.clearExecutiveSummary, true);
  });
});

test("stdio docs guide mentions executiveSummary", async () => {
  await withTransport(200, {}, async (rpc) => {
    const readDocsTasks = await rpc("resources/read", { uri: "kanbanflow://docs/tasks" });
    assert.ok(readDocsTasks.result.contents[0].text.includes("executiveSummary"));
  });
});

test("stdio list_projects, create_project, and update_project forward company", async () => {
  await withTransport(
    200,
    { id: 12, name: "Company Demo", company: "BrewTopia" },
    async (rpc, requests) => {
      await callTool(rpc, "list_projects", { company: "BrewTopia" });
      assert.equal(requests[0].method, "GET");
      assert.equal(requests[0].url, "/api/projects?company=BrewTopia");

      await callTool(rpc, "create_project", {
        name: "Company Demo",
        company: "BrewTopia"
      });
      assert.equal(requests[1].method, "POST");
      assert.equal(requests[1].url, "/api/projects");
      assert.equal(requests[1].body.company, "BrewTopia");

      await callTool(rpc, "update_project", {
        projectId: 12,
        name: "Company Demo",
        company: "Heystack"
      });
      assert.equal(requests[2].method, "PUT");
      assert.equal(requests[2].url, "/api/projects/12");
      assert.equal(requests[2].body.company, "Heystack");

      await callTool(rpc, "update_project", {
        projectId: 12,
        name: "Company Demo",
        company: " "
      });
      assert.equal(requests[3].method, "PUT");
      assert.equal(requests[3].url, "/api/projects/12");
      assert.equal(requests[3].body.company, " ");
      await callTool(rpc, "update_project", {
        projectId: 12,
        company: "BrewTopia",
        targetVelocityPointsPerDay: 14.5,
        includeWeekendsInForecast: true,
        excludeUsHolidaysInForecast: false,
        actor: "Joel Fuller"
      });
      assert.equal(requests[4].method, "PUT");
      assert.equal(requests[4].url, "/api/projects/12");
      assert.equal(requests[4].headers["x-kanbanflow-actor"], "Joel Fuller");
      assert.equal(requests[4].body.name, undefined);
      assert.equal(requests[4].body.company, "BrewTopia");
      assert.equal(requests[4].body.targetVelocityPointsPerDay, 14.5);
      assert.equal(requests[4].body.includeWeekendsInForecast, true);
      assert.equal(requests[4].body.excludeUsHolidaysInForecast, false);

      await callTool(rpc, "update_project", {
        projectId: 12,
        clearTargetVelocity: true
      });
      assert.equal(requests[5].body.clearTargetVelocity, true);
      assert.equal(requests[5].body.targetVelocityPointsPerDay, undefined);
    }
  );
});

test("stdio project tools forward cardTypes and task tools forward cardType", async () => {
  await withTransport(200, { id: 88, name: "Card" }, async (rpc, requests) => {
    await callTool(rpc, "create_project", { name: "P", cardTypes: ["Bug", "Incident"] });
    assert.deepEqual(requests[0].body.cardTypes, ["Bug", "Incident"]);
    await callTool(rpc, "update_project", { projectId: 1, name: "P" });
    assert.equal("cardTypes" in requests[1].body, false);
    await callTool(rpc, "update_project", { projectId: 1, cardTypes: [] });
    assert.deepEqual(requests[2].body.cardTypes, []);

    await callTool(rpc, "create_task", { featureId: 3, name: "Card", cardType: "Bug" });
    assert.equal(requests[3].body.cardType, "Bug");
    await callTool(rpc, "update_task", { taskId: 88, name: "Card", cardType: "" });
    assert.equal(requests[4].body.cardType, "");
    await callTool(rpc, "update_task", { taskId: 88, name: "Card" });
    assert.equal("cardType" in requests[5].body, false);
  });
});

test("stdio create_task and update_task forward systemMapViewSlug, systemMapNodeId, and clearSystemMapLink", async () => {
  await withTransport(200, { id: 88, featureId: 3, name: "Map Task", systemMapViewSlug: "overview", systemMapNodeId: "api-svc" }, async (rpc, requests) => {
    await callTool(rpc, "create_task", {
      featureId: 3,
      name: "Map Task",
      systemMapViewSlug: "overview",
      systemMapNodeId: "api-svc"
    });
    assert.equal(requests[0].method, "POST");
    assert.equal(requests[0].body.systemMapViewSlug, "overview");
    assert.equal(requests[0].body.systemMapNodeId, "api-svc");

    await callTool(rpc, "update_task", {
      taskId: 88,
      name: "Map Task",
      systemMapViewSlug: "data",
      systemMapNodeId: "orders-db"
    });
    assert.equal(requests[1].method, "PUT");
    assert.equal(requests[1].body.systemMapViewSlug, "data");
    assert.equal(requests[1].body.systemMapNodeId, "orders-db");
    assert.equal(requests[1].body.clearSystemMapLink, undefined);

    await callTool(rpc, "update_task", {
      taskId: 88,
      name: "Map Task",
      clearSystemMapLink: true
    });
    assert.equal(requests[2].method, "PUT");
    assert.equal(requests[2].body.clearSystemMapLink, true);
  });
});

test("stdio create_project and update_project forward readinessPolicy", async () => {
  await withTransport(200, { id: 15, name: "Policy Demo", readinessPolicy: "EnforceWithApproval" }, async (rpc, requests) => {
    await callTool(rpc, "create_project", {
      name: "Policy Demo",
      readinessPolicy: "EnforceWithApproval"
    });
    assert.equal(requests[0].method, "POST");
    assert.equal(requests[0].url, "/api/projects");
    assert.equal(requests[0].body.readinessPolicy, "EnforceWithApproval");

    await callTool(rpc, "update_project", {
      projectId: 15,
      readinessPolicy: "Enforce"
    });
    assert.equal(requests[1].method, "PUT");
    assert.equal(requests[1].url, "/api/projects/15");
    assert.equal(requests[1].body.readinessPolicy, "Enforce");
  });
});

test("stdio create_task, update_task, assign_task, and approve_task_plan forward impact, plan, overrideReason, and approval", async () => {
  await withTransport(200, { id: 88, featureId: 3, name: "Readiness Task" }, async (rpc, requests) => {
    await callTool(rpc, "create_task", {
      featureId: 3,
      name: "Readiness Task",
      executiveSummary: "Plain summary",
      impact: "Why it matters",
      plan: "1. Do step -> AC-1",
      storyPoints: 5,
      overrideReason: "Emergency fix"
    });
    assert.equal(requests[0].method, "POST");
    assert.equal(requests[0].url, "/api/features/3/tasks");
    assert.equal(requests[0].body.impact, "Why it matters");
    assert.equal(requests[0].body.plan, "1. Do step -> AC-1");
    assert.equal(requests[0].body.storyPoints, 5);
    assert.equal(requests[0].body.overrideReason, "Emergency fix");

    await callTool(rpc, "update_task", {
      taskId: 88,
      name: "Readiness Task",
      impact: "Updated impact",
      plan: "Updated plan",
      overrideReason: "Hotfix"
    });
    assert.equal(requests[1].method, "PUT");
    assert.equal(requests[1].url, "/api/tasks/88");
    assert.equal(requests[1].body.impact, "Updated impact");
    assert.equal(requests[1].body.plan, "Updated plan");
    assert.equal(requests[1].body.overrideReason, "Hotfix");

    await callTool(rpc, "update_task", {
      taskId: 88,
      name: "Readiness Task",
      clearImpact: true,
      clearPlan: true
    });
    assert.equal(requests[2].body.clearImpact, true);
    assert.equal(requests[2].body.clearPlan, true);

    await callTool(rpc, "approve_task_plan", { taskId: 88, actor: "lead-reviewer" });
    assert.equal(requests[3].method, "POST");
    assert.equal(requests[3].url, "/api/tasks/88/plan/approve");
    assert.deepEqual(requests[3].body, { actor: "lead-reviewer" });

    await callTool(rpc, "assign_task", {
      taskId: 88,
      assignee: "dev-agent",
      startWork: true,
      overrideReason: "Approved triage"
    });
    assert.equal(requests[4].method, "PATCH");
    assert.equal(requests[4].url, "/api/tasks/88/assignee");
    assert.equal(requests[4].body.overrideReason, "Approved triage");
  });
});

test("stdio query_tasks and get_next_tasks forward ready, estimated, and planApproved filters", async () => {
  await withTransport(200, { items: [] }, async (rpc, requests) => {
    await callTool(rpc, "query_tasks", {
      projectId: 5,
      ready: true,
      estimated: false,
      planApproved: true
    });
    assert.equal(requests[0].method, "GET");
    assert.ok(requests[0].url.includes("ready=true"));
    assert.ok(requests[0].url.includes("estimated=false"));
    assert.ok(requests[0].url.includes("planApproved=true"));

    await callTool(rpc, "get_next_tasks", {
      projectId: 5,
      limit: 10,
      ready: true,
      estimated: true,
      planApproved: false
    });
    assert.equal(requests[1].method, "GET");
    assert.ok(requests[1].url.startsWith("/api/projects/5/next-tasks?"));
    assert.ok(requests[1].url.includes("limit=10"));
    assert.ok(requests[1].url.includes("ready=true"));
    assert.ok(requests[1].url.includes("estimated=true"));
    assert.ok(requests[1].url.includes("planApproved=false"));
  });
});

test("stdio acceptance criteria tools support completed and planReference parity", async () => {
  await withTransport(200, { id: 91, taskItemId: 88, text: "Check", completed: false, sortOrder: 0 }, async (rpc, requests) => {
    await callTool(rpc, "create_acceptance_criterion", {
      taskId: 88,
      text: "Verify endpoint",
      sortOrder: 0,
      completed: true,
      planReference: "Step 1"
    });
    assert.equal(requests[0].method, "POST");
    assert.equal(requests[0].url, "/api/tasks/88/acceptance-criteria");
    assert.deepEqual(requests[0].body, {
      text: "Verify endpoint",
      sortOrder: 0,
      completed: true,
      planReference: "Step 1"
    });

    await callTool(rpc, "update_acceptance_criterion", {
      acId: 91,
      planReference: "Step 2",
      clearPlanReference: true
    });
    assert.equal(requests[1].method, "PUT");
    assert.equal(requests[1].url, "/api/acceptance-criteria/91");
    assert.deepEqual(requests[1].body, {
      planReference: "Step 2",
      clearPlanReference: true
    });
  });
});

test("stdio initialize instructions and guide expose accurate readiness guidance and tools", async () => {
  await withTransport(200, {}, async (rpc) => {
    const init = await rpc("initialize", {
      protocolVersion: "2025-03-26",
      capabilities: {},
      clientInfo: { name: "parity-check", version: "1.0" }
    });
    const instructions = init.result.instructions;
    for (const token of ["ReadinessPolicy", "approve_task_plan", "get_step_context", "Unestimated", "four core items", "plan_approval"]) {
      assert.ok(instructions.includes(token), `Missing instruction token: ${token}`);
    }
    assert.ok(!instructions.includes("five fields"), "Instructions must not claim readiness checks five fields");
    assert.ok(!instructions.includes("InProgress` or `Done"), "Readiness gate applies to moves into InProgress, not Done");

    const tasksDoc = await rpc("resources/read", { uri: "kanbanflow://docs/tasks" });
    const tasksText = tasksDoc.result.contents[0].text;
    assert.ok(tasksText.includes("four core items"));
    assert.ok(!tasksText.includes("five fields"));

    const boardGuideCall = await callTool(rpc, "get_kanbanflow_guide", { topic: "board" });
    const boardGuide = JSON.parse(boardGuideCall.result.content[0].text);
    assert.ok(boardGuide.guide.includes("moving into `InProgress` from any other status"));
    assert.ok(!boardGuide.guide.includes("starting/completing unready leaf tasks"));

    const list = await rpc("tools/list", {});
    const toolNames = list.result.tools.map((t) => t.name);
    assert.ok(toolNames.includes("approve_task_plan"));
    assert.ok(toolNames.includes("get_step_context"));
    const updateTaskTool = list.result.tools.find((t) => t.name === "update_task");
    assert.ok(updateTaskTool);
    assert.ok(!updateTaskTool.inputSchema.properties.overrideReason.description.includes("or -> Done with unmet criteria"));
  });
});
