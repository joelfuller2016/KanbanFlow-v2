import test from "node:test";
import assert from "node:assert/strict";
import { createServer } from "node:http";
import { spawn } from "node:child_process";
import { once } from "node:events";
import { fileURLToPath } from "node:url";

async function withTransport(handler, check) {
  const requests = [];
  const api = createServer(async (req, res) => {
    let raw = "";
    for await (const chunk of req) raw += chunk;
    const body = raw.length ? JSON.parse(raw) : undefined;
    requests.push({ method: req.method, url: req.url, body });
    const result = handler(req, body);
    res.writeHead(result.status, { "Content-Type": "application/json" });
    res.end(result.body === undefined ? undefined : JSON.stringify(result.body));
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
    await rpc("initialize", { protocolVersion: "2024-11-05", capabilities: {}, clientInfo: { name: "fleet-mcp-test", version: "1" } });
    child.stdin.write(JSON.stringify({ jsonrpc: "2.0", method: "notifications/initialized" }) + "\n");
    await check(rpc, requests);
  } finally {
    child.stdin.end();
    if (child.exitCode === null) child.kill();
    await new Promise(resolve => api.close(resolve));
  }
}

test("stdio tools/list advertises fleet memory, handoff and lease tools", async () => {
  await withTransport(() => ({ status: 200, body: {} }), async rpc => {
    const listing = await rpc("tools/list", {});
    const names = listing.result.tools.map(t => t.name);
    for (const name of [
      "list_project_memory", "create_project_memory", "delete_project_memory",
      "list_task_handoffs", "create_task_handoff",
      "get_task_lease", "acquire_task_lease", "heartbeat_task_lease", "release_task_lease",
      "report_fleet_capabilities", "get_task_fleet_activity", "get_task_fleet_routing"
    ]) {
      assert.ok(names.includes(name), `missing ${name}`);
    }
  });
});

test("stdio create_project_memory and acquire_task_lease forward to REST", async () => {
  await withTransport((req) => {
    if (req.method === "POST" && req.url === "/api/projects/51/memory")
      return { status: 201, body: { id: 4, projectId: 51, title: "Ports" } };
    if (req.method === "POST" && req.url === "/api/tasks/9/lease")
      return { status: 200, body: { taskId: 9, laneId: "claude-1" } };
    return { status: 404, body: { message: "unexpected" } };
  }, async (rpc, requests) => {
    const memory = await rpc("tools/call", {
      name: "create_project_memory",
      arguments: { projectId: 51, title: "Ports", content: "    Use 5123", agentName: "claude-1" }
    });
    assert.equal(memory.error, undefined);
    assert.equal(requests[0].body.content, "    Use 5123");
    const lease = await rpc("tools/call", {
      name: "acquire_task_lease",
      arguments: { taskId: 9, machineId: "pc:Birch", laneId: "claude-1", ttlSeconds: 30 }
    });
    assert.equal(lease.error, undefined);
    assert.equal(requests[0].url, "/api/projects/51/memory");
    assert.equal(requests[1].url, "/api/tasks/9/lease");
  });
});

test("stdio report_fleet_capabilities and card fleet reads forward to REST", async () => {
  await withTransport((req) => {
    if (req.method === "POST" && req.url === "/api/fleet/heartbeat")
      return { status: 200, body: { machineId: "pc:Birch", capabilities: [{ name: "claude", available: true }] } };
    if (req.method === "GET" && req.url === "/api/tasks/9/fleet-activity")
      return { status: 200, body: { taskId: 9, handoffs: [] } };
    if (req.method === "GET" && req.url === "/api/tasks/9/fleet-routing")
      return { status: 200, body: { card: { taskId: 9, assignedRole: "backend" } } };
    return { status: 404, body: { message: "unexpected" } };
  }, async (rpc, requests) => {
    const heartbeat = await rpc("tools/call", {
      name: "report_fleet_capabilities",
      arguments: { machineId: "pc:Birch", capabilities: [{ name: "claude", available: true }] }
    });
    assert.equal(heartbeat.error, undefined);
    const activity = await rpc("tools/call", { name: "get_task_fleet_activity", arguments: { taskId: 9 } });
    assert.equal(activity.error, undefined);
    const routing = await rpc("tools/call", { name: "get_task_fleet_routing", arguments: { taskId: 9 } });
    assert.equal(routing.error, undefined);
    assert.deepEqual(requests.map(r => r.url), [
      "/api/fleet/heartbeat",
      "/api/tasks/9/fleet-activity",
      "/api/tasks/9/fleet-routing"
    ]);
  });
});
