import assert from "node:assert/strict";

// #3722 width: at 390x844 the open card panel stays inside the layout viewport.
// A classic scrollbar gutter makes 100vw wider than that viewport, which used to
// pin the panel with right:0 and push its left edge negative.

async function panelBox(page) {
  return page.locator('[data-testid="task-detail-panel"]').evaluate((el) => {
    const rect = el.getBoundingClientRect();
    return {
      left: rect.left,
      right: rect.right,
      width: rect.width,
      viewport: window.innerWidth,
    };
  });
}

function assertFits(box, label) {
  assert.ok(box.left >= 0, `${label}: panel left edge ${box.left} is outside the viewport`);
  assert.ok(box.right <= box.viewport + 0.5,
    `${label}: panel right edge ${box.right} exceeds viewport width ${box.viewport}`);
  assert.ok(box.width <= box.viewport + 0.5,
    `${label}: panel width ${box.width} exceeds viewport width ${box.viewport}`);
}

export async function verifyPhoneCardPanelWidth(page, baseUrl, api) {
  const project = await api("POST", "/api/projects", { name: `Phone card ${Date.now()}`, actor: "ui-e2e" });
  const feature = await api("POST", `/api/projects/${project.id}/features`, { name: "Unsorted", actor: "ui-e2e" });
  const task = await api("POST", `/api/features/${feature.id}/tasks`, {
    name: "Phone card panel", actor: "ui-e2e",
  });
  const saved = page.viewportSize();
  try {
    await page.setViewportSize({ width: 390, height: 844 });
    await page.goto(`${baseUrl}/project/${project.id}?task=${task.id}`);
    const panel = page.locator('[data-testid="task-detail-panel"]');
    await panel.waitFor({ state: "visible" });
    assertFits(await panelBox(page), "390x844");

    await page.addStyleTag({
      content: "html { overflow-y: scroll !important; scrollbar-gutter: stable; } ::-webkit-scrollbar { width: 15px !important; }",
    });
    assertFits(await panelBox(page), "390x844 with a scrollbar gutter");
  } finally {
    if (saved) await page.setViewportSize(saved);
    await api("DELETE", `/api/projects/${project.id}`).catch(() => {});
  }
}
