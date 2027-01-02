// Usage: node scripts/check-card-deep-link.mjs http://127.0.0.1:5123/project/10?task=3449
import assert from "node:assert/strict";
import { chromium } from "playwright";

const url = new URL(process.argv[2]);
assert(url.searchParams.has("task"), "Provide a board URL with a task query parameter");
const browser = await chromium.launch();
try {
  const page = await browser.newPage();
  await page.addInitScript(() => {
    const observer = new MutationObserver(() => {
      if (!document.querySelector(".task-detail-panel.show #task-detail-title")) return;
      window.cardBeforeBoard = !document.querySelector(".project-shell");
      observer.disconnect();
    });
    observer.observe(document, { childList: true, subtree: true, attributes: true });
  });
  const start = Date.now();
  await page.goto(url.href, { waitUntil: "domcontentloaded" });
  const title = page.locator(".task-detail-panel.show #task-detail-title");
  await title.waitFor();
  const opened = Date.now();
  assert(await page.evaluate(() => window.cardBeforeBoard), "Board rendered before or with the card");
  const comments = page.locator("#task-comment-input");
  await comments.fill("Unsaved deep-link test draft");
  await page.locator(".project-shell").waitFor();
  const board = Date.now();
  assert(await title.isVisible(), "Board render dismissed the card");
  assert.equal(await comments.inputValue(), "Unsaved deep-link test draft");
  await title.click();
  await page.locator("input#task-detail-title").waitFor();
  await page.getByTestId("task-detail-close-button").click();
  await title.waitFor({ state: "hidden" });
  assert(await page.locator(".project-shell").isVisible(), "Closing the card hid the board");
  console.log(`Card visible in ${opened - start} ms, board visible in ${board - start} ms`);
} finally {
  await browser.close();
}
