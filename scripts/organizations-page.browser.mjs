import assert from "node:assert/strict";

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

async function until(check, description, timeoutMs = 8000) {
  const deadline = Date.now() + timeoutMs;
  do {
    if (await check()) return;
    await sleep(100);
  } while (Date.now() < deadline);
  throw new Error(`Timed out waiting for ${description}`);
}

// KF-45: the Organizations page adds, renames, describes and deletes organizations through the same
// service as REST and MCP, refuses what they refuse, and keeps keyboard focus where the user is.
export async function verifyOrganizationsPage(page, api) {
  const stamp = Date.now();
  const origin = new URL(page.url()).origin;
  const initialViewport = page.viewportSize();
  const runtimeErrors = [];
  // A Development host probes for hot-reload settings and gets a 404; that is the host, not the page.
  const isDotnetHotReloadProbe = (url) =>
    typeof url === "string" && url.includes("/_framework/dotnet-browser-tools/hot-reload-settings.json");
  const onConsole = (msg) => {
    if (msg.type() !== "error") return;
    if (isDotnetHotReloadProbe(msg.location()?.url)) return;
    runtimeErrors.push(`console.error: ${msg.text()}`);
  };
  const onPageError = (err) => runtimeErrors.push(`pageerror: ${err?.message || err}`);
  const onResponse = (res) => {
    if (res.status() === 404 && isDotnetHotReloadProbe(res.url())) return;
    if (res.status() >= 400) {
      runtimeErrors.push(`http ${res.status()}: ${res.request().method()} ${res.url()}`);
    }
  };

  page.on("console", onConsole);
  page.on("pageerror", onPageError);
  page.on("response", onResponse);

  const organizationIdsBefore = new Set((await api("GET", "/api/organizations")).map((o) => o.id));
  const alphaName = `KF45 Alpha ${stamp}`;
  const alphaRenamed = `KF45 Alpha Renamed ${stamp}`;
  const betaName = `KF45 Beta ${stamp}`;
  let project = null;

  const rowFor = (id) => page.locator(`[data-testid="organization-row"][data-organization-id="${id}"]`);
  const status = page.getByTestId("organizations-status");
  const waitForInteractive = () =>
    page.locator('[data-testid="organizations-page"][data-interactive="true"]').waitFor();
  const focusIs = (testId, rowId) => page.evaluate(([expectedTestId, expectedRowId]) => {
    const el = document.activeElement;
    if (!el || el.getAttribute("data-testid") !== expectedTestId) return false;
    if (expectedRowId === null) return true;
    return el.closest('[data-testid="organization-row"]')?.getAttribute("data-organization-id") === expectedRowId;
  }, [testId, rowId === undefined ? null : String(rowId)]);
  // The table's scroll box: it may scroll sideways on a narrow screen, never up and down. The
  // table's collapsed bottom border reaches a pixel past the box, so the box scrolls vertically
  // (and shows a scrollbar where scrollbars take room) whenever its vertical overflow is auto.
  const tableBox = () => page.evaluate(() => {
    const table = document.querySelector('[data-testid="organizations-table-scroll"]');
    return {
      scrollWidth: table?.scrollWidth ?? 0,
      clientWidth: table?.clientWidth ?? 0,
      scrollHeight: table?.scrollHeight ?? 0,
      clientHeight: table?.clientHeight ?? 0,
      overflowY: table ? getComputedStyle(table).overflowY : "",
    };
  });
  const assertNoVerticalScroll = (box, where) =>
    assert.ok(!(["auto", "scroll"].includes(box.overflowY) && box.scrollHeight > box.clientHeight),
      `the organization table scrolls vertically ${where}: overflow-y ${box.overflowY}, ${box.scrollHeight} > ${box.clientHeight}`);

  try {
    // 0. An organization with one project, created the way an agent creates it.
    project = await api("POST", "/api/projects", { name: `KF45 Project ${stamp}`, organizationName: alphaName });
    const alphaId = project.organizationId;
    assert.ok(Number.isInteger(alphaId) && alphaId > 0, "the project should join a new organization");

    // 1. Home's header links to the page, which lists the organization and links its project.
    await page.goto(`${origin}/`);
    await page.getByTestId("home-organizations-link").click();
    await page.waitForURL(`${origin}/organizations`);
    await waitForInteractive();
    const alphaRow = rowFor(alphaId);
    await alphaRow.waitFor();
    assert.equal((await alphaRow.getByTestId("organization-name").innerText()).trim(), alphaName);
    const projectLink = alphaRow.getByTestId("organization-project-link");
    assert.equal((await projectLink.innerText()).trim(), project.name);
    assert.equal(await projectLink.getAttribute("href"), `/project/${project.id}`);

    // 2. Add an organization with a description; the form clears and the name box keeps focus.
    await page.getByTestId("organization-new-name").fill(betaName);
    await page.getByTestId("organization-new-description").fill("Second test organization");
    await page.getByTestId("organization-add").click();
    await status.getByText(`Added ${betaName}.`, { exact: true }).waitFor();
    const beta = (await api("GET", "/api/organizations")).find((o) => o.name === betaName);
    assert.ok(beta, "the API should list the organization added on the page");
    assert.equal(beta.description, "Second test organization");
    assert.equal(beta.projectCount, 0);
    const betaRow = rowFor(beta.id);
    await betaRow.waitFor();
    assert.equal((await betaRow.getByTestId("organization-description").innerText()).trim(), "Second test organization");
    assert.equal((await betaRow.getByTestId("organization-projects").innerText()).trim(), "No projects");
    assert.equal(await page.getByTestId("organization-new-name").inputValue(), "", "the form should clear after an add");
    await until(() => focusIs("organization-new-name"), "focus to return to the name box after an add");
    assertNoVerticalScroll(await tableBox(), "at desktop width");

    // 3. A duplicate name (case and spacing fold to the same key) and a blank name are refused.
    //    The duplicate is sent with Enter: the form must submit through the page, not reload it.
    const countBefore = (await api("GET", "/api/organizations")).length;
    await page.getByTestId("organization-new-name").fill(`  ${betaName.toUpperCase().replace(" ", "   ")} `);
    await page.getByTestId("organization-new-name").press("Enter");
    // The message names the organization that has the name, without the id REST and MCP give.
    await page.getByTestId("organization-add-error").getByText(`An organization named ${betaName} already exists.`, { exact: true }).waitFor();
    await waitForInteractive();
    await page.getByTestId("organization-new-name").fill("   ");
    await page.getByTestId("organization-add").click();
    await page.getByTestId("organization-add-error").getByText("Organization name is required.", { exact: true }).waitFor();
    assert.equal((await api("GET", "/api/organizations")).length, countBefore, "a refused add must not create an organization");
    await page.getByTestId("organization-new-name").fill("");

    // 4. Rename the organization that has a project: the project's company copy follows, and so
    //    does Home's filter pill. Other rows wait while one row is edited.
    await alphaRow.getByTestId("organization-edit").click();
    await page.getByTestId("organization-edit-name").waitFor();
    await until(() => focusIs("organization-edit-name"), "Edit to focus the name box");
    assert.ok((await page.getByTestId("organization-edit-form").innerText()).includes("A new name also shows on its 1 project."));
    assert.equal(await betaRow.getByTestId("organization-edit").isDisabled(), true, "other rows wait while one is edited");
    await page.getByTestId("organization-edit-name").fill(alphaRenamed);
    await page.getByTestId("organization-edit-save").click();
    await status.getByText(`Saved ${alphaRenamed}.`, { exact: true }).waitFor();
    assert.equal(await page.getByTestId("organization-add-error").count(), 0,
      "the refused add's error should clear once the rename succeeds");
    assert.equal((await alphaRow.getByTestId("organization-name").innerText()).trim(), alphaRenamed);
    await until(() => focusIs("organization-edit", alphaId), "focus to return to the row's Edit button after a save");
    const renamedProject = await api("GET", `/api/projects/${project.id}`);
    assert.equal(renamedProject.organizationId, alphaId);
    assert.equal(renamedProject.organizationName, alphaRenamed);
    assert.equal(renamedProject.company, alphaRenamed, "a rename should update the project's company copy");

    await page.goto(`${origin}/`);
    await page.locator(`[data-testid="company-filter-pill"][data-company="${alphaRenamed}"]`).waitFor();
    assert.equal(await page.locator(`[data-testid="company-filter-pill"][data-company="${alphaName}"]`).count(), 0,
      "Home should no longer show the old name");
    await page.goto(`${origin}/organizations`);
    await waitForInteractive();

    // 5. A rename onto another organization's name is refused, and focus goes back to the name
    //    box; Cancel keeps the old name and hands focus back to Edit.
    await betaRow.getByTestId("organization-edit").click();
    await page.getByTestId("organization-edit-name").fill(alphaRenamed.toLowerCase());
    await page.getByTestId("organization-edit-name").press("Enter");
    await page.getByTestId("organization-edit-error").getByText(`An organization named ${alphaRenamed} already exists.`, { exact: true }).waitFor();
    await until(() => focusIs("organization-edit-name"), "focus to return to the name box after a refused save");
    await page.getByTestId("organization-edit-cancel").click();
    await betaRow.getByTestId("organization-name").waitFor();
    assert.equal((await betaRow.getByTestId("organization-name").innerText()).trim(), betaName);
    await until(() => focusIs("organization-edit", beta.id), "focus to return to Edit after Cancel");

    // 6. Escape cancels an edit too; a cleared description saves as none.
    await betaRow.getByTestId("organization-edit").click();
    await page.getByTestId("organization-edit-name").fill("Not saved");
    await page.getByTestId("organization-edit-name").press("Escape");
    await betaRow.getByTestId("organization-name").waitFor();
    assert.equal((await betaRow.getByTestId("organization-name").innerText()).trim(), betaName);
    await until(() => focusIs("organization-edit", beta.id), "focus to return to Edit after Escape");
    await betaRow.getByTestId("organization-edit").click();
    await page.getByTestId("organization-edit-description").fill("");
    await page.getByTestId("organization-edit-save").click();
    await status.getByText(`Saved ${betaName}.`, { exact: true }).waitFor();
    assert.equal(await betaRow.getByTestId("organization-description").count(), 0);
    assert.equal((await api("GET", `/api/organizations/${beta.id}`)).description, null);

    // 7. Delete is refused while a project belongs to the organization. The dialog takes focus,
    //    Escape closes it, and focus goes back to the Delete button.
    const modal = page.getByTestId("organization-delete-modal");
    await alphaRow.getByTestId("organization-delete").click();
    await modal.getByTestId("organization-delete-blocked").waitFor();
    assert.ok((await modal.getByTestId("organization-delete-blocked").innerText()).includes("still has 1 project."));
    assert.equal(await modal.getByTestId("organization-delete-confirm").count(), 0, "no Delete button while a project belongs to it");
    await until(() => page.evaluate(() => !!document.activeElement?.closest('[data-testid="organization-delete-modal"]')),
      "the dialog to take focus");
    await page.keyboard.press("Escape");
    await modal.waitFor({ state: "detached" });
    await until(() => focusIs("organization-delete", alphaId), "focus to return to the Delete button");
    assert.equal((await api("GET", `/api/organizations/${alphaId}`)).projectCount, 1);

    // 8. A project that joins after the dialog opened makes the service refuse the delete; the
    //    dialog switches to its refusal, keeps focus inside, and nothing is deleted.
    await betaRow.getByTestId("organization-delete").click();
    await modal.getByTestId("organization-delete-confirm").waitFor();
    const latecomer = await api("POST", "/api/projects", { name: `KF45 Latecomer ${stamp}`, organizationId: beta.id });
    try {
      await modal.getByTestId("organization-delete-confirm").click();
      await modal.getByTestId("organization-delete-blocked").waitFor();
      assert.ok((await modal.getByTestId("organization-delete-blocked").innerText()).includes("still has 1 project."));
      assert.equal(await modal.getByTestId("organization-delete-confirm").count(), 0);
      await until(() => page.evaluate(() => !!document.activeElement?.closest('[data-testid="organization-delete-modal"]')),
        "focus to stay inside the dialog after the refusal");
      assert.equal((await api("GET", `/api/organizations/${beta.id}`)).projectCount, 1, "the refused delete must keep the organization");
      await modal.getByTestId("organization-delete-cancel").click();
      await modal.waitFor({ state: "detached" });
    } finally {
      await api("DELETE", `/api/projects/${latecomer.id}`);
    }

    // 9. The empty organization is deleted after a confirmation; focus moves to the list heading.
    await betaRow.getByTestId("organization-delete").click();
    await modal.getByTestId("organization-delete-confirm").click();
    await status.getByText(`Deleted ${betaName}.`, { exact: true }).waitFor();
    await modal.waitFor({ state: "detached" });
    await betaRow.waitFor({ state: "detached" });
    await until(() => focusIs("organizations-list-heading"), "focus to move to the list heading after a delete");
    await assert.rejects(api("GET", `/api/organizations/${beta.id}`), /-> 404/);

    // 10. A phone-width screen does not scroll sideways.
    await page.setViewportSize({ width: 390, height: 844 });
    await page.goto(`${origin}/organizations`);
    await waitForInteractive();
    await alphaRow.waitFor();
    const geometry = await page.evaluate(() => ({
      scrollWidth: document.documentElement.scrollWidth,
      innerWidth: window.innerWidth,
    }));
    assert.ok(geometry.scrollWidth <= geometry.innerWidth,
      `phone width scrolls sideways: ${geometry.scrollWidth} > ${geometry.innerWidth}`);
    const phoneTable = await tableBox();
    assert.ok(phoneTable.scrollWidth <= phoneTable.clientWidth,
      `the organization table scrolls sideways at phone width: ${phoneTable.scrollWidth} > ${phoneTable.clientWidth}`);
    assertNoVerticalScroll(phoneTable, "at phone width");

    assert.deepEqual(runtimeErrors, [], `Unexpected browser errors:\n${runtimeErrors.join("\n")}`);
  } finally {
    page.off("console", onConsole);
    page.off("pageerror", onPageError);
    page.off("response", onResponse);
    if (initialViewport) await page.setViewportSize(initialViewport).catch(() => {});
    if (project) await api("DELETE", `/api/projects/${project.id}`).catch(() => {});
    const organizationsAfter = await api("GET", "/api/organizations").catch(() => []);
    for (const organization of organizationsAfter) {
      if (!organizationIdsBefore.has(organization.id)) {
        await api("DELETE", `/api/organizations/${organization.id}`).catch(() => {});
      }
    }
  }
}
