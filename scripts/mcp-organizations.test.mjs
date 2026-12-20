import test from "node:test";
import assert from "node:assert/strict";
import { createServer } from "node:http";
import { spawn } from "node:child_process";
import { once } from "node:events";
import { fileURLToPath } from "node:url";

// KF-44: the stdio wrapper's organization tools and the organization fields of the project tools
// forward to the same REST routes the native tools use. Real stdio JSON-RPC and a real HTTP
// adapter; the fixture replaces only the REST server (same helper as mcp-parity.test.mjs, which
// does not export it).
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
    const initialized = await rpc("initialize", { protocolVersion: "2024-11-05", capabilities: {}, clientInfo: { name: "mcp-organizations-test", version: "1" } });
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

test("stdio tools/list advertises the organization tools and the project organization fields", async () => {
  await withTransport(200, {}, async (rpc) => {
    const { tools } = (await rpc("tools/list", {})).result;
    for (const name of ["list_organizations", "create_organization", "update_organization", "delete_organization"]) {
      assert.ok(tools.some(t => t.name === name), `tools/list is missing ${name}`);
    }
    const props = name => tools.find(t => t.name === name).inputSchema.properties;
    assert.ok(props("list_projects").organizationId);
    assert.ok(props("create_project").organizationId && props("create_project").organizationName);
    assert.ok(props("update_project").organizationId && props("update_project").organizationName && props("update_project").clearOrganization);
  });
});

test("stdio organization tools forward to /api/organizations with the actor", async () => {
  await withTransport(200, { id: 4, name: "SBE" }, async (rpc, requests) => {
    await callTool(rpc, "list_organizations", {});
    assert.equal(requests[0].method, "GET");
    assert.equal(requests[0].url, "/api/organizations");

    await callTool(rpc, "create_organization", { name: "SBE", description: "State client", actor: "Joel Fuller" });
    assert.equal(requests[1].method, "POST");
    assert.equal(requests[1].url, "/api/organizations");
    assert.deepEqual(requests[1].body, { name: "SBE", description: "State client", actor: "Joel Fuller" });
    assert.equal(requests[1].headers["x-kanbanflow-actor"], "Joel Fuller");

    await callTool(rpc, "update_organization", { organizationId: 4, name: "SBE Illinois" });
    assert.equal(requests[2].method, "PUT");
    assert.equal(requests[2].url, "/api/organizations/4");
    assert.equal(requests[2].body.name, "SBE Illinois");
    assert.equal(requests[2].body.actor, "mcp-agent");

    await callTool(rpc, "update_organization", { organizationId: 4, description: " " });
    assert.equal(requests[3].body.description, " ");
    assert.equal(requests[3].body.name, undefined);
  });
});

test("stdio delete_organization sends the actor as a query parameter", async () => {
  await withTransport(204, undefined, async (rpc, requests) => {
    const call = await callTool(rpc, "delete_organization", { organizationId: 4, actor: "Joel Fuller" });
    assert.equal(requests[0].method, "DELETE");
    assert.equal(requests[0].url, "/api/organizations/4?actor=Joel%20Fuller");
    assert.match(call.result.content[0].text, /Organization deleted/);
  });
});

test("stdio project tools forward organizationId, organizationName and clearOrganization", async () => {
  await withTransport(200, { id: 12, name: "Website", organizationId: 4 }, async (rpc, requests) => {
    await callTool(rpc, "list_projects", { organizationId: 4 });
    assert.equal(requests[0].url, "/api/projects?organizationId=4");

    await callTool(rpc, "list_projects", { company: "BrewTopia", organizationId: 4 });
    assert.equal(requests[1].url, "/api/projects?company=BrewTopia&organizationId=4");

    await callTool(rpc, "create_project", { name: "Website", organizationId: 4 });
    assert.equal(requests[2].method, "POST");
    assert.equal(requests[2].body.organizationId, 4);

    await callTool(rpc, "create_project", { name: "Payroll", organizationName: "BrewTopia" });
    assert.equal(requests[3].body.organizationName, "BrewTopia");
    assert.equal(requests[3].body.organizationId, undefined);

    await callTool(rpc, "update_project", { projectId: 12, organizationId: 5 });
    assert.equal(requests[4].method, "PUT");
    assert.equal(requests[4].url, "/api/projects/12");
    assert.equal(requests[4].body.organizationId, 5);
    assert.equal(requests[4].body.clearOrganization, undefined);

    await callTool(rpc, "update_project", { projectId: 12, clearOrganization: true });
    assert.equal(requests[5].body.clearOrganization, true);

    await callTool(rpc, "update_project", { projectId: 12, organizationName: " " });
    assert.equal(requests[6].body.organizationName, " ");
  });
});

test("stdio project tools reject a non-integer organizationId before calling REST", async () => {
  await withTransport(200, {}, async (rpc, requests) => {
    const call = await rpc("tools/call", { name: "update_project", arguments: { projectId: 12, organizationId: "four" } });
    assert.ok(call.error || call.result?.isError, `expected an error, got ${JSON.stringify(call)}`);
    assert.equal(requests.length, 0);
  });
});
