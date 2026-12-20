import assert from "node:assert/strict";
import { deflateSync } from "node:zlib";

// KF-42: one viewer opens task attachments, task folder files and docs assets inside KanbanFlow.
// Drives the real app: uploads made-up sample files, opens each in the viewer from the task panel
// and the docs wiki, checks what each library rendered, and fails on any browser error or any
// HTTP response of 400 and above (for example a viewer library or PDF.js resource that 404s).

// ── Sample files ──────────────────────────────────────────────────────────────────────────────
// Small, valid files built in memory, so no binary fixtures live in the repository: a PDF, a Word
// .docx, an Excel .xlsx, a CSV, Markdown, a PNG, a C# file, a PowerPoint placeholder and a .zip.
// All text is made-up sample data. They stay in this module because the harness test copies only
// ui-e2e.mjs and the *.browser.mjs files.

const CRC_TABLE = (() => {
  const table = new Uint32Array(256);
  for (let n = 0; n < 256; n++) {
    let c = n;
    for (let k = 0; k < 8; k++) c = c & 1 ? 0xedb88320 ^ (c >>> 1) : c >>> 1;
    table[n] = c >>> 0;
  }
  return table;
})();

export function crc32(buffer) {
  let crc = 0xffffffff;
  for (const byte of buffer) crc = CRC_TABLE[(crc ^ byte) & 0xff] ^ (crc >>> 8);
  return (crc ^ 0xffffffff) >>> 0;
}

/** A ZIP archive with stored (uncompressed) entries, which is all a .docx, .xlsx or .pptx needs. */
export function zip(entries) {
  const parts = [];
  const central = [];
  let offset = 0;
  for (const { name, data } of entries) {
    const nameBytes = Buffer.from(name, "utf8");
    const body = Buffer.isBuffer(data) ? data : Buffer.from(data, "utf8");
    const crc = crc32(body);
    const local = Buffer.alloc(30);
    local.writeUInt32LE(0x04034b50, 0);
    local.writeUInt16LE(20, 4);
    local.writeUInt16LE(0x0800, 6);
    local.writeUInt16LE(0, 8);
    local.writeUInt16LE(0, 10);
    local.writeUInt16LE(0x21, 12);
    local.writeUInt32LE(crc, 14);
    local.writeUInt32LE(body.length, 18);
    local.writeUInt32LE(body.length, 22);
    local.writeUInt16LE(nameBytes.length, 26);
    local.writeUInt16LE(0, 28);
    parts.push(local, nameBytes, body);

    const header = Buffer.alloc(46);
    header.writeUInt32LE(0x02014b50, 0);
    header.writeUInt16LE(20, 4);
    header.writeUInt16LE(20, 6);
    header.writeUInt16LE(0x0800, 8);
    header.writeUInt16LE(0, 10);
    header.writeUInt16LE(0, 12);
    header.writeUInt16LE(0x21, 14);
    header.writeUInt32LE(crc, 16);
    header.writeUInt32LE(body.length, 20);
    header.writeUInt32LE(body.length, 24);
    header.writeUInt16LE(nameBytes.length, 28);
    header.writeUInt32LE(offset, 42);
    central.push(header, nameBytes);
    offset += local.length + nameBytes.length + body.length;
  }
  const centralSize = central.reduce((total, part) => total + part.length, 0);
  const end = Buffer.alloc(22);
  end.writeUInt32LE(0x06054b50, 0);
  end.writeUInt16LE(entries.length, 8);
  end.writeUInt16LE(entries.length, 10);
  end.writeUInt32LE(centralSize, 12);
  end.writeUInt32LE(offset, 16);
  return Buffer.concat([...parts, ...central, end]);
}

const XML = '<?xml version="1.0" encoding="UTF-8" standalone="yes"?>';
const RELS_NS = "http://schemas.openxmlformats.org/package/2006/relationships";
const OFFICE_DOC = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument";

/** A one-page PDF with its text in a standard font, and a correct cross-reference table. */
export function pdf(text) {
  const escaped = text.replace(/[\\()]/g, ch => `\\${ch}`);
  const content = `BT /F1 24 Tf 72 700 Td (${escaped}) Tj ET`;
  const objects = [
    "<< /Type /Catalog /Pages 2 0 R >>",
    "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
    "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 4 0 R /Resources << /Font << /F1 5 0 R >> >> >>",
    `<< /Length ${Buffer.byteLength(content)} >>\nstream\n${content}\nendstream`,
    "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>",
  ];
  let body = "%PDF-1.4\n";
  const offsets = [];
  objects.forEach((object, index) => {
    offsets.push(Buffer.byteLength(body));
    body += `${index + 1} 0 obj\n${object}\nendobj\n`;
  });
  const xref = Buffer.byteLength(body);
  body += `xref\n0 ${objects.length + 1}\n0000000000 65535 f \n`;
  for (const value of offsets) body += `${String(value).padStart(10, "0")} 00000 n \n`;
  body += `trailer\n<< /Size ${objects.length + 1} /Root 1 0 R >>\nstartxref\n${xref}\n%%EOF\n`;
  return Buffer.from(body, "latin1");
}

/** A .docx with one paragraph, a safe https link and a javascript: link the viewer must disarm. */
export function docx(text) {
  return zip([
    { name: "[Content_Types].xml", data: `${XML}<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/><Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/></Types>` },
    { name: "_rels/.rels", data: `${XML}<Relationships xmlns="${RELS_NS}"><Relationship Id="rId1" Type="${OFFICE_DOC}" Target="word/document.xml"/></Relationships>` },
    { name: "word/_rels/document.xml.rels", data: `${XML}<Relationships xmlns="${RELS_NS}"><Relationship Id="rId8" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/hyperlink" Target="https://example.com/kf42" TargetMode="External"/><Relationship Id="rId9" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/hyperlink" Target="javascript:alert(document.domain)" TargetMode="External"/></Relationships>` },
    { name: "word/document.xml", data: `${XML}<w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><w:body><w:p><w:r><w:t>${text}</w:t></w:r></w:p><w:p><w:hyperlink r:id="rId8"><w:r><w:t>Safe link</w:t></w:r></w:hyperlink></w:p><w:p><w:hyperlink r:id="rId9"><w:r><w:t>Script link</w:t></w:r></w:hyperlink></w:p><w:sectPr><w:pgSz w:w="12240" w:h="15840"/><w:pgMar w:top="1440" w:right="1440" w:bottom="1440" w:left="1440"/></w:sectPr></w:body></w:document>` },
  ]);
}

function inlineCell(ref, value) {
  const escaped = String(value).replace(/&/g, "&amp;").replace(/</g, "&lt;").replace(/>/g, "&gt;");
  return `<c r="${ref}" t="inlineStr"><is><t>${escaped}</t></is></c>`;
}

/** An .xlsx with two sheets; the first has a cell whose text looks like HTML. */
export function xlsx(text) {
  const sheet = rows => `${XML}<worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><sheetData>${rows}</sheetData></worksheet>`;
  return zip([
    { name: "[Content_Types].xml", data: `${XML}<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/><Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/><Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/><Override PartName="/xl/worksheets/sheet2.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/></Types>` },
    { name: "_rels/.rels", data: `${XML}<Relationships xmlns="${RELS_NS}"><Relationship Id="rId1" Type="${OFFICE_DOC}" Target="xl/workbook.xml"/></Relationships>` },
    { name: "xl/workbook.xml", data: `${XML}<workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><sheets><sheet name="Budget" sheetId="1" r:id="rId1"/><sheet name="Notes" sheetId="2" r:id="rId2"/></sheets></workbook>` },
    { name: "xl/_rels/workbook.xml.rels", data: `${XML}<Relationships xmlns="${RELS_NS}"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml"/><Relationship Id="rId2" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet2.xml"/></Relationships>` },
    { name: "xl/worksheets/sheet1.xml", data: sheet(`<row r="1">${inlineCell("A1", "Item")}${inlineCell("B1", "Amount")}</row><row r="2">${inlineCell("A2", text)}<c r="B2"><v>42</v></c></row><row r="3">${inlineCell("A3", "<img src=x onerror=alert(1)>")}<c r="B3"><v>7</v></c></row>`) },
    { name: "xl/worksheets/sheet2.xml", data: sheet(`<row r="1">${inlineCell("A1", "Second sheet note")}</row>`) },
  ]);
}

/** A small RGB PNG (96x64, a two-colour checkerboard). */
export function png() {
  const width = 96;
  const height = 64;
  const raw = Buffer.alloc((width * 3 + 1) * height);
  for (let y = 0; y < height; y++) {
    const row = y * (width * 3 + 1);
    raw[row] = 0;
    for (let x = 0; x < width; x++) {
      const at = row + 1 + x * 3;
      const blue = (Math.floor(x / 8) + Math.floor(y / 8)) % 2 === 0;
      raw[at] = blue ? 37 : 245;
      raw[at + 1] = blue ? 99 : 158;
      raw[at + 2] = blue ? 235 : 11;
    }
  }
  const chunk = (type, data) => {
    const length = Buffer.alloc(4);
    length.writeUInt32BE(data.length);
    const typed = Buffer.concat([Buffer.from(type, "latin1"), data]);
    const crc = Buffer.alloc(4);
    crc.writeUInt32BE(crc32(typed));
    return Buffer.concat([length, typed, crc]);
  };
  const ihdr = Buffer.alloc(13);
  ihdr.writeUInt32BE(width, 0);
  ihdr.writeUInt32BE(height, 4);
  ihdr[8] = 8;
  ihdr[9] = 2;
  return Buffer.concat([
    Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]),
    chunk("IHDR", ihdr),
    chunk("IDAT", deflateSync(raw)),
    chunk("IEND", Buffer.alloc(0)),
  ]);
}

/** Every sample, keyed by a short name, with the file name and MIME type a browser would send. */
export function sampleFiles(stamp) {
  return {
    pdf: { name: `kf42-brief-${stamp}.pdf`, mimeType: "application/pdf", buffer: pdf(`KF-42 PDF sample ${stamp}`) },
    docx: { name: `kf42-plan-${stamp}.docx`, mimeType: "application/vnd.openxmlformats-officedocument.wordprocessingml.document", buffer: docx(`KF-42 Word sample ${stamp}`) },
    xlsx: { name: `kf42-budget-${stamp}.xlsx`, mimeType: "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", buffer: xlsx(`KF-42 Sheet sample ${stamp}`) },
    csv: { name: `kf42-contacts-${stamp}.csv`, mimeType: "text/csv", buffer: Buffer.from(`name,email\nAlex Rivera,alex@example.com\nSam Lee,sam@example.org\nKF-42 CSV sample ${stamp},team@example.edu\n`, "utf8") },
    markdown: { name: `kf42-notes-${stamp}.md`, mimeType: "text/markdown", buffer: Buffer.from(`# KF-42 Markdown sample ${stamp}\n\n- First point\n- Second point with **bold** text\n\n[Script link](javascript:window.kf42Injected=true)\n\n<script>window.kf42Injected = true</script>\n`, "utf8") },
    image: { name: `kf42-diagram-${stamp}.png`, mimeType: "image/png", buffer: png() },
    code: { name: `KfFortyTwo${stamp}.cs`, mimeType: "text/plain", buffer: Buffer.from(`namespace Sample;\n\npublic static class KfFortyTwo\n{\n    // KF-42 code sample ${stamp}\n    public static int Answer() => 42;\n}\n`, "utf8") },
    pptx: { name: `kf42-deck-${stamp}.pptx`, mimeType: "application/vnd.openxmlformats-officedocument.presentationml.presentation", buffer: zip([{ name: "[Content_Types].xml", data: `${XML}<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"/>` }]) },
    archive: { name: `kf42-bundle-${stamp}.zip`, mimeType: "application/zip", buffer: zip([{ name: "readme.txt", data: "Sample archive." }]) },
  };
}

/** A plain-text file just over the size warning threshold. */
export function largeText(stamp, minimumBytes) {
  const line = `KF-42 large file line ${stamp}: the quick brown fox jumps over the lazy dog.\n`;
  const lines = Math.ceil((minimumBytes + 1024) / Buffer.byteLength(line));
  return { name: `kf42-large-${stamp}.txt`, mimeType: "text/plain", buffer: Buffer.from(line.repeat(lines), "utf8") };
}

// ── Scenario ────────────────────────────────────────────────────────────────────────────────

async function upload(origin, path, file, fields = {}) {
  const form = new FormData();
  form.append("file", new Blob([file.buffer], { type: file.mimeType }), file.name);
  for (const [name, value] of Object.entries(fields)) form.append(name, value);
  const response = await fetch(`${origin}${path}`, { method: "POST", body: form });
  const text = await response.text();
  if (!response.ok) throw new Error(`upload ${file.name} -> ${response.status}: ${text.slice(0, 200)}`);
  return JSON.parse(text);
}

export async function verifyFileViewer(page, api, clickUntil, nativeMcpTool) {
  const stamp = Date.now();
  const origin = new URL(page.url()).origin;
  const runtimeErrors = [];
  const onConsole = msg => { if (msg.type() === "error") runtimeErrors.push(`console.error: ${msg.text()}`); };
  const onPageError = err => runtimeErrors.push(`pageerror: ${err?.message || err}`);
  const onResponse = res => { if (res.status() >= 400) runtimeErrors.push(`http ${res.status()}: ${res.request().method()} ${res.url()}`); };
  page.on("console", onConsole);
  page.on("pageerror", onPageError);
  page.on("response", onResponse);

  const project = await api("POST", "/api/projects", {
    name: `File Viewer E2E ${stamp}`,
    description: "Open Word, PDF, Markdown, image and spreadsheet files inside KanbanFlow (KF-42).",
  });

  try {
    const feature = await api("POST", `/api/projects/${project.id}/features`, { name: "Phase 1: Files" });
    const task = await api("POST", `/api/features/${feature.id}/tasks`, { name: `Viewer task ${stamp}`, status: "Todo" });
    const files = sampleFiles(stamp);
    const ids = {};
    for (const [key, file] of Object.entries(files)) {
      ids[key] = (await upload(origin, `/api/tasks/${task.id}/attachments`, file)).id;
    }
    const capabilities = await api("GET", "/api/file-viewer");
    ids.large = (await upload(origin, `/api/tasks/${task.id}/attachments`, largeText(stamp, capabilities.largeFileWarningBytes))).id;
    const assetPath = `Documentation/${files.docx.name}`;
    await upload(origin, `/api/projects/${project.id}/docs/assets`, files.docx, { relativePath: assetPath });

    // REST and native MCP agree on the viewer for every file.
    const expected = {
      pdf: "Pdf", docx: "Word", xlsx: "Spreadsheet", csv: "Spreadsheet", markdown: "Markdown",
      image: "Image", code: "Text", pptx: "Presentation", archive: "Download", large: "Text",
    };
    for (const [key, viewer] of Object.entries(expected)) {
      const descriptor = await api("GET", `/api/attachments/${ids[key]}/viewer`);
      assert.equal(descriptor.viewer, viewer, `${key} opens in ${viewer}`);
    }
    assert.equal((await api("GET", `/api/attachments/${ids.large}/viewer`)).largeFile, true);
    const viaMcp = JSON.parse((await nativeMcpTool("get_file_viewer", { projectId: project.id, assetPath })).content[0].text);
    assert.equal(viaMcp.viewer, "Word");

    await page.goto(`${origin}/project/${project.id}`);
    await page.locator('.project-shell[data-sidebar-hydrated="true"]').waitFor({ state: "attached" });
    await clickUntil(() => page.getByTestId(`board-card-${task.id}-title`).click(), page.getByTestId("task-detail-panel"));
    await clickUntil(() => page.getByTestId("task-subtasks-toggle").click(), page.getByTestId(`task-attachment-view-${ids.pdf}`));

    // A type with no viewer keeps today's download link and gets no View button.
    assert.equal(await page.getByTestId(`task-attachment-view-${ids.archive}`).count(), 0);
    const archiveDownload = page.getByTestId(`task-attachment-${ids.archive}`).getByRole("link", { name: "Download" });
    assert.equal(await archiveDownload.getAttribute("href"), `/api/attachments/${ids.archive}?download=true`);

    // The task panel and the docs wiki each hold one viewer; scope to the panel's.
    const viewer = page.getByTestId("task-detail-panel").getByTestId("file-viewer");
    const host = '[data-testid="task-detail-panel"] [data-testid="file-viewer-host"]';
    async function open(id) {
      await page.getByTestId(`task-attachment-view-${id}`).click();
      await viewer.waitFor({ state: "visible" });
    }
    async function closeWithEscape(id) {
      await page.keyboard.press("Escape");
      await viewer.waitFor({ state: "hidden" });
      assert.ok(await page.getByTestId("task-detail-panel").isVisible(), "Escape closes the viewer, not the task panel");
      await page.waitForFunction(
        testId => document.activeElement?.getAttribute("data-testid") === testId,
        `task-attachment-view-${id}`);
    }

    // PDF: the prebuilt PDF.js viewer, its standard font and its text layer.
    await open(ids.pdf);
    await page.waitForFunction(sel => document.querySelector(`${sel} iframe`)?.dataset.kfPdfPages === "1", host);
    await page.waitForFunction(
      ({ sel, text }) => document.querySelector(`${sel} iframe`)?.contentDocument?.querySelector(".textLayer")?.textContent?.includes(text),
      { sel: host, text: `KF-42 PDF sample ${stamp}` });
    assert.match(await viewer.getByTestId("file-viewer-meta").innerText(), /PDF\.js \(prebuilt viewer\) 6\.5\.438/);
    // Escape still closes the dialog when focus is inside the PDF.js frame.
    await page.frameLocator(`${host} iframe`).locator("#viewerContainer").click({ position: { x: 8, y: 8 } });
    assert.equal(await page.evaluate(() => document.activeElement?.tagName), "IFRAME");
    await closeWithEscape(ids.pdf);

    // Word: docx-preview inside a sandboxed iframe; a javascript: link is disarmed.
    await open(ids.docx);
    await page.waitForFunction(sel => document.querySelector(`${sel} iframe`)?.dataset.kfDocx === "rendered", host);
    const word = await page.evaluate(sel => {
      const frame = document.querySelector(`${sel} iframe`);
      const doc = frame.contentDocument;
      const links = [...doc.querySelectorAll("a")].map(a => ({ text: a.textContent, href: a.getAttribute("href"), target: a.getAttribute("target") }));
      return { sandbox: frame.getAttribute("sandbox"), text: doc.body.textContent, links };
    }, host);
    assert.ok(word.text.includes(`KF-42 Word sample ${stamp}`), "the Word text renders");
    assert.ok(!word.sandbox.includes("allow-scripts"), "the Word iframe cannot run scripts");
    assert.deepEqual(word.links.find(link => link.text === "Safe link"), { text: "Safe link", href: "https://example.com/kf42", target: "_blank" });
    assert.equal(word.links.find(link => link.text === "Script link")?.href ?? null, null);
    // Escape pressed inside the document itself still closes the viewer.
    await page.locator(`${host} iframe`).contentFrame().locator("body").click();
    await closeWithEscape(ids.docx);

    // Excel: two sheets, HTML-looking cell text stays text.
    await open(ids.xlsx);
    const sheet = page.locator(`${host} .kf-sheet`);
    await page.locator(`${host} .kf-sheet[data-kf-sheet-rows="3"]`).waitFor();
    await sheet.getByText(`KF-42 Sheet sample ${stamp}`).waitFor();
    await sheet.getByText("<img src=x onerror=alert(1)>").waitFor();
    assert.equal(await sheet.locator("table img").count(), 0);
    await sheet.getByRole("tab", { name: "Notes" }).click();
    await sheet.getByText("Second sheet note").waitFor();
    await closeWithEscape(ids.xlsx);

    // CSV in the same spreadsheet viewer.
    await open(ids.csv);
    await page.locator(`${host} .kf-sheet[data-kf-sheet-rows="4"]`).waitFor();
    await page.locator(`${host} .kf-sheet`).getByText("team@example.edu").waitFor();
    await closeWithEscape(ids.csv);

    // Markdown renders with the server's renderer and sanitizer instead of plain text.
    await open(ids.markdown);
    const markdown = viewer.getByTestId("file-viewer-markdown");
    await markdown.locator("h1").getByText(`KF-42 Markdown sample ${stamp}`).waitFor();
    assert.equal(await markdown.locator("script").count(), 0);
    assert.equal(await markdown.locator('a[href^="javascript:"]').count(), 0);
    assert.equal(await page.evaluate(() => window.kf42Injected), undefined);
    await closeWithEscape(ids.markdown);

    // Image: viewer.js with rotate.
    await open(ids.image);
    await page.locator(`${host} .kf-image-viewer[data-kf-image="viewed"]`).waitFor();
    await page.locator(`${host} .viewer-rotate-right`).click();
    await page.waitForFunction(sel => (document.querySelector(`${sel} .viewer-canvas img`)?.style.transform ?? "").includes("rotate(90deg)"), host);
    await closeWithEscape(ids.image);

    // Code: highlight.js with the C# grammar.
    await open(ids.code);
    const code = page.locator(`${host} pre.kf-code-viewer[data-kf-language="csharp"]`);
    await code.waitFor();
    assert.ok(await code.locator(".hljs-keyword").count() > 0, "C# keywords are highlighted");
    assert.match(await code.innerText(), new RegExp(`KF-42 code sample ${stamp}`));
    await closeWithEscape(ids.code);

    // PowerPoint: a PDF when LibreOffice is installed on the server, otherwise a download.
    await open(ids.pptx);
    if (capabilities.officeConversion.available) {
      // The sample is not a real deck, so LibreOffice may refuse it; either way the viewer answers.
      await page.locator(`${host} iframe, [data-testid="file-viewer-render-error"]`).first().waitFor();
    } else {
      const offer = viewer.getByTestId("file-viewer-download-offer");
      await offer.waitFor();
      assert.match(await offer.innerText(), /LibreOffice/);
      assert.equal(await offer.getByRole("link").getAttribute("href"), `/api/attachments/${ids.pptx}?download=true`);
    }
    await closeWithEscape(ids.pptx);

    // A file over the threshold asks first, then loads.
    await open(ids.large);
    await viewer.getByTestId("file-viewer-size-warning").waitFor();
    assert.equal(await page.locator(host).count(), 0, "nothing loads before the user agrees");
    await viewer.getByTestId("file-viewer-load-anyway").click();
    await page.locator(`${host} pre.kf-code-viewer[data-kf-language="plaintext"]`).waitFor();
    await closeWithEscape(ids.large);

    // Docs assets open in the same viewer from the wiki.
    await page.getByTestId("task-detail-close-button").click();
    await page.getByTestId("task-detail-panel").waitFor({ state: "hidden" });
    await clickUntil(() => page.getByTestId("rail-docs-tab").click(), page.getByTestId("wiki-assets-section"));
    const wikiViewer = page.getByTestId("project-docs-wiki").getByTestId("file-viewer");
    await page.getByRole("button", { name: `View asset ${assetPath}` }).click();
    await wikiViewer.waitFor({ state: "visible" });
    await page.waitForFunction(
      () => document.querySelector('[data-testid="project-docs-wiki"] [data-testid="file-viewer-host"] iframe')?.dataset.kfDocx === "rendered");
    await wikiViewer.getByTestId("file-viewer-close").click();
    await wikiViewer.waitFor({ state: "hidden" });

    // An email attachment opens in the same viewer from the Communication view (KF-38).
    const mailbox = `viewer-${stamp}@example.com`;
    await api("POST", `/api/projects/${project.id}/mail/accounts`, { address: mailbox, provider: "ImportOnly", allMailBelongsToProject: true });
    const boundary = `kf-${stamp}`;
    const eml = [`From: Jordan Ellis <jordan.ellis@example.edu>`, `To: ${mailbox}`, `Subject: Notes for the viewer ${stamp}`,
      "Date: Tue, 01 Dec 2026 15:00:00 +0000", `Message-ID: <viewer-${stamp}@example.edu>`, "MIME-Version: 1.0",
      `Content-Type: multipart/mixed; boundary="${boundary}"`, "", `--${boundary}`, "Content-Type: text/plain; charset=utf-8", "",
      "Notes attached.", `--${boundary}`, 'Content-Type: text/markdown; name="mail-notes.md"', 'Content-Disposition: attachment; filename="mail-notes.md"',
      "", "# Mail notes", "", `Rendered from an email ${stamp}.`, `--${boundary}--`, ""].join("\r\n");
    const form = new FormData();
    form.append("accountAddress", mailbox);
    form.append("files", new Blob([eml], { type: "message/rfc822" }), "notes.eml");
    await fetch(`${origin}/api/projects/${project.id}/mail/import`, { method: "POST", body: form });
    await page.goto(`${origin}/project/${project.id}?view=comms`);
    await page.getByTestId("comms-view").waitFor({ state: "visible", timeout: 15000 });
    // Blazor connects after the first paint, so select the email until the reader shows it.
    await clickUntil(() => page.getByTestId("comms-row").first().click(), page.getByTestId("comms-attachment-view"));
    await page.getByTestId("comms-attachment-view").click();
    const commsViewer = page.getByTestId("comms-viewer").getByTestId("file-viewer");
    await commsViewer.waitFor({ state: "visible" });
    await commsViewer.getByTestId("file-viewer-markdown").waitFor({ state: "visible" });
    assert.match(await commsViewer.getByTestId("file-viewer-markdown").innerText(), new RegExp(`Rendered from an email ${stamp}`));
    assert.equal(await commsViewer.getByTestId("file-viewer-open-tab").count(), 0, "an email attachment never opens as a page here");
    await commsViewer.getByTestId("file-viewer-close").click();
    await commsViewer.waitFor({ state: "hidden" });
    const account = (await api("GET", "/api/mail/accounts")).find(a => a.address === mailbox);
    if (account) await api("DELETE", `/api/mail/accounts/${account.id}`);

    assert.deepEqual(runtimeErrors, [], `Unexpected browser runtime/HTTP errors:\n${runtimeErrors.join("\n")}`);
  } finally {
    page.off("console", onConsole);
    page.off("pageerror", onPageError);
    page.off("response", onResponse);
    await api("DELETE", `/api/projects/${project.id}`).catch(() => {});
  }
}
