import test from "node:test";
import assert from "node:assert/strict";
import { createServer } from "node:http";
import { spawn } from "node:child_process";
import { once } from "node:events";
import { fileURLToPath } from "node:url";
import { mailTools, mailToolNames } from "./mail-tools.mjs";

// KF-37, KF-43: the stdio wrapper lists the mail tools with the native schemas and forwards each call,
// unchanged, to the native POST /mcp endpoint. Real stdio JSON-RPC; the fixture replaces only the app.
async function withWrapper(nativeResult, check, { delayMs = 0, env = {} } = {}) {
  const requests = [];
  const api = createServer(async (req, res) => {
    let raw = "";
    for await (const chunk of req) raw += chunk;
    const body = raw.length ? JSON.parse(raw) : undefined;
    requests.push({ method: req.method, url: req.url, body });
    if (delayMs) await new Promise(resolve => setTimeout(resolve, delayMs));
    res.writeHead(200, { "Content-Type": "application/json" });
    res.end(JSON.stringify({ jsonrpc: "2.0", id: body?.id ?? 1, result: nativeResult }));
  });
  api.listen(0, "127.0.0.1");
  await once(api, "listening");
  const child = spawn(process.execPath, [fileURLToPath(new URL("./mcp-server.mjs", import.meta.url))], {
    windowsHide: true,
    env: { ...process.env, KANBANFLOW_API_URL: `http://127.0.0.1:${api.address().port}`, KANBANFLOW_USAGE_LOG: "off", ...env },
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
    await rpc("initialize", { protocolVersion: "2024-11-05", capabilities: {}, clientInfo: { name: "mail-tools-test", version: "1" } });
    child.stdin.write(JSON.stringify({ jsonrpc: "2.0", method: "notifications/initialized" }) + "\n");
    await check(rpc, requests);
  } finally {
    child.stdin.end();
    if (child.exitCode === null) child.kill();
    await new Promise(resolve => api.close(resolve));
  }
}

test("the wrapper lists every mail tool with the native schema", async () => {
  await withWrapper({}, async rpc => {
    const listing = await rpc("tools/list", {});
    const listed = new Map(listing.result.tools.map(tool => [tool.name, tool]));
    assert.equal(mailTools.length, 32);
    for (const tool of mailTools) {
      assert.ok(listed.has(tool.name), `${tool.name} is listed`);
      assert.deepEqual(listed.get(tool.name).inputSchema, tool.inputSchema);
    }
    assert.ok(mailToolNames.has("list_project_mail"));
    assert.ok(mailToolNames.has("set_mail_account_imap"));
  });
});

test("the IMAP settings call reaches the native endpoint unchanged and nothing else", async () => {
  const account = { id: 3, provider: "Imap", connected: true, imap: { host: "imap.example.org", port: 993, useSsl: true, username: "sam" } };
  await withWrapper({ content: [{ type: "text", text: JSON.stringify(account) }] }, async (rpc, requests) => {
    const args = { accountId: 3, host: "imap.example.org", username: "sam", password: "app-password-1", actor: "Alex Rivera" };
    const call = await rpc("tools/call", { name: "set_mail_account_imap", arguments: args });
    assert.equal(call.error, undefined);
    assert.deepEqual(JSON.parse(call.result.content[0].text), account);
    assert.deepEqual(requests.map(r => `${r.method} ${r.url}`), ["POST /mcp"]);
    assert.equal(requests[0].body.params.name, "set_mail_account_imap");
    assert.deepEqual(requests[0].body.params.arguments, args);
  });
});

test("mail tool calls are forwarded unchanged to the native MCP endpoint", async () => {
  const page = { items: [{ id: 7, subject: "Kickoff" }], total: 1, nextCursor: null };
  await withWrapper({ content: [{ type: "text", text: JSON.stringify(page) }] }, async (rpc, requests) => {
    const args = { projectId: 14, limit: 5, kind: "Meeting", query: "kickoff" };
    const call = await rpc("tools/call", { name: "list_project_mail", arguments: args });
    assert.equal(call.error, undefined);
    assert.deepEqual(JSON.parse(call.result.content[0].text), page);
    const forwarded = requests.filter(r => r.url === "/mcp");
    assert.equal(forwarded.length, 1);
    assert.equal(forwarded[0].method, "POST");
    assert.equal(forwarded[0].body.method, "tools/call");
    assert.equal(forwarded[0].body.params.name, "list_project_mail");
    assert.deepEqual(forwarded[0].body.params.arguments, args);
  });
});

test("a native mail tool error reaches the caller as an error", async () => {
  await withWrapper({ isError: true, content: [{ type: "text", text: "Project 999 not found." }] }, async rpc => {
    const call = await rpc("tools/call", { name: "get_mail_message", arguments: { messageId: 999 } });
    const text = call.error?.message ?? call.result?.content?.[0]?.text ?? "";
    assert.ok(call.error || call.result?.isError, "the call is reported as failed");
    assert.match(text, /not found/);
  });
});

test("a mail sync gets a longer native timeout than an ordinary call", async () => {
  const done = { content: [{ type: "text", text: JSON.stringify({ status: "completed" }) }] };
  await withWrapper(done, async rpc => {
    const sync = await rpc("tools/call", { name: "sync_mail_account", arguments: { accountId: 1 } });
    assert.equal(sync.error, undefined);
    assert.equal(JSON.parse(sync.result.content[0].text).status, "completed");
    const list = await rpc("tools/call", { name: "list_mail_accounts", arguments: {} });
    const text = list.error?.message ?? list.result?.content?.[0]?.text ?? "";
    assert.match(text, /timed out after 300ms/);
  }, { delayMs: 800, env: { KANBANFLOW_MCP_TIMEOUT_MS: "300" } });
});
