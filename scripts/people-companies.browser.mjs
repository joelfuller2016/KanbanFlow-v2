import assert from "node:assert/strict";

// KF-39: imported mail becomes people and companies. In the real browser against the real app: the People
// and Companies pages, a share notice showing the person behind it, stepping through a timeline, confirm,
// merge, a repeat match that keeps the merge, split, a company rename that matches the project's Company
// text, ties, and the same data through native MCP.

function eml({ from, to, cc, subject, body, messageId, date, inReplyTo }) {
  return Buffer.from([
    `From: ${from}`,
    `To: ${to}`,
    ...(cc ? [`Cc: ${cc}`] : []),
    `Subject: ${subject}`,
    `Date: ${date}`,
    `Message-ID: <${messageId}>`,
    ...(inReplyTo ? [`In-Reply-To: <${inReplyTo}>`] : []),
    "MIME-Version: 1.0",
    "Content-Type: text/plain; charset=utf-8",
    "",
    body,
    "",
  ].join("\r\n"), "utf8");
}

/** Made-up sample mail: two people at a work domain, a Google Drive share notice, and a free-mail sender. */
export function sampleDirectoryMail(stamp, mailbox) {
  return [
    { name: "budget.eml", buffer: eml({ from: "Morgan Diaz <morgan.diaz@example.org>", to: mailbox, cc: "Sam Okafor <sam.okafor@example.org>",
      subject: `Budget ${stamp}`, body: "Here is the draft budget.", messageId: `budget-${stamp}@example.org`, date: "Tue, 01 Dec 2026 15:00:00 +0000" }) },
    { name: "reply.eml", buffer: eml({ from: `Alex Rivera <${mailbox}>`, to: "morgan.diaz@example.org", subject: `Re: Budget ${stamp}`,
      body: "Thanks, looks good.", messageId: `reply-${stamp}@example.com`, inReplyTo: `budget-${stamp}@example.org`, date: "Tue, 01 Dec 2026 16:00:00 +0000" }) },
    { name: "share.eml", buffer: eml({ from: "\"Morgan Diaz (via Google Drive)\" <drive-shares-dm-noreply@google.com>", to: mailbox,
      subject: `Document shared with you: "Budget plan ${stamp}"`, body: "Morgan Diaz shared a document with you.\nhttps://docs.google.com/document/d/sample/edit",
      messageId: `share-${stamp}@google.com`, date: "Wed, 02 Dec 2026 09:00:00 +0000" }) },
    { name: "phone.eml", buffer: eml({ from: `Morgan <morgan.d.${stamp}@gmail.com>`, to: mailbox, subject: `From my phone ${stamp}`,
      body: "Sent from my phone.", messageId: `phone-${stamp}@gmail.com`, date: "Thu, 03 Dec 2026 10:00:00 +0000" }) },
  ];
}

async function importMail(origin, projectId, mailbox, files) {
  const form = new FormData();
  form.append("accountAddress", mailbox);
  for (const file of files) form.append("files", new Blob([file.buffer], { type: "message/rfc822" }), file.name);
  const res = await fetch(`${origin}/api/projects/${projectId}/mail/import`, { method: "POST", body: form });
  const text = await res.text();
  if (!res.ok) throw new Error(`import -> ${res.status}: ${text.slice(0, 200)}`);
  return JSON.parse(text);
}

// The pages prerender first; a click before the circuit is live is lost. Wait for this page's own marker,
// because after a link click the previous page's marker can still be in the document.
async function waitInteractive(page, key) {
  await page.locator(`[data-testid="directory-ready"][data-page="${key}"][data-interactive="true"]`).waitFor({ state: "attached", timeout: 15000 });
}

function idFromUrl(page) {
  return Number(new URL(page.url()).pathname.split("/").pop());
}

async function waitText(page, testId, pattern, timeout = 10000) {
  await page.waitForFunction(
    ([id, source]) => new RegExp(source).test(document.querySelector(`[data-testid="${id}"]`)?.textContent ?? ""),
    [testId, pattern.source], { timeout });
}

function toolJson(result) {
  return JSON.parse(result.content.find((item) => item.type === "text").text);
}

export async function verifyPeopleAndCompanies(page, api, clickUntil, nativeMcpTool) {
  const stamp = Date.now();
  const origin = new URL(page.url()).origin;
  const runtimeErrors = [];
  const onConsole = (msg) => { if (msg.type() === "error") runtimeErrors.push(`console.error: ${msg.text()}`); };
  const onPageError = (err) => runtimeErrors.push(`pageerror: ${err?.message || err}`);
  const onResponse = (res) => { if (res.status() >= 400) runtimeErrors.push(`http ${res.status()}: ${res.request().method()} ${res.url()}`); };
  page.on("console", onConsole);
  page.on("pageerror", onPageError);
  page.on("response", onResponse);

  const mailbox = `people-e2e-${stamp}@example.com`;
  const companyName = `Example Foundation ${stamp}`;
  const project = await api("POST", "/api/projects", { name: `People E2E ${stamp}`, company: companyName });
  try {
    await api("POST", `/api/projects/${project.id}/mail/accounts`, { address: mailbox, provider: "ImportOnly", allMailBelongsToProject: true });
    const imported = await importMail(origin, project.id, mailbox, sampleDirectoryMail(stamp, mailbox));
    assert.equal(imported.imported, 4);

    // The People page lists everyone in the mail; sync made them, so they are suggested.
    await page.goto(`${origin}/`);
    await clickUntil(() => page.getByTestId("nav-people").click(), page.getByTestId("people-filters"));
    await waitInteractive(page, "people");
    await page.getByTestId("people-search").fill("morgan");
    await page.getByTestId("people-search").press("Enter");
    await page.waitForFunction(() => document.querySelectorAll('[data-testid="people-row"]').length === 2, null, { timeout: 10000 });
    const diazRow = page.getByTestId("people-row").filter({ hasText: "Morgan Diaz" });
    assert.match(await diazRow.innerText(), /Suggested/);
    assert.match(await page.getByTestId("people-row").filter({ hasText: `morgan.d.${stamp}@gmail.com` }).innerText(), /Morgan/);

    // A person's page: the share notice shows the person behind it, and the timeline can be stepped through.
    await diazRow.getByTestId("people-link").click();
    await page.waitForURL(/\/people\/\d+$/);
    const morganId = idFromUrl(page);
    await waitInteractive(page, `person-${morganId}`);
    await waitText(page, "timeline-total", /3 emails/);
    await waitText(page, "timeline-subject", new RegExp(`Budget plan ${stamp}`));
    const sender = page.getByTestId("timeline-participant").first();
    assert.match(await sender.innerText(), /From:\s*Morgan Diaz\s*\(via Google Drive\)/);
    assert.equal(await sender.locator("a").getAttribute("href"), `/people/${morganId}`);
    assert.doesNotMatch(await page.getByTestId("timeline-participants").innerText(), /drive-shares/);
    await page.getByTestId("timeline-older").click();
    await waitText(page, "timeline-position", /2 of 3/);
    await waitText(page, "timeline-subject", new RegExp(`^Re: Budget ${stamp}$`));
    await page.getByTestId("timeline-older").click();
    await waitText(page, "timeline-position", /3 of 3/);
    assert.ok(await page.getByTestId("timeline-older").isDisabled(), "Older stops at the oldest email");
    await page.getByTestId("timeline-reader").press("ArrowLeft");
    await waitText(page, "timeline-position", /2 of 3/);
    await page.getByTestId("timeline-newer").click();
    await waitText(page, "timeline-position", /1 of 3/);

    // Confirm, then merge the free-mail address into this person.
    await page.getByTestId("person-confirm").click();
    await waitText(page, "person-status", /Confirmed/);
    await page.getByTestId("person-merge-search").fill(`morgan.d.${stamp}`);
    await page.getByTestId("person-merge-find").click();
    const result = page.getByTestId("person-merge-result").filter({ hasText: `morgan.d.${stamp}@gmail.com` });
    await result.getByTestId("person-merge").click();
    await result.getByTestId("person-merge-confirm").click();
    await waitText(page, "person-notice", /merged into Morgan Diaz/);
    await waitText(page, "timeline-total", /4 emails/);
    assert.equal(await page.getByTestId("person-address").count(), 2);

    // Matching the stored mail again keeps the merge.
    await page.getByTestId("person-back").click();
    await page.waitForURL(/\/people$/);
    await waitInteractive(page, "people");
    await page.getByTestId("directory-match").click();
    await waitText(page, "directory-match-result", /emails checked: 0 senders and recipients matched, 0 new people/);
    const merged = await api("GET", `/api/people/${morganId}`);
    assert.deepEqual(merged.addresses.map((a) => a.address).sort(), [`morgan.d.${stamp}@gmail.com`, "morgan.diaz@example.org"]);
    assert.equal(merged.messageCount, 4);

    // Split the free-mail address off again, into a person of its own.
    await page.goto(`${origin}/people/${morganId}`);
    await waitInteractive(page, `person-${morganId}`);
    await page.getByTestId("person-address").filter({ hasText: `morgan.d.${stamp}@gmail.com` }).locator("input[type=checkbox]").check();
    await page.getByTestId("person-split-name").fill("Morgan (personal)");
    await page.getByTestId("person-split").click();
    await page.waitForFunction((id) => !location.pathname.endsWith(`/people/${id}`) && /\/people\/\d+$/.test(location.pathname), morganId, { timeout: 10000 });
    await waitInteractive(page, `person-${idFromUrl(page)}`);
    await waitText(page, "person-name", /Morgan \(personal\)/);
    await waitText(page, "timeline-total", /1 email$/);
    assert.equal((await api("GET", `/api/people/${morganId}`)).messageCount, 3);

    // The company of the work domain: rename it to the project's Company text, so the project names it.
    const company = (await api("GET", "/api/companies?q=example.org")).items.find((c) => c.domains.includes("example.org"));
    assert.equal(company.status, "Suggested");
    await page.goto(`${origin}/companies`);
    await waitInteractive(page, "companies");
    await page.getByTestId("companies-search").fill("example.org");
    await page.getByTestId("companies-search").press("Enter");
    await page.getByTestId("companies-row").filter({ hasText: "example.org" }).getByTestId("companies-link").click();
    await page.waitForURL(new RegExp(`/companies/${company.id}$`));
    await waitInteractive(page, `company-${company.id}`);
    await waitText(page, "timeline-total", /3 emails/);
    // Other scenarios share this database and may leave people at example.org, so check this run's: one Morgan
    // (the free-mail Morgan is not the company's) and one Sam.
    const companyPeople = (await page.getByTestId("company-person").allInnerTexts()).map((t) => t.split(/\s/)[0]);
    assert.deepEqual(companyPeople.filter((name) => name === "Morgan" || name === "Sam").sort(), ["Morgan", "Sam"]);
    await page.getByTestId("company-edit-name").fill(companyName);
    await page.getByTestId("company-save").click();
    await waitText(page, "company-notice", /Saved/);
    await waitText(page, "company-name", new RegExp(companyName));
    await waitText(page, "company-status", /Confirmed/);
    const projectRow = page.getByTestId("directory-project").filter({ hasText: project.name });
    await projectRow.waitFor({ state: "visible" });
    assert.match(await projectRow.innerText(), /3 emails/);
    assert.match(await projectRow.innerText(), /Named by the project/);
    await page.getByTestId("timeline-older").click();
    await waitText(page, "timeline-position", /2 of 3/);

    // Tie the company to the project, then untie it.
    await page.getByTestId("directory-tie-project").selectOption(String(project.id));
    await page.getByTestId("directory-tie").click();
    await projectRow.getByTestId("directory-project-tied").waitFor({ state: "visible" });
    const directory = toolJson(await nativeMcpTool("get_project_directory", { projectId: project.id }));
    assert.equal(directory.company.state, "Matched");
    assert.equal(directory.company.company.id, company.id);
    assert.equal(directory.ties.length, 1);
    await projectRow.getByTestId("directory-untie").click();
    await projectRow.getByTestId("directory-project-tied").waitFor({ state: "detached" });
    assert.equal((await api("GET", `/api/projects/${project.id}/directory`)).ties.length, 0);

    // The same participants through native MCP: the notice is Morgan's, not the notification address's.
    const mail = await api("GET", `/api/projects/${project.id}/mail/messages?q=${encodeURIComponent(`Budget plan ${stamp}`)}`);
    const participants = toolJson(await nativeMcpTool("list_mail_participants", { messageIds: [mail.items[0].id] }));
    const from = participants[0].participants.find((p) => p.role === "From");
    assert.equal(from.person.id, morganId);
    assert.equal(from.via, "Google Drive");

    // The Communication view filters the project's mail by person, and the reader names the people (KF-38).
    await page.goto(`${origin}/project/${project.id}?view=comms`);
    await page.getByTestId("comms-view").waitFor({ state: "visible", timeout: 15000 });
    const personFilter = page.getByTestId("comms-filter-person");
    await personFilter.waitFor({ state: "visible" });
    const filtered = await api("GET", `/api/projects/${project.id}/mail/messages?personId=${morganId}`);
    assert.ok(filtered.total >= 1 && filtered.total < imported.imported, `person filter total ${filtered.total}`);
    // Blazor connects after the first paint; choose the person until the list shows only their mail.
    const rowsAre = (n) => page.waitForFunction((count) => document.querySelectorAll('[data-testid="comms-row"]').length === count, n, { timeout: 3000 });
    for (let attempt = 1; ; attempt++) {
      await personFilter.selectOption(String(morganId));
      try {
        await rowsAre(filtered.total);
        break;
      } catch (error) {
        if (attempt === 5) throw error;
        await personFilter.selectOption("");
      }
    }
    await page.getByTestId("comms-row").first().click();
    const readerPerson = page.getByTestId("comms-reader-person").filter({ hasText: "Morgan" });
    await readerPerson.first().waitFor({ state: "visible" });
    assert.equal(await readerPerson.first().getAttribute("href"), `/people/${morganId}`);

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
