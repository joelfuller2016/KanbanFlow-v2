import assert from "node:assert/strict";

// KF-37: Project Settings > Email accounts — add an account, import .eml files, change the
// filters and remove the account, in the real browser against the real app.

function sampleEml({ from, to, subject, body, messageId, date }) {
  return Buffer.from([
    `From: ${from}`,
    `To: ${to}`,
    `Subject: ${subject}`,
    `Date: ${date}`,
    `Message-ID: <${messageId}>`,
    "MIME-Version: 1.0",
    "Content-Type: text/plain; charset=utf-8",
    "",
    body,
    "",
  ].join("\r\n"), "utf8");
}

// The project page restores its saved sidebar state after the first render, which can close the
// header menu just after a click opened it; retry until the settings panel is on screen.
async function openProjectSettings(page) {
  const panel = page.getByTestId("project-mail-settings");
  const settings = page.getByTestId("project-settings-button");
  const toggle = page.getByTestId("toggle-project-header-menu-button");
  for (let attempt = 0; attempt < 15 && !(await panel.isVisible()); attempt++) {
    if (await settings.isVisible()) await settings.click({ timeout: 2000 }).catch(() => {});
    else if (await toggle.isVisible()) await toggle.click({ timeout: 2000 }).catch(() => {});
    await page.waitForTimeout(400);
  }
  await panel.waitFor({ state: "visible", timeout: 5000 });
}

export async function verifyProjectMailSettings(page, api, clickUntil) {
  const stamp = Date.now();
  const origin = new URL(page.url()).origin;
  const runtimeErrors = [];
  const onConsole = (msg) => { if (msg.type() === "error") runtimeErrors.push(`console.error: ${msg.text()}`); };
  const onPageError = (err) => runtimeErrors.push(`pageerror: ${err?.message || err}`);
  const onResponse = (res) => { if (res.status() >= 400) runtimeErrors.push(`http ${res.status()}: ${res.request().method()} ${res.url()}`); };
  page.on("console", onConsole);
  page.on("pageerror", onPageError);
  page.on("response", onResponse);

  const project = await api("POST", "/api/projects", { name: `Mail Settings E2E ${stamp}` });
  const mailbox = `e2e-${stamp}@example.com`;
  try {
    // Coming back from a Google sign-in that did not finish opens Project Settings with the reason.
    await page.goto(`${origin}/project/${project.id}?mailError=access_denied`);
    await page.getByTestId("project-mail-settings").waitFor({ state: "visible", timeout: 15000 });
    assert.match(await page.getByTestId("project-mail-notice").innerText(), /did not finish: access_denied/);
    await page.getByTestId("edit-item-close-button").click();
    await page.getByTestId("edit-item-modal").waitFor({ state: "hidden" });

    await page.goto(`${origin}/project/${project.id}`);
    await openProjectSettings(page);
    const panel = page.getByTestId("project-mail-settings");
    await panel.getByTestId("project-mail-empty").waitFor({ state: "visible" });

    // Add a Gmail account. Google sign-in is not configured in the test app, so the panel says so.
    await panel.getByTestId("project-mail-add").locator("summary").click();
    await panel.getByTestId("project-mail-add-address").fill(mailbox);
    await panel.getByTestId("project-mail-add-provider").selectOption("Gmail");
    await panel.getByTestId("project-mail-add-submit").click();
    const row = panel.getByTestId("project-mail-account").filter({ hasText: mailbox });
    await row.waitFor({ state: "visible" });
    await row.getByTestId("project-mail-not-connected").waitFor({ state: "visible" });
    await row.getByTestId("project-mail-google-not-configured").waitFor({ state: "visible" });
    assert.match(await panel.getByTestId("project-mail-notice").innerText(), /added to this project/);

    // Import two .eml files into that mailbox.
    await panel.getByTestId("project-mail-import").locator("summary").click();
    assert.equal(await panel.getByTestId("project-mail-import-address").inputValue(), mailbox);
    await panel.getByTestId("project-mail-import-files").setInputFiles([
      { name: "kickoff.eml", mimeType: "message/rfc822", buffer: sampleEml({ from: "Jordan Ellis <jordan.ellis@example.edu>", to: mailbox,
        subject: "Kickoff", body: "Can we meet Thursday?", messageId: `kickoff-${stamp}@example.edu`, date: "Tue, 01 Dec 2026 15:00:00 +0000" }) },
      { name: "reply.eml", mimeType: "message/rfc822", buffer: sampleEml({ from: mailbox, to: "jordan.ellis@example.edu",
        subject: "Re: Kickoff", body: "Thursday works.", messageId: `reply-${stamp}@example.com`, date: "Tue, 01 Dec 2026 16:00:00 +0000" }) },
    ]);
    await panel.getByTestId("project-mail-import-submit").click();
    await page.waitForFunction(
      () => /Imported 2 email\(s\)/.test(document.querySelector('[data-testid="project-mail-notice"]')?.textContent ?? ""),
      null, { timeout: 15000 });
    await page.waitForFunction(
      (address) => [...document.querySelectorAll('[data-testid="project-mail-account"]')]
        .some(el => el.textContent.includes(address) && el.querySelector('[data-testid="project-mail-count"]')?.textContent.trim() === "2 emails"),
      mailbox, { timeout: 10000 });
    // The account was added without a rule, so its mail is in All mail (KF-38) until linked.
    const mail = await api("GET", `/api/projects/${project.id}/mail/messages?scope=all`);
    assert.equal(mail.total, 2);
    assert.deepEqual(mail.items.map(m => m.direction), ["Outbound", "Inbound"]);
    const conversations = await api("GET", `/api/projects/${project.id}/mail/conversations?scope=all`);
    assert.equal(conversations.total, 1, "the reply joins the kickoff conversation");

    // Change the filters.
    await row.getByTestId("project-mail-edit").click();
    await row.locator(`input[id^="mail-edit-participants-"]`).fill("example.edu");
    await row.getByRole("button", { name: "Save", exact: true }).click();
    await page.waitForFunction(
      () => /only with @example\.edu/.test(document.querySelector('[data-testid="project-mail-account"]')?.textContent ?? ""),
      null, { timeout: 10000 });
    const bindings = await api("GET", `/api/projects/${project.id}/mail/accounts`);
    assert.deepEqual(bindings[0].participantFilter, ["@example.edu"]);

    // Remove it, with the two-step confirm.
    await row.getByTestId("project-mail-remove").click();
    await row.getByTestId("project-mail-remove-confirm").click();
    await panel.getByTestId("project-mail-empty").waitFor({ state: "visible" });
    assert.equal((await api("GET", `/api/projects/${project.id}/mail/accounts`)).length, 0);
    // The account and its stored mail stay after unbinding.
    const accounts = await api("GET", "/api/mail/accounts");
    assert.equal(accounts.find(a => a.address === mailbox)?.messageCount, 2);

    assert.deepEqual(runtimeErrors, [], `Browser errors: ${runtimeErrors.join("; ")}`);
  } finally {
    page.off("console", onConsole);
    page.off("pageerror", onPageError);
    page.off("response", onResponse);
    if (await page.getByTestId("edit-item-modal").isVisible().catch(() => false)) {
      await page.getByTestId("edit-item-close-button").click().catch(() => {});
    }
    const account = (await api("GET", "/api/mail/accounts")).find(a => a.address === mailbox);
    if (account) await api("DELETE", `/api/mail/accounts/${account.id}`);
    await api("DELETE", `/api/projects/${project.id}`).catch(() => {});
  }
}
