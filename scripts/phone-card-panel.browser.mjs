#!/usr/bin/env node
// Phone card panel: at 390x844 the open panel's left edge stays inside the viewport,
// including when a classic scrollbar gutter makes 100vw wider than the layout viewport.
// Usage: node scripts/phone-card-panel.browser.mjs http://127.0.0.1:5123

import { chromium } from "playwright";

const origin = process.argv[2] ?? "http://127.0.0.1:5123";

async function api(method, path, body) {
  const res = await fetch(`${origin}${path}`, {
    method,
    headers: body ? { "content-type": "application/json" } : undefined,
    body: body ? JSON.stringify(body) : undefined,
  });
  const text = await res.text();
  if (!res.ok) throw new Error(`${method} ${path} -> ${res.status}: ${text.slice(0, 200)}`);
  return text ? JSON.parse(text) : null;
}

const project = await api("POST", "/api/projects", { name: `Phone card ${Date.now()}`, actor: "phone-card" });
const feature = await api("POST", `/api/projects/${project.id}/features`, { name: "Unsorted", actor: "phone-card" });
const task = await api("POST", `/api/features/${feature.id}/tasks`, {
  name: "Fleet e2e smoke test: add docs/fleet/e2e-smoke.md",
  actor: "phone-card",
});

const browser = await chromium.launch();
const page = await browser.newPage({ viewport: { width: 390, height: 844 } });
try {
  await page.goto(`${origin}/project/${project.id}?task=${task.id}`, { waitUntil: "networkidle" });
  const panel = page.locator('[data-testid="task-detail-panel"]');
  await panel.waitFor({ state: "visible", timeout: 20000 });

  const fitted = await panel.evaluate((el) => el.getBoundingClientRect().left);
  if (fitted < 0) throw new Error(`panel left edge ${fitted} is outside the viewport`);

  // A stable 15px gutter is the live phone-walkthrough case: 100vw stays 390 while
  // right:0 follows the layout viewport, which used to place the panel at x=-15.
  await page.addStyleTag({ content: `
    html { overflow-y: scroll !important; scrollbar-gutter: stable; }
    body { min-height: 3000px !important; }
    ::-webkit-scrollbar { width: 15px !important; }
  `});
  const gutterLeft = await panel.evaluate((el) => el.getBoundingClientRect().left);
  if (gutterLeft < 0) throw new Error(`panel left edge ${gutterLeft} after a scrollbar gutter`);

  const from = "/fleet?lane=CX&machine=pc%3ADesk";
  await page.goto(`${origin}/project/${project.id}?task=${task.id}&from=${encodeURIComponent(from)}`, { waitUntil: "networkidle" });
  await panel.waitFor({ state: "visible", timeout: 20000 });
  await page.locator('[data-testid="task-detail-close-button"]').click();
  await page.waitForURL((url) => url.pathname === "/fleet" && url.searchParams.get("lane") === "CX", { timeout: 15000 });

  await page.goto(`${origin}/project/${project.id}?task=${task.id}`, { waitUntil: "networkidle" });
  await panel.waitFor({ state: "visible", timeout: 20000 });
  await page.locator('[data-testid="task-detail-close-button"]').click();
  await panel.waitFor({ state: "hidden", timeout: 15000 });
  const stayed = new URL(page.url());
  if (stayed.pathname !== `/project/${project.id}`)
    throw new Error(`board close left the project: ${page.url()}`);

  console.log(`phone card panel: left ${fitted} then ${gutterLeft}; fleet close returned to ${from}`);
} finally {
  await browser.close();
  await api("DELETE", `/api/projects/${project.id}`).catch(() => {});
}
