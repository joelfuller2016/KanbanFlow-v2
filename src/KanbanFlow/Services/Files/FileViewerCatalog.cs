namespace KanbanFlow.Services.Files;

/// <summary>Which viewer opens a file inside KanbanFlow (KF-42). <see cref="Download"/> means none does.</summary>
public enum FileViewerKind
{
    Download,
    Pdf,
    Word,
    Spreadsheet,
    Markdown,
    Image,
    Text,
    Video,
    /// <summary>PowerPoint and OpenDocument presentations, shown as a PDF that LibreOffice makes on the server.</summary>
    Presentation,
    /// <summary>A preview page a file's provider hosts, such as Google Drive or SharePoint (KF-41).</summary>
    ExternalPreview
}

/// <summary>The viewer for one file and, for text, the highlight.js language to colour it with.</summary>
public readonly record struct FileViewerMatch(FileViewerKind Kind, string? Language = null);

/// <summary>A viewer library served from <c>wwwroot/lib</c> (or, for Markdig, the server) with its pinned version and license.</summary>
public sealed record FileViewerLibrary(string Name, string Version, string License, string Location, string Source);

/// <summary>
/// Pure, DB-free rules that pick a viewer by file extension first and MIME type second, plus the
/// pinned viewer libraries and the paths the browser loads them from. Types with no viewer keep
/// today's download behavior.
/// </summary>
public static class FileViewerCatalog
{
    /// <summary>Text above this size is shown without highlighting, so a big log cannot stall the page.</summary>
    public const int MaxHighlightBytes = 1024 * 1024;

    /// <summary>Rows per page in the spreadsheet viewer.</summary>
    public const int SpreadsheetPageRows = 500;

    public static readonly FileViewerLibrary PdfJs = new(
        "PDF.js (prebuilt viewer)", "6.5.438", "Apache-2.0", "wwwroot/lib/pdfjs",
        "https://github.com/mozilla/pdf.js/releases/download/v6.5.438/pdfjs-6.5.438-dist.zip");

    public static readonly FileViewerLibrary DocxPreview = new(
        "docx-preview", "0.4.1", "Apache-2.0", "wwwroot/lib/docx-preview",
        "https://cdn.jsdelivr.net/npm/docx-preview@0.4.1/");

    public static readonly FileViewerLibrary JsZip = new(
        "JSZip", "3.10.2", "MIT (dual-licensed MIT or GPL-3.0-or-later; used under MIT)", "wwwroot/lib/jszip",
        "https://cdn.jsdelivr.net/npm/jszip@3.10.2/");

    public static readonly FileViewerLibrary SheetJs = new(
        "SheetJS Community Edition", "0.20.3", "Apache-2.0", "wwwroot/lib/sheetjs",
        "https://cdn.sheetjs.com/xlsx-0.20.3/package/dist/xlsx.full.min.js");

    public static readonly FileViewerLibrary Markdig = new(
        "Markdig", "1.8.0", "BSD-2-Clause", "NuGet package, rendered on the server by MarkdownRenderer",
        "https://www.nuget.org/packages/Markdig/1.8.0");

    public static readonly FileViewerLibrary ViewerJs = new(
        "viewer.js", "1.15.2", "MIT", "wwwroot/lib/viewerjs",
        "https://cdn.jsdelivr.net/npm/viewerjs@1.15.2/");

    public static readonly FileViewerLibrary HighlightJs = new(
        "highlight.js", "11.13.0", "BSD-3-Clause", "wwwroot/lib/highlight.js",
        "https://cdn.jsdelivr.net/npm/@highlightjs/cdn-assets@11.13.0/");

    public static readonly FileViewerLibrary DomPurify = new(
        "DOMPurify", "3.5.1", "Apache-2.0 OR MPL-2.0", "wwwroot/lib/dompurify",
        "https://cdn.jsdelivr.net/npm/dompurify@3.5.1/");

    public static IReadOnlyList<FileViewerLibrary> Libraries { get; } =
        [PdfJs, DocxPreview, JsZip, SheetJs, Markdig, ViewerJs, HighlightJs, DomPurify];

    /// <summary>Files the browser loads on first use, relative to the app base (<c>wwwroot</c>).</summary>
    public static class Assets
    {
        public const string PdfViewer = "lib/pdfjs/web/viewer.html";
        public const string JsZip = "lib/jszip/dist/jszip.min.js";
        public const string DocxPreview = "lib/docx-preview/dist/docx-preview.min.js";
        public const string SheetJs = "lib/sheetjs/xlsx.full.min.js";
        public const string DomPurify = "lib/dompurify/dist/purify.es.mjs";
        public const string ViewerJs = "lib/viewerjs/dist/viewer.min.js";
        public const string ViewerJsStyles = "lib/viewerjs/dist/viewer.min.css";
        public const string HighlightCore = "lib/highlight.js/es/core.min.js";
        public const string HighlightLanguages = "lib/highlight.js/es/languages/";
        public const string HighlightTheme = "lib/highlight.js/styles/github.min.css";

        public static IReadOnlyList<string> All { get; } =
            [PdfViewer, JsZip, DocxPreview, SheetJs, DomPurify, ViewerJs, ViewerJsStyles, HighlightCore, HighlightTheme];
    }

    /// <summary>The highlight.js grammars vendored under <see cref="Assets.HighlightLanguages"/>.</summary>
    public static IReadOnlyList<string> HighlightLanguages { get; } =
        ["bash", "csharp", "css", "diff", "dockerfile", "ini", "javascript", "json", "powershell", "python", "scss", "sql", "typescript", "xml", "yaml"];

    /// <summary>Extensions LibreOffice converts to PDF for the presentation viewer.</summary>
    public static IReadOnlyList<string> PresentationExtensions { get; } = [".pptx", ".ppt", ".ppsx", ".pps", ".odp"];

    private static readonly Dictionary<string, FileViewerMatch> ByExtension = BuildExtensionMap();

    /// <summary>Picks the viewer for a file by extension, falling back to its MIME type.</summary>
    public static FileViewerMatch Classify(string? fileName, string? contentType)
    {
        var name = Path.GetFileName((fileName ?? string.Empty).Trim());
        if (string.Equals(name, "Dockerfile", StringComparison.OrdinalIgnoreCase))
            return new(FileViewerKind.Text, "dockerfile");

        var extension = Path.GetExtension(name).ToLowerInvariant();
        if (extension.Length > 0 && ByExtension.TryGetValue(extension, out var match))
            return match;

        // An extension the catalog knows nothing about keeps today's behavior. Only a file with no
        // usable extension is classified by its MIME type, because uploads often report a wrong one.
        if (extension.Length > 0 && !IsGenericExtension(extension))
            return new(FileViewerKind.Download);

        return ClassifyContentType(contentType);
    }

    /// <summary>True when a viewer other than a download exists for the file.</summary>
    public static bool CanView(string? fileName, string? contentType) =>
        Classify(fileName, contentType).Kind != FileViewerKind.Download;

    /// <summary>The library shown for a viewer, or null when the browser itself plays the file.</summary>
    public static FileViewerLibrary? LibraryFor(FileViewerKind kind) => kind switch
    {
        FileViewerKind.Pdf or FileViewerKind.Presentation => PdfJs,
        FileViewerKind.Word => DocxPreview,
        FileViewerKind.Spreadsheet => SheetJs,
        FileViewerKind.Markdown => Markdig,
        FileViewerKind.Image => ViewerJs,
        FileViewerKind.Text => HighlightJs,
        _ => null
    };

    /// <summary>Lower-case extensions that open in each viewer, for the capabilities listing.</summary>
    public static IReadOnlyList<string> ExtensionsFor(FileViewerKind kind) =>
        ByExtension.Where(pair => pair.Value.Kind == kind).Select(pair => pair.Key).Order(StringComparer.Ordinal).ToList();

    private static bool IsGenericExtension(string extension) => extension is ".bin" or ".dat" or ".tmp";

    private static FileViewerMatch ClassifyContentType(string? contentType)
    {
        var mime = (contentType ?? string.Empty).Split(';')[0].Trim().ToLowerInvariant();
        return mime switch
        {
            "application/pdf" => new(FileViewerKind.Pdf),
            "image/png" or "image/jpeg" or "image/gif" or "image/webp" or "image/bmp" => new(FileViewerKind.Image),
            "video/mp4" or "video/webm" => new(FileViewerKind.Video),
            "text/markdown" or "text/x-markdown" => new(FileViewerKind.Markdown),
            "text/csv" => new(FileViewerKind.Spreadsheet),
            "text/tab-separated-values" => new(FileViewerKind.Spreadsheet),
            "application/vnd.openxmlformats-officedocument.wordprocessingml.document" => new(FileViewerKind.Word),
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"
                or "application/vnd.ms-excel"
                or "application/vnd.oasis.opendocument.spreadsheet" => new(FileViewerKind.Spreadsheet),
            "application/vnd.openxmlformats-officedocument.presentationml.presentation"
                or "application/vnd.ms-powerpoint"
                or "application/vnd.oasis.opendocument.presentation" => new(FileViewerKind.Presentation),
            "application/json" => new(FileViewerKind.Text, "json"),
            "text/plain" => new(FileViewerKind.Text, "plaintext"),
            _ => new(FileViewerKind.Download)
        };
    }

    private static Dictionary<string, FileViewerMatch> BuildExtensionMap()
    {
        var map = new Dictionary<string, FileViewerMatch>(StringComparer.OrdinalIgnoreCase);
        void Add(FileViewerKind kind, string? language, params string[] extensions)
        {
            foreach (var extension in extensions)
                map[extension] = new FileViewerMatch(kind, language);
        }

        Add(FileViewerKind.Pdf, null, ".pdf");
        Add(FileViewerKind.Word, null, ".docx");
        Add(FileViewerKind.Spreadsheet, null, ".xlsx", ".xlsm", ".xlsb", ".xls", ".ods", ".csv", ".tsv");
        Add(FileViewerKind.Markdown, null, ".md", ".markdown");
        Add(FileViewerKind.Image, null, ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp");
        Add(FileViewerKind.Video, null, ".mp4", ".webm", ".mov");
        Add(FileViewerKind.Presentation, null, [.. PresentationExtensions]);

        Add(FileViewerKind.Text, "csharp", ".cs", ".csx");
        Add(FileViewerKind.Text, "javascript", ".js", ".mjs", ".cjs", ".jsx");
        Add(FileViewerKind.Text, "typescript", ".ts", ".tsx", ".mts", ".cts");
        Add(FileViewerKind.Text, "python", ".py");
        Add(FileViewerKind.Text, "sql", ".sql");
        Add(FileViewerKind.Text, "json", ".json");
        Add(FileViewerKind.Text, "yaml", ".yaml", ".yml");
        Add(FileViewerKind.Text, "xml", ".xml", ".csproj", ".props", ".targets", ".config", ".resx", ".xaml", ".razor", ".cshtml", ".rdl");
        Add(FileViewerKind.Text, "css", ".css");
        Add(FileViewerKind.Text, "scss", ".scss");
        Add(FileViewerKind.Text, "powershell", ".ps1", ".psm1", ".psd1");
        Add(FileViewerKind.Text, "bash", ".sh", ".bash", ".zsh");
        Add(FileViewerKind.Text, "ini", ".ini", ".cfg", ".conf", ".toml", ".editorconfig");
        Add(FileViewerKind.Text, "diff", ".diff", ".patch");
        Add(FileViewerKind.Text, "plaintext", ".txt", ".log", ".jsonl", ".rpt", ".bicep", ".tf", ".tfvars", ".sln",
            ".gitignore", ".gitattributes", ".dockerignore", ".go", ".java", ".kt", ".rs", ".rb", ".php", ".c", ".h", ".cpp", ".hpp",
            ".swift", ".lua", ".r");
        return map;
    }
}
