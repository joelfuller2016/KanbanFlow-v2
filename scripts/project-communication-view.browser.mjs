import assert from "node:assert/strict";

// KF-38: the Communication view in the real browser — All mail and Project lists, stepping back
// through a conversation, linking it to a task, the project timeline, "not this project", and the
// task panel's Communication section.

function eml({ from, to, subject, body, messageId, date, inReplyTo, attachment }) {
  const headers = [
    `From: ${from}`, `To: ${to}`, `Subject: ${subject}`, `Date: ${date}`, `Message-ID: <${messageId}>`, "MIME-Version: 1.0",
  ];
  if (inReplyTo) headers.push(`In-Reply-To: <${inReplyTo}>`, `References: <${inReplyTo}>`);
  if (!attachment) return Buffer.from([...headers, "Content-Type: text/plain; charset=utf-8", "", body, ""].join("\r\n"));
  const boundary = "kf38boundary";
  return Buffer.from([...headers, `Content-Type: multipart/mixed; boundary="${boundary}"`, "",
    `--${boundary}`, "Content-Type: text/plain; charset=utf-8", "", body, "",
    `--${boundary}`, `Content-Type: application/pdf; name="${attachment}"`, `Content-Disposition: attachment; filename="${attachment}"`,
    "Content-Transfer-Encoding: base64", "", Buffer.from("%PDF-1.4 sample").toString("base64"), "", `--${boundary}--`, ""].join("\r\n"));
}

async function waitForText(page, testId, pattern, timeout = 10000) {
  await page.waitForFunction(({ id, source }) => new RegExp(source).test(document.querySelector(`[data-testid="${id}"]`)?.textContent ?? ""),
    { id: testId, source: pattern.source }, { timeout });
}

export async function verifyProjectCommunicationView(page, api) {
  const stamp = Date.now();
  const origin = new URL(page.url()).origin;
  const runtimeErrors = [];
  const onConsole = (msg) => { if (msg.type() === "error") runtimeErrors.push(`console.error: ${msg.text()}`); };
  const onPageError = (err) => runtimeErrors.push(`pageerror: ${err?.message || err}`);
  const onResponse = (res) => { if (res.status() >= 400) runtimeErrors.push(`http ${res.status()}: ${res.request().method()} ${res.url()}`); };
  page.on("console", onConsole);
  page.on("pageerror", onPageError);
  page.on("response", onResponse);

  const mailbox = `comms-${stamp}@example.com`;
  const project = await api("POST", "/api/projects", { name: `Communication E2E ${stamp}` });
  try {
    const feature = await api("POST", `/api/projects/${project.id}/features`, { name: "Delivery" });
    const task = await api("POST", `/api/features/${feature.id}/tasks`, { name: `Review the scope ${stamp}`, status: "Todo" });
    // Bound without a rule: its mail shows in All mail only, until linked.
    await api("POST", `/api/projects/${project.id}/mail/accounts`, { address: mailbox, provider: "ImportOnly", allMailBelongsToProject: false });
    const form = new FormData();
    form.append("accountAddress", mailbox);
    const files = [
      ["kickoff.eml", eml({ from: "Jordan Ellis <jordan.ellis@example.edu>", to: mailbox, subject: "Kickoff", body: "Can we start Monday?",
        messageId: `k1-${stamp}@example.edu`, date: "Tue, 01 Dec 2026 15:00:00 +0000" })],
      ["reply.eml", eml({ from: mailbox, to: "jordan.ellis@example.edu", subject: "Re: Kickoff", body: "Monday works.",
        messageId: `k2-${stamp}@example.com`, date: "Wed, 02 Dec 2026 15:00:00 +0000", inReplyTo: `k1-${stamp}@example.edu` })],
      ["invoice.eml", eml({ from: "Sam Patel <sam.patel@example.edu>", to: mailbox, subject: "Invoice", body: "Invoice attached.",
        messageId: `inv-${stamp}@example.edu`, date: "Thu, 03 Dec 2026 15:00:00 +0000", attachment: "invoice.pdf" })],
    ];
    for (const [name, buffer] of files) form.append("files", new Blob([buffer], { type: "message/rfc822" }), name);
    const imported = await (await fetch(`${origin}/api/projects/${project.id}/mail/import`, { method: "POST", body: form })).json();
    assert.equal(imported.imported, 3);

    await page.goto(`${origin}/project/${project.id}?view=comms`);
    await page.getByTestId("comms-view").waitFor({ state: "visible", timeout: 15000 });
    await waitForText(page, "comms-count-all", /^3$/);
    assert.equal((await page.getByTestId("comms-count-project").innerText()).trim(), "0");
    await page.getByTestId("comms-list-empty").waitFor({ state: "visible" });

    // All mail: open the kickoff and step through its conversation.
    // The page is drawn before Blazor connects, and a click before that is lost: switch lists until the row shows.
    const kickoffRow = page.getByTestId("comms-row").filter({ hasText: "Can we start Monday?" });
    for (let attempt = 1; !(await kickoffRow.isVisible()); attempt++) {
      if (attempt > 10) throw new Error("The All mail list never showed the kickoff email.");
      await page.getByTestId("comms-scope-all").click();
      await kickoffRow.waitFor({ state: "visible", timeout: 1500 }).catch(() => {});
    }
    await kickoffRow.click();
    await waitForText(page, "comms-reader-subject", /^Kickoff$/);
    await waitForText(page, "comms-thread-position", /1 of 2/);
    await page.getByTestId("comms-reader").focus();
    await page.keyboard.press("ArrowRight");
    await waitForText(page, "comms-reader-subject", /Re: Kickoff/);
    await waitForText(page, "comms-thread-position", /2 of 2/);
    await page.getByTestId("comms-thread-older").click();
    await waitForText(page, "comms-reader-subject", /^Kickoff$/);
    assert.equal(await page.getByTestId("comms-bubble").count(), 2);

    // Keys typed in the task list (a task's first letter, the arrows) stay in it: the reader keeps this email.
    await page.getByTestId("comms-link-task").focus();
    for (const key of ["j", "k", "ArrowRight", "ArrowLeft"]) await page.keyboard.press(key);
    await page.waitForTimeout(500);
    await waitForText(page, "comms-thread-position", /1 of 2/);
    await waitForText(page, "comms-reader-subject", /^Kickoff$/);

    // Link the whole conversation to the task.
    await page.getByTestId("comms-whole-conversation").check();
    await page.getByTestId("comms-link-task").selectOption(String(task.id));
    await page.getByTestId("comms-link-task-submit").click();
    await waitForText(page, "comms-notice", new RegExp(`Linked to task #${task.id}`));
    await waitForText(page, "comms-count-project", /^2$/);
    try {
      await page.getByTestId("comms-task-links").waitFor({ state: "visible", timeout: 10000 });
    } catch (error) {
      const chain = await page.evaluate(() => {
        const out = [];
        for (let node = document.querySelector('[data-testid="comms-task-links"]'); node && node !== document.body; node = node.parentElement) {
          const style = getComputedStyle(node);
          const box = node.getBoundingClientRect();
          out.push(`${node.tagName.toLowerCase()}.${String(node.className).split(" ").slice(0, 2).join(".")} display=${style.display} visibility=${style.visibility} ${Math.round(box.width)}x${Math.round(box.height)}`);
        }
        return out;
      });
      await page.screenshot({ path: "ui-e2e-artifacts/kf38-task-links.png", fullPage: true }).catch(() => {});
      throw new Error(`The task links list is not visible: ${chain.join(" < ")}. ${error.message}`);
    }

    // Project list and the project timeline.
    await page.getByTestId("comms-scope-project").click();
    await page.waitForFunction(() => document.querySelectorAll('[data-testid="comms-row"]').length === 2, null, { timeout: 10000 });
    await page.getByTestId("comms-mode-timeline").click();
    await page.getByTestId("comms-project-timeline").waitFor({ state: "visible" });
    assert.equal(await page.getByTestId("comms-timeline-point").count(), 2);
    await page.getByTestId("comms-timeline-point").last().click();
    await waitForText(page, "comms-reader-subject", /Re: Kickoff/);

    // "Not this project" on the invoice, from All mail.
    await page.getByTestId("comms-mode-messages").click();
    await page.getByTestId("comms-scope-all").click();
    await page.getByTestId("comms-row").filter({ hasText: "Invoice attached." }).click();
    await waitForText(page, "comms-reader-subject", /^Invoice$/);
    await page.getByTestId("comms-attachments").waitFor({ state: "visible" });
    await page.getByTestId("comms-link-reject").click();
    await waitForText(page, "comms-notice", /not this project/i);
    await page.getByTestId("comms-filter-link").selectOption("rejected");
    await page.waitForFunction(() => document.querySelectorAll('[data-testid="comms-row"]').length === 1, null, { timeout: 10000 });

    const taskMail = await api("GET", `/api/tasks/${task.id}/mail`);
    assert.equal(taskMail.total, 2);
    assert.equal(taskMail.items.length, 2);

    // The task panel lists the linked emails and opens one in the Communication view.
    await page.goto(`${origin}/project/${project.id}?task=${task.id}`);
    const section = page.getByTestId("task-mail-section");
    await section.waitFor({ state: "visible", timeout: 15000 });
    await page.waitForFunction(() => document.querySelectorAll('[data-testid="task-mail-item"]').length === 2, null, { timeout: 10000 });
    await section.getByRole("link", { name: "Kickoff", exact: true }).click();
    await page.getByTestId("comms-view").waitFor({ state: "visible", timeout: 15000 });
    await waitForText(page, "comms-reader-subject", /^Kickoff$/);

    assert.deepEqual(runtimeErrors, [], `Browser errors: ${runtimeErrors.join("; ")}`);
  } finally {
    page.off("console", onConsole);
    page.off("pageerror", onPageError);
    page.off("response", onResponse);
    const account = (await api("GET", "/api/mail/accounts")).find(a => a.address === mailbox);
    if (account) await api("DELETE", `/api/mail/accounts/${account.id}`);
    await api("DELETE", `/api/projects/${project.id}`).catch(() => {});
  }
}
