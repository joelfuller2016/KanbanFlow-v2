import assert from "node:assert/strict";

// KF-41: the project Files workspace in the browser. A host folder becomes the default location;
// gathering collects the email's attachment and its Google Docs link once each; the attachment opens
// in the viewer, is saved as a copy and added to a task's folder; an upload lands in the location;
// the location can be browsed; and a Google file without a connected Google location says so.

function eml(stamp, mailbox) {
  const boundary = `kf-files-${stamp}`;
  return [
    "From: Jordan Ellis <jordan.ellis@example.edu>", `To: ${mailbox}`, `Subject: Scope and budget ${stamp}`,
    "Date: Tue, 01 Dec 2026 15:00:00 +0000", `Message-ID: <files-${stamp}@example.edu>`, "MIME-Version: 1.0",
    `Content-Type: multipart/mixed; boundary="${boundary}"`, "",
    `--${boundary}`, "Content-Type: text/plain; charset=utf-8", "",
    "The scope notes are attached. The budget is here:",
    `https://docs.google.com/document/d/1KfFilesE2eBudgetDoc${stamp}/edit?usp=sharing`,
    `--${boundary}`, 'Content-Type: text/markdown; name="scope-notes.md"', 'Content-Disposition: attachment; filename="scope-notes.md"', "",
    "# Scope notes", "", `Agreed scope for run ${stamp}.`,
    `--${boundary}--`, "",
  ].join("\r\n");
}

async function noticeMatching(page, pattern, timeout = 15000) {
  await page.waitForFunction((source) => new RegExp(source).test(document.querySelector('[data-testid="files-notice"]')?.textContent ?? ""),
    pattern.source, { timeout });
  return page.getByTestId("files-notice").innerText();
}

export async function verifyProjectFiles(page, api) {
  const stamp = Date.now();
  const origin = new URL(page.url()).origin;
  const runtimeErrors = [];
  const onConsole = (msg) => { if (msg.type() === "error") runtimeErrors.push(`console.error: ${msg.text()}`); };
  const onPageError = (err) => runtimeErrors.push(`pageerror: ${err?.message || err}`);
  const onResponse = (res) => { if (res.status() >= 400) runtimeErrors.push(`http ${res.status()}: ${res.request().method()} ${res.url()}`); };
  page.on("console", onConsole);
  page.on("pageerror", onPageError);
  page.on("response", onResponse);

  const mailbox = `files-${stamp}@example.com`;
  const project = await api("POST", "/api/projects", { name: `Files E2E ${stamp}` });
  try {
    const feature = await api("POST", `/api/projects/${project.id}/features`, { name: "Delivery" });
    const task = await api("POST", `/api/features/${feature.id}/tasks`, { name: `Approve the scope ${stamp}`, status: "Todo" });
    await api("POST", `/api/projects/${project.id}/mail/accounts`, { address: mailbox, provider: "ImportOnly", allMailBelongsToProject: true });
    const form = new FormData();
    form.append("accountAddress", mailbox);
    form.append("files", new Blob([eml(stamp, mailbox)], { type: "message/rfc822" }), "scope.eml");
    await fetch(`${origin}/api/projects/${project.id}/mail/import`, { method: "POST", body: form });

    await page.goto(`${origin}/project/${project.id}?view=files`);
    await page.getByTestId("files-view").waitFor({ state: "visible", timeout: 15000 });
    await page.getByTestId("files-locations-empty").waitFor({ state: "visible" });

    // A folder on the server, the first location, becomes the default. Blazor connects after the first
    // paint, so add until the location shows.
    const locationRow = page.getByTestId("files-location").filter({ hasText: "Project files" });
    for (let attempt = 1; !(await locationRow.isVisible()); attempt++) {
      if (attempt > 10) throw new Error("The location was never added.");
      await page.getByTestId("files-add-location-name").fill("Project files");
      await page.getByTestId("files-add-location-submit").click({ timeout: 1500 }).catch(() => {});
      await locationRow.waitFor({ state: "visible", timeout: 1500 }).catch(() => {});
    }
    await locationRow.getByTestId("files-location-default").waitFor({ state: "visible" });

    // Gathering lists the attachment and the Google Docs link, each with the email it came from.
    await page.getByTestId("files-gather").click();
    assert.match(await noticeMatching(page, /Gathered from 1 email/), /2 new/);
    const attachment = page.getByTestId("files-row").filter({ hasText: "scope-notes.md" });
    const doc = page.getByTestId("files-row").filter({ hasText: "Google" });
    await attachment.waitFor({ state: "visible" });
    assert.match(await attachment.getByTestId("files-row-email").innerText(), new RegExp(`Scope and budget ${stamp}`));
    assert.match(await attachment.getByTestId("files-row-access").innerText(), /Available/);
    assert.match(await doc.getByTestId("files-row-access").innerText(), /Not checked/);

    // The attachment opens in the viewer (KF-42), rendered from Markdown.
    await attachment.getByTestId("files-row-view").click();
    const viewer = page.getByTestId("files-viewer").getByTestId("file-viewer");
    await viewer.getByTestId("file-viewer-markdown").waitFor({ state: "visible" });
    assert.match(await viewer.getByTestId("file-viewer-markdown").innerText(), new RegExp(`Agreed scope for run ${stamp}`));
    assert.equal(await viewer.getByTestId("file-viewer-open-tab").count(), 0, "a workspace file never opens as a page here");
    await viewer.getByTestId("file-viewer-close").click();
    await viewer.waitFor({ state: "hidden" });

    // Save a copy in the default location, then add the file to the task's folder.
    await attachment.getByTestId("files-row-actions").click();
    await attachment.getByTestId("files-row-copy").click();
    await noticeMatching(page, /Saved a copy of scope-notes\.md in Project files/);
    await page.waitForFunction(() => [...document.querySelectorAll('[data-testid="files-row"]')]
      .some((row) => row.textContent.includes("scope-notes.md") && row.querySelector('[data-testid="files-row-saved"]')?.textContent.includes("Project files")));
    await attachment.getByTestId("files-row-task").selectOption(String(task.id));
    await attachment.getByTestId("files-row-link-task").click();
    await noticeMatching(page, new RegExp(`Added scope-notes\\.md to task #${task.id}`));
    const attachments = await api("GET", `/api/tasks/${task.id}/attachments`);
    assert.ok(attachments.some((a) => a.fileName === "scope-notes.md"), "the file is in the task's folder");

    // An upload goes to the default location; browsing the location shows the copy and the upload.
    await page.getByTestId("files-upload-input").setInputFiles({ name: `minutes-${stamp}.txt`, mimeType: "text/plain", buffer: Buffer.from("Minutes") });
    await noticeMatching(page, new RegExp(`Uploaded minutes-${stamp}\\.txt to Project files`));
    await page.getByTestId("files-row").filter({ hasText: `minutes-${stamp}.txt` }).waitFor({ state: "visible" });
    await locationRow.getByTestId("files-location-browse").click();
    await page.getByTestId("files-browse").waitFor({ state: "visible" });
    await page.waitForFunction(() => document.querySelectorAll('[data-testid="files-browse-item"]').length === 2);
    assert.deepEqual((await page.getByTestId("files-browse-file").allInnerTexts()).sort(), [`minutes-${stamp}.txt`, "scope-notes.md"]);
    await page.getByTestId("files-browse-close").click();

    // Without a connected Google Drive location, checking the Google file says what to connect.
    await doc.getByTestId("files-row-check").click();
    await noticeMatching(page, /not checked/i);
    await doc.getByTestId("files-row-actions").click();
    assert.match(await doc.getByTestId("files-row-access-detail").innerText(), /Connect a Google Drive location/);

    assert.deepEqual(runtimeErrors, [], `Browser errors: ${runtimeErrors.join("; ")}`);
  } finally {
    page.off("console", onConsole);
    page.off("pageerror", onPageError);
    page.off("response", onResponse);
    const account = (await api("GET", "/api/mail/accounts")).find((a) => a.address === mailbox);
    if (account) await api("DELETE", `/api/mail/accounts/${account.id}`);
    await api("DELETE", `/api/projects/${project.id}`).catch(() => {});
  }
}
