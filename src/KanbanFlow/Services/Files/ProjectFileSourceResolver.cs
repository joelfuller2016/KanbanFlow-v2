namespace KanbanFlow.Services.Files;

/// <summary>
/// Files of a project's Files workspace (KF-41) for the file viewer (KF-42). The bytes come from the
/// workspace's content route: a saved copy, an email attachment, or the cloud file through a connected
/// location. A Google Doc, Sheet or Slides, or an Office file in SharePoint or OneDrive, opens as the
/// provider's PDF form. Like email attachments, a workspace file never opens as a page of this origin.
/// </summary>
public sealed class ProjectFileSourceResolver(IServiceScopeFactory scopes) : IFileSourceResolver
{
    public string Kind => FileSourceKinds.ProjectFile;

    public static string ContentUrl(int projectId, int fileId) => $"/api/projects/{projectId}/files/{fileId}/content";

    public async Task<ResolvedFile> ResolveAsync(FileViewerSource source, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.ProjectId is not int projectId || projectId <= 0 || source.Id is not int fileId || fileId <= 0)
            throw new ValidationException("A workspace file needs a positive projectId and file id.");
        await using var scope = scopes.CreateAsyncScope();
        ProjectFileViewerInfo info;
        try
        {
            info = await scope.ServiceProvider.GetRequiredService<IProjectFileService>().GetViewerInfoAsync(projectId, fileId, ct);
        }
        catch (Exception ex) when (ex is ProjectFileNotFoundException or ProjectNotFoundException)
        {
            throw new FileViewerSourceNotFoundException(ex.Message);
        }
        catch (Exception ex) when (ProjectFileService.IsCloudOutage(ex) || ex is GoogleDriveException or MicrosoftDriveException)
        {
            // The viewer shows a message for this, rather than ending the page's connection.
            throw new ValidationException($"The file's cloud location could not be reached just now: {ex.Message} Try again in a moment.");
        }
        if (!info.HasContent && !info.HasProviderPdf)
            throw new ValidationException($"'{info.FileName}' has no content KanbanFlow can open yet. Open it at its source, or connect a location and use Check.");
        var content = ContentUrl(projectId, fileId);
        return new ResolvedFile(
            new FileViewerSource(Kind, Id: fileId, ProjectId: projectId),
            info.FileName,
            info.ContentType,
            info.Size,
            content,
            content + "?download=true",
            null,
            $"/api/projects/{projectId}/files/{fileId}/pdf",
            info.LocalPath,
            info.PreviewUrl,
            info.HasProviderPdf ? content + "?format=pdf" : null);
    }
}
