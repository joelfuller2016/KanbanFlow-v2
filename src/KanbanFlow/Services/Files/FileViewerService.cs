using System.Globalization;

namespace KanbanFlow.Services.Files;

/// <summary>
/// The one file viewer behind the Blazor <c>FileViewer</c> component, the REST endpoints in
/// <c>FileViewerEndpoints</c> and the MCP tools in <c>FileViewerMcpTools</c> (KF-42).
/// </summary>
public interface IFileViewerService
{
    /// <summary>What this server can open, with the pinned library versions and licenses.</summary>
    FileViewerCapabilities GetCapabilities();

    /// <summary>Picks the viewer for one file and the same-origin URLs the browser loads it from.</summary>
    Task<FileViewerDescriptor> DescribeAsync(FileViewerSource source, CancellationToken ct = default);

    /// <summary>Renders a Markdown file with <see cref="IMarkdownRenderer"/> and its sanitizer.</summary>
    Task<string> RenderMarkdownAsync(FileViewerSource source, CancellationToken ct = default);

    /// <summary>The file as a PDF: a PDF as it is, a presentation converted by LibreOffice.</summary>
    Task<FileViewerPdf> GetPdfAsync(FileViewerSource source, CancellationToken ct = default);
}

public sealed class FileViewerService : IFileViewerService
{
    private static readonly FileViewerKind[] ListedViewers =
    [
        FileViewerKind.Pdf, FileViewerKind.Word, FileViewerKind.Spreadsheet, FileViewerKind.Markdown,
        FileViewerKind.Image, FileViewerKind.Text, FileViewerKind.Video, FileViewerKind.Presentation
    ];

    private readonly Dictionary<string, IFileSourceResolver> resolvers;
    private readonly IOfficePdfConverter converter;
    private readonly IMarkdownRenderer markdown;
    private readonly FileViewerOptions options;

    public FileViewerService(
        IEnumerable<IFileSourceResolver> resolvers,
        IOfficePdfConverter converter,
        IMarkdownRenderer markdown,
        FileViewerOptions options)
    {
        this.resolvers = resolvers.ToDictionary(resolver => resolver.Kind, StringComparer.OrdinalIgnoreCase);
        this.converter = converter;
        this.markdown = markdown;
        this.options = options;
    }

    public FileViewerCapabilities GetCapabilities()
    {
        var viewers = ListedViewers
            .Select(kind => new FileViewerKindInfo(
                kind.ToString(),
                FileViewerCatalog.ExtensionsFor(kind),
                FileViewerCatalog.LibraryFor(kind) is { } library ? $"{library.Name} {library.Version}" : null,
                Describe(kind)))
            .ToList();

        var conversion = new OfficeConversionInfo(
            converter.IsAvailable,
            "LibreOffice (soffice --headless --convert-to pdf)",
            converter.ExecutablePath,
            FileViewerCatalog.PresentationExtensions,
            converter.IsAvailable
                ? "Presentations convert to PDF on the server and open in PDF.js."
                : "LibreOffice (soffice) was not found on this server, so presentations offer a download.");

        return new FileViewerCapabilities(
            viewers,
            FileViewerCatalog.Libraries,
            options.LargeFileWarningBytes,
            conversion,
            resolvers.Keys.Order(StringComparer.Ordinal).ToList());
    }

    public async Task<FileViewerDescriptor> DescribeAsync(FileViewerSource source, CancellationToken ct = default)
    {
        var file = await ResolveAsync(source, ct).ConfigureAwait(false);
        var match = Match(file);
        var kind = match.Kind;

        bool? conversionAvailable = kind == FileViewerKind.Presentation
            ? converter.IsAvailable && file.LocalPath is not null && file.PdfUrl is not null
            : null;
        var pdfUrl = kind switch
        {
            FileViewerKind.Pdf => file.ProviderPdfUrl ?? file.ContentUrl,
            FileViewerKind.Presentation when conversionAvailable == true => file.PdfUrl,
            _ => null
        };
        var largeFile = kind is not (FileViewerKind.Download or FileViewerKind.ExternalPreview)
            && file.SizeBytes > options.LargeFileWarningBytes;
        var message = kind switch
        {
            FileViewerKind.Download => "No viewer opens this type of file. Download it instead.",
            FileViewerKind.Presentation when conversionAvailable != true =>
                "PowerPoint files show as PDF when LibreOffice is installed on the server. Download the file instead.",
            FileViewerKind.ExternalPreview => "Shown in the file provider's own preview page.",
            _ when largeFile =>
                $"This file is {FormatSize(file.SizeBytes)}. Loading it in the browser may be slow.",
            FileViewerKind.Presentation => "Converted to PDF by LibreOffice on the server.",
            _ => null
        };

        return new FileViewerDescriptor(
            file.Source,
            file.FileName,
            file.ContentType,
            file.SizeBytes,
            kind.ToString(),
            match.Language,
            FileViewerCatalog.LibraryFor(kind) is { } library ? $"{library.Name} {library.Version}" : null,
            largeFile,
            options.LargeFileWarningBytes,
            file.ContentUrl,
            file.DownloadUrl,
            file.OpenUrl,
            pdfUrl,
            conversionAvailable,
            kind == FileViewerKind.ExternalPreview ? file.ProviderPreviewUrl : null,
            message);
    }

    public async Task<string> RenderMarkdownAsync(FileViewerSource source, CancellationToken ct = default)
    {
        var file = await ResolveAsync(source, ct).ConfigureAwait(false);
        if (Match(file).Kind != FileViewerKind.Markdown)
            throw new ValidationException($"{file.FileName} is not a Markdown file.");

        var text = await File.ReadAllTextAsync(file.LocalPath!, ct).ConfigureAwait(false);
        return markdown.RenderToSafeHtml(text);
    }

    public async Task<FileViewerPdf> GetPdfAsync(FileViewerSource source, CancellationToken ct = default)
    {
        var file = await ResolveAsync(source, ct).ConfigureAwait(false);
        var kind = Match(file).Kind;
        if (file.LocalPath is null)
            throw new ValidationException($"{file.FileName} is not stored on this server, so it has no PDF form here.");

        // The inline /pdf route, which serves exactly this PDF: an email attachment's content route downloads it.
        if (kind == FileViewerKind.Pdf)
            return new FileViewerPdf(file.LocalPath, file.FileName, file.SizeBytes, Converted: false, FromCache: false, file.PdfUrl ?? file.ContentUrl);

        if (kind != FileViewerKind.Presentation || file.PdfUrl is null)
        {
            throw new ValidationException(
                $"{file.FileName} has no PDF form. Only PDFs and presentations ({string.Join(", ", FileViewerCatalog.PresentationExtensions)}) do.");
        }

        var converted = await converter.ConvertAsync(file.LocalPath, ct).ConfigureAwait(false);
        return new FileViewerPdf(
            converted.PdfPath,
            Path.ChangeExtension(file.FileName, ".pdf"),
            converted.SizeBytes,
            Converted: true,
            converted.FromCache,
            file.PdfUrl);
    }

    private async Task<ResolvedFile> ResolveAsync(FileViewerSource source, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (string.IsNullOrWhiteSpace(source.Kind) || !resolvers.TryGetValue(source.Kind, out var resolver))
        {
            throw new ValidationException(
                $"Unknown file source '{source.Kind}'. Known sources: {string.Join(", ", resolvers.Keys.Order(StringComparer.Ordinal))}.");
        }
        return await resolver.ResolveAsync(source, ct).ConfigureAwait(false);
    }

    private static FileViewerMatch Match(ResolvedFile file)
    {
        if (!string.IsNullOrWhiteSpace(file.ProviderPreviewUrl))
            return new FileViewerMatch(FileViewerKind.ExternalPreview);
        if (!string.IsNullOrWhiteSpace(file.ProviderPdfUrl))
            return new FileViewerMatch(FileViewerKind.Pdf);

        var match = FileViewerCatalog.Classify(file.FileName, file.ContentType);
        // Markdown renders on the server; a file that is not on this disk is shown as plain text.
        return match.Kind == FileViewerKind.Markdown && file.LocalPath is null
            ? new FileViewerMatch(FileViewerKind.Text, "plaintext")
            : match;
    }

    private static string Describe(FileViewerKind kind) => kind switch
    {
        FileViewerKind.Pdf => "PDFs in the prebuilt PDF.js viewer.",
        FileViewerKind.Word => "Word .docx files with their page layout, rendered without running anything inside them.",
        FileViewerKind.Spreadsheet => $"Excel, OpenDocument and CSV sheets as tables, {FileViewerCatalog.SpreadsheetPageRows} rows per page, sanitized with DOMPurify.",
        FileViewerKind.Markdown => "Markdown rendered on the server with Markdig and the same sanitizer as task descriptions.",
        FileViewerKind.Image => "Images with zoom, rotate and flip.",
        FileViewerKind.Text => $"Text and code with highlighting (files up to {FormatSize(FileViewerCatalog.MaxHighlightBytes)}).",
        FileViewerKind.Video => "Video in the browser's own player.",
        FileViewerKind.Presentation => "PowerPoint and OpenDocument presentations as PDF, when LibreOffice is installed on the server.",
        _ => kind.ToString()
    };

    internal static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024.0:0.#} KB"),
        _ => string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024.0):0.#} MB")
    };
}
