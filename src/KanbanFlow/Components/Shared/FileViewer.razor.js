// File viewer (KF-42). Renders one file into a host element that Blazor does not manage.
// Each library loads from wwwroot/lib on first use. File bytes come from the same-origin URL in
// options.contentUrl through fetch(); they never cross Blazor's JS interop, whose messages are
// small. Nothing here inserts unsanitized HTML: SheetJS and highlight.js output goes through
// DOMPurify, Word documents render inside an iframe that is sandboxed without scripts, and PDF.js
// runs its own prebuilt viewer with scripting in PDFs turned off.

const scripts = new Map();
const styles = new Map();
const modules = new Map();
const viewers = new WeakMap();
const ALLOWED_LINK_PROTOCOLS = new Set(["http:", "https:", "mailto:"]);
let pdfViewerHookInstalled = false;

export function assetUrl(path) {
    return new URL(path, document.baseURI).href;
}

function loadScript(path) {
    const url = assetUrl(path);
    if (!scripts.has(url)) {
        scripts.set(url, new Promise((resolve, reject) => {
            const script = document.createElement("script");
            script.src = url;
            script.async = false;
            script.addEventListener("load", () => resolve(), { once: true });
            script.addEventListener("error", () => {
                scripts.delete(url);
                script.remove();
                reject(new Error(`The viewer library ${path} did not load.`));
            }, { once: true });
            document.head.append(script);
        }));
    }
    return scripts.get(url);
}

function loadStyle(path) {
    const url = assetUrl(path);
    if (!styles.has(url)) {
        styles.set(url, new Promise((resolve, reject) => {
            const link = document.createElement("link");
            link.rel = "stylesheet";
            link.href = url;
            link.addEventListener("load", () => resolve(), { once: true });
            link.addEventListener("error", () => {
                styles.delete(url);
                link.remove();
                reject(new Error(`The viewer styles ${path} did not load.`));
            }, { once: true });
            document.head.append(link);
        }));
    }
    return styles.get(url);
}

function loadModule(path) {
    const url = assetUrl(path);
    if (!modules.has(url)) {
        modules.set(url, import(url).catch(error => {
            modules.delete(url);
            throw new Error(`The viewer library ${path} did not load: ${error?.message ?? error}`);
        }));
    }
    return modules.get(url);
}

async function fetchBytes(url, signal) {
    const response = await fetch(url, { credentials: "same-origin", signal });
    if (!response.ok) {
        throw new Error(`The file could not be loaded (HTTP ${response.status}).`);
    }
    return response.arrayBuffer();
}

/** Keeps only links a reader can follow safely, and opens them outside the viewer. */
export function safeLinkTarget(href) {
    if (typeof href !== "string" || href.trim() === "") return null;
    const value = href.trim();
    if (value.startsWith("#")) return { href: value, external: false };
    let parsed;
    try {
        parsed = new URL(value, "https://viewer.invalid/");
    } catch {
        return null;
    }
    if (!ALLOWED_LINK_PROTOCOLS.has(parsed.protocol) || parsed.hostname === "viewer.invalid") return null;
    return { href: parsed.href, external: true };
}

/** The rows shown on one page of a sheet, as zero-based inclusive indexes. */
export function pageRange(range, page, pageRows) {
    const totalRows = range.e.r - range.s.r + 1;
    const pageCount = Math.max(1, Math.ceil(totalRows / pageRows));
    const current = Math.min(Math.max(0, page), pageCount - 1);
    const first = range.s.r + current * pageRows;
    const last = Math.min(range.e.r, first + pageRows - 1);
    return { page: current, pageCount, totalRows, first, last };
}

function state(host) {
    return viewers.get(host);
}

function isCurrent(host, current) {
    return viewers.get(host) === current && !current.controller.signal.aborted;
}

export async function render(host, options) {
    if (!host) return;
    dispose(host);
    const current = { controller: new AbortController(), cleanups: [] };
    viewers.set(host, current);
    host.replaceChildren();
    host.dataset.kfViewerState = "loading";

    try {
        switch (options.viewer) {
            case "Pdf":
            case "Presentation":
                renderPdf(host, options);
                break;
            case "Word":
                await renderWord(host, options, current);
                break;
            case "Spreadsheet":
                await renderSpreadsheet(host, options, current);
                break;
            case "Image":
                await renderImage(host, options, current);
                break;
            case "Text":
                await renderText(host, options, current);
                break;
            default:
                throw new Error(`No viewer opens ${options.viewer} files.`);
        }
        if (isCurrent(host, current)) host.dataset.kfViewerState = "ready";
    } catch (error) {
        if (!isCurrent(host, current)) return;
        host.dataset.kfViewerState = "error";
        throw error instanceof Error ? error : new Error(String(error));
    }
}

export function dispose(host) {
    if (!host) return;
    const current = state(host);
    if (!current) return;
    viewers.delete(host);
    current.controller.abort();
    for (const cleanup of current.cleanups.splice(0)) {
        try { cleanup(); } catch { /* the element is already gone */ }
    }
    host.replaceChildren();
    delete host.dataset.kfViewerState;
}

// ── PDF and converted presentations: the prebuilt PDF.js viewer in an iframe ─────────────────
// The viewer announces itself to its parent with a "webviewerloaded" event before it reads its
// options, which is the documented way to configure the prebuilt viewer from an embedding page.
function installPdfViewerHook() {
    if (pdfViewerHookInstalled) return;
    pdfViewerHookInstalled = true;
    document.addEventListener("webviewerloaded", event => {
        const viewerWindow = event.detail?.source;
        const frame = viewerWindow?.frameElement;
        if (!frame || !frame.hasAttribute("data-kf-pdf-viewer")) return;
        viewerWindow.PDFViewerApplicationOptions?.setAll({
            disablePreferences: true,
            // An empty language uses the English strings built into the viewer, so no locale files load.
            localeProperties: { lang: "" },
            enableScripting: false,
            disableHistory: true,
            externalLinkTarget: 2,
            defaultUrl: ""
        });
        // Escape inside the viewer closes the dialog, unless PDF.js used it (to close its find bar).
        viewerWindow.addEventListener("keydown", keyEvent => {
            if (keyEvent.key !== "Escape") return;
            setTimeout(() => {
                if (!keyEvent.defaultPrevented && frame.isConnected) {
                    frame.dispatchEvent(new KeyboardEvent("keydown", { key: "Escape", bubbles: true, cancelable: true }));
                }
            });
        });
        const app = viewerWindow.PDFViewerApplication;
        app?.initializedPromise?.then(() => {
            app.eventBus.on("pagesloaded", e => { frame.dataset.kfPdfPages = String(e.pagesCount); });
            app.eventBus.on("documenterror", () => { frame.dataset.kfPdfError = "true"; });
        });
    });
}

function renderPdf(host, options) {
    installPdfViewerHook();
    const frame = document.createElement("iframe");
    frame.className = "kf-file-viewer-frame";
    frame.title = `PDF viewer: ${options.fileName}`;
    // Reachable with Tab inside the dialog's focus trap, which lists [tabindex] elements.
    frame.tabIndex = 0;
    frame.setAttribute("data-kf-pdf-viewer", "");
    frame.src = `${assetUrl(options.assets.pdfViewer)}?file=${encodeURIComponent(options.pdfUrl)}`;
    host.append(frame);
}

// ── Word (.docx): docx-preview inside a sandboxed iframe ─────────────────────────────────────
async function renderWord(host, options, current) {
    const [buffer] = await Promise.all([
        fetchBytes(options.contentUrl, current.controller.signal),
        loadScript(options.assets.jsZip).then(() => loadScript(options.assets.docxPreview))
    ]);
    if (!isCurrent(host, current)) return;
    if (!window.docx?.renderAsync) throw new Error("docx-preview did not load.");

    const frame = document.createElement("iframe");
    frame.className = "kf-file-viewer-frame kf-file-viewer-docx";
    frame.title = `Word document: ${options.fileName}`;
    frame.tabIndex = 0;
    // No allow-scripts: nothing inside the document can run, and its links cannot reach this page.
    frame.setAttribute("sandbox", "allow-same-origin allow-popups allow-popups-to-escape-sandbox");
    const loaded = new Promise(resolve => frame.addEventListener("load", resolve, { once: true }));
    frame.srcdoc = "<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\"><title>Word document</title></head><body></body></html>";
    host.append(frame);
    await loaded;
    if (!isCurrent(host, current)) return;

    const doc = frame.contentDocument;
    doc.body.style.margin = "0";
    // Keys pressed inside the frame do not bubble to this page. The frame runs no script of its own,
    // so this page listens on its document and passes Escape on to the dialog.
    doc.addEventListener("keydown", keyEvent => {
        if (keyEvent.key !== "Escape" || !frame.isConnected) return;
        keyEvent.preventDefault();
        frame.dispatchEvent(new KeyboardEvent("keydown", { key: "Escape", bubbles: true, cancelable: true }));
    });
    await window.docx.renderAsync(buffer, doc.body, doc.head, {
        className: "docx",
        inWrapper: true,
        breakPages: true,
        ignoreLastRenderedPageBreak: true,
        renderAltChunks: false,
        renderComments: false,
        renderChanges: false,
        useBase64URL: true,
        experimental: false
    });
    if (!isCurrent(host, current)) return;
    for (const link of doc.querySelectorAll("a[href]")) {
        const target = safeLinkTarget(link.getAttribute("href"));
        if (!target) {
            link.removeAttribute("href");
        } else if (target.external) {
            link.setAttribute("href", target.href);
            link.setAttribute("target", "_blank");
            link.setAttribute("rel", "noopener noreferrer");
        }
    }
    frame.dataset.kfDocx = "rendered";
}

/**
 * Text of a delimited file. A byte-order mark names the encoding (UTF-8, UTF-16 little or big
 * endian, as spreadsheet programs export Unicode text); without one the file is read as UTF-8.
 */
export function decodeText(buffer) {
    const bytes = buffer instanceof Uint8Array ? buffer : new Uint8Array(buffer);
    let encoding = "utf-8";
    if (bytes.length >= 2 && bytes[0] === 0xff && bytes[1] === 0xfe) encoding = "utf-16le";
    else if (bytes.length >= 2 && bytes[0] === 0xfe && bytes[1] === 0xff) encoding = "utf-16be";
    // TextDecoder drops the byte-order mark itself.
    return new TextDecoder(encoding).decode(bytes);
}

// ── Spreadsheets and CSV: SheetJS, sanitized with DOMPurify, paged ───────────────────────────
async function renderSpreadsheet(host, options, current) {
    const [buffer, , purify] = await Promise.all([
        fetchBytes(options.contentUrl, current.controller.signal),
        loadScript(options.assets.sheetJs),
        loadModule(options.assets.domPurify)
    ]);
    if (!isCurrent(host, current)) return;
    const XLSX = window.XLSX;
    if (!XLSX?.read) throw new Error("SheetJS did not load.");
    const DOMPurify = purify.default;

    const delimited = options.extension === ".csv" || options.extension === ".tsv";
    const workbook = delimited
        ? XLSX.read(decodeText(buffer), {
            type: "string",
            raw: true,
            FS: options.extension === ".tsv" ? "\t" : undefined
        })
        : XLSX.read(buffer, { type: "array" });

    const root = document.createElement("div");
    root.className = "kf-sheet";
    const tabs = document.createElement("div");
    tabs.className = "kf-sheet-tabs";
    tabs.setAttribute("role", "tablist");
    tabs.setAttribute("aria-label", "Sheets");
    const pager = document.createElement("div");
    pager.className = "kf-sheet-pager";
    const status = document.createElement("span");
    status.className = "kf-sheet-status";
    status.setAttribute("aria-live", "polite");
    const previous = pagerButton("Previous rows");
    const next = pagerButton("Next rows");
    pager.append(status, previous, next);
    const panel = document.createElement("div");
    panel.className = "kf-sheet-table";
    panel.setAttribute("role", "tabpanel");
    panel.tabIndex = 0;
    root.append(tabs, pager, panel);
    host.append(root);

    let sheetIndex = 0;
    let page = 0;
    const tabButtons = workbook.SheetNames.map((name, index) => {
        const button = document.createElement("button");
        button.type = "button";
        button.className = "kf-sheet-tab";
        button.setAttribute("role", "tab");
        button.id = `kf-sheet-tab-${index}`;
        button.textContent = name;
        button.addEventListener("click", () => { sheetIndex = index; page = 0; show(); });
        tabs.append(button);
        return button;
    });
    tabs.hidden = workbook.SheetNames.length < 2;
    tabs.addEventListener("keydown", event => {
        if (event.key !== "ArrowRight" && event.key !== "ArrowLeft") return;
        event.preventDefault();
        const step = event.key === "ArrowRight" ? 1 : -1;
        sheetIndex = (sheetIndex + step + tabButtons.length) % tabButtons.length;
        page = 0;
        show();
        tabButtons[sheetIndex].focus();
    });
    previous.addEventListener("click", () => { page -= 1; show(); });
    next.addEventListener("click", () => { page += 1; show(); });

    function show() {
        tabButtons.forEach((button, index) => {
            const selected = index === sheetIndex;
            button.setAttribute("aria-selected", selected ? "true" : "false");
            button.tabIndex = selected ? 0 : -1;
        });
        panel.setAttribute("aria-labelledby", `kf-sheet-tab-${sheetIndex}`);
        const sheet = workbook.Sheets[workbook.SheetNames[sheetIndex]];
        const ref = sheet?.["!ref"];
        if (!ref) {
            panel.replaceChildren(Object.assign(document.createElement("p"), {
                className: "kf-sheet-empty",
                textContent: "This sheet is empty."
            }));
            status.textContent = "";
            previous.hidden = next.hidden = true;
            root.dataset.kfSheetRows = "0";
            return;
        }
        const range = XLSX.utils.decode_range(ref);
        const rows = pageRange(range, page, options.sheetPageRows);
        page = rows.page;
        // sheet_to_html reads the sheet's !ref, so narrow it to this page for the call.
        sheet["!ref"] = XLSX.utils.encode_range({ s: { r: rows.first, c: range.s.c }, e: { r: rows.last, c: range.e.c } });
        let html;
        try {
            html = XLSX.utils.sheet_to_html(sheet, { header: "", footer: "", editable: false });
        } finally {
            sheet["!ref"] = ref;
        }
        const fragment = DOMPurify.sanitize(html, { RETURN_DOM_FRAGMENT: true });
        panel.replaceChildren(fragment);
        panel.querySelector("table")?.classList.add("kf-sheet-grid");
        status.textContent = rows.pageCount > 1
            ? `Rows ${rows.first - range.s.r + 1}-${rows.last - range.s.r + 1} of ${rows.totalRows}`
            : `${rows.totalRows} row${rows.totalRows === 1 ? "" : "s"}`;
        previous.disabled = rows.page === 0;
        next.disabled = rows.page >= rows.pageCount - 1;
        previous.hidden = next.hidden = rows.pageCount < 2;
        root.dataset.kfSheetRows = String(rows.totalRows);
    }

    show();
}

function pagerButton(label) {
    const button = document.createElement("button");
    button.type = "button";
    button.className = "btn btn-sm btn-outline-secondary";
    button.textContent = label;
    return button;
}

// ── Images: viewer.js inline, for zoom and rotate ────────────────────────────────────────────
async function renderImage(host, options, current) {
    await Promise.all([loadScript(options.assets.viewerJs), loadStyle(options.assets.viewerJsStyles)]);
    if (!isCurrent(host, current)) return;
    if (!window.Viewer) throw new Error("viewer.js did not load.");

    const wrapper = document.createElement("div");
    wrapper.className = "kf-image-viewer";
    const image = document.createElement("img");
    image.alt = options.fileName;
    // viewer.js draws its own copy of the image; the source element stays hidden.
    image.className = "kf-image-source";
    wrapper.append(image);
    host.append(wrapper);
    const loaded = new Promise((resolve, reject) => {
        image.addEventListener("load", resolve, { once: true });
        image.addEventListener("error", () => reject(new Error("The image could not be loaded.")), { once: true });
    });
    image.src = options.contentUrl;
    await loaded;
    if (!isCurrent(host, current)) return;

    const viewer = new window.Viewer(image, {
        inline: true,
        navbar: false,
        title: false,
        button: false,
        transition: false,
        focus: false,
        toolbar: {
            zoomIn: 1, zoomOut: 1, oneToOne: 1, reset: 1, prev: 0, play: 0, next: 0,
            rotateLeft: 1, rotateRight: 1, flipHorizontal: 1, flipVertical: 1
        },
        viewed() { wrapper.dataset.kfImage = "viewed"; }
    });
    current.cleanups.push(() => viewer.destroy());
}

// ── Text and code: highlight.js with only the vendored languages ────────────────────────────
async function renderText(host, options, current) {
    const buffer = await fetchBytes(options.contentUrl, current.controller.signal);
    if (!isCurrent(host, current)) return;
    const text = new TextDecoder("utf-8").decode(buffer);
    const pre = document.createElement("pre");
    pre.className = "kf-code-viewer";
    pre.tabIndex = 0;
    pre.setAttribute("aria-label", options.fileName);
    const code = document.createElement("code");
    pre.append(code);

    const language = options.language;
    const highlight = language && language !== "plaintext" && buffer.byteLength <= options.maxHighlightBytes;
    if (highlight) {
        const [core, grammar, purify] = await Promise.all([
            loadModule(options.assets.highlightCore),
            loadModule(`${options.assets.highlightLanguages}${language}.min.js`),
            loadModule(options.assets.domPurify),
            loadStyle(options.assets.highlightTheme)
        ]);
        if (!isCurrent(host, current)) return;
        const hljs = core.default;
        if (!hljs.getLanguage(language)) hljs.registerLanguage(language, grammar.default);
        const highlighted = hljs.highlight(text, { language, ignoreIllegals: true }).value;
        code.className = `hljs language-${language}`;
        code.replaceChildren(purify.default.sanitize(highlighted, { RETURN_DOM_FRAGMENT: true }));
    } else {
        code.textContent = text;
    }
    pre.dataset.kfLanguage = highlight ? language : "plaintext";
    host.append(pre);
}
