using KanbanFlow.Components.Shared;
using KanbanFlow.Services.Files;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;

namespace KanbanFlow.Tests.Files;

/// <summary>
/// KF-42: what the FileViewer component renders on the server for each kind of file. The JS
/// viewers run in the browser and are covered by scripts/file-viewer.browser.mjs.
/// </summary>
public sealed class FileViewerComponentTests
{
    [Fact]
    public async Task ClosedViewer_RendersHidden()
    {
        using var kit = new FileViewerTestKit();

        var html = await RenderAsync(kit, source: null);

        Assert.Contains("display: none;", html, StringComparison.Ordinal);
        Assert.DoesNotContain("modal-backdrop", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Markdown_RendersOnTheServer_Sanitized()
    {
        using var kit = new FileViewerTestKit();
        var (_, taskId) = await kit.CreateTaskAsync();
        var notes = await kit.UploadTextAsync(taskId, "notes.md", "# Rendered heading\n\n<script>alert(1)</script>\n", "text/plain");

        var html = await RenderAsync(kit, FileViewerSource.Attachment(notes.Id));

        Assert.Contains("data-testid=\"file-viewer-markdown\"", html, StringComparison.Ordinal);
        Assert.Contains("<h1>Rendered heading</h1>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("display: block;", html, StringComparison.Ordinal);
        Assert.Contains("modal-backdrop", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LargeFile_AsksBeforeLoading()
    {
        using var kit = new FileViewerTestKit();
        var (_, taskId) = await kit.CreateTaskAsync();
        var big = await kit.UploadTextAsync(taskId, "big.md", new string('#', 300));

        var html = await RenderAsync(kit, FileViewerSource.Attachment(big.Id), kit.Options(largeFileWarningBytes: 100));

        Assert.Contains("data-testid=\"file-viewer-size-warning\"", html, StringComparison.Ordinal);
        Assert.Contains("Load anyway", html, StringComparison.Ordinal);
        Assert.DoesNotContain("file-viewer-markdown", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PresentationWithoutLibreOffice_AndUnknownTypes_OfferADownload()
    {
        using var kit = new FileViewerTestKit();
        var (_, taskId) = await kit.CreateTaskAsync();
        var deck = await kit.UploadAsync(taskId, "deck.pptx", [1, 2, 3]);
        var archive = await kit.UploadAsync(taskId, "bundle.zip", [1, 2, 3], "application/zip");

        var deckHtml = await RenderAsync(kit, FileViewerSource.Attachment(deck.Id));
        Assert.Contains("data-testid=\"file-viewer-download-offer\"", deckHtml, StringComparison.Ordinal);
        Assert.Contains("LibreOffice", deckHtml, StringComparison.Ordinal);
        Assert.Contains($"href=\"/api/attachments/{deck.Id}?download=true\"", deckHtml, StringComparison.Ordinal);

        var archiveHtml = await RenderAsync(kit, FileViewerSource.Attachment(archive.Id));
        Assert.Contains("data-testid=\"file-viewer-download-offer\"", archiveHtml, StringComparison.Ordinal);
        Assert.Contains("No viewer opens this type of file", archiveHtml, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BrowserViewers_GetAnUnmanagedHost_AndVideoUsesThePlayer()
    {
        using var kit = new FileViewerTestKit();
        var (_, taskId) = await kit.CreateTaskAsync();
        var pdf = await kit.UploadAsync(taskId, "brief.pdf", FileViewerTestKit.Pdf());
        var video = await kit.UploadAsync(taskId, "demo.mp4", [0, 0, 0, 24], "video/mp4");

        var pdfHtml = await RenderAsync(kit, FileViewerSource.Attachment(pdf.Id));
        Assert.Contains("<div class=\"kf-file-viewer-host\" data-testid=\"file-viewer-host\"></div>", pdfHtml, StringComparison.Ordinal);
        Assert.Contains("data-viewer=\"Pdf\"", pdfHtml, StringComparison.Ordinal);
        Assert.Contains("PDF.js (prebuilt viewer) 6.5.438", pdfHtml, StringComparison.Ordinal);
        Assert.Contains($"href=\"/api/attachments/{pdf.Id}\"", pdfHtml, StringComparison.Ordinal);

        var videoHtml = await RenderAsync(kit, FileViewerSource.Attachment(video.Id));
        Assert.Contains($"src=\"/api/attachments/{video.Id}\"", videoHtml, StringComparison.Ordinal);
        Assert.Contains("data-testid=\"file-viewer-video\"", videoHtml, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MissingFile_ShowsTheReason()
    {
        using var kit = new FileViewerTestKit();

        var html = await RenderAsync(kit, FileViewerSource.Attachment(4242));

        Assert.Contains("data-testid=\"file-viewer-error\"", html, StringComparison.Ordinal);
        Assert.Contains("Attachment 4242 not found.", html, StringComparison.Ordinal);
    }

    private static async Task<string> RenderAsync(FileViewerTestKit kit, FileViewerSource? source, FileViewerOptions? options = null)
    {
        await using var services = new ServiceCollection()
            .AddSingleton<IFileViewerService>(kit.Service(options: options))
            .AddSingleton<IJSRuntime, UnusedJsRuntime>()
            .BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, NullLoggerFactory.Instance);
        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var output = await renderer.RenderComponentAsync<FileViewer>(ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                [nameof(FileViewer.Source)] = source
            }));
            return output.ToHtmlString();
        });
    }

    /// <summary>Test double: static rendering never runs OnAfterRender, so no JS call is made.</summary>
    private sealed class UnusedJsRuntime : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            throw new InvalidOperationException($"Unexpected JS call {identifier}.");

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
            throw new InvalidOperationException($"Unexpected JS call {identifier}.");
    }
}
