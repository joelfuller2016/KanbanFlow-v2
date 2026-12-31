#!/usr/bin/env node
// Standalone runner for the Queue-for-Fleet hover lock. Expects a disposable app.
//   KANBANFLOW_API_URL=http://127.0.0.1:5178 node scripts/card-queue-hover.browser.run.mjs
import { chromium } from "playwright";
import { verifyCardQueueHover } from "./card-queue-hover.browser.mjs";

const origin = process.env.KANBANFLOW_API_URL || "http://127.0.0.1:5178";
if (origin.endsWith(":5123")) {
  throw new Error("The normal board is excluded from fixture writes.");
}

const api = async (method, path, data) => {
  const res = await fetch(origin + path, {
    method,
    headers: data ? { "content-type": "application/json" } : undefined,
    body: data ? JSON.stringify(data) : undefined,
  });
  const text = await res.text();
  if (!res.ok) throw new Error(`${method} ${path}: ${res.status} ${text}`);
  return text ? JSON.parse(text) : null;
};

const browser = await chromium.launch();
const page = await browser.newPage({ viewport: { width: 1440, height: 1000 } });
try {
  await page.goto(origin);
  const result = await verifyCardQueueHover(page, api);
  console.log(JSON.stringify(result, null, 2));
} finally {
  await browser.close();
}
