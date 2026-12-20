using System.Text;
using KanbanFlow.Services;
using KanbanFlow.Services.Files;

namespace KanbanFlow.Tests.Files;

/// <summary>KF-42: the viewer service over real task attachments and docs assets.</summary>
public sealed class FileViewerServiceTests
{
    [Fact]
    public async Task Describe_TaskAttachments_PicksTheViewerAndSameOriginUrls()
    {
        using var kit = new FileViewerTestKit();
        var (_, taskId) = await kit.CreateTaskAsync();
        var pdf = await kit.UploadAsync(taskId, "brief.pdf", FileViewerTestKit.Pdf(), "application/pdf");
        var docx = await kit.UploadAsync(taskId, "plan.docx", [0x50, 0x4b, 0x03, 0x04], "application/vnd.openxmlformats-officedocument.wordprocessingml.document");
        var code = await kit.UploadTextAsync(taskId, "Program.cs", "class Program {}", "text/plain");
        var service = kit.Service();

        var pdfView = await service.DescribeAsync(FileViewerSource.Attachment(pdf.Id));
        Assert.Equal("Pdf", pdfView.Viewer);
        Assert.Equal($"/api/attachments/{pdf.Id}", pdfView.ContentUrl);
        Assert.Equal($"/api/attachments/{pdf.Id}", pdfView.PdfUrl);
        Assert.Equal($"/api/attachments/{pdf.Id}", pdfView.OpenUrl);
        Assert.Equal($"/api/attachments/{pdf.Id}?download=true", pdfView.DownloadUrl);
        Assert.Equal("PDF.js (prebuilt viewer) 6.5.438", pdfView.Library);
        Assert.Equal(FileSourceKinds.TaskAttachment, pdfView.Source.Kind);
        Assert.Equal(pdf.Id, pdfView.Source.Id);
        Assert.False(pdfView.LargeFile);
        Assert.Null(pdfView.Message);

        var docxView = await service.DescribeAsync(FileViewerSource.Attachment(docx.Id));
        Assert.Equal("Word", docxView.Viewer);
        Assert.Null(docxView.OpenUrl);
        Assert.Null(docxView.PdfUrl);
        Assert.Equal(4, docxView.SizeBytes);

        var codeView = await service.DescribeAsync(FileViewerSource.Attachment(code.Id));
        Assert.Equal("Text", codeView.Viewer);
        Assert.Equal("csharp", codeView.Language);
    }

    [Fact]
    public async Task Describe_FlagsFilesOverTheThreshold_BeforeTheyLoad()
    {
        using var kit = new FileViewerTestKit();
        var (_, taskId) = await kit.CreateTaskAsync();
        var small = await kit.UploadTextAsync(taskId, "small.txt", new string('a', 100));
        var large = await kit.UploadTextAsync(taskId, "large.txt", new string('a', 101));
        var archive = await kit.UploadAsync(taskId, "large.zip", new byte[500], "application/zip");
        var service = kit.Service(options: kit.Options(largeFileWarningBytes: 100));

        Assert.False((await service.DescribeAsync(FileViewerSource.Attachment(small.Id))).LargeFile);
        var largeView = await service.DescribeAsync(FileViewerSource.Attachment(large.Id));
        Assert.True(largeView.LargeFile);
        Assert.Equal(100, largeView.LargeFileWarningBytes);
        Assert.Contains("101 B", largeView.Message, StringComparison.Ordinal);
        // A download never loads in the browser, so it never needs the warning.
        var archiveView = await service.DescribeAsync(FileViewerSource.Attachment(archive.Id));
        Assert.Equal("Download", archiveView.Viewer);
        Assert.False(archiveView.LargeFile);
        Assert.Contains("Download", archiveView.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Describe_Presentation_OffersADownloadWithoutLibreOffice_AndAPdfWithIt()
    {
        using var kit = new FileViewerTestKit();
        var (_, taskId) = await kit.CreateTaskAsync();
        var deck = await kit.UploadAsync(taskId, "deck.pptx", [1, 2, 3], "application/octet-stream");

        var without = await kit.Service(new RecordingOfficePdfConverter(available: false)).DescribeAsync(FileViewerSource.Attachment(deck.Id));
        Assert.Equal("Presentation", without.Viewer);
        Assert.False(without.ConversionAvailable);
        Assert.Null(without.PdfUrl);
        Assert.Contains("LibreOffice", without.Message, StringComparison.Ordinal);

        var with = await kit.Service(new RecordingOfficePdfConverter(available: true)).DescribeAsync(FileViewerSource.Attachment(deck.Id));
        Assert.True(with.ConversionAvailable);
        Assert.Equal($"/api/attachments/{deck.Id}/pdf", with.PdfUrl);
    }

    [Fact]
    public async Task GetPdf_ServesAPdfAsItIs_ConvertsAPresentation_AndRefusesOtherTypes()
    {
        using var kit = new FileViewerTestKit();
        var (_, taskId) = await kit.CreateTaskAsync();
        var pdf = await kit.UploadAsync(taskId, "brief.pdf", FileViewerTestKit.Pdf());
        var deck = await kit.UploadAsync(taskId, "deck.pptx", [1, 2, 3]);
        var sheet = await kit.UploadAsync(taskId, "budget.xlsx", [1, 2, 3]);
        var converter = new RecordingOfficePdfConverter(available: true, outputDirectory: kit.Root);
        var service = kit.Service(converter);

        var original = await service.GetPdfAsync(FileViewerSource.Attachment(pdf.Id));
        Assert.False(original.Converted);
        Assert.Equal("brief.pdf", original.FileName);
        Assert.True(kit.Attachments.TryResolveExistingFile(pdf.RelativePath, out var storedPdf));
        Assert.Equal(storedPdf, original.LocalPath);
        Assert.Empty(converter.Converted);

        var converted = await service.GetPdfAsync(FileViewerSource.Attachment(deck.Id));
        Assert.True(converted.Converted);
        Assert.Equal("deck.pdf", converted.FileName);
        Assert.Equal($"/api/attachments/{deck.Id}/pdf", converted.PdfUrl);
        Assert.Single(converter.Converted);
        Assert.StartsWith("%PDF-", Encoding.ASCII.GetString(await File.ReadAllBytesAsync(converted.LocalPath))[..5], StringComparison.Ordinal);

        var refused = await Assert.ThrowsAsync<ValidationException>(() => service.GetPdfAsync(FileViewerSource.Attachment(sheet.Id)));
        Assert.Contains("no PDF form", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetPdf_WithoutLibreOffice_ReportsThatConversionIsUnavailable()
    {
        using var kit = new FileViewerTestKit();
        var (_, taskId) = await kit.CreateTaskAsync();
        var deck = await kit.UploadAsync(taskId, "deck.pptx", [1, 2, 3]);

        await Assert.ThrowsAsync<OfficeConversionUnavailableException>(
            () => kit.Service(new RecordingOfficePdfConverter(available: false)).GetPdfAsync(FileViewerSource.Attachment(deck.Id)));
    }

    [Fact]
    public async Task RenderMarkdown_UsesTheMarkdownRendererAndItsSanitizer()
    {
        using var kit = new FileViewerTestKit();
        var (_, taskId) = await kit.CreateTaskAsync();
        var notes = await kit.UploadTextAsync(taskId, "notes.md",
            "# Release notes\n\n- **First** point\n\n[Script link](javascript:alert(1))\n\n<script>alert(1)</script>\n<img src=\"/x.png\" onerror=\"alert(1)\">\n",
            "text/plain");
        var text = await kit.UploadTextAsync(taskId, "plain.txt", "# not markdown");
        var service = kit.Service();

        var view = await service.DescribeAsync(FileViewerSource.Attachment(notes.Id));
        Assert.Equal("Markdown", view.Viewer);
        Assert.Equal("Markdig 1.6.0", view.Library);

        var html = await service.RenderMarkdownAsync(FileViewerSource.Attachment(notes.Id));
        Assert.Contains("<h1>Release notes</h1>", html, StringComparison.Ordinal);
        Assert.Contains("<strong>First</strong>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("onerror", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("javascript:", html, StringComparison.OrdinalIgnoreCase);

        await Assert.ThrowsAsync<ValidationException>(() => service.RenderMarkdownAsync(FileViewerSource.Attachment(text.Id)));
    }

    [Fact]
    public async Task Describe_RefusesLinksAndReportsMissingAttachments()
    {
        using var kit = new FileViewerTestKit();
        var (_, taskId) = await kit.CreateTaskAsync();
        var link = await kit.Resources.AddLinkAsync(taskId, "https://example.com/spec", "Spec", null, "test");
        var gone = await kit.UploadTextAsync(taskId, "gone.txt", "temporary");
        Assert.True(kit.Attachments.TryResolveExistingFile(gone.RelativePath, out var gonePath));
        File.Delete(gonePath);
        var service = kit.Service();

        await Assert.ThrowsAsync<ValidationException>(() => service.DescribeAsync(FileViewerSource.Attachment(link.Id)));
        var missing = await Assert.ThrowsAsync<FileViewerSourceNotFoundException>(() => service.DescribeAsync(FileViewerSource.Attachment(9999)));
        Assert.Equal("Attachment 9999 not found.", missing.Message);
        await Assert.ThrowsAsync<FileViewerSourceNotFoundException>(() => service.DescribeAsync(FileViewerSource.Attachment(gone.Id)));
        await Assert.ThrowsAsync<ValidationException>(() => service.DescribeAsync(new FileViewerSource(FileSourceKinds.TaskAttachment)));
    }

    [Fact]
    public async Task DocAssets_OpenInTheSameViewer_AndPathsStayInsideTheProject()
    {
        using var kit = new FileViewerTestKit();
        var (projectId, _) = await kit.CreateTaskAsync();
        await kit.SaveAssetAsync(projectId, "Documentation/plan.docx", [0x50, 0x4b, 0x03, 0x04]);
        await kit.SaveAssetAsync(projectId, "Documentation/deck.pptx", [1, 2, 3]);
        await kit.SaveAssetAsync(projectId, "notes.md", Encoding.UTF8.GetBytes("# Asset notes"));
        var service = kit.Service(new RecordingOfficePdfConverter(available: true, outputDirectory: kit.Root));

        var word = await service.DescribeAsync(FileViewerSource.DocAsset(projectId, "Documentation/plan.docx"));
        Assert.Equal("Word", word.Viewer);
        Assert.Equal("plan.docx", word.FileName);
        Assert.Equal($"/api/projects/{projectId}/docs/assets/Documentation/plan.docx", word.ContentUrl);
        Assert.Equal(FileSourceKinds.DocAsset, word.Source.Kind);
        Assert.Equal("Documentation/plan.docx", word.Source.Path);
        Assert.Null(word.OpenUrl);

        var deck = await service.DescribeAsync(FileViewerSource.DocAsset(projectId, "Documentation/deck.pptx"));
        Assert.Equal($"/api/projects/{projectId}/docs/asset-pdf/Documentation/deck.pptx", deck.PdfUrl);
        var pdf = await service.GetPdfAsync(FileViewerSource.DocAsset(projectId, "Documentation/deck.pptx"));
        Assert.True(pdf.Converted);

        Assert.Contains("<h1>Asset notes</h1>", await service.RenderMarkdownAsync(FileViewerSource.DocAsset(projectId, "notes.md")), StringComparison.Ordinal);

        await Assert.ThrowsAsync<ValidationException>(() => service.DescribeAsync(FileViewerSource.DocAsset(projectId, "../secrets.txt")));
        await Assert.ThrowsAsync<ValidationException>(() => service.DescribeAsync(FileViewerSource.DocAsset(projectId, "C:/Windows/win.ini")));
        await Assert.ThrowsAsync<FileViewerSourceNotFoundException>(() => service.DescribeAsync(FileViewerSource.DocAsset(projectId, "Documentation/missing.pdf")));
        await Assert.ThrowsAsync<FileViewerSourceNotFoundException>(() => service.DescribeAsync(FileViewerSource.DocAsset(projectId + 1, "Documentation/plan.docx")));
    }

    [Fact]
    public async Task UnknownSourceKinds_AreRefusedWithTheKnownOnes()
    {
        using var kit = new FileViewerTestKit();

        var error = await Assert.ThrowsAsync<ValidationException>(() => kit.Service().DescribeAsync(new FileViewerSource("GoogleDrive", Key: "abc")));

        Assert.Contains("GoogleDrive", error.Message, StringComparison.Ordinal);
        Assert.Contains("DocAsset, TaskAttachment", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProviderResolvers_PlugIn_ForPreviewPagesAndPdfExports()
    {
        // The extension point KF-41 uses for Google Drive and SharePoint: one more resolver.
        using var kit = new FileViewerTestKit();
        var preview = kit.Service(extraResolvers: new ProviderTestResolver("https://provider.example.com/file/abc/preview", null));
        var export = kit.Service(extraResolvers: new ProviderTestResolver(null, "/api/test-provider/abc/pdf"));

        var previewView = await preview.DescribeAsync(new FileViewerSource(ProviderTestResolver.ProviderKind, Key: "abc"));
        Assert.Equal("ExternalPreview", previewView.Viewer);
        Assert.Equal("https://provider.example.com/file/abc/preview", previewView.PreviewUrl);
        Assert.False(previewView.LargeFile);

        var exportView = await export.DescribeAsync(new FileViewerSource(ProviderTestResolver.ProviderKind, Key: "abc"));
        Assert.Equal("Pdf", exportView.Viewer);
        Assert.Equal("/api/test-provider/abc/pdf", exportView.PdfUrl);
        Assert.Null(exportView.PreviewUrl);

        Assert.Contains(ProviderTestResolver.ProviderKind, preview.GetCapabilities().Sources);
        await Assert.ThrowsAsync<FileViewerSourceNotFoundException>(
            () => preview.DescribeAsync(new FileViewerSource(ProviderTestResolver.ProviderKind, Key: "missing")));
    }

    [Fact]
    public void Capabilities_ListViewersLibrariesConversionAndSources()
    {
        using var kit = new FileViewerTestKit();

        var without = kit.Service(new RecordingOfficePdfConverter(available: false), kit.Options(largeFileWarningBytes: 4096)).GetCapabilities();
        Assert.Equal(["Pdf", "Word", "Spreadsheet", "Markdown", "Image", "Text", "Video", "Presentation"], without.Viewers.Select(v => v.Viewer));
        Assert.Contains(".docx", without.Viewers.Single(v => v.Viewer == "Word").Extensions);
        Assert.Contains(".csv", without.Viewers.Single(v => v.Viewer == "Spreadsheet").Extensions);
        Assert.Equal(8, without.Libraries.Count);
        Assert.All(without.Libraries, library =>
        {
            Assert.False(string.IsNullOrWhiteSpace(library.Version));
            Assert.False(string.IsNullOrWhiteSpace(library.License));
        });
        Assert.Equal(4096, without.LargeFileWarningBytes);
        Assert.False(without.OfficeConversion.Available);
        Assert.Null(without.OfficeConversion.ExecutablePath);
        Assert.Equal([".pptx", ".ppt", ".ppsx", ".pps", ".odp"], without.OfficeConversion.Extensions);
        Assert.Equal([FileSourceKinds.DocAsset, FileSourceKinds.TaskAttachment], without.Sources);

        var with = kit.Service(new RecordingOfficePdfConverter(available: true)).GetCapabilities();
        Assert.True(with.OfficeConversion.Available);
        Assert.Equal("/test/soffice", with.OfficeConversion.ExecutablePath);
    }
}
