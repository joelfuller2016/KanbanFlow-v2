import test from "node:test";
import assert from "node:assert/strict";
import { createServer } from "node:http";
import { spawn } from "node:child_process";
import { once } from "node:events";
import { fileURLToPath } from "node:url";
import { directoryTools, directoryToolNames } from "./directory-tools.mjs";
import { mailToolNames } from "./mail-tools.mjs";

// KF-39: the stdio wrapper lists the people and companies tools with the native schemas and forwards
// each call, unchanged, to the native POST /mcp endpoint. Real stdio JSON-RPC; the fixture replaces only the app.
async function withWrapper(nativeResult, check) {
  const requests = [];
  const api = createServer(async (req, res) => {
    let raw = "";
    for await (const chunk of req) raw += chunk;
    const body = raw.length ? JSON.parse(raw) : undefined;
    requests.push({ method: req.method, url: req.url, body });
    res.writeHead(200, { "Content-Type": "application/json" });
    res.end(JSON.stringify({ jsonrpc: "2.0", id: body?.id ?? 1, result: nativeResult }));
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
      pending.get(message.id)?.(message);
    }
  });
  child.stderr.resume();
  const rpc = (method, params) => new Promise((resolve, reject) => {
    const id = ++nextId;
    const timeout = setTimeout(() => reject(new Error(`Timed out: ${method}`)), 10000);
    pending.set(id, message => { clearTimeout(timeout); resolve(message); });
    child.stdin.write(JSON.stringify({ jsonrpc: "2.0", id, method, params }) + "\n");
  });
  try {
    await rpc("initialize", { protocolVersion: "2024-11-05", capabilities: {}, clientInfo: { name: "directory-tools-test", version: "1" } });
    child.stdin.write(JSON.stringify({ jsonrpc: "2.0", method: "notifications/initialized" }) + "\n");
    await check(rpc, requests);
  } finally {
    child.stdin.end();
    if (child.exitCode === null) child.kill();
    await new Promise(resolve => api.close(resolve));
  }
}

test("the wrapper lists every people and companies tool with the native schema", async () => {
  await withWrapper({}, async rpc => {
    const listing = await rpc("tools/list", {});
    const listed = new Map(listing.result.tools.map(tool => [tool.name, tool]));
    assert.equal(directoryTools.length, 20);
    for (const tool of directoryTools) {
      assert.ok(listed.has(tool.name), `${tool.name} is listed`);
      assert.deepEqual(listed.get(tool.name).inputSchema, tool.inputSchema);
      assert.equal(listing.result.tools.filter(t => t.name === tool.name).length, 1, `${tool.name} is listed once`);
      assert.ok(!mailToolNames.has(tool.name), `${tool.name} is not also a mail tool`);
    }
    assert.ok(directoryToolNames.has("get_company_timeline"));
    assert.deepEqual(directoryTools.find(t => t.name === "merge_people").inputSchema.required, ["personId", "mergePersonIds"]);
  });
});

test("people and companies tool calls are forwarded unchanged to the native MCP endpoint", async () => {
  const page = { items: [{ id: 3, name: "Jordan Ellis", status: "Suggested" }], total: 1, nextCursor: null };
  await withWrapper({ content: [{ type: "text", text: JSON.stringify(page) }] }, async (rpc, requests) => {
    const args = { query: "jordan", status: "Suggested", projectId: 14, limit: 5 };
    const call = await rpc("tools/call", { name: "list_people", arguments: args });
    assert.equal(call.error, undefined);
    assert.deepEqual(JSON.parse(call.result.content[0].text), page);
    const merge = { personId: 3, mergePersonIds: [4, 5], actor: "Alex Rivera" };
    const merged = await rpc("tools/call", { name: "merge_people", arguments: merge });
    assert.equal(merged.error, undefined);
    const forwarded = requests.filter(r => r.url === "/mcp");
    assert.equal(forwarded.length, 2);
    assert.ok(forwarded.every(r => r.method === "POST" && r.body.method === "tools/call"));
    assert.equal(forwarded[0].body.params.name, "list_people");
    assert.deepEqual(forwarded[0].body.params.arguments, args);
    assert.equal(forwarded[1].body.params.name, "merge_people");
    assert.deepEqual(forwarded[1].body.params.arguments, merge);
  });
});

test("a native people and companies tool error reaches the caller as an error", async () => {
  await withWrapper({ isError: true, content: [{ type: "text", text: "Person 999 not found." }] }, async rpc => {
    const call = await rpc("tools/call", { name: "get_person", arguments: { personId: 999 } });
    const text = call.error?.message ?? call.result?.content?.[0]?.text ?? "";
    assert.ok(call.error || call.result?.isError, "the call is reported as failed");
    assert.match(text, /not found/);
  });
});
