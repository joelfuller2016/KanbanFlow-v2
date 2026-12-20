using KanbanFlow.Data;
using KanbanFlow.Services.ExternalSync;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Services.Files;

/// <summary>Task attachments and task folder files, stored under the attachment root.</summary>
public sealed class TaskAttachmentFileSourceResolver(IDbContextFactory<AppDbContext> dbFactory, TaskAttachmentStorage storage)
    : IFileSourceResolver
{
    public string Kind => FileSourceKinds.TaskAttachment;

    public async Task<ResolvedFile> ResolveAsync(FileViewerSource source, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.Id is not int id || id <= 0)
            throw new ValidationException("A task attachment needs a positive attachment id.");

        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var attachment = await db.TaskAttachments
            .AsNoTracking()
            .FirstOrDefaultAsync(a => a.Id == id, ct)
            .ConfigureAwait(false)
            ?? throw new FileViewerSourceNotFoundException($"Attachment {id} not found.");

        if (TaskResourceService.IsLinkAttachment(attachment))
            throw new ValidationException($"Attachment {id} is a web link, not a stored file; open its URL instead.");
        if (!storage.TryResolveExistingFile(attachment.RelativePath, out var fullPath))
            throw new FileViewerSourceNotFoundException($"Attachment file for {id} is missing from local storage.");

        var contentUrl = $"/api/attachments/{id}";
        return new ResolvedFile(
            new FileViewerSource(Kind, Id: id),
            attachment.FileName,
            attachment.ContentType,
            FileSourceSize.Of(fullPath, $"Attachment file for {id} is missing from local storage."),
            contentUrl,
            $"{contentUrl}?download=true",
            TaskAttachmentStorage.IsSafeInlineContentType(attachment.ContentType) ? contentUrl : null,
            $"{contentUrl}/pdf",
            fullPath);
    }
}

/// <summary>Uploaded project documentation assets (<c>projects/{id}/docs</c> in the attachment root).</summary>
public sealed class DocAssetFileSourceResolver(ProjectDocAssetStorage storage) : IFileSourceResolver
{
    public string Kind => FileSourceKinds.DocAsset;

    /// <summary>The same-origin URL that serves a docs asset in PDF form.</summary>
    public static string BuildPdfUrl(int projectId, string normalizedRelativePath) =>
        $"/api/projects/{projectId}/docs/asset-pdf/{EncodePath(normalizedRelativePath)}";

    public Task<ResolvedFile> ResolveAsync(FileViewerSource source, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.ProjectId is not int projectId || projectId <= 0)
            throw new ValidationException("A docs asset needs a positive projectId.");
        if (!ProjectDocAssetStorage.TryNormalizeRelativePath(source.Path, out var normalized, out var pathError))
            throw new ValidationException(pathError);
        if (!storage.TryResolveExistingFile(projectId, normalized, out var fullPath, out var contentType, out var downloadOnly))
            throw new FileViewerSourceNotFoundException($"Docs asset '{normalized}' is not among project {projectId}'s uploaded assets.");

        var url = ProjectDocAssetStorage.BuildAssetUrl(projectId, normalized);
        return Task.FromResult(new ResolvedFile(
            new FileViewerSource(Kind, ProjectId: projectId, Path: normalized),
            Path.GetFileName(normalized),
            contentType,
            FileSourceSize.Of(fullPath, $"Docs asset '{normalized}' is not among project {projectId}'s uploaded assets."),
            url,
            url,
            downloadOnly ? null : url,
            BuildPdfUrl(projectId, normalized),
            fullPath));
    }

    private static string EncodePath(string normalizedRelativePath) =>
        string.Join('/', normalizedRelativePath.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.EscapeDataString));
}

/// <summary>
/// Attachments of stored email (KF-38), kept under the mail folder. An attachment is outside
/// content, so it never opens as a page on this origin: no <see cref="ResolvedFile.OpenUrl"/>, and
/// the bytes come from the download route, or the inline route for raster images.
/// </summary>
public sealed class MailAttachmentFileSourceResolver(IDbContextFactory<AppDbContext> dbFactory, Mail.MailStorage storage) : IFileSourceResolver
{
    public string Kind => FileSourceKinds.MailAttachment;

    public static string PdfUrl(int attachmentId) => $"/api/mail/attachments/{attachmentId}/pdf";

    public async Task<ResolvedFile> ResolveAsync(FileViewerSource source, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.Id is not int id || id <= 0)
            throw new ValidationException("An email attachment needs a positive attachment id.");
        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var attachment = await db.MailAttachments.AsNoTracking().FirstOrDefaultAsync(a => a.Id == id, ct).ConfigureAwait(false)
            ?? throw new FileViewerSourceNotFoundException($"Email attachment {id} not found.");
        string fullPath;
        try
        {
            fullPath = storage.Resolve(attachment.StoredPath);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            // A blank stored path, or one outside the mail folder, names no file this server can show.
            throw new FileViewerSourceNotFoundException($"The file of email attachment {id} is missing from the mail folder.");
        }
        if (!File.Exists(fullPath)) throw new FileViewerSourceNotFoundException($"The file of email attachment {id} is missing from the mail folder.");
        var download = $"/api/mail/messages/{attachment.MailMessageId}/attachments/{id}";
        var contentType = string.IsNullOrWhiteSpace(attachment.ContentType) ? "application/octet-stream" : attachment.ContentType;
        var raster = contentType.ToLowerInvariant() is "image/png" or "image/jpeg" or "image/gif" or "image/webp" or "image/bmp";
        return new ResolvedFile(
            new FileViewerSource(Kind, Id: id),
            attachment.FileName,
            contentType,
            FileSourceSize.Of(fullPath, $"The file of email attachment {id} is missing from the mail folder."),
            raster ? download + "/inline" : download,
            download,
            null,
            PdfUrl(id),
            fullPath);
    }
}

internal static class FileSourceSize
{
    /// <summary>The file's length, or not-found when it disappeared after it was resolved.</summary>
    public static long Of(string fullPath, string notFoundMessage)
    {
        try
        {
            return new FileInfo(fullPath).Length;
        }
        catch (FileNotFoundException)
        {
            throw new FileViewerSourceNotFoundException(notFoundMessage);
        }
    }
}
