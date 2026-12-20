using System.Text.Json;
using System.Text.RegularExpressions;
using KanbanFlow.Services.Files;

namespace KanbanFlow.Tests.Files;

/// <summary>
/// KF-42: which viewer opens which file, and that every viewer library the browser loads is
/// vendored under wwwroot/lib at its pinned version and listed in the third-party notices.
/// </summary>
public sealed class FileViewerCatalogTests
{
    [Theory]
    [InlineData("brief.pdf", "application/pdf", FileViewerKind.Pdf, null)]
    [InlineData("SCAN.PDF", "application/octet-stream", FileViewerKind.Pdf, null)]
    [InlineData("plan.docx", "application/octet-stream", FileViewerKind.Word, null)]
    [InlineData("budget.xlsx", "application/octet-stream", FileViewerKind.Spreadsheet, null)]
    [InlineData("legacy.xls", null, FileViewerKind.Spreadsheet, null)]
    [InlineData("contacts.csv", "text/csv", FileViewerKind.Spreadsheet, null)]
    [InlineData("export.tsv", null, FileViewerKind.Spreadsheet, null)]
    [InlineData("notes.md", "text/plain", FileViewerKind.Markdown, null)]
    [InlineData("diagram.png", "image/png", FileViewerKind.Image, null)]
    [InlineData("photo.jpeg", null, FileViewerKind.Image, null)]
    [InlineData("demo.mp4", "video/mp4", FileViewerKind.Video, null)]
    [InlineData("deck.pptx", "application/octet-stream", FileViewerKind.Presentation, null)]
    [InlineData("deck.odp", null, FileViewerKind.Presentation, null)]
    [InlineData("Program.cs", "text/plain", FileViewerKind.Text, "csharp")]
    [InlineData("app.mjs", null, FileViewerKind.Text, "javascript")]
    [InlineData("deploy.ps1", "text/plain", FileViewerKind.Text, "powershell")]
    [InlineData("KanbanFlow.csproj", null, FileViewerKind.Text, "xml")]
    [InlineData("settings.json", "application/json", FileViewerKind.Text, "json")]
    [InlineData("build.log", "text/plain", FileViewerKind.Text, "plaintext")]
    [InlineData("Dockerfile", null, FileViewerKind.Text, "dockerfile")]
    public void Classify_PicksTheViewerByExtension(string fileName, string? contentType, FileViewerKind kind, string? language)
    {
        var match = FileViewerCatalog.Classify(fileName, contentType);

        Assert.Equal(kind, match.Kind);
        Assert.Equal(language, match.Language);
        Assert.True(FileViewerCatalog.CanView(fileName, contentType));
    }

    [Theory]
    [InlineData("bundle.zip", "application/zip")]
    [InlineData("installer.exe", "application/octet-stream")]
    [InlineData("legacy.doc", "application/msword")]
    [InlineData("message.eml", "message/rfc822")]
    // Never rendered on this origin: HTML and SVG keep today's download behavior.
    [InlineData("page.html", "text/html")]
    [InlineData("logo.svg", "image/svg+xml")]
    // An unknown extension keeps the download even when the reported MIME type claims a viewer.
    [InlineData("payload.weird", "application/pdf")]
    public void Classify_KeepsTheDownloadForTypesWithoutAViewer(string fileName, string contentType)
    {
        Assert.Equal(FileViewerKind.Download, FileViewerCatalog.Classify(fileName, contentType).Kind);
        Assert.False(FileViewerCatalog.CanView(fileName, contentType));
    }

    [Theory]
    [InlineData("image001", "image/png", FileViewerKind.Image)]
    [InlineData("scan", "application/pdf", FileViewerKind.Pdf)]
    [InlineData("data.bin", "application/pdf", FileViewerKind.Pdf)]
    [InlineData("readme", "text/markdown", FileViewerKind.Markdown)]
    [InlineData("report", "application/vnd.openxmlformats-officedocument.wordprocessingml.document", FileViewerKind.Word)]
    [InlineData("deck", "application/vnd.ms-powerpoint", FileViewerKind.Presentation)]
    [InlineData("unknown", "application/octet-stream", FileViewerKind.Download)]
    [InlineData("unknown", null, FileViewerKind.Download)]
    public void Classify_UsesTheMimeTypeOnlyWhenTheNameHasNoUsableExtension(string fileName, string? contentType, FileViewerKind kind)
    {
        Assert.Equal(kind, FileViewerCatalog.Classify(fileName, contentType).Kind);
    }

    [Fact]
    public void EveryHighlightLanguage_IsVendored()
    {
        var root = Path.Combine(RepositorySource.Root(), "src", "KanbanFlow", "wwwroot");
        var languages = FileViewerCatalog.ExtensionsFor(FileViewerKind.Text)
            .Select(extension => FileViewerCatalog.Classify("file" + extension, null).Language)
            .Append(FileViewerCatalog.Classify("Dockerfile", null).Language)
            .Where(language => language is not "plaintext")
            .Distinct()
            .ToList();

        Assert.NotEmpty(languages);
        foreach (var language in languages)
        {
            Assert.Contains(language, FileViewerCatalog.HighlightLanguages);
            var grammar = Path.Combine(root, FileViewerCatalog.Assets.HighlightLanguages.Replace('/', Path.DirectorySeparatorChar), $"{language}.min.js");
            Assert.True(File.Exists(grammar), $"highlight.js grammar for {language} is not vendored at {grammar}.");
        }
    }

    [Fact]
    public void EveryAssetTheBrowserLoads_IsVendored()
    {
        var root = Path.Combine(RepositorySource.Root(), "src", "KanbanFlow", "wwwroot");
        foreach (var asset in FileViewerCatalog.Assets.All)
            Assert.True(File.Exists(Path.Combine(root, asset.Replace('/', Path.DirectorySeparatorChar))), $"{asset} is missing from wwwroot.");

        // The prebuilt PDF.js viewer needs its core, worker and renderer from the same release.
        foreach (var file in new[] { "build/pdf.mjs", "build/pdf.worker.mjs", "build/pdf.renderer.mjs", "web/viewer.mjs", "web/viewer.css", "LICENSE" })
            Assert.True(File.Exists(Path.Combine(root, "lib", "pdfjs", file.Replace('/', Path.DirectorySeparatorChar))), $"lib/pdfjs/{file} is missing.");
    }

    [Fact]
    public void VendoredPdfJs_IsThePinnedRelease()
    {
        var core = RepositorySource.Read("src/KanbanFlow/wwwroot/lib/pdfjs/build/pdf.mjs");
        var viewer = RepositorySource.Read("src/KanbanFlow/wwwroot/lib/pdfjs/web/viewer.mjs");

        Assert.Contains($"pdfjsVersion = {FileViewerCatalog.PdfJs.Version}", core, StringComparison.Ordinal);
        Assert.Contains($"pdfjsVersion = {FileViewerCatalog.PdfJs.Version}", viewer, StringComparison.Ordinal);
        // The viewer and the core share a build-time id; a core from another build breaks the viewer.
        var coreId = Regex.Match(core, "const INTERNAL_EVT = \"([0-9a-f-]+)\"").Groups[1].Value;
        var viewerId = Regex.Match(viewer, "const INTERNAL_EVT = \"([0-9a-f-]+)\"").Groups[1].Value;
        Assert.NotEmpty(coreId);
        Assert.Equal(coreId, viewerId);
    }

    [Fact]
    public void LibmanPinsTheVersionsTheCatalogReports_AndEveryLibmanFileIsCommitted()
    {
        using var manifest = JsonDocument.Parse(RepositorySource.Read("libman.json"));
        var libraries = manifest.RootElement.GetProperty("libraries").EnumerateArray().ToList();
        var ids = libraries.Select(entry => entry.GetProperty("library").GetString()!).ToList();

        Assert.Contains($"docx-preview@{FileViewerCatalog.DocxPreview.Version}", ids);
        Assert.Contains($"jszip@{FileViewerCatalog.JsZip.Version}", ids);
        Assert.Contains($"viewerjs@{FileViewerCatalog.ViewerJs.Version}", ids);
        Assert.Contains($"dompurify@{FileViewerCatalog.DomPurify.Version}", ids);
        Assert.Contains($"@highlightjs/cdn-assets@{FileViewerCatalog.HighlightJs.Version}", ids);
        Assert.Contains(FileViewerCatalog.SheetJs.Source, ids);
        Assert.Contains($"/xlsx-{FileViewerCatalog.SheetJs.Version}/", FileViewerCatalog.SheetJs.Source, StringComparison.Ordinal);

        var repository = RepositorySource.Root();
        foreach (var entry in libraries)
        {
            var destination = entry.GetProperty("destination").GetString()!;
            var files = entry.TryGetProperty("files", out var listed)
                ? listed.EnumerateArray().Select(file => file.GetString()!).ToList()
                : [Path.GetFileName(new Uri(entry.GetProperty("library").GetString()!).AbsolutePath)];
            foreach (var file in files)
            {
                var path = Path.Combine(repository, destination.Replace('/', Path.DirectorySeparatorChar), file.Replace('/', Path.DirectorySeparatorChar));
                Assert.True(File.Exists(path), $"{destination}/{file} from libman.json is not committed.");
            }
        }
    }

    [Fact]
    public void Markdig_IsTheVersionTheProjectReferences()
    {
        var project = RepositorySource.Read("src/KanbanFlow/KanbanFlow.csproj");

        Assert.Contains($"<PackageReference Include=\"Markdig\" Version=\"{FileViewerCatalog.Markdig.Version}\" />", project, StringComparison.Ordinal);
    }

    [Fact]
    public void ThirdPartyNotices_ListEveryLibraryWithItsVersionAndLicense()
    {
        var notices = RepositorySource.Read("THIRD-PARTY-NOTICES.md");

        foreach (var library in FileViewerCatalog.Libraries)
        {
            var section = Regex.Match(notices, $@"^## {Regex.Escape(library.Name)}\r?\n(?<body>(?:(?!^## ).*\r?\n?)*)", RegexOptions.Multiline);
            Assert.True(section.Success, $"THIRD-PARTY-NOTICES.md has no '## {library.Name}' section.");
            var body = section.Groups["body"].Value;
            Assert.Contains($"Version: {library.Version}", body, StringComparison.Ordinal);
            Assert.Contains($"License: {library.License}", body, StringComparison.Ordinal);
            Assert.Contains(library.Source, body, StringComparison.Ordinal);
        }
    }
}
