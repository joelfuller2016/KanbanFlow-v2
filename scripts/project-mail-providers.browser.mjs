import assert from "node:assert/strict";
import { createServer } from "node:net";
import { once } from "node:events";

// KF-43: Project Settings > Email accounts with Microsoft 365 and IMAP, in the real browser against
// the real app. The IMAP mailbox is a scripted IMAP server on 127.0.0.1 (a test fixture, like the
// API fixtures in the *.test.mjs files), so Sync now runs the app's real MailKit client end to end.

const MONTHS = ["Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"];

// Commands that would change a mailbox. The scripted server refuses them, and the scenario
// asserts the app never sent one.
const WRITE_COMMANDS = /^(UID )?(SELECT|STORE|COPY|MOVE|EXPUNGE|APPEND|DELETE|RENAME|CREATE|SUBSCRIBE|UNSUBSCRIBE)\b/i;

function sampleEml({ from, to, subject, body, messageId, date, inReplyTo }) {
  return Buffer.from([
    `From: ${from}`,
    `To: ${to}`,
    `Subject: ${subject}`,
    `Date: ${date.toUTCString().replace("GMT", "+0000")}`,
    `Message-ID: <${messageId}>`,
    ...(inReplyTo ? [`In-Reply-To: <${inReplyTo}>`, `References: <${inReplyTo}>`] : []),
    "MIME-Version: 1.0",
    "Content-Type: text/plain; charset=utf-8",
    "",
    body,
    "",
  ].join("\r\n"), "utf8");
}

function imapDate(date) {
  const pad = (n) => String(n).padStart(2, "0");
  return `${pad(date.getUTCDate())}-${MONTHS[date.getUTCMonth()]}-${date.getUTCFullYear()} `
    + `${pad(date.getUTCHours())}:${pad(date.getUTCMinutes())}:${pad(date.getUTCSeconds())} +0000`;
}

// Words of a command: atoms, quoted strings (unquoted), and parenthesized groups kept whole.
function tokenize(command) {
  const words = [];
  let i = 0;
  while (i < command.length) {
    if (command[i] === " ") { i++; continue; }
    if (command[i] === "\"") {
      let value = "";
      for (i++; i < command.length && command[i] !== "\""; i++) {
        if (command[i] === "\\" && i + 1 < command.length) i++;
        value += command[i];
      }
      i++;
      words.push(value);
      continue;
    }
    if (command[i] === "(") {
      let depth = 0;
      const start = i;
      for (; i < command.length; i++) {
        if (command[i] === "(") depth++;
        else if (command[i] === ")" && --depth === 0) break;
      }
      words.push(command.slice(start, i + 1));
      i++;
      continue;
    }
    let end = command.indexOf(" ", i);
    if (end < 0) end = command.length;
    words.push(command.slice(i, end));
    i = end;
  }
  return words;
}

function reader(socket) {
  let buffer = Buffer.alloc(0);
  let ended = false;
  let wake = null;
  socket.on("data", (chunk) => { buffer = Buffer.concat([buffer, chunk]); wake?.(); });
  const finish = () => { ended = true; wake?.(); };
  socket.on("end", finish);
  socket.on("close", finish);
  socket.on("error", finish);
  const wait = () => new Promise((resolve) => { wake = () => { wake = null; resolve(); }; });
  return {
    async line() {
      for (;;) {
        const at = buffer.indexOf("\r\n");
        if (at >= 0) {
          const text = buffer.subarray(0, at).toString("utf8");
          buffer = buffer.subarray(at + 2);
          return text;
        }
        if (ended) return null;
        await wait();
      }
    },
    async bytes(count) {
      for (;;) {
        if (buffer.length >= count) {
          const out = buffer.subarray(0, count);
          buffer = buffer.subarray(count);
          return out;
        }
        if (ended) return null;
        await wait();
      }
    },
  };
}

// A minimal IMAP4rev1 server for MailKit: LOGIN, LIST with SPECIAL-USE, EXAMINE, UID SEARCH, UID FETCH
// and LOGOUT. It records every command (without its tag) and answers NO to anything else.
export async function startScriptedImapServer({ username, password, folders }) {
  const capabilities = "IMAP4rev1 SPECIAL-USE LITERAL+";
  const commands = [];
  const sockets = new Set();
  const inSet = (folder, set, uid) => {
    const highest = folder.messages.reduce((max, m) => Math.max(max, m.uid), 0);
    return set.split(",").some((part) => {
      const [a, b = a] = part.split(":").map((v) => (v === "*" ? highest : Number(v)));
      return uid >= Math.min(a, b) && uid <= Math.max(a, b);
    });
  };

  async function serve(socket) {
    const input = reader(socket);
    const write = (text) => socket.write(text);
    let selected = null;
    write(`* OK [CAPABILITY ${capabilities}] Scripted IMAP ready\r\n`);
    for (;;) {
      let line = await input.line();
      if (line === null) return;
      // Fold literals ({n} or {n+}) into quoted strings.
      for (let match = /\{(\d+)(\+?)\}$/.exec(line); match; match = /\{(\d+)(\+?)\}$/.exec(line)) {
        if (!match[2]) write("+ Ready for literal\r\n");
        const literal = await input.bytes(Number(match[1]));
        const rest = await input.line();
        if (literal === null || rest === null) return;
        line = line.slice(0, match.index) + JSON.stringify(literal.toString("utf8")) + rest;
      }
      const space = line.indexOf(" ");
      if (space < 0) continue;
      const tag = line.slice(0, space);
      const command = line.slice(space + 1);
      commands.push(command);
      const words = tokenize(command);
      let name = words[0].toUpperCase();
      if (name === "UID" && words[1]) name = `UID ${words[1].toUpperCase()}`;
      if (name === "CAPABILITY") {
        write(`* CAPABILITY ${capabilities}\r\n${tag} OK CAPABILITY completed\r\n`);
      } else if (name === "NOOP") {
        write(`${tag} OK NOOP completed\r\n`);
      } else if (name === "LOGIN") {
        write(words[1] === username && words[2] === password
          ? `${tag} OK [CAPABILITY ${capabilities}] Logged in\r\n`
          : `${tag} NO [AUTHENTICATIONFAILED] Invalid credentials\r\n`);
      } else if (name === "LIST") {
        const specialUseOnly = (words[1] || "").toUpperCase() === "(SPECIAL-USE)";
        const pattern = words[words.length - 1];
        let out = "";
        if (pattern === "") out = "* LIST (\\Noselect) \"/\" \"\"\r\n";
        else {
          for (const folder of folders) {
            if (specialUseOnly && !folder.attributes.includes("\\Sent")) continue;
            if (pattern !== "*" && pattern !== "%" && pattern.toUpperCase() !== folder.name.toUpperCase()) continue;
            out += `* LIST (${folder.attributes}) "/" "${folder.name}"\r\n`;
          }
        }
        write(`${out}${tag} OK LIST completed\r\n`);
      } else if (name === "EXAMINE") {
        selected = folders.find((f) => f.name.toUpperCase() === (words[1] || "").toUpperCase()) ?? null;
        if (!selected) { write(`${tag} NO [NONEXISTENT] No such mailbox\r\n`); continue; }
        const next = selected.messages.reduce((max, m) => Math.max(max, m.uid), 0) + 1;
        write("* FLAGS (\\Answered \\Flagged \\Deleted \\Seen \\Draft)\r\n* OK [PERMANENTFLAGS ()] Read-only mailbox\r\n"
          + `* ${selected.messages.length} EXISTS\r\n* 0 RECENT\r\n* OK [UIDVALIDITY ${selected.uidValidity}] UIDs valid\r\n`
          + `* OK [UIDNEXT ${next}] Predicted next UID\r\n${tag} OK [READ-ONLY] EXAMINE completed\r\n`);
      } else if (name === "UID SEARCH" && selected) {
        let found = selected.messages;
        for (let i = 2; i < words.length; i++) {
          const key = words[i].toUpperCase();
          if (key === "UID" && words[i + 1]) { const set = words[++i]; found = found.filter((m) => inSet(selected, set, m.uid)); }
          else if (key === "SINCE" && words[i + 1]) {
            const [day, month, year] = words[++i].split("-");
            const since = Date.UTC(Number(year), MONTHS.indexOf(month), Number(day));
            found = found.filter((m) => Date.UTC(m.date.getUTCFullYear(), m.date.getUTCMonth(), m.date.getUTCDate()) >= since);
          }
        }
        write(`* SEARCH${found.map((m) => ` ${m.uid}`).join("")}\r\n${tag} OK SEARCH completed\r\n`);
      } else if (name === "UID FETCH" && selected) {
        const items = words.slice(3).join(" ").toUpperCase();
        selected.messages.forEach((message, index) => {
          if (!inSet(selected, words[2], message.uid)) return;
          const parts = [`UID ${message.uid}`];
          if (items.includes("INTERNALDATE")) parts.push(`INTERNALDATE "${imapDate(message.date)}"`);
          if (items.includes("ENVELOPE")) parts.push(`ENVELOPE (NIL NIL NIL NIL NIL NIL NIL NIL NIL "<${message.messageId}>")`);
          if (items.includes("BODY.PEEK[]") || items.includes("BODY[]")) {
            write(`* ${index + 1} FETCH (${parts.join(" ")} BODY[] {${message.raw.length}}\r\n`);
            write(message.raw);
            write(")\r\n");
          } else {
            write(`* ${index + 1} FETCH (${parts.join(" ")})\r\n`);
          }
        });
        write(`${tag} OK FETCH completed\r\n`);
      } else if (name === "LOGOUT") {
        write(`* BYE Logging out\r\n${tag} OK LOGOUT completed\r\n`);
        socket.end();
        return;
      } else {
        write(`${tag} NO ${name} is not allowed here\r\n`);
      }
    }
  }

  const server = createServer((socket) => {
    sockets.add(socket);
    socket.on("close", () => sockets.delete(socket));
    serve(socket).catch(() => socket.destroy());
  });
  server.listen(0, "127.0.0.1");
  await once(server, "listening");
  return {
    port: server.address().port,
    commands,
    async close() {
      for (const socket of sockets) socket.destroy();
      await new Promise((resolve) => server.close(resolve));
    },
  };
}

async function openProjectSettings(page) {
  const panel = page.getByTestId("project-mail-settings");
  const settings = page.getByTestId("project-settings-button");
  const toggle = page.getByTestId("toggle-project-header-menu-button");
  // The project page restores its saved sidebar state after the first render, which can close the
  // header menu just after a click opened it; retry until the settings panel is on screen.
  for (let attempt = 0; attempt < 15 && !(await panel.isVisible()); attempt++) {
    if (await settings.isVisible()) await settings.click({ timeout: 2000 }).catch(() => {});
    else if (await toggle.isVisible()) await toggle.click({ timeout: 2000 }).catch(() => {});
    await page.waitForTimeout(400);
  }
  await panel.waitFor({ state: "visible", timeout: 5000 });
}

async function addAccount(page, panel, address, provider) {
  const add = panel.getByTestId("project-mail-add");
  if (!(await add.getAttribute("open").then((v) => v !== null).catch(() => false))) await add.locator("summary").click();
  await panel.getByTestId("project-mail-add-address").fill(address);
  await panel.getByTestId("project-mail-add-provider").selectOption(provider);
  await panel.getByTestId("project-mail-add-submit").click();
  const row = panel.getByTestId("project-mail-account").filter({ hasText: address });
  await row.waitFor({ state: "visible", timeout: 10000 });
  return row;
}

async function noticeMatching(page, pattern, timeout = 20000) {
  await page.waitForFunction(
    (source) => new RegExp(source).test(document.querySelector('[data-testid="project-mail-notice"]')?.textContent ?? ""),
    pattern.source, { timeout });
  return page.getByTestId("project-mail-notice").innerText();
}

export async function verifyProjectMailProviders(page, api, nativeMcpTool) {
  const stamp = Date.now();
  const origin = new URL(page.url()).origin;
  const runtimeErrors = [];
  const onConsole = (msg) => { if (msg.type() === "error") runtimeErrors.push(`console.error: ${msg.text()}`); };
  const onPageError = (err) => runtimeErrors.push(`pageerror: ${err?.message || err}`);
  const onResponse = (res) => { if (res.status() >= 400) runtimeErrors.push(`http ${res.status()}: ${res.request().method()} ${res.url()}`); };
  page.on("console", onConsole);
  page.on("pageerror", onPageError);
  page.on("response", onResponse);

  const microsoftBox = `e2e-m365-${stamp}@example.com`;
  const imapBox = `e2e-imap-${stamp}@example.org`;
  const imapPassword = `app-password-${stamp}`;
  const kickoff = new Date(Date.UTC(2026, 11, 1, 15, 0, 0));
  const imap = await startScriptedImapServer({
    username: imapBox,
    password: imapPassword,
    folders: [
      { name: "INBOX", attributes: "\\HasNoChildren", uidValidity: 1700000301, messages: [
        { uid: 1, date: kickoff, messageId: `kickoff-${stamp}@example.edu`, raw: sampleEml({ from: "Jordan Ellis <jordan.ellis@example.edu>",
          to: imapBox, subject: "Kickoff", body: "Can we meet Thursday?", messageId: `kickoff-${stamp}@example.edu`, date: kickoff }) },
      ] },
      { name: "Sent Items", attributes: "\\HasNoChildren \\Sent", uidValidity: 1700000302, messages: [
        { uid: 1, date: new Date(kickoff.getTime() + 3600_000), messageId: `reply-${stamp}@example.org`, raw: sampleEml({ from: imapBox,
          to: "jordan.ellis@example.edu", subject: "Re: Kickoff", body: "Thursday works.", messageId: `reply-${stamp}@example.org`,
          date: new Date(kickoff.getTime() + 3600_000), inReplyTo: `kickoff-${stamp}@example.edu` }) },
      ] },
    ],
  });
  const project = await api("POST", "/api/projects", { name: `Mail Providers E2E ${stamp}` });
  try {
    const settings = await api("GET", "/api/mail/settings");
    await page.goto(`${origin}/project/${project.id}`);
    await openProjectSettings(page);
    const panel = page.getByTestId("project-mail-settings");

    // Microsoft 365: without a client id and secret the panel says what to set; with them it links to sign-in.
    const microsoftRow = await addAccount(page, panel, microsoftBox, "Microsoft365");
    await microsoftRow.getByTestId("project-mail-not-connected").waitFor({ state: "visible" });
    assert.match(await microsoftRow.innerText(), /Microsoft 365/);
    if (settings.microsoftConfigured) {
      const href = await microsoftRow.getByTestId("project-mail-connect-microsoft").getAttribute("href");
      assert.match(href, new RegExp(`/connect/microsoft\\?returnUrl=%2Fproject%2F${project.id}$`));
    } else {
      assert.match(await microsoftRow.getByTestId("project-mail-microsoft-not-configured").innerText(), /KANBANFLOW_MICROSOFT_CLIENT_ID/);
    }
    assert.equal(await microsoftRow.getByTestId("project-mail-sync-now").count(), 0, "no Sync now before the account is connected");

    // IMAP: adding the account opens its settings, already filled with the address as username.
    const imapRow = await addAccount(page, panel, imapBox, "Imap");
    assert.match(await panel.getByTestId("project-mail-notice").innerText(), /Enter its IMAP settings/);
    const form = imapRow.getByTestId("project-mail-imap-form");
    await form.waitFor({ state: "visible" });
    assert.equal(await form.getByTestId("project-mail-imap-username").inputValue(), imapBox);
    // A preset fills the server, port and SSL; the scripted server then replaces them.
    await form.getByTestId("project-mail-imap-preset").selectOption("iCloud");
    await page.waitForFunction(() => document.querySelector('[data-testid="project-mail-imap-host"]')?.value === "imap.mail.me.com", null,
      { timeout: 5000 });
    assert.equal(await form.getByTestId("project-mail-imap-password").getAttribute("type"), "password");
    await form.getByTestId("project-mail-imap-host").fill("127.0.0.1");
    await form.getByTestId("project-mail-imap-ssl").uncheck();
    await page.waitForFunction(() => document.querySelector('[data-testid="project-mail-imap-port"]')?.value === "143", null, { timeout: 5000 });
    await form.getByTestId("project-mail-imap-port").fill(String(imap.port));
    await form.getByTestId("project-mail-imap-password").fill(imapPassword);
    await form.getByTestId("project-mail-imap-save").click();
    assert.match(await noticeMatching(page, /IMAP settings saved/), new RegExp(imapBox));
    await imapRow.getByTestId("project-mail-connected").waitFor({ state: "visible" });

    // The password is stored, never returned: not by REST, nor by native MCP.
    const accountsJson = JSON.stringify(await api("GET", "/api/mail/accounts"));
    assert.ok(!accountsJson.includes(imapPassword), "the IMAP password is not in the account list");
    const account = (await api("GET", "/api/mail/accounts")).find((a) => a.address === imapBox);
    assert.deepEqual(account.imap, { host: "127.0.0.1", port: imap.port, useSsl: false, username: imapBox });
    const detail = await nativeMcpTool("get_mail_account", { accountId: account.id });
    assert.ok(!JSON.stringify(detail).includes(imapPassword), "the IMAP password is not in get_mail_account");

    // Sync now reads the mailbox through the app's MailKit client.
    await imapRow.getByTestId("project-mail-sync-now").click();
    assert.match(await noticeMatching(page, /Listed all mail: 2 downloaded/), new RegExp(imapBox));
    await page.waitForFunction(
      (address) => [...document.querySelectorAll('[data-testid="project-mail-account"]')]
        .some((el) => el.textContent.includes(address) && el.querySelector('[data-testid="project-mail-count"]')?.textContent.trim() === "2 emails"),
      imapBox, { timeout: 10000 });
    // The account is bound without a rule, so its mail is in the project's All mail list (KF-38).
    const mail = await api("GET", `/api/projects/${project.id}/mail/messages?scope=all`);
    assert.equal(mail.total, 2);
    assert.deepEqual(mail.items.map((m) => m.direction), ["Outbound", "Inbound"]);
    assert.equal((await api("GET", `/api/projects/${project.id}/mail/conversations?scope=all`)).total, 1, "the reply joins the kickoff conversation");
    assert.ok(imap.commands.some((c) => c === "EXAMINE INBOX"), `folders are examined read-only: ${imap.commands.join(" | ")}`);
    assert.ok(imap.commands.some((c) => /^UID FETCH \d+ \(BODY\.PEEK\[\]\)/i.test(c)), "messages download with BODY.PEEK[]");
    assert.deepEqual(imap.commands.filter((c) => WRITE_COMMANDS.test(c)), [], "nothing in the mailbox is changed");

    // A wrong password is reported on the next sync, with what to check.
    await imapRow.getByTestId("project-mail-imap-edit").click();
    assert.equal(await form.getByTestId("project-mail-imap-password").inputValue(), "", "the saved password is never shown");
    await form.getByTestId("project-mail-imap-password").fill("not-the-password");
    await form.getByTestId("project-mail-imap-save").click();
    await noticeMatching(page, /IMAP settings saved/);
    await imapRow.getByTestId("project-mail-sync-now").click();
    assert.match(await noticeMatching(page, /refused the sign-in/), /app password/);
    await imapRow.getByTestId("project-mail-sync-error").waitFor({ state: "visible" });

    assert.deepEqual(runtimeErrors, [], `Browser errors: ${runtimeErrors.join("; ")}`);
  } finally {
    page.off("console", onConsole);
    page.off("pageerror", onPageError);
    page.off("response", onResponse);
    if (await page.getByTestId("edit-item-modal").isVisible().catch(() => false)) {
      await page.getByTestId("edit-item-close-button").click().catch(() => {});
    }
    for (const address of [microsoftBox, imapBox]) {
      const account = (await api("GET", "/api/mail/accounts")).find((a) => a.address === address);
      if (account) await api("DELETE", `/api/mail/accounts/${account.id}`);
    }
    await api("DELETE", `/api/projects/${project.id}`).catch(() => {});
    await imap.close();
  }
}
