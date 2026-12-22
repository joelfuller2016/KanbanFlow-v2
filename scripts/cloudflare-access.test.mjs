// Cloudflare Access service-token support in the stdio MCP wrapper (cloudflare-access.mjs and its
// two call sites in mcp-server.mjs: restJson and nativeMcpToolCall).
//
// The unit tests cover reading the token and recognising Cloudflare's answers. The process tests
// spawn the real wrapper against a real local HTTP stub, because the behaviour that matters is what
// actually goes over the wire: which headers each request carries, that a redirect is not followed,
// and that the secret never shows up in the wrapper's output.

import test from "node:test";
import assert from "node:assert/strict";
import { createServer } from "node:http";
import { spawn } from "node:child_process";
import { once } from "node:events";
import { fileURLToPath } from "node:url";
import {
  readCloudflareAccess,
  describeAccessRejection,
  isSafeTokenTransport,
  CF_ACCESS_CLIENT_ID_ENV,
  CF_ACCESS_CLIENT_SECRET_ENV
} from "./cloudflare-access.mjs";

const wrapperPath = fileURLToPath(new URL("./mcp-server.mjs", import.meta.url));
const CLIENT_ID = "0123456789abcdef.access";
const CLIENT_SECRET = "s3cr3t-value-that-must-never-be-printed";
// Port 1 is on the list fetch refuses to connect to. So if the wrapper ever follows this redirect,
// the test fails here instead of sending a request to Cloudflare.
const signInUrl = "https://example-team.cloudflareaccess.com:1/cdn-cgi/access/login/board.example.com?kid=abc&meta=SIGNED.TOKEN.VALUE&redirect_url=%2Fapi%2Fprojects";

// ---------- readCloudflareAccess ----------

test("no token variables: not configured, no headers, no error", () => {
  assert.deepEqual(readCloudflareAccess({}), { configured: false, headers: {}, error: null });
  assert.deepEqual(readCloudflareAccess({ [CF_ACCESS_CLIENT_ID_ENV]: "  ", [CF_ACCESS_CLIENT_SECRET_ENV]: "" }),
    { configured: false, headers: {}, error: null });
});

test("both token variables: the two CF-Access headers, trimmed", () => {
  const access = readCloudflareAccess({ [CF_ACCESS_CLIENT_ID_ENV]: ` ${CLIENT_ID} `, [CF_ACCESS_CLIENT_SECRET_ENV]: `${CLIENT_SECRET}\n` });
  assert.equal(access.configured, true);
  assert.equal(access.error, null);
  assert.deepEqual(access.headers, { "CF-Access-Client-Id": CLIENT_ID, "CF-Access-Client-Secret": CLIENT_SECRET });
});

test("only one token variable: an error naming the missing one, and no headers", () => {
  const idOnly = readCloudflareAccess({ [CF_ACCESS_CLIENT_ID_ENV]: CLIENT_ID });
  assert.equal(idOnly.configured, false);
  assert.deepEqual(idOnly.headers, {});
  assert.match(idOnly.error, new RegExp(`${CF_ACCESS_CLIENT_ID_ENV} is set but ${CF_ACCESS_CLIENT_SECRET_ENV} is not`));

  const secretOnly = readCloudflareAccess({ [CF_ACCESS_CLIENT_SECRET_ENV]: CLIENT_SECRET });
  assert.match(secretOnly.error, new RegExp(`${CF_ACCESS_CLIENT_SECRET_ENV} is set but ${CF_ACCESS_CLIENT_ID_ENV} is not`));
  assert.ok(!secretOnly.error.includes(CLIENT_SECRET), "the error must not quote the secret");
});

test("a value that cannot be a header is refused by name, without quoting it", () => {
  for (const name of [CF_ACCESS_CLIENT_ID_ENV, CF_ACCESS_CLIENT_SECRET_ENV]) {
    const env = { [CF_ACCESS_CLIENT_ID_ENV]: CLIENT_ID, [CF_ACCESS_CLIENT_SECRET_ENV]: CLIENT_SECRET, [name]: "bad-value with spaces" };
    const access = readCloudflareAccess(env);
    assert.equal(access.configured, false);
    assert.deepEqual(access.headers, {});
    assert.match(access.error, new RegExp(`^${name} contains characters`));
    assert.ok(!access.error.includes("bad-value"));
  }
});

test("the token goes only to an https:// board or to this computer", () => {
  for (const url of ["https://board.example.com", "http://127.0.0.1:5123", "http://127.8.9.10", "http://localhost:5123", "http://[::1]:5123"]) {
    assert.equal(isSafeTokenTransport(url), true, url);
  }
  for (const url of ["http://board.example.com", "http://192.168.1.20:5123", "http://127.0.0.1.example.com", "ftp://board.example.com", "not a url"]) {
    assert.equal(isSafeTokenTransport(url), false, url);
  }
});

test("a token for a plain http:// board on another machine is refused, without quoting it", () => {
  const env = { [CF_ACCESS_CLIENT_ID_ENV]: CLIENT_ID, [CF_ACCESS_CLIENT_SECRET_ENV]: CLIENT_SECRET };
  const remote = readCloudflareAccess(env, "http://board.example.com");
  assert.equal(remote.configured, false);
  assert.deepEqual(remote.headers, {});
  assert.match(remote.error, /KANBANFLOW_API_URL is not an https:\/\/ address/);
  assert.ok(!remote.error.includes(CLIENT_SECRET) && !remote.error.includes(CLIENT_ID));

  assert.equal(readCloudflareAccess(env, "https://board.example.com").configured, true);
  assert.equal(readCloudflareAccess(env, "http://127.0.0.1:5123").configured, true);
  // With no token there is nothing to protect, so a plain http:// board is fine.
  assert.deepEqual(readCloudflareAccess({}, "http://board.example.com"), { configured: false, headers: {}, error: null });
});

// ---------- describeAccessRejection ----------

// A Response as fetch returns it after following redirects, or for a given request address.
function fetched(response, { url, redirected = false }) {
  Object.defineProperty(response, "url", { value: url });
  Object.defineProperty(response, "redirected", { value: redirected });
  return response;
}

const base = { apiBaseUrl: "https://board.example.com", accessConfigured: false };

test("a redirect to the Cloudflare Access sign-in page asks for the token variables", () => {
  const message = describeAccessRejection(new Response(null, { status: 302, headers: { location: signInUrl } }), base);
  assert.match(message, /behind Cloudflare Access/);
  assert.match(message, new RegExp(CF_ACCESS_CLIENT_ID_ENV));
  assert.match(message, new RegExp(CF_ACCESS_CLIENT_SECRET_ENV));
  assert.ok(!message.includes("SIGNED.TOKEN.VALUE"), "the sign-in link's signed token must not be echoed");
});

test("the same redirect with a token set says the token was not accepted", () => {
  const message = describeAccessRejection(new Response(null, { status: 302, headers: { location: signInUrl } }),
    { ...base, accessConfigured: true });
  assert.match(message, /did not accept the service token/);
  assert.match(message, /Service Auth policy/);
});

test("any other redirect is reported with its address but not its query string", () => {
  const message = describeAccessRejection(
    new Response(null, { status: 301, headers: { location: "https://other.example.com/api/projects?code=private" } }), base);
  assert.match(message, /HTTP 301 redirect to https:\/\/other\.example\.com\/api\/projects\./);
  assert.ok(!message.includes("code=private"));
  assert.match(message, /KANBANFLOW_API_URL/);
});

test("a followed redirect that ended on the Cloudflare sign-in page asks for the token variables", () => {
  const page = fetched(new Response("<html>Sign in</html>", { status: 200, headers: { "content-type": "text/html" } }),
    { url: signInUrl, redirected: true });
  const message = describeAccessRejection(page, base);
  assert.match(message, /behind Cloudflare Access/);
  assert.match(message, new RegExp(CF_ACCESS_CLIENT_ID_ENV));
  assert.ok(!message.includes("SIGNED.TOKEN.VALUE"));

  // A followed redirect that ended on the board itself is the board's answer.
  const board = fetched(new Response("[]", { status: 200 }), { url: "https://board.example.com/api/projects", redirected: true });
  assert.equal(describeAccessRejection(board, base), null);
});

test("a relative redirect is resolved against the address that was requested", () => {
  const response = fetched(new Response(null, { status: 302, headers: { location: "../login" } }),
    { url: "https://board.example.com/api/projects/5" });
  assert.match(describeAccessRejection(response, base), /redirect to https:\/\/board\.example\.com\/api\/login\./);
});

test("with a token set, a redirect elsewhere says the token is why it was not followed", () => {
  const message = describeAccessRejection(
    new Response(null, { status: 307, headers: { location: "https://other.example.com/api/projects" } }), { ...base, accessConfigured: true });
  assert.match(message, /does not follow redirects, so that the token is never sent to another address/);
});

test("a redirect with a missing or unreadable address still gets an explanation", () => {
  for (const headers of [{}, { location: "https://[bad" }]) {
    for (const accessConfigured of [false, true]) {
      assert.match(describeAccessRejection(new Response(null, { status: 302, headers }), { ...base, accessConfigured }),
        /HTTP 302 redirect to an address the board did not give\./);
    }
  }
});

// Cloudflare's own answers, as it gives them (captured 2026-12-22 from its error test pages and from
// a board behind Access that was sent a made-up token). The JSON forms are what it sends a client
// that asks for JSON. Access sends its HTML form when the request also accepts text/event-stream.
const cloudflareError = {
  status: 530, title: "Error 1033: Cloudflare Tunnel error", error_code: 1033, error_name: "tunnel_error", cloudflare_error: true, retryable: true,
  detail: "The host is configured as a Cloudflare Tunnel, but Cloudflare is currently unable to reach it."
};
const accessRefusal = {
  message: "Unauthorized. You don't have permission to view this. Please contact your system administrator.",
  status_code: 401, aud: "0123abcd", ray_id: "a6e0c5e009155aae", is_warp: false, is_gateway: false, mtls_status: "NONE"
};

// Calls describeAccessRejection with an answer that came through Cloudflare. An object is sent as
// JSON, a string as HTML.
function describe(status, body, { accessConfigured = true, headers = {} } = {}) {
  const isJson = typeof body !== "string";
  const text = isJson ? JSON.stringify(body) : body;
  const response = new Response(text, {
    status, headers: { "cf-ray": "abc-EWR", "content-type": isJson ? "application/json; charset=utf-8" : "text/html;charset=UTF-8", ...headers }
  });
  return describeAccessRejection(response, { ...base, accessConfigured, body: text });
}

test("a refusal by Cloudflare Access is explained, as JSON or as HTML, with and without a token", () => {
  for (const status of [401, 403]) {
    for (const body of [{ ...accessRefusal, status_code: status }, "<html>Unauthorized</html>"]) {
      const configured = describe(status, body);
      assert.match(configured, new RegExp(`Cloudflare refused the request \\(HTTP ${status}\\)\\. Check that the service token`));
      assert.match(describe(status, body, { accessConfigured: false }),
        new RegExp(`Cloudflare refused the request \\(HTTP ${status}\\)\\. If https://board\\.example\\.com is behind`));
      // Only an HTML 403 can also be a firewall rule. In JSON a firewall block says what it is.
      assert.equal(/firewall/.test(configured), status === 403 && typeof body === "string");
    }
  }
});

test("a Cloudflare security challenge is not blamed on the token", () => {
  const message = describe(403, "<html>Just a moment...</html>", { headers: { "cf-mitigated": "challenge" } });
  assert.match(message, /security rule/);
  assert.match(message, /service token settings are not the cause/);
  assert.doesNotMatch(message, /Check that the service token/);
});

test("Cloudflare's JSON errors are given in its own words, with its error code", () => {
  assert.equal(describe(530, cloudflareError),
    "Cloudflare answered in place of the board at https://board.example.com (HTTP 530, error 1033): The host is configured as a Cloudflare Tunnel, but Cloudflare is currently unable to reach it. The board may be stopped, or its computer or Cloudflare tunnel may be off.");

  const blocked = describe(403, { cloudflare_error: true, error_code: 1020, detail: "The request was blocked by a Cloudflare firewall rule configured by the site owner." });
  assert.match(blocked, /\(HTTP 403, error 1020\): The request was blocked by a Cloudflare firewall rule/);
  assert.doesNotMatch(blocked, /service token/);

  // Cloudflare repeats the status as the code of a 5xx error, and may leave out the explanation.
  assert.match(describe(522, { cloudflare_error: true, error_code: 522 }), /\(HTTP 522\)\. The board may be stopped/);
});

test("Cloudflare's HTML error page is replaced by one sentence", () => {
  for (const status of [429, 502, 503, 504, 520, 521, 522, 523, 524, 525, 526, 527, 528, 529, 530]) {
    const message = describe(status, "<html>Cloudflare</html>");
    assert.match(message, new RegExp(`Cloudflare answered in place of the board at https://board\\.example\\.com \\(HTTP ${status}\\)\\.`));
    assert.ok(!message.includes("<html>"));
  }
});

test("only an unreachable board is called stopped, and a timeout warns against sending again", () => {
  for (const body of [{ cloudflare_error: true, detail: "Details." }, "<html>Cloudflare</html>"]) {
    for (const status of [429, 502, 503, 504, 520, 521, 522, 523, 524, 525, 526, 530]) {
      const message = describe(status, body);
      assert.equal(/may be stopped/.test(message), [502, 521, 522, 523, 530].includes(status), `stopped, HTTP ${status}`);
      assert.equal(/check before sending it again/.test(message), [504, 524].includes(status), `timeout, HTTP ${status}`);
      // The board's own 502 for a failed sync can end up behind Cloudflare's page.
      assert.equal(/lastSyncError/.test(message), status === 502, `failed sync, HTTP ${status}`);
    }
  }
});

test("the board's own answers are left alone", () => {
  assert.equal(describe(200, []), null);
  // Only errors are looked at: a board that returns this text in a task is not an error.
  assert.equal(describe(200, cloudflareError), null);
  for (const status of [400, 401, 403, 404, 422, 429, 500, 502, 503]) {
    assert.equal(describe(status, { message: "Definition of Done not met" }), null, `JSON ${status}`);
    assert.equal(describe(status, ["no"]), null, `JSON array ${status}`);
  }
  // The app's own page for an unhandled error, and answers that did not come through Cloudflare.
  assert.equal(describe(500, "<html>Error</html>"), null);
  const direct = (status, body, type) => describeAccessRejection(new Response(body, { status, headers: { "content-type": type } }), { ...base, body });
  assert.equal(direct(502, "<html/>", "text/html"), null);
  assert.equal(direct(530, JSON.stringify(cloudflareError), "application/json"), null);
});

// ---------- the real wrapper over the wire ----------

// A stub board. Records every request; answers by mode:
//   "board"    - GET /api/projects -> [], POST /mcp -> a JSON-RPC tool result
//   "signin"   - every request -> 302 to the Cloudflare Access sign-in page. Only for runs with a
//                token, which never follow it, so no test ever sends a request to that public host.
//   "redirect" - every request -> 307 to the same path on redirectTo, another local stub
//   "down"     - every request -> Cloudflare's JSON 530, its answer when the board's tunnel is off
//   "refused"  - every request -> Access's 401 for a token it does not know: HTML to a request that
//                accepts text/event-stream (/mcp), otherwise JSON
async function startStubBoard(mode, redirectTo = null) {
  const requests = [];
  const server = createServer(async (req, res) => {
    let body = "";
    for await (const chunk of req) body += chunk;
    requests.push({ method: req.method, url: req.url, headers: req.headers });
    if (mode === "signin") {
      res.writeHead(302, { Location: signInUrl, "Content-Type": "text/html" });
      res.end("<html>Redirecting to sign in</html>");
      return;
    }
    if (mode === "down") {
      res.writeHead(530, { "CF-Ray": "abc-EWR", "Content-Type": "application/json; charset=utf-8" });
      res.end(JSON.stringify(cloudflareError));
      return;
    }
    if (mode === "refused") {
      const html = req.headers.accept.includes("text/event-stream");
      res.writeHead(401, { "CF-Ray": "abc-EWR", "Content-Type": html ? "text/html;charset=UTF-8" : "application/json; charset=utf-8" });
      res.end(html ? "<html>Unauthorized</html>" : JSON.stringify(accessRefusal));
      return;
    }
    if (mode === "redirect") {
      res.writeHead(307, { Location: `${redirectTo}${req.url}` });
      res.end();
      return;
    }
    if (req.method === "POST" && req.url === "/mcp") {
      const rpc = JSON.parse(body);
      res.writeHead(200, { "Content-Type": "application/json" });
      res.end(JSON.stringify({ jsonrpc: "2.0", id: rpc.id, result: { content: [{ type: "text", text: "{\"entities\":[]}" }] } }));
      return;
    }
    res.writeHead(200, { "Content-Type": "application/json" });
    res.end("[]");
  });
  server.listen(0, "127.0.0.1");
  await once(server, "listening");
  return { server, requests, url: `http://127.0.0.1:${server.address().port}` };
}

// Sends the requests, closes stdin, and collects everything the wrapper printed until it exits.
async function runWrapper(apiUrl, env, requests) {
  const child = spawn(process.execPath, [wrapperPath], {
    windowsHide: true,
    env: {
      ...process.env,
      [CF_ACCESS_CLIENT_ID_ENV]: "",
      [CF_ACCESS_CLIENT_SECRET_ENV]: "",
      KANBANFLOW_API_URL: apiUrl,
      KANBANFLOW_USAGE_LOG: "off",
      KANBANFLOW_MCP_TIMEOUT_MS: "3000",
      ...env
    },
    stdio: ["pipe", "pipe", "pipe"]
  });
  let stdout = "";
  let stderr = "";
  child.stdout.setEncoding("utf8").on("data", chunk => { stdout += chunk; });
  child.stderr.setEncoding("utf8").on("data", chunk => { stderr += chunk; });
  child.stdin.write(JSON.stringify({ jsonrpc: "2.0", id: 0, method: "initialize", params: { protocolVersion: "2025-06-18", capabilities: {}, clientInfo: { name: "cf-access-test", version: "1" } } }) + "\n");
  for (const request of requests) child.stdin.write(JSON.stringify(request) + "\n");
  child.stdin.end();

  const timer = setTimeout(() => child.kill(), 10000);
  const [code] = await once(child, "close");
  clearTimeout(timer);
  const messages = stdout.split("\n").filter(line => line.trim()).map(line => JSON.parse(line));
  return { code, stdout, stderr, byId: id => messages.find(message => message.id === id) };
}

const listProjects = { jsonrpc: "2.0", id: 1, method: "tools/call", params: { name: "list_projects", arguments: {} } };
const readGraph = { jsonrpc: "2.0", id: 2, method: "tools/call", params: { name: "read_graph", arguments: {} } };

test("with a token set, the REST call and the native /mcp call both carry it", async () => {
  const board = await startStubBoard("board");
  try {
    const run = await runWrapper(board.url, { [CF_ACCESS_CLIENT_ID_ENV]: CLIENT_ID, [CF_ACCESS_CLIENT_SECRET_ENV]: CLIENT_SECRET },
      [listProjects, readGraph]);
    assert.ok(run.byId(1)?.result, `list_projects should succeed; stdout: ${run.stdout} stderr: ${run.stderr}`);
    assert.ok(run.byId(2)?.result, `read_graph should succeed; stdout: ${run.stdout} stderr: ${run.stderr}`);

    const rest = board.requests.find(r => r.method === "GET" && r.url.startsWith("/api/projects"));
    const native = board.requests.find(r => r.method === "POST" && r.url === "/mcp");
    for (const [label, request] of [["REST", rest], ["native /mcp", native]]) {
      assert.ok(request, `expected a ${label} request`);
      assert.equal(request.headers["cf-access-client-id"], CLIENT_ID, `${label} request client id`);
      assert.equal(request.headers["cf-access-client-secret"], CLIENT_SECRET, `${label} request client secret`);
    }
    assert.ok(!run.stdout.includes(CLIENT_SECRET) && !run.stderr.includes(CLIENT_SECRET), "the secret must never be printed");
  } finally {
    await new Promise(resolve => board.server.close(resolve));
  }
});

test("without a token, no CF-Access headers are sent (a local board is unchanged)", async () => {
  const board = await startStubBoard("board");
  try {
    const run = await runWrapper(board.url, {}, [listProjects]);
    assert.ok(run.byId(1)?.result, `list_projects should succeed; stderr: ${run.stderr}`);
    assert.equal(board.requests.length, 1);
    assert.equal(board.requests[0].headers["cf-access-client-id"], undefined);
    assert.equal(board.requests[0].headers["cf-access-client-secret"], undefined);
  } finally {
    await new Promise(resolve => board.server.close(resolve));
  }
});

test("without a token, a redirect is followed as before, on both paths", async () => {
  const target = await startStubBoard("board");
  const proxy = await startStubBoard("redirect", target.url);
  try {
    const run = await runWrapper(proxy.url, {}, [listProjects, readGraph]);
    assert.ok(run.byId(1)?.result, `list_projects should succeed; stdout: ${run.stdout} stderr: ${run.stderr}`);
    assert.ok(run.byId(2)?.result, `read_graph should succeed; stdout: ${run.stdout} stderr: ${run.stderr}`);
    assert.equal(proxy.requests.length, 2);
    assert.equal(target.requests.length, 2);
  } finally {
    await new Promise(resolve => proxy.server.close(resolve));
    await new Promise(resolve => target.server.close(resolve));
  }
});

test("with a token, a redirect is not followed, on both paths, and its target gets nothing", async () => {
  const target = await startStubBoard("board");
  const proxy = await startStubBoard("redirect", target.url);
  try {
    const run = await runWrapper(proxy.url, { [CF_ACCESS_CLIENT_ID_ENV]: CLIENT_ID, [CF_ACCESS_CLIENT_SECRET_ENV]: CLIENT_SECRET },
      [listProjects, readGraph]);
    for (const id of [1, 2]) {
      const error = run.byId(id)?.error;
      assert.ok(error, `request ${id} should fail; stdout: ${run.stdout}`);
      assert.match(error.message, /does not follow redirects/);
      assert.equal(error.data?.status, 307);
    }
    assert.equal(proxy.requests.length, 2);
    assert.equal(target.requests.length, 0, "the token must not be sent on to the redirect's target");
    assert.ok(!run.stdout.includes(CLIENT_SECRET) && !run.stderr.includes(CLIENT_SECRET));
  } finally {
    await new Promise(resolve => proxy.server.close(resolve));
    await new Promise(resolve => target.server.close(resolve));
  }
});

test("a token with a plain http:// board on another machine is refused at startup and by each call", async () => {
  const run = await runWrapper("http://board.invalid:5123", { [CF_ACCESS_CLIENT_ID_ENV]: CLIENT_ID, [CF_ACCESS_CLIENT_SECRET_ENV]: CLIENT_SECRET },
    [listProjects, readGraph]);
  assert.match(run.stderr, /KANBANFLOW_API_URL is not an https:\/\/ address/);
  for (const id of [1, 2]) {
    assert.match(run.byId(id)?.error?.message ?? "", /KANBANFLOW_API_URL is not an https:\/\/ address/);
  }
  assert.equal(run.code, 0);
  assert.ok(!run.stdout.includes(CLIENT_SECRET) && !run.stderr.includes(CLIENT_SECRET));
});

test("with a token Cloudflare rejects, the error says the token was not accepted", async () => {
  const board = await startStubBoard("signin");
  try {
    const run = await runWrapper(board.url, { [CF_ACCESS_CLIENT_ID_ENV]: CLIENT_ID, [CF_ACCESS_CLIENT_SECRET_ENV]: CLIENT_SECRET }, [listProjects]);
    assert.match(run.byId(1)?.error?.message ?? "", /did not accept the service token/);
    assert.equal(board.requests.length, 1, "the sign-in redirect must not be followed");
    assert.ok(!run.stdout.includes(CLIENT_SECRET) && !run.stderr.includes(CLIENT_SECRET));
  } finally {
    await new Promise(resolve => board.server.close(resolve));
  }
});

test("a board Cloudflare cannot reach is explained on both paths", async () => {
  const board = await startStubBoard("down");
  try {
    const run = await runWrapper(board.url, {}, [listProjects, readGraph]);
    for (const id of [1, 2]) {
      const error = run.byId(id)?.error;
      assert.match(error?.message ?? "", /^Cloudflare answered in place of the board .*currently unable to reach it\. The board may be stopped/, `request ${id}; stdout: ${run.stdout}`);
      assert.equal(error.data?.status, 530);
    }
  } finally {
    await new Promise(resolve => board.server.close(resolve));
  }
});

test("a token Access refuses with a 401 is explained on both paths", async () => {
  const board = await startStubBoard("refused");
  try {
    const run = await runWrapper(board.url, { [CF_ACCESS_CLIENT_ID_ENV]: CLIENT_ID, [CF_ACCESS_CLIENT_SECRET_ENV]: CLIENT_SECRET }, [listProjects, readGraph]);
    for (const id of [1, 2]) {
      const error = run.byId(id)?.error;
      assert.match(error?.message ?? "", /^Cloudflare refused the request \(HTTP 401\)\. Check that the service token/, `request ${id}; stdout: ${run.stdout}`);
      assert.equal(error.data?.status, 401);
    }
    assert.ok(!run.stdout.includes(CLIENT_SECRET) && !run.stderr.includes(CLIENT_SECRET));
  } finally {
    await new Promise(resolve => board.server.close(resolve));
  }
});

test("a token value that cannot be a header is reported by the real wrapper, and nothing is sent", async () => {
  const board = await startStubBoard("board");
  try {
    const run = await runWrapper(board.url, { [CF_ACCESS_CLIENT_ID_ENV]: CLIENT_ID, [CF_ACCESS_CLIENT_SECRET_ENV]: `${CLIENT_SECRET} x` }, [listProjects, readGraph]);
    assert.match(run.stderr, new RegExp(`${CF_ACCESS_CLIENT_SECRET_ENV} contains characters`));
    for (const id of [1, 2]) {
      assert.match(run.byId(id)?.error?.message ?? "", new RegExp(`${CF_ACCESS_CLIENT_SECRET_ENV} contains characters`));
    }
    assert.equal(board.requests.length, 0);
    assert.ok(!run.stdout.includes(CLIENT_SECRET) && !run.stderr.includes(CLIENT_SECRET));
  } finally {
    await new Promise(resolve => board.server.close(resolve));
  }
});

test("a half-set token is reported at startup and by each call, and nothing is sent", async () => {
  const board = await startStubBoard("board");
  try {
    const run = await runWrapper(board.url, { [CF_ACCESS_CLIENT_SECRET_ENV]: CLIENT_SECRET }, [listProjects, readGraph]);
    assert.match(run.stderr, new RegExp(`${CF_ACCESS_CLIENT_SECRET_ENV} is set but ${CF_ACCESS_CLIENT_ID_ENV} is not`));
    for (const id of [1, 2]) {
      assert.match(run.byId(id)?.error?.message ?? "", new RegExp(`${CF_ACCESS_CLIENT_ID_ENV} is not`));
    }
    assert.equal(board.requests.length, 0);
    assert.equal(run.code, 0);
    assert.ok(!run.stdout.includes(CLIENT_SECRET) && !run.stderr.includes(CLIENT_SECRET));
  } finally {
    await new Promise(resolve => board.server.close(resolve));
  }
});
