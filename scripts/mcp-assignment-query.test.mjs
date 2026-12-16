import test from "node:test";
import assert from "node:assert/strict";
import { createServer } from "node:http";
import { spawn } from "node:child_process";
import { once } from "node:events";
import { fileURLToPath } from "node:url";

async function withTransport(status, response, check) {
  const requests = [];
  const api = createServer(async (req, res) => {
    let raw = "";
    for await (const chunk of req) raw += chunk;
    requests.push({ method: req.method, url: req.url, body: raw.length ? JSON.parse(raw) : undefined });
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
  const rpc = (method, params) => new Promise((resolve, reject) => {
    const id = ++nextId;
    const timeout = setTimeout(() => { pending.delete(id); reject(new Error(`Timed out: ${method}`)); }, 10000);
    pending.set(id, { resolve, reject, timeout });
    child.stdin.write(JSON.stringify({ jsonrpc: "2.0", id, method, params }) + "\n");
  });
  try {
    const initialized = await rpc("initialize", { protocolVersion: "2024-11-05", capabilities: {}, clientInfo: { name: "mcp-assignment-query-test", version: "1" } });
    assert.equal(initialized.error, undefined);
    child.stdin.write(JSON.stringify({ jsonrpc: "2.0", method: "notifications/initialized" }) + "\n");
    await check(rpc, requests);
  } finally {
    child.stdin.end();
    if (child.exitCode === null) child.kill();
    await new Promise(resolve => api.close(resolve));
  }
}

test("stdio tools/list advertises query_tasks, get_active_work, and assign_task", async () => {
  await withTransport(200, {}, async (rpc) => {
    const listing = await rpc("tools/list", {});
    const names = new Set(listing.result.tools.map(t => t.name));
    assert.ok(names.has("query_tasks"));
    assert.ok(names.has("get_active_work"));
    assert.ok(names.has("assign_task"));
  });
});

test("stdio query_tasks forwards filters, clamps limit 1..500, and rejects non-integer or >Int32 limits", async () => {
  await withTransport(200, { total: 0, items: [] }, async (rpc, requests) => {
    const res = await rpc("tools/call", {
      name: "query_tasks",
      arguments: {
        projectIds: "7,11",
        worker: "Joel Fuller",
        status: "Todo,InProgress",
        externalNumber: 42,
        isBlocked: false,
        limit: 9999,
        offset: 5
      }
    });
    assert.equal(res.error, undefined);
    assert.equal(requests.length, 1);
    assert.equal(requests[0].method, "GET");
    const u = new URL(requests[0].url, "http://x");
    assert.equal(u.pathname, "/api/tasks");
    assert.equal(u.searchParams.get("projectIds"), "7,11");
    assert.equal(u.searchParams.get("worker"), "Joel Fuller");
    assert.equal(u.searchParams.get("status"), "Todo,InProgress");
    assert.equal(u.searchParams.get("externalNumber"), "42");
    assert.equal(u.searchParams.get("isBlocked"), "false");
    assert.equal(u.searchParams.get("limit"), "500");
    assert.equal(u.searchParams.get("offset"), "5");

    const clampLow = await rpc("tools/call", { name: "query_tasks", arguments: { limit: 0 } });
    assert.equal(clampLow.error, undefined);
    assert.equal(new URL(requests[1].url, "http://x").searchParams.get("limit"), "1");

    const badStr = await rpc("tools/call", { name: "query_tasks", arguments: { limit: "bad" } });
    assert.equal(badStr.error?.code, -32602);
    const badOverflow = await rpc("tools/call", { name: "query_tasks", arguments: { limit: 3000000000 } });
    assert.equal(badOverflow.error?.code, -32602);
  });
});

test("stdio get_active_work routes global vs project-scoped endpoints", async () => {
  await withTransport(200, { workers: [] }, async (rpc, requests) => {
    await rpc("tools/call", { name: "get_active_work", arguments: { worker: "FLEET_View", includeDone: true } });
    let u = new URL(requests[0].url, "http://x");
    assert.equal(u.pathname, "/api/tasks/active-work");
    assert.equal(u.searchParams.get("worker"), "FLEET_View");
    assert.equal(u.searchParams.get("includeDone"), "true");

    await rpc("tools/call", { name: "get_active_work", arguments: { projectId: 11, exactMatch: true } });
    u = new URL(requests[1].url, "http://x");
    assert.equal(u.pathname, "/api/projects/11/active-work");
    assert.equal(u.searchParams.get("exactMatch"), "true");
  });
});

test("stdio assign_task and claim_task forward assignee, actor default, and assignToActor", async () => {
  await withTransport(200, { id: 12 }, async (rpc, requests) => {
    await rpc("tools/call", {
      name: "assign_task",
      arguments: { taskId: 12, assignee: "claude-opus", claim: true, startWork: true }
    });
    assert.equal(requests[0].method, "PATCH");
    assert.equal(requests[0].url, "/api/tasks/12/assignee");
    assert.deepEqual(requests[0].body, {
      assignee: "claude-opus",
      actor: "mcp-agent",
      claim: true,
      startWork: true
    });

    await rpc("tools/call", {
      name: "claim_task",
      arguments: { taskId: 12, actor: "claude-opus", assignToActor: true }
    });
    assert.equal(requests[1].method, "POST");
    assert.equal(requests[1].url, "/api/tasks/12/claim");
    assert.deepEqual(requests[1].body, { actor: "claude-opus", assignToActor: true });
  });
});
