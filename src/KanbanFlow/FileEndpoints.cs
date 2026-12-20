using KanbanFlow.Services;
using KanbanFlow.Services.Files;
using KanbanFlow.Services.Mail;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;

namespace KanbanFlow;

public record FileLocationCreateDto(string? Kind, string? Name, string? Folder, bool? MakeDefault, string? Actor = null);
public record FileLocationUpdateDto(string? Name, bool? MakeDefault, string? Actor = null);
public record ProjectFileCopyDto(int? LocationId, string? Format, string? Actor = null);
public record ProjectFileLinkDto(string? Url, string? Title, string? Actor);
public record ProjectFileTaskDto(int? TaskId, string? Actor);

/// <summary>REST surface of the project Files workspace (KF-41): locations, gathered files, copies, uploads and task links.</summary>
public static class FileEndpoints
{
    public static WebApplication MapFileEndpoints(this WebApplication app)
    {
        // ── Locations ─────────────────────────────────────────────────────
        app.MapGet("/api/projects/{projectId:int}/files/locations", (int projectId, IProjectFileService files, CancellationToken ct) =>
            Run(async () => Results.Ok(await files.ListLocationsAsync(projectId, ct))));

        app.MapPost("/api/projects/{projectId:int}/files/locations", (int projectId, FileLocationCreateDto dto, HttpContext http,
            IProjectFileService files, CancellationToken ct) => Run(async () =>
            {
                var actor = MailEndpoints.Actor(http, dto.Actor);
                var location = (dto.Kind ?? "").Trim().ToLowerInvariant() switch
                {
                    "hostfolder" or "host" => await files.AddHostFolderAsync(projectId, dto.Name, dto.MakeDefault, actor, ct),
                    "googledrive" or "google" => await files.AddGoogleDriveAsync(projectId, dto.Name, dto.Folder, dto.MakeDefault, actor, ct),
                    "sharepoint" or "onedrive" or "microsoft" => await files.AddMicrosoftAsync(projectId, dto.Name, dto.Folder, dto.MakeDefault, actor, ct),
                    _ => throw new ValidationException($"Invalid kind: {dto.Kind}. Valid values: HostFolder, GoogleDrive, SharePoint, OneDrive.")
                };
                return Results.Created($"/api/projects/{projectId}/files/locations/{location.Id}", location);
            }));

        app.MapPut("/api/projects/{projectId:int}/files/locations/{locationId:int}", (int projectId, int locationId, FileLocationUpdateDto dto,
            HttpContext http, IProjectFileService files, CancellationToken ct) =>
            Run(async () => Results.Ok(await files.UpdateLocationAsync(projectId, locationId, dto.Name, dto.MakeDefault,
                MailEndpoints.Actor(http, dto.Actor), ct))));

        app.MapDelete("/api/projects/{projectId:int}/files/locations/{locationId:int}", (int projectId, int locationId, string? actor,
            HttpContext http, IProjectFileService files, CancellationToken ct) => Run(async () =>
            {
                await files.RemoveLocationAsync(projectId, locationId, MailEndpoints.Actor(http, actor), ct);
                return Results.NoContent();
            }));

        app.MapGet("/api/projects/{projectId:int}/files/locations/{locationId:int}/browse", (int projectId, int locationId, string? folder,
            IProjectFileService files, CancellationToken ct) => Run(async () => Results.Ok(await files.BrowseAsync(projectId, locationId, folder, ct))));

        // ── Sign-in for cloud locations ───────────────────────────────────
        app.MapGet("/api/projects/{projectId:int}/files/locations/{locationId:int}/connect/google", (int projectId, int locationId, string? returnUrl,
            HttpContext http, IProjectFileService files, CancellationToken ct) =>
            Run(async () => Results.Redirect(await files.BeginGoogleConnectAsync(projectId, locationId, returnUrl ?? $"/project/{projectId}?view=files",
                BaseUrl(http), ct))));

        app.MapGet("/api/projects/{projectId:int}/files/locations/{locationId:int}/connect/microsoft", (int projectId, int locationId,
            string? returnUrl, HttpContext http, IProjectFileService files, CancellationToken ct) =>
            Run(async () => Results.Redirect(await files.BeginMicrosoftConnectAsync(projectId, locationId,
                returnUrl ?? $"/project/{projectId}?view=files", BaseUrl(http), ct))));

        app.MapGet(ProjectFileService.GoogleCallbackPath, (string? code, string? state, string? error, MailCredentialProtector protector,
            IProjectFileService files, ILogger<ProjectFileService> logger, CancellationToken ct) =>
            Callback(state, error, null, protector, logger, parsed => files.CompleteGoogleConnectAsync(parsed, code ?? "", ct)));

        app.MapGet(ProjectFileService.MicrosoftCallbackPath, (string? code, string? state, string? error,
            [FromQuery(Name = "error_description")] string? errorDescription, MailCredentialProtector protector, IProjectFileService files,
            ILogger<ProjectFileService> logger, CancellationToken ct) =>
            Callback(state, error, errorDescription, protector, logger, parsed => files.CompleteMicrosoftConnectAsync(parsed, code ?? "", ct)));

        // ── Files ─────────────────────────────────────────────────────────
        app.MapGet("/api/projects/{projectId:int}/files", (int projectId, string? source, string? q, IProjectFileService files, CancellationToken ct) =>
            Run(async () => Results.Ok(await files.ListFilesAsync(projectId, source, q, ct))));

        app.MapGet("/api/projects/{projectId:int}/files/{fileId:int}", (int projectId, int fileId, IProjectFileService files, CancellationToken ct) =>
            Run(async () => Results.Ok(await files.GetFileAsync(projectId, fileId, ct))));

        app.MapPost("/api/projects/{projectId:int}/files/gather", (int projectId, IProjectFileService files, CancellationToken ct) =>
            Run(async () => Results.Ok(await files.GatherAsync(projectId, ct))));

        app.MapPost("/api/projects/{projectId:int}/files/refresh", (int projectId, IProjectFileService files, CancellationToken ct) =>
            Run(async () => Results.Ok(await files.RefreshAllAsync(projectId, ct))));

        app.MapPost("/api/projects/{projectId:int}/files/{fileId:int}/refresh", (int projectId, int fileId, IProjectFileService files,
            CancellationToken ct) => Run(async () => Results.Ok(await files.RefreshAsync(projectId, fileId, ct))));

        app.MapPost("/api/projects/{projectId:int}/files/links", (int projectId, ProjectFileLinkDto dto, HttpContext http, IProjectFileService files,
            CancellationToken ct) => Run(async () =>
            {
                var file = await files.AddLinkAsync(projectId, dto.Url, dto.Title, MailEndpoints.Actor(http, dto.Actor), ct);
                return Results.Created($"/api/projects/{projectId}/files/{file.Id}", file);
            }));

        app.MapPost("/api/projects/{projectId:int}/files/{fileId:int}/copy", (int projectId, int fileId, ProjectFileCopyDto? dto,
            HttpContext http, IProjectFileService files, CancellationToken ct) =>
            Run(async () => Results.Ok(await files.SaveCopyAsync(projectId, fileId, dto?.LocationId, dto?.Format,
                MailEndpoints.Actor(http, dto?.Actor), ct))));

        app.MapPost("/api/projects/{projectId:int}/files/{fileId:int}/tasks", (int projectId, int fileId, ProjectFileTaskDto dto, HttpContext http,
            IProjectFileService files, CancellationToken ct) => Run(async () =>
            {
                if (dto.TaskId is not int taskId) throw new ValidationException("taskId is required.");
                var attachment = await files.LinkToTaskAsync(projectId, fileId, taskId, MailEndpoints.Actor(http, dto.Actor), ct);
                return Results.Ok(new { attachment.Id, TaskId = attachment.TaskItemId, attachment.FileName, attachment.ContentType, attachment.SourceUrl });
            }));

        app.MapPost("/api/projects/{projectId:int}/files/upload", (int projectId, HttpRequest request, IProjectFileService files,
            CancellationToken ct) => Run(async () =>
            {
                if (!request.HasFormContentType) throw new ValidationException("Send the file as multipart/form-data with a 'file' field.");
                var form = await request.ReadFormAsync(ct);
                var upload = form.Files.GetFile("file") ?? throw new ValidationException("Add the file in a 'file' field.");
                int? locationId = int.TryParse(form["locationId"], out var id) ? id : null;
                await using var stream = upload.OpenReadStream();
                var file = await files.UploadAsync(projectId, locationId, upload.FileName, upload.ContentType, stream,
                    MailEndpoints.Actor(request.HttpContext, form["actor"]), ct);
                return Results.Created($"/api/projects/{projectId}/files/{file.Id}", file);
            })).DisableAntiforgery().WithMetadata(new RequestSizeLimitAttribute(ProjectFileService.MaxCopyBytes + 1024 * 1024))
            .WithMetadata(new RequestFormLimitsAttribute { MultipartBodyLengthLimit = ProjectFileService.MaxCopyBytes + 1024 * 1024 });

        // The bytes. Outside content never renders on this origin: only PDFs and raster images are
        // served as themselves (with nosniff); anything else downloads.
        app.MapGet("/api/projects/{projectId:int}/files/{fileId:int}/content", (int projectId, int fileId, string? format, bool? download,
            HttpContext http, IProjectFileService files, CancellationToken ct) => Run(async () =>
            {
                var asPdf = string.Equals(format, "pdf", StringComparison.OrdinalIgnoreCase);
                if (!string.IsNullOrWhiteSpace(format) && !asPdf) throw new ValidationException($"Invalid format: {format}. Valid value: pdf.");
                var (content, name, mime) = await files.GetContentAsync(projectId, fileId, ct, asPdf);
                var type = asPdf ? "application/pdf" : (mime ?? "").ToLowerInvariant();
                var shown = download != true && (type == "application/pdf" || type is "image/png" or "image/jpeg" or "image/gif" or "image/webp" or "image/bmp");
                var disposition = new ContentDispositionHeaderValue(shown ? "inline" : "attachment");
                disposition.SetHttpFileName(name);
                http.Response.Headers.ContentDisposition = disposition.ToString();
                http.Response.Headers.XContentTypeOptions = "nosniff";
                return Results.Bytes(content, shown ? type : "application/octet-stream");
            }));

        return app;
    }

    private static string BaseUrl(HttpContext http) => $"{http.Request.Scheme}://{http.Request.Host}{http.Request.PathBase}";

    private static async Task<IResult> Callback(string? state, string? error, string? errorDescription, MailCredentialProtector protector,
        ILogger logger, Func<FileLocationOAuthState, Task> complete)
    {
        var parsed = protector.UnprotectState<FileLocationOAuthState>(state, ProjectFileService.StatePurpose);
        if (parsed is null)
            return Results.BadRequest(new { message = "The sign-in link expired or was changed. Start again from the Files view." });
        if (!string.IsNullOrWhiteSpace(error))
        {
            var reason = MicrosoftOAuthClient.FirstLine(errorDescription) is { } line ? $"{error} ({line})" : error;
            return Results.Redirect(GmailConnectionService.WithQuery(parsed.ReturnUrl, "filesError", reason));
        }
        try
        {
            await complete(parsed);
            return Results.Redirect(GmailConnectionService.WithQuery(parsed.ReturnUrl, "files", "connected"));
        }
        catch (Exception ex) when (ex is MailSyncException or GoogleOAuthException or MicrosoftOAuthException or GoogleDriveException
            or MicrosoftDriveException or HttpRequestException or ValidationException)
        {
            logger.LogWarning(ex, "[files] Sign-in for file location {LocationId} did not complete.", parsed.LocationId);
            return Results.Redirect(GmailConnectionService.WithQuery(parsed.ReturnUrl, "filesError", ex.Message));
        }
    }

    /// <summary>Maps the Files services' exceptions to the API's usual status codes and <c>{ message }</c> bodies.</summary>
    internal static async Task<IResult> Run(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (Exception ex) when (ex is ProjectNotFoundException or FileLocationNotFoundException or ProjectFileNotFoundException or TaskNotFoundException
            or MailMessageNotFoundException)
        {
            return Results.NotFound(new { message = ex.Message });
        }
        catch (ValidationException ex)
        {
            return Results.UnprocessableEntity(new { message = ex.Message });
        }
        catch (MailSyncException ex)
        {
            return Results.Conflict(new { message = ex.Message });
        }
        catch (Exception ex) when (ex is GoogleDriveException or MicrosoftDriveException or GoogleOAuthException or MicrosoftOAuthException
            or HttpRequestException)
        {
            return Results.Json(new { message = ex.Message }, statusCode: StatusCodes.Status502BadGateway);
        }
        catch (TaskCanceledException ex) when (ex.InnerException is TimeoutException)
        {
            // The HttpClient's timeout, not the caller's cancel.
            return Results.Json(new { message = "The cloud location did not answer in time. Try again, or save a smaller file." },
                statusCode: StatusCodes.Status504GatewayTimeout);
        }
    }
}
