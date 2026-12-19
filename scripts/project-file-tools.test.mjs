import test from "node:test";
import assert from "node:assert/strict";
import { createServer } from "node:http";
import { spawn } from "node:child_process";
import { once } from "node:events";
import { fileURLToPath } from "node:url";
import { projectFileTools, projectFileToolNames } from "./project-file-tools.mjs";

// KF-41: the stdio wrapper lists the Files workspace tools with the native schemas and forwards each
// call, unchanged, to the native POST /mcp endpoint. Real stdio JSON-RPC; the fixture replaces only the app.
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
    await rpc("initialize", { protocolVersion: "2024-11-05", capabilities: {}, clientInfo: { name: "project-file-tools-test", version: "1" } });
    child.stdin.write(JSON.stringify({ jsonrpc: "2.0", method: "notifications/initialized" }) + "\n");
    await check(rpc, requests);
  } finally {
    child.stdin.end();
    if (child.exitCode === null) child.kill();
    await new Promise(resolve => api.close(resolve));
  }
}

test("the wrapper lists every Files workspace tool with the native schema", async () => {
  await withWrapper({}, async rpc => {
    const listing = await rpc("tools/list", {});
    const listed = new Map(listing.result.tools.map(tool => [tool.name, tool]));
    assert.deepEqual([...projectFileToolNames].sort(), ["add_file_location", "add_project_file_link", "browse_file_location", "gather_project_files",
      "get_project_file", "link_project_file_to_task", "list_file_locations", "list_project_files", "refresh_project_files", "remove_file_location",
      "save_project_file_copy", "update_file_location", "upload_project_file"]);
    for (const tool of projectFileTools) {
      assert.ok(listed.has(tool.name), `${tool.name} is listed`);
      assert.deepEqual(listed.get(tool.name).inputSchema, tool.inputSchema);
      assert.equal(listed.get(tool.name).description, tool.description);
    }
    assert.deepEqual(listed.get("add_file_location").inputSchema.required, ["projectId", "kind", "name"]);
  });
});

test("Files workspace tool calls are forwarded unchanged to the native MCP endpoint", async () => {
  const file = { id: 4, title: "scope-draft.txt", sourceKind: "MailAttachment" };
  await withWrapper({ content: [{ type: "text", text: JSON.stringify(file) }] }, async (rpc, requests) => {
    for (const [name, args] of [
      ["list_project_files", { projectId: 3 }],
      ["gather_project_files", { projectId: 3 }],
      ["save_project_file_copy", { projectId: 3, fileId: 4, format: "pdf" }],
      ["link_project_file_to_task", { projectId: 3, fileId: 4, taskId: 9 }],
    ]) {
      const call = await rpc("tools/call", { name, arguments: args });
      assert.equal(call.error, undefined);
      assert.deepEqual(JSON.parse(call.result.content[0].text), file);
      const forwarded = requests.at(-1);
      assert.equal(forwarded.url, "/mcp");
      assert.equal(forwarded.body.params.name, name);
      assert.deepEqual(forwarded.body.params.arguments, args);
    }
  });
});

test("the guide's files topic covers the Files workspace on stdio", async () => {
  await withWrapper({}, async (rpc, requests) => {
    const call = await rpc("tools/call", { name: "get_kanbanflow_guide", arguments: { topic: "files" } });
    const parsed = JSON.parse(call.result.content[0].text);
    assert.match(parsed.guide, /gather_project_files/);
    assert.match(parsed.guide, /add_file_location/);
    assert.equal(requests.length, 0, "the guide is local to the wrapper");
  });
});
