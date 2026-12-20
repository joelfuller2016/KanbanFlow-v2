# Third-party notices

KanbanFlow serves its browser libraries from its own `src/KanbanFlow/wwwroot/lib` folder, so the
app works on a private network with no outside service. Each library below is pinned to one
version, and its license file is committed next to it. The file viewer (KF-42) loads a library
only when a file that needs it is opened.

Most libraries are vendored with [LibMan](https://learn.microsoft.com/aspnet/core/client-side/libman/)
from `libman.json`. To restore or check them, run `libman restore` at the repository root; the
files it writes are committed. PDF.js is the exception, described in its section.

## PDF.js (prebuilt viewer)

- Version: 6.5.438
- License: Apache-2.0
- Source: https://github.com/mozilla/pdf.js/releases/download/v6.5.438/pdfjs-6.5.438-dist.zip
- SHA-256 of that zip: `fcbe9ba21d9911843e3502adc178a7f549a524a4055f887bedc942e5490c6ba1`
- Location: `src/KanbanFlow/wwwroot/lib/pdfjs`; license text in `LICENSE` there.
- Used for: PDFs, and presentations after LibreOffice converts them to PDF on the server.
- Why it is not in `libman.json`: the prebuilt viewer (`web/viewer.html`, `web/viewer.mjs`,
  `web/viewer.css`) is published only in the release zip, not in the `pdfjs-dist` npm package. The
  viewer and `build/pdf.mjs` share an id generated at build time, so both must come from the same
  build, and every PDF.js file here is copied from that one zip.
- Files copied from the zip: `LICENSE`, `build/pdf.mjs`, `build/pdf.worker.mjs`,
  `build/pdf.renderer.mjs`, `web/viewer.html`, `web/viewer.mjs`, `web/viewer.css`,
  `web/images/*`, `web/cmaps/*`, `web/standard_fonts/*`, `web/iccs/*`, and from `web/wasm/` the
  OpenJPEG, JBIG2 and qcms decoders with their licenses.
- Left out on purpose: source maps, `web/locale/` (the viewer runs with its built-in English
  strings), `build/pdf.sandbox.mjs` and the QuickJS files (JavaScript inside PDFs is turned off),
  `web/debugger.*` and the sample PDF.
- To update: download the new release zip, record its URL and SHA-256 here, replace the files
  listed above, and change the version in `FileViewerCatalog.PdfJs`.
- Bundled with it, each under its own license file in the same folder: Adobe CMap resources
  (`web/cmaps/LICENSE`, BSD-3-Clause), Foxit fonts from PDFium (`web/standard_fonts/LICENSE_FOXIT`,
  BSD-3-Clause), Liberation Sans fonts (`web/standard_fonts/LICENSE_LIBERATION`, GPL-2.0 with the
  font exception), OpenJPEG (`web/wasm/LICENSE_OPENJPEG`, BSD-2-Clause), JBIG2 from PDFium
  (`web/wasm/LICENSE_JBIG2`, BSD-3-Clause), qcms (`web/wasm/LICENSE_QCMS`, MIT), the PDF.js
  WebAssembly wrappers (`web/wasm/LICENSE_PDFJS_*`) and a CMYK ICC profile (`web/iccs/LICENSE`, CC0-1.0).

## docx-preview

- Version: 0.4.1
- License: Apache-2.0
- Source: https://cdn.jsdelivr.net/npm/docx-preview@0.4.1/
- Location: `src/KanbanFlow/wwwroot/lib/docx-preview`; license text in `LICENSE` there.
- Used for: Word `.docx` files, rendered inside an iframe that is sandboxed without scripts.

## JSZip

- Version: 3.10.2
- License: MIT (dual-licensed MIT or GPL-3.0-or-later; used under MIT)
- Source: https://cdn.jsdelivr.net/npm/jszip@3.10.2/
- Location: `src/KanbanFlow/wwwroot/lib/jszip`; license text in `LICENSE.markdown` there.
- Used for: reading `.docx` packages for docx-preview.

## SheetJS Community Edition

- Version: 0.20.3
- License: Apache-2.0
- Source: https://cdn.sheetjs.com/xlsx-0.20.3/package/dist/xlsx.full.min.js
- License file source: https://cdn.sheetjs.com/xlsx-0.20.3/package/LICENSE
- Location: `src/KanbanFlow/wwwroot/lib/sheetjs`; license text in `LICENSE` there.
- Used for: Excel, OpenDocument and CSV spreadsheets. SheetJS publishes current versions on
  cdn.sheetjs.com, not on npm (the npm `xlsx` package stops at 0.18.5), so `libman.json` fetches
  the standalone file and its license from those URLs with the `filesystem` provider.

## Markdig

- Version: 1.6.0
- License: BSD-2-Clause
- Source: https://www.nuget.org/packages/Markdig/1.6.0
- Location: NuGet package referenced by `src/KanbanFlow/KanbanFlow.csproj`; it runs on the server.
- Used for: Markdown files, rendered by `MarkdownRenderer` with the same sanitizer as task
  descriptions.

## viewer.js

- Version: 1.15.2
- License: MIT
- Source: https://cdn.jsdelivr.net/npm/viewerjs@1.15.2/
- Location: `src/KanbanFlow/wwwroot/lib/viewerjs`; license text in `LICENSE` there.
- Used for: images, with zoom, rotate and flip.

## highlight.js

- Version: 11.13.0
- License: BSD-3-Clause
- Source: https://cdn.jsdelivr.net/npm/@highlightjs/cdn-assets@11.13.0/
- Location: `src/KanbanFlow/wwwroot/lib/highlight.js`; license text in `LICENSE` there.
- Used for: text and code files. Only the core, the `github` theme and the grammars KanbanFlow
  uses are vendored: bash, csharp, css, diff, dockerfile, ini, javascript, json, powershell,
  python, scss, sql, typescript, xml and yaml.

## DOMPurify

- Version: 3.5.1
- License: Apache-2.0 OR MPL-2.0
- Source: https://cdn.jsdelivr.net/npm/dompurify@3.5.1/
- Location: `src/KanbanFlow/wwwroot/lib/dompurify`; license text in `LICENSE` there.
- Used for: sanitizing the HTML that SheetJS and highlight.js produce before it is shown.

## Bootstrap

- Version: 5.3.3
- License: MIT
- Source: https://cdn.jsdelivr.net/npm/bootstrap@5.3.3/
- Location: `src/KanbanFlow/wwwroot/lib/bootstrap`; the license notice is in the header of each file.
- Used for: the application's layout and components.

## SortableJS

- Version: 1.15.6
- License: MIT
- Source: https://cdn.jsdelivr.net/npm/sortablejs@1.15.6/
- Location: `src/KanbanFlow/wwwroot/lib/sortablejs`; the license notice is in the header of the file.
- Used for: drag and drop on the board.
