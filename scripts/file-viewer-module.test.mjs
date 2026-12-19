import test from "node:test";
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { Script, createContext } from "node:vm";

// KF-42: the pure helpers of the collocated file viewer module, run outside a browser. The
// rendering itself is covered against the real app by scripts/file-viewer.browser.mjs.
const sourceUrl = new URL("../src/KanbanFlow/Components/Shared/FileViewer.razor.js", import.meta.url);
const context = createContext({ URL, WeakMap, Map, Set, Promise, Error, TextDecoder, Uint8Array, ArrayBuffer });
new Script(readFileSync(sourceUrl, "utf8").replace(/^export /gm, "")
  + "\nglobalThis.viewerModule = { safeLinkTarget, pageRange, decodeText };", { filename: sourceUrl.pathname }).runInContext(context);
const { safeLinkTarget, pageRange, decodeText } = context.viewerModule;

test("Word links keep web and mail targets and open them outside the viewer", () => {
  assert.deepEqual({ ...safeLinkTarget("https://example.com/plan?x=1") }, { href: "https://example.com/plan?x=1", external: true });
  assert.deepEqual({ ...safeLinkTarget(" http://example.org ") }, { href: "http://example.org/", external: true });
  assert.deepEqual({ ...safeLinkTarget("mailto:team@example.edu") }, { href: "mailto:team@example.edu", external: true });
  assert.deepEqual({ ...safeLinkTarget("#_Toc123") }, { href: "#_Toc123", external: false });
});

test("Word links that could run code or point at this server are dropped", () => {
  for (const href of [
    "javascript:alert(document.domain)",
    " JavaScript:alert(1)",
    "data:text/html,<script>alert(1)</script>",
    "vbscript:msgbox(1)",
    "file:///C:/Windows/win.ini",
    "relative/page.html",
    "/api/attachments/1",
    "",
    null,
  ]) {
    assert.equal(safeLinkTarget(href), null, `${href} is dropped`);
  }
});

test("sheet pages cover every row exactly once", () => {
  const range = { s: { r: 0, c: 0 }, e: { r: 1234, c: 3 } };
  const pages = [];
  for (let page = 0; page < 3; page++) pages.push(pageRange(range, page, 500));

  assert.deepEqual(pages.map(p => [p.first, p.last]), [[0, 499], [500, 999], [1000, 1234]]);
  assert.ok(pages.every(p => p.pageCount === 3 && p.totalRows === 1235));
});

test("sheet paging clamps to the first and last page and honours a range that starts lower down", () => {
  const range = { s: { r: 4, c: 1 }, e: { r: 9, c: 2 } };

  assert.deepEqual({ ...pageRange(range, -3, 4) }, { page: 0, pageCount: 2, totalRows: 6, first: 4, last: 7 });
  assert.deepEqual({ ...pageRange(range, 99, 4) }, { page: 1, pageCount: 2, totalRows: 6, first: 8, last: 9 });
  assert.deepEqual({ ...pageRange({ s: { r: 0, c: 0 }, e: { r: 0, c: 0 } }, 0, 500) }, { page: 0, pageCount: 1, totalRows: 1, first: 0, last: 0 });
});

test("delimited text is decoded by its byte-order mark", () => {
  const text = "Name\tAmount\r\nCafé\t42\r\n";
  const utf16le = new Uint8Array([0xff, 0xfe, ...Buffer.from(text, "utf16le")]);
  const utf16be = new Uint8Array([0xfe, 0xff, ...Buffer.from(text, "utf16le").swap16()]);
  const utf8 = new Uint8Array([0xef, 0xbb, 0xbf, ...Buffer.from(text, "utf8")]);
  for (const bytes of [utf16le, utf16be, utf8, new Uint8Array(Buffer.from(text, "utf8"))]) {
    assert.equal(decodeText(bytes.buffer), text);
  }
});
