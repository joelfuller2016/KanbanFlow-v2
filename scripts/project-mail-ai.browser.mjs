import assert from "node:assert/strict";

// KF-40: AI reading in the browser. The UI test app has no AI model behind it, so "Read with AI"
// must report that it did not finish and leave the email readable. The instructions editor saves
// a new version, and Project Settings switches AI reading off for an account.

export async function verifyProjectMailAi(page, api) {
  const stamp = Date.now();
  const origin = new URL(page.url()).origin;
  const runtimeErrors = [];
  const onConsole = (msg) => { if (msg.type() === "error") runtimeErrors.push(`console.error: ${msg.text()}`); };
  const onPageError = (err) => runtimeErrors.push(`pageerror: ${err?.message || err}`);
  const onResponse = (res) => { if (res.status() >= 400) runtimeErrors.push(`http ${res.status()}: ${res.request().method()} ${res.url()}`); };
  page.on("console", onConsole);
  page.on("pageerror", onPageError);
  page.on("response", onResponse);

  const mailbox = `ai-${stamp}@example.com`;
  const project = await api("POST", "/api/projects", { name: `Mail AI E2E ${stamp}` });
  const originalPrompt = await api("GET", "/api/mail/ai/prompt");
  try {
    await api("POST", `/api/projects/${project.id}/mail/accounts`, { address: mailbox, provider: "ImportOnly", allMailBelongsToProject: true });
    const form = new FormData();
    form.append("accountAddress", mailbox);
    const eml = ["From: Jordan Ellis <jordan.ellis@example.edu>", `To: ${mailbox}`, "Subject: Totals check",
      "Date: Tue, 01 Dec 2026 15:00:00 +0000", `Message-ID: <ai-${stamp}@example.edu>`, "MIME-Version: 1.0",
      "Content-Type: text/plain; charset=utf-8", "", "Can you check the totals by Friday?", ""].join("\r\n");
    form.append("files", new Blob([eml], { type: "message/rfc822" }), "totals.eml");
    await fetch(`${origin}/api/projects/${project.id}/mail/import`, { method: "POST", body: form });

    await page.goto(`${origin}/project/${project.id}?view=comms`);
    await page.getByTestId("comms-view").waitFor({ state: "visible", timeout: 15000 });
    // The page is drawn before Blazor connects, and a click before that is lost: select until the reader opens.
    for (let attempt = 1; !(await page.getByTestId("comms-ai").isVisible()); attempt++) {
      if (attempt > 10) throw new Error("The reader never opened the email.");
      await page.getByTestId("comms-row").first().click();
      await page.getByTestId("comms-ai").waitFor({ state: "visible", timeout: 1500 }).catch(() => {});
    }
    await page.getByTestId("comms-ai-read").click();
    await page.getByTestId("comms-ai-error").waitFor({ state: "visible", timeout: 30000 });
    assert.match(await page.getByTestId("comms-ai-error").innerText(), /did not finish/);
    // The email itself is still readable.
    assert.match(await page.getByTestId("comms-body-text").innerText(), /check the totals/);

    // The instructions editor saves a new version.
    await page.getByTestId("comms-ai-prompt").locator("summary").click();
    const text = page.getByTestId("comms-ai-prompt-text");
    await text.waitFor({ state: "visible" });
    assert.match(await text.inputValue(), /You read one email/);
    await text.fill(`${await text.inputValue()}\nKeep summaries under 30 words. (${stamp})`);
    await page.getByTestId("comms-ai-prompt-save").click();
    await page.waitForFunction(() => /Saved as instructions version \d+/.test(document.querySelector('[data-testid="comms-notice"]')?.textContent ?? ""),
      null, { timeout: 10000 });
    const prompt = await api("GET", "/api/mail/ai/prompt");
    assert.ok(prompt.version > originalPrompt.version);
    assert.match(prompt.text, new RegExp(String(stamp)));

    // Project Settings switches AI reading off for the account.
    await page.goto(`${origin}/project/${project.id}`);
    const panel = page.getByTestId("project-mail-settings");
    const settings = page.getByTestId("project-settings-button");
    const toggle = page.getByTestId("toggle-project-header-menu-button");
    for (let attempt = 0; attempt < 15 && !(await panel.isVisible()); attempt++) {
      if (await settings.isVisible()) await settings.click({ timeout: 2000 }).catch(() => {});
      else if (await toggle.isVisible()) await toggle.click({ timeout: 2000 }).catch(() => {});
      await page.waitForTimeout(400);
    }
    const aiToggle = panel.getByTestId("project-mail-account").filter({ hasText: mailbox }).getByTestId("project-mail-ai-toggle");
    assert.match(await aiToggle.innerText(), /AI reading: on/);
    await aiToggle.click();
    await page.waitForFunction((address) => [...document.querySelectorAll('[data-testid="project-mail-account"]')]
      .some(el => el.textContent.includes(address) && /AI reading: off/.test(el.textContent)), mailbox, { timeout: 10000 });
    assert.equal((await api("GET", "/api/mail/accounts")).find(a => a.address === mailbox).aiReadingEnabled, false);

    assert.deepEqual(runtimeErrors, [], `Browser errors: ${runtimeErrors.join("; ")}`);
  } finally {
    page.off("console", onConsole);
    page.off("pageerror", onPageError);
    page.off("response", onResponse);
    if (await page.getByTestId("edit-item-modal").isVisible().catch(() => false)) {
      await page.getByTestId("edit-item-close-button").click().catch(() => {});
    }
    // Restore the instructions the suite started with, so later runs see the default.
    await api("PUT", "/api/mail/ai/prompt", { text: originalPrompt.text }).catch(() => {});
    const account = (await api("GET", "/api/mail/accounts")).find(a => a.address === mailbox);
    if (account) await api("DELETE", `/api/mail/accounts/${account.id}`);
    await api("DELETE", `/api/projects/${project.id}`).catch(() => {});
  }
}
