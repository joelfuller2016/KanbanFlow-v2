using System.ComponentModel;
using KanbanFlow.Services;
using KanbanFlow.Services.Files;
using KanbanFlow.Services.Mail;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace KanbanFlow.Mcp;

/// <summary>
/// Native MCP tools for the project Files workspace (KF-41). They call the same service as the REST
/// endpoints in <see cref="FileEndpoints"/>; the stdio wrapper forwards the same tool names here
/// (<c>scripts/project-file-tools.mjs</c>). Connecting a Google Drive, SharePoint or OneDrive location
/// is a browser sign-in, so each location carries the <c>connectUrl</c> a person opens.
/// </summary>
[McpServerToolType]
public static class ProjectFileMcpTools
{
    private const string DefaultActor = "mcp-agent";

    /// <summary>Largest file <see cref="UploadProjectFile"/> takes as base64.</summary>
    public const int MaxUploadBytes = 20 * 1024 * 1024;

    public sealed record ProjectFileTaskLink(int AttachmentId, int TaskId, string FileName, string ContentType, string? SourceUrl);

    [McpServerTool(Name = "list_file_locations")]
    [Description("List a project's file locations: host folders on the KanbanFlow server, Google Drive folders, and SharePoint or OneDrive folders. Each has its kind, name, whether it is connected, the account it signs in as, whether it is the default place to save, and connectUrl, the path a person opens in a browser to sign in to Google or Microsoft.")]
    public static Task<IReadOnlyList<FileLocationView>> ListFileLocations(IProjectFileService files,
        [Description("The project id (from list_projects).")] int projectId, CancellationToken cancellationToken = default) =>
        Run(() => files.ListLocationsAsync(projectId, cancellationToken));

    [McpServerTool(Name = "add_file_location")]
    [Description("Add a file location to a project. kind HostFolder: a folder on the KanbanFlow server, named by name. kind GoogleDrive: a Google Drive folder by its link or id in folder (My Drive when empty). kind SharePoint or OneDrive: a folder by its sharing link in folder (the person's OneDrive when empty). Cloud locations then need a browser sign-in at their connectUrl. The first location becomes the default unless makeDefault is false.")]
    public static Task<FileLocationView> AddFileLocation(IProjectFileService files, int projectId,
        [Description("HostFolder, GoogleDrive, SharePoint or OneDrive.")] string kind,
        [Description("The location's name; for a host folder, its folder name.")] string name,
        [Description("Google Drive: the folder link or id. SharePoint or OneDrive: the folder's sharing link.")] string? folder = null,
        bool? makeDefault = null, [Description("Who made the change, for the project history (default mcp-agent).")] string? actor = null, CancellationToken cancellationToken = default) =>
        Run(() => (kind ?? "").Trim().ToLowerInvariant() switch
        {
            "hostfolder" or "host" => files.AddHostFolderAsync(projectId, name, makeDefault, actor ?? DefaultActor, cancellationToken),
            "googledrive" or "google" => files.AddGoogleDriveAsync(projectId, name, folder, makeDefault, actor ?? DefaultActor, cancellationToken),
            "sharepoint" or "onedrive" or "microsoft" => files.AddMicrosoftAsync(projectId, name, folder, makeDefault, actor ?? DefaultActor, cancellationToken),
            _ => throw new ValidationException($"Invalid kind: {kind}. Valid values: HostFolder, GoogleDrive, SharePoint, OneDrive.")
        });

    [McpServerTool(Name = "update_file_location")]
    [Description("Rename a cloud file location or make a location the default place to save copies and uploads (makeDefault true), or stop it being the default (false). A host folder keeps its folder name.")]
    public static Task<FileLocationView> UpdateFileLocation(IProjectFileService files, int projectId, int locationId, string? name = null,
        bool? makeDefault = null, [Description("Who made the change, for the project history (default mcp-agent).")] string? actor = null, CancellationToken cancellationToken = default) =>
        Run(() => files.UpdateLocationAsync(projectId, locationId, name, makeDefault, actor ?? DefaultActor, cancellationToken));

    [McpServerTool(Name = "remove_file_location")]
    [Description("Remove a file location from a project. Copies saved there stay where they are; the files only stop pointing at them. An upload copied there from another location points at its first copy again; an upload kept only there leaves the list.")]
    public static Task<string> RemoveFileLocation(IProjectFileService files, int projectId, int locationId, [Description("Who made the change, for the project history (default mcp-agent).")] string? actor = null,
        CancellationToken cancellationToken = default) =>
        Run(async () =>
        {
            await files.RemoveLocationAsync(projectId, locationId, actor ?? DefaultActor, cancellationToken);
            return $"File location {locationId} removed from project {projectId}.";
        });

    [McpServerTool(Name = "browse_file_location")]
    [Description("List the folders and files in a file location, folders first. folder is a reference from an earlier listing (a subfolder path for a host folder, an item id for Google Drive, SharePoint or OneDrive); leave it empty for the location's own folder.")]
    public static Task<IReadOnlyList<FileLocationItem>> BrowseFileLocation(IProjectFileService files, int projectId, int locationId,
        string? folder = null, CancellationToken cancellationToken = default) =>
        Run(() => files.BrowseAsync(projectId, locationId, folder, cancellationToken));

    [McpServerTool(Name = "list_project_files")]
    [Description("List the files in a project's Files workspace, newest first: email attachments, Google Drive and Microsoft file links found in the project's mail or tasks, uploads and added web links. Each has its source (MailAttachment, GoogleLink, MicrosoftLink, WebLink, Upload), the email it came from, who shared it and when, its saved copy and location, and access (Available, NoAccess, Missing, Unknown). Filter by source and by query text in the title or sharer.")]
    public static Task<IReadOnlyList<ProjectFileView>> ListProjectFiles(IProjectFileService files, int projectId,
        [Description("MailAttachment, GoogleLink, MicrosoftLink, WebLink or Upload.")] string? source = null,
        [Description("Text to find in the title or who shared it.")] string? query = null, CancellationToken cancellationToken = default) =>
        Run(() => files.ListFilesAsync(projectId, source, query, cancellationToken));

    [McpServerTool(Name = "get_project_file")]
    [Description("Get one file of a project's Files workspace.")]
    public static Task<ProjectFileView> GetProjectFile(IProjectFileService files, int projectId, int fileId, CancellationToken cancellationToken = default) =>
        Run(() => files.GetFileAsync(projectId, fileId, cancellationToken));

    [McpServerTool(Name = "gather_project_files")]
    [Description("Collect every attachment and Google or Microsoft file link in the project's mail, and the Google or Microsoft links on its tasks, into the Files workspace. A file shared twice is listed once, and running it again adds only what is new. New links are checked when a cloud location is connected.")]
    public static Task<FileGatherResult> GatherProjectFiles(IProjectFileService files, int projectId, CancellationToken cancellationToken = default) =>
        Run(() => files.GatherAsync(projectId, cancellationToken));

    [McpServerTool(Name = "refresh_project_files")]
    [Description("Check files' names, types and access again: one file (fileId), or every file of the project when fileId is empty. Cloud files are checked through a connected location of the project.")]
    public static Task<object> RefreshProjectFiles(IProjectFileService files, int projectId, int? fileId = null, CancellationToken cancellationToken = default) =>
        Run(async () => fileId is int id ? (object)await files.RefreshAsync(projectId, id, cancellationToken) : await files.RefreshAllAsync(projectId, cancellationToken));

    [McpServerTool(Name = "add_project_file_link")]
    [Description("Add a link to a file or folder to the project's Files workspace by hand. A Google Drive or Docs link, or a SharePoint or OneDrive link, is recognized as one; any other https link is kept as a web link.")]
    public static Task<ProjectFileView> AddProjectFileLink(IProjectFileService files, int projectId, string url, string? title = null,
        string? actor = null, CancellationToken cancellationToken = default) =>
        Run(() => files.AddLinkAsync(projectId, url, title, actor ?? DefaultActor, cancellationToken));

    [McpServerTool(Name = "save_project_file_copy")]
    [Description("Save a copy of a workspace file into a file location (the project's default when locationId is empty). Google Docs, Sheets and Slides are exported to Word, Excel or PowerPoint, or to PDF with format pdf; an Office file in SharePoint or OneDrive can be saved as PDF the same way. Any other file, an upload included, is copied as it is.")]
    public static Task<ProjectFileView> SaveProjectFileCopy(IProjectFileService files, int projectId, int fileId, int? locationId = null,
        [Description("office (default) or pdf.")] string? format = null, [Description("Who made the change, for the project history (default mcp-agent).")] string? actor = null, CancellationToken cancellationToken = default) =>
        Run(() => files.SaveCopyAsync(projectId, fileId, locationId, format, actor ?? DefaultActor, cancellationToken));

    [McpServerTool(Name = "upload_project_file")]
    [Description("Upload a new file into a file location of the project (the default when locationId is empty). The content is base64, at most 20 MB here; larger files go through the REST upload or the Files view.")]
    public static Task<ProjectFileView> UploadProjectFile(IProjectFileService files, int projectId, string fileName,
        [Description("The file's bytes as base64.")] string contentBase64, string? contentType = null, int? locationId = null, string? actor = null,
        CancellationToken cancellationToken = default) =>
        Run(async () =>
        {
            byte[] bytes;
            try
            {
                bytes = Convert.FromBase64String(contentBase64 ?? "");
            }
            catch (FormatException)
            {
                throw new ValidationException("contentBase64 is not valid base64.");
            }
            if (bytes.Length > MaxUploadBytes) throw new ValidationException($"A file uploaded over MCP is at most {MaxUploadBytes / (1024 * 1024)} MB.");
            await using var stream = new MemoryStream(bytes, writable: false);
            return await files.UploadAsync(projectId, locationId, fileName, contentType, stream, actor ?? DefaultActor, cancellationToken);
        });

    [McpServerTool(Name = "link_project_file_to_task")]
    [Description("Put a workspace file in a task's folder: a cloud or web file as a link, any other file as a stored attachment (at most 25 MB).")]
    public static Task<ProjectFileTaskLink> LinkProjectFileToTask(IProjectFileService files, int projectId, int fileId, int taskId,
        string? actor = null, CancellationToken cancellationToken = default) =>
        Run(async () =>
        {
            var attachment = await files.LinkToTaskAsync(projectId, fileId, taskId, actor ?? DefaultActor, cancellationToken);
            return new ProjectFileTaskLink(attachment.Id, attachment.TaskItemId, attachment.FileName, attachment.ContentType,
                string.IsNullOrEmpty(attachment.SourceUrl) ? null : attachment.SourceUrl);
        });

    private static async Task<T> Run<T>(Func<Task<T>> action)
    {
        try
        {
            return await action();
        }
        catch (Exception ex) when (ex is ProjectNotFoundException or FileLocationNotFoundException or ProjectFileNotFoundException or TaskNotFoundException
            or MailMessageNotFoundException or ValidationException or MailSyncException or GoogleDriveException or MicrosoftDriveException
            or GoogleOAuthException or MicrosoftOAuthException or HttpRequestException)
        {
            throw new McpException(ex.Message);
        }
        catch (TaskCanceledException ex) when (ex.InnerException is TimeoutException)
        {
            throw new McpException("The cloud location did not answer in time. Try again, or save a smaller file.");
        }
    }
}
