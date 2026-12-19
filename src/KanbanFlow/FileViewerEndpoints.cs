using KanbanFlow.Services;
using KanbanFlow.Services.Files;
using Microsoft.Net.Http.Headers;

namespace KanbanFlow;

/// <summary>
/// REST surface of the file viewer (KF-42). The bytes themselves keep coming from the existing
/// same-origin routes (<c>/api/attachments/{id}</c> and <c>/api/projects/{id}/docs/assets/...</c>);
/// these routes say which viewer opens a file and serve files in PDF form.
/// </summary>
public static class FileViewerEndpoints
{
    public static WebApplication MapFileViewerEndpoints(this WebApplication app)
    {
        // GET /api/file-viewer — viewers, pinned libraries and licenses, the size warning, PowerPoint conversion
        app.MapGet("/api/file-viewer", (IFileViewerService viewer) => Results.Ok(viewer.GetCapabilities()));

        // GET /api/attachments/{id}/viewer — which viewer opens a task attachment, and its URLs
        app.MapGet("/api/attachments/{id:int}/viewer", (int id, IFileViewerService viewer, CancellationToken ct) =>
            Run(async () => Results.Ok(await viewer.DescribeAsync(FileViewerSource.Attachment(id), ct))));

        // GET /api/attachments/{id}/pdf — the attachment as a PDF (PowerPoint converted by LibreOffice)
        app.MapGet("/api/attachments/{id:int}/pdf", (int id, HttpContext http, IFileViewerService viewer, CancellationToken ct) =>
            Run(async () => PdfFile(http, await viewer.GetPdfAsync(FileViewerSource.Attachment(id), ct))));

        // GET /api/projects/{projectId}/docs/asset-viewer/{*relativePath} — which viewer opens an uploaded docs asset
        app.MapGet("/api/projects/{projectId:int}/docs/asset-viewer/{*relativePath}", (int projectId, string? relativePath,
            IFileViewerService viewer, CancellationToken ct) =>
            Run(async () => Results.Ok(await viewer.DescribeAsync(FileViewerSource.DocAsset(projectId, relativePath ?? string.Empty), ct))));

        // GET /api/projects/{projectId}/docs/asset-pdf/{*relativePath} — an uploaded docs asset as a PDF
        app.MapGet("/api/projects/{projectId:int}/docs/asset-pdf/{*relativePath}", (int projectId, string? relativePath,
            HttpContext http, IFileViewerService viewer, CancellationToken ct) =>
            Run(async () => PdfFile(http, await viewer.GetPdfAsync(FileViewerSource.DocAsset(projectId, relativePath ?? string.Empty), ct))));

        // GET /api/mail/attachments/{id}/viewer — which viewer opens an email attachment (KF-38)
        app.MapGet("/api/mail/attachments/{id:int}/viewer", (int id, IFileViewerService viewer, CancellationToken ct) =>
            Run(async () => Results.Ok(await viewer.DescribeAsync(FileViewerSource.MailAttachment(id), ct))));

        // GET /api/mail/attachments/{id}/pdf — an email attachment as a PDF (PowerPoint converted by LibreOffice)
        app.MapGet("/api/mail/attachments/{id:int}/pdf", (int id, HttpContext http, IFileViewerService viewer, CancellationToken ct) =>
            Run(async () => PdfFile(http, await viewer.GetPdfAsync(FileViewerSource.MailAttachment(id), ct))));

        // GET /api/projects/{projectId}/files/{fileId}/viewer — which viewer opens a workspace file (KF-41)
        app.MapGet("/api/projects/{projectId:int}/files/{fileId:int}/viewer", (int projectId, int fileId, IFileViewerService viewer, CancellationToken ct) =>
            Run(async () => Results.Ok(await viewer.DescribeAsync(FileViewerSource.ProjectFile(projectId, fileId), ct))));

        // GET /api/projects/{projectId}/files/{fileId}/pdf — a workspace file stored on this server as a PDF
        app.MapGet("/api/projects/{projectId:int}/files/{fileId:int}/pdf", (int projectId, int fileId, HttpContext http, IFileViewerService viewer,
            CancellationToken ct) => Run(async () => PdfFile(http, await viewer.GetPdfAsync(FileViewerSource.ProjectFile(projectId, fileId), ct))));

        return app;
    }

    private static IResult PdfFile(HttpContext http, FileViewerPdf pdf)
    {
        // Inline, with the file's name, so the browser and PDF.js show and save it under that name.
        var disposition = new ContentDispositionHeaderValue("inline");
        disposition.SetHttpFileName(pdf.FileName);
        http.Response.Headers.ContentDisposition = disposition.ToString();
        http.Response.Headers.XContentTypeOptions = "nosniff";
        return Results.File(pdf.LocalPath, "application/pdf", enableRangeProcessing: true);
    }

    /// <summary>Maps the viewer's exceptions to the API's status codes and <c>{ message }</c> bodies.</summary>
    internal static async Task<IResult> Run(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (FileViewerSourceNotFoundException ex)
        {
            return Results.NotFound(new { message = ex.Message });
        }
        catch (ValidationException ex)
        {
            return Results.UnprocessableEntity(new { message = ex.Message });
        }
        catch (OfficeConversionUnavailableException ex)
        {
            return Results.Json(new { message = ex.Message }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }
        catch (OfficeConversionFailedException ex)
        {
            return Results.Json(new { message = ex.Message }, statusCode: StatusCodes.Status502BadGateway);
        }
    }
}
