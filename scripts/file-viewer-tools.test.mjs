import test from "node:test";
import assert from "node:assert/strict";
import { createServer } from "node:http";
import { spawn } from "node:child_process";
import { once } from "node:events";
import { fileURLToPath } from "node:url";
import { fileViewerTools, fileViewerToolNames } from "./file-viewer-tools.mjs";

// KF-42: the stdio wrapper lists the file viewer tools with the native schemas and forwards each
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
    await rpc("initialize", { protocolVersion: "2024-11-05", capabilities: {}, clientInfo: { name: "file-viewer-tools-test", version: "1" } });
    child.stdin.write(JSON.stringify({ jsonrpc: "2.0", method: "notifications/initialized" }) + "\n");
    await check(rpc, requests);
  } finally {
    child.stdin.end();
    if (child.exitCode === null) child.kill();
    await new Promise(resolve => api.close(resolve));
  }
}

test("the wrapper lists every file viewer tool with the native schema", async () => {
  await withWrapper({}, async rpc => {
    const listing = await rpc("tools/list", {});
    const listed = new Map(listing.result.tools.map(tool => [tool.name, tool]));
    assert.deepEqual([...fileViewerToolNames], ["get_file_viewer_capabilities", "get_file_viewer", "convert_file_to_pdf"]);
    for (const tool of fileViewerTools) {
      assert.ok(listed.has(tool.name), `${tool.name} is listed`);
      assert.deepEqual(listed.get(tool.name).inputSchema, tool.inputSchema);
      assert.equal(listed.get(tool.name).description, tool.description);
    }
    assert.deepEqual(Object.keys(listed.get("get_file_viewer").inputSchema.properties), ["attachmentId", "projectId", "assetPath", "mailAttachmentId"]);
  });
});

test("file viewer tool calls are forwarded unchanged to the native MCP endpoint", async () => {
  const descriptor = { fileName: "plan.docx", viewer: "Word", contentUrl: "/api/attachments/7" };
  await withWrapper({ content: [{ type: "text", text: JSON.stringify(descriptor) }] }, async (rpc, requests) => {
    for (const [name, args] of [
      ["get_file_viewer", { attachmentId: 7 }],
      ["get_file_viewer", { projectId: 3, assetPath: "Documentation/plan.docx" }],
      ["convert_file_to_pdf", { attachmentId: 9 }],
      ["get_file_viewer_capabilities", {}],
    ]) {
      const call = await rpc("tools/call", { name, arguments: args });
      assert.equal(call.error, undefined);
      assert.deepEqual(JSON.parse(call.result.content[0].text), descriptor);
      const forwarded = requests.at(-1);
      assert.equal(forwarded.url, "/mcp");
      assert.equal(forwarded.method, "POST");
      assert.equal(forwarded.body.method, "tools/call");
      assert.equal(forwarded.body.params.name, name);
      assert.deepEqual(forwarded.body.params.arguments, args);
    }
    assert.ok(requests.every(request => request.url === "/mcp"), "no REST route is called");
  });
});

test("a native file viewer error reaches the caller as an error", async () => {
  await withWrapper({ isError: true, content: [{ type: "text", text: "Attachment 999 not found." }] }, async rpc => {
    const call = await rpc("tools/call", { name: "get_file_viewer", arguments: { attachmentId: 999 } });
    const text = call.error?.message ?? call.result?.content?.[0]?.text ?? "";
    assert.ok(call.error || call.result?.isError, "the call is reported as failed");
    assert.match(text, /not found/);
  });
});

test("the guide has a files topic on stdio", async () => {
  await withWrapper({}, async (rpc, requests) => {
    const call = await rpc("tools/call", { name: "get_kanbanflow_guide", arguments: { topic: "files" } });
    const parsed = JSON.parse(call.result.content[0].text);
    assert.equal(parsed.topic, "files");
    assert.ok(parsed.availableTopics.includes("files"));
    assert.match(parsed.guide, /get_file_viewer/);
    assert.match(parsed.guide, /LibreOffice/);
    assert.equal(requests.length, 0, "the guide is local to the wrapper");
  });
});
