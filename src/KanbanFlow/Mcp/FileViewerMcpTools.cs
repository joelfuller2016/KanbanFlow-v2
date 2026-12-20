using System.ComponentModel;
using KanbanFlow.Services;
using KanbanFlow.Services.Files;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace KanbanFlow.Mcp;

/// <summary>
/// Native MCP tools for the file viewer (KF-42). They call <see cref="IFileViewerService"/>, the
/// same service as the REST routes in <see cref="FileViewerEndpoints"/>; the stdio wrapper forwards
/// the same tool names here (<c>scripts/file-viewer-tools.mjs</c>).
/// </summary>
[McpServerToolType]
public static class FileViewerMcpTools
{
    /// <summary>A file's PDF form, without the server's local path.</summary>
    public sealed record FileViewerPdfResult(FileViewerSource Source, string FileName, string PdfUrl, long SizeBytes, bool Converted, bool FromCache);

    [McpServerTool(Name = "get_file_viewer_capabilities")]
    [Description("List the viewers KanbanFlow opens files in (PDF, Word, spreadsheets and CSV, Markdown, images, text and code, video, and presentations as PDF), the file extensions each opens, every viewer library with its pinned version and license, the size above which the browser asks before loading a file, whether LibreOffice is installed for presentation conversion, and the file sources this server resolves.")]
    public static FileViewerCapabilities GetFileViewerCapabilities(IFileViewerService viewer) => viewer.GetCapabilities();

    [McpServerTool(Name = "get_file_viewer")]
    [Description("Tell which viewer opens one file inside KanbanFlow: a task attachment (attachmentId), an email attachment (mailAttachmentId, from get_mail_message) or an uploaded project docs asset (projectId and assetPath). Returns viewer (Pdf, Word, Spreadsheet, Markdown, Image, Text, Video, Presentation or Download), the highlight language for text, the library, size and largeFile flag, and the same-origin contentUrl, downloadUrl and pdfUrl a browser loads. Download means no viewer opens the type.")]
    public static Task<FileViewerDescriptor> GetFileViewer(
        IFileViewerService viewer,
        [Description("Task attachment id (from /api/tasks/{taskId}/attachments). Give this, or projectId and assetPath.")] int? attachmentId = null,
        [Description("Project id of an uploaded docs asset; use with assetPath.")] int? projectId = null,
        [Description("Relative path of the docs asset, for example Documentation/plan.docx.")] string? assetPath = null,
        [Description("Email attachment id (attachments[].id from get_mail_message).")] int? mailAttachmentId = null,
        CancellationToken cancellationToken = default) =>
        Run(() => viewer.DescribeAsync(Source(attachmentId, projectId, assetPath, mailAttachmentId), cancellationToken));

    [McpServerTool(Name = "convert_file_to_pdf")]
    [Description("Make the PDF form of a PDF or presentation (.pptx, .ppt, .ppsx, .pps, .odp): a task attachment (attachmentId), an email attachment (mailAttachmentId) or a docs asset (projectId and assetPath). Presentations are converted by LibreOffice on the server and cached by content, so a second call is quick. Returns the same-origin pdfUrl a browser opens. Fails when LibreOffice is not installed (see get_file_viewer_capabilities) or the file is another type.")]
    public static Task<FileViewerPdfResult> ConvertFileToPdf(
        IFileViewerService viewer,
        [Description("Task attachment id. Give this, or projectId and assetPath.")] int? attachmentId = null,
        [Description("Project id of an uploaded docs asset; use with assetPath.")] int? projectId = null,
        [Description("Relative path of the docs asset.")] string? assetPath = null,
        [Description("Email attachment id (attachments[].id from get_mail_message).")] int? mailAttachmentId = null,
        CancellationToken cancellationToken = default) =>
        Run(async () =>
        {
            var source = Source(attachmentId, projectId, assetPath, mailAttachmentId);
            var pdf = await viewer.GetPdfAsync(source, cancellationToken);
            var descriptor = await viewer.DescribeAsync(source, cancellationToken);
            return new FileViewerPdfResult(descriptor.Source, pdf.FileName, pdf.PdfUrl, pdf.SizeBytes, pdf.Converted, pdf.FromCache);
        });

    private static FileViewerSource Source(int? attachmentId, int? projectId, string? assetPath, int? mailAttachmentId = null)
    {
        var hasAsset = projectId is not null || !string.IsNullOrWhiteSpace(assetPath);
        if (new[] { attachmentId is not null, hasAsset, mailAttachmentId is not null }.Count(given => given) > 1)
            throw new McpException("Give one of attachmentId, mailAttachmentId, or projectId and assetPath.");
        if (mailAttachmentId is int mailId)
            return FileViewerSource.MailAttachment(mailId);
        if (attachmentId is int id)
            return FileViewerSource.Attachment(id);
        if (projectId is int project && !string.IsNullOrWhiteSpace(assetPath))
            return FileViewerSource.DocAsset(project, assetPath.Trim());
        throw new McpException("Give attachmentId for a task attachment, or projectId and assetPath for a docs asset.");
    }

    /// <summary>Turns the viewer's exceptions, and storage errors, into tool errors that say what went wrong.</summary>
    internal static async Task<T> Run<T>(Func<Task<T>> action)
    {
        try
        {
            return await action();
        }
        catch (Exception ex) when (ex is FileViewerSourceNotFoundException or ValidationException
            or OfficeConversionUnavailableException or OfficeConversionFailedException)
        {
            throw new McpException(ex.Message);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new McpException(FileViewerMessages.MissingFile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new McpException(FileViewerMessages.UnreadableFile);
        }
    }
}
