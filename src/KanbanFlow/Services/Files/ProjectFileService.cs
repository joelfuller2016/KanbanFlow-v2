using KanbanFlow.Data;
using KanbanFlow.Models;
using KanbanFlow.Models.Files;
using KanbanFlow.Models.Mail;
using KanbanFlow.Services.Mail;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Services.Files;

public sealed record FileLocationView(int Id, int ProjectId, string Kind, string Name, string RootReference, string? WebUrl, string? AccountAddress,
    bool Connected, string? ConnectUrl, bool IsDefault, string? LastError, DateTime CreatedAt, DateTime UpdatedAt);

public sealed record ProjectFileView(int Id, int ProjectId, string Title, string? MimeType, long? Size, string SourceKind, string SourceReference,
    string? SourceUrl, int? MailMessageId, string? MailSubject, string? SharedByName, string? SharedByAddress, DateTime? SharedAt, int? FileLocationId,
    string? FileLocationName, string? StoredReference, string? StoredUrl, string Access, string? AccessDetail, DateTime? LastCheckedAt, bool IsFolder,
    bool HasContent, string ContentUrl, DateTime CreatedAt);

public sealed record FileGatherResult(int ProjectId, int EmailsScanned, int TaskLinksScanned, int Added, int AlreadyListed, int Checked);

public sealed record FileRefreshResult(int ProjectId, int Checked, int Available, int NoAccess, int Missing, int Unknown);

public sealed record FileLocationOAuthState(int LocationId, string ReturnUrl, string RedirectUri, string Nonce, string? CodeVerifier = null);

/// <summary>What the file viewer (KF-42) needs to open a workspace file.</summary>
public sealed record ProjectFileViewerInfo(int ProjectId, int FileId, string FileName, string ContentType, long Size, string? LocalPath,
    bool HasContent, bool HasProviderPdf, string? PreviewUrl);

public sealed class FileLocationNotFoundException(int projectId, int locationId)
    : Exception($"File location {locationId} not found on project {projectId}.");

public sealed class ProjectFileNotFoundException(int projectId, int fileId) : Exception($"File {fileId} not found on project {projectId}.");

public interface IProjectFileService
{
    Task<IReadOnlyList<FileLocationView>> ListLocationsAsync(int projectId, CancellationToken ct = default);

    /// <summary>Adds a folder on the KanbanFlow host, kept with the other stored files beside the database.</summary>
    Task<FileLocationView> AddHostFolderAsync(int projectId, string? name, bool? makeDefault, string? actor = null, CancellationToken ct = default);

    /// <summary>Adds a Google Drive folder by its link or id (My Drive when none is given); connect it to Google before use.</summary>
    Task<FileLocationView> AddGoogleDriveAsync(int projectId, string? name, string? folderUrlOrId, bool? makeDefault, string? actor = null,
        CancellationToken ct = default);

    /// <summary>
    /// Adds a SharePoint or OneDrive folder by its link (the signed-in person's OneDrive when none is
    /// given). The folder is found when the location connects to Microsoft.
    /// </summary>
    Task<FileLocationView> AddMicrosoftAsync(int projectId, string? name, string? folderUrl, bool? makeDefault, string? actor = null,
        CancellationToken ct = default);

    Task<FileLocationView> UpdateLocationAsync(int projectId, int locationId, string? name, bool? makeDefault, string? actor = null,
        CancellationToken ct = default);

    /// <summary>
    /// Removes a location. Copies saved there stay where they are; the files only stop pointing at them.
    /// An upload copied there from another location points at its first copy again; an upload kept only
    /// there leaves the list.
    /// </summary>
    Task RemoveLocationAsync(int projectId, int locationId, string? actor = null, CancellationToken ct = default);

    Task<string> BeginGoogleConnectAsync(int projectId, int locationId, string? returnUrl, string requestBaseUrl, CancellationToken ct = default);
    Task CompleteGoogleConnectAsync(FileLocationOAuthState state, string code, CancellationToken ct = default);
    Task<string> BeginMicrosoftConnectAsync(int projectId, int locationId, string? returnUrl, string requestBaseUrl, CancellationToken ct = default);
    Task CompleteMicrosoftConnectAsync(FileLocationOAuthState state, string code, CancellationToken ct = default);
    Task<IReadOnlyList<FileLocationItem>> BrowseAsync(int projectId, int locationId, string? folder, CancellationToken ct = default);

    Task<IReadOnlyList<ProjectFileView>> ListFilesAsync(int projectId, string? source, string? query, CancellationToken ct = default);
    Task<ProjectFileView> GetFileAsync(int projectId, int fileId, CancellationToken ct = default);

    /// <summary>
    /// Collects every attachment and Google or Microsoft file link in the project's mail, and the Google
    /// or Microsoft links on its tasks. A file shared twice is listed once; running it again adds only
    /// what is new. New Google links are checked when a connected Google Drive location exists.
    /// </summary>
    Task<FileGatherResult> GatherAsync(int projectId, CancellationToken ct = default);

    /// <summary>Adds a link to a file or folder by hand; a Google or Microsoft link is recognized as one.</summary>
    Task<ProjectFileView> AddLinkAsync(int projectId, string? url, string? title, string? actor, CancellationToken ct = default);

    /// <summary>Checks a file's name, type and access again: through a connected location for cloud files, on disk otherwise.</summary>
    Task<ProjectFileView> RefreshAsync(int projectId, int fileId, CancellationToken ct = default);

    Task<FileRefreshResult> RefreshAllAsync(int projectId, CancellationToken ct = default);

    /// <summary>
    /// Saves a copy of the file in a location (the default one when none is given). Google Docs, Sheets
    /// and Slides are exported to Word, Excel or PowerPoint, or to PDF when <paramref name="format"/> is
    /// <c>pdf</c>; an Office file in SharePoint or OneDrive can be saved as PDF too. Any other file is copied
    /// as it is, an upload from its saved copy.
    /// </summary>
    Task<ProjectFileView> SaveCopyAsync(int projectId, int fileId, int? locationId, string? format, string? actor = null,
        CancellationToken ct = default);

    Task<ProjectFileView> UploadAsync(int projectId, int? locationId, string fileName, string? contentType, Stream content, string? actor,
        CancellationToken ct = default);

    /// <summary>
    /// The file's bytes: the saved copy, the email attachment, or the cloud file through a connected
    /// location. With <paramref name="asPdf"/>, the provider's PDF form: a Google Doc, Sheet or Slides
    /// exported, or an Office file converted by Microsoft; a PDF is itself.
    /// </summary>
    Task<(byte[] Content, string FileName, string MimeType)> GetContentAsync(int projectId, int fileId, CancellationToken ct = default, bool asPdf = false);

    /// <summary>What the file viewer needs: the name and type, where the bytes are, and the provider's PDF form or preview.</summary>
    Task<ProjectFileViewerInfo> GetViewerInfoAsync(int projectId, int fileId, CancellationToken ct = default);

    /// <summary>Puts the file in a task's folder: a cloud file as a web link, any other file as a stored attachment.</summary>
    Task<TaskAttachment> LinkToTaskAsync(int projectId, int fileId, int taskId, string? actor, CancellationToken ct = default);
}

/// <summary>The project Files workspace (KF-41).</summary>
/// <remarks>
/// A file a person adds, uploads, copies or removes with a location goes through the audited save, so
/// each change is in the project's history with who made it. Gathering and checks only list what the
/// project's mail and the providers already hold, and use a plain save, as mail sync does. File
/// locations hold a protected sign-in, so, like mail accounts, each of their changes adds an event
/// through <see cref="FileLocationAudit"/>, never with the sign-in. What a file changes on a task goes
/// through <see cref="ITaskResourceService"/>.
/// </remarks>
public sealed class ProjectFileService(
    IDbContextFactory<AppDbContext> dbFactory,
    ProjectFileStorage storage,
    MailStorage mailStorage,
    IMailQueryService mail,
    ITaskResourceService taskResources,
    GoogleOAuthClient googleOAuth,
    GoogleMailOptions googleOptions,
    MicrosoftOAuthClient microsoftOAuth,
    MicrosoftMailOptions microsoftOptions,
    MailCredentialProtector protector,
    IHttpClientFactory httpFactory,
    TimeProvider time) : IProjectFileService
{
    public const string GoogleCallbackPath = "/api/files/oauth/google/callback";
    public const string MicrosoftCallbackPath = "/api/files/oauth/microsoft/callback";

    /// <summary>A Microsoft location's reference until it connects and its folder is found.</summary>
    public const string PendingReference = "pending";
    public const string StatePurpose = "KanbanFlow.Files.OAuthState.v1";

    /// <summary>Largest file saved as a copy or uploaded (task attachments stay at 25 MB).</summary>
    public const long MaxCopyBytes = 100L * 1024 * 1024;

    /// <summary>At most this many new Google or Microsoft links are checked at the end of one gathering.</summary>
    public const int MaxChecksPerGather = 25;

    private const string AttachmentPrefix = "sha256:";

    /// <summary>Marks the error raised when a provider no longer accepts a location's sign-in, so another connected account is tried.</summary>
    private const string SignInRejected = "KanbanFlow.Files.SignInRejected";

    /// <summary>The HttpClient of the Drive and SharePoint calls: its timeout leaves time for a copy of up to 100 MB.</summary>
    public const string HttpClientName = "kanbanflow-files";

    /// <summary>The first wait before Google Drive is asked again after a rate limit or a 5xx; each retry doubles it.</summary>
    internal TimeSpan DriveRetryBase { get; set; } = TimeSpan.FromSeconds(1);

    public async Task<IReadOnlyList<FileLocationView>> ListLocationsAsync(int projectId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await EnsureProjectAsync(db, projectId, ct);
        return (await db.ProjectFileLocations.AsNoTracking().Where(l => l.ProjectId == projectId)
            .OrderByDescending(l => l.IsDefault).ThenBy(l => l.Name).ToListAsync(ct)).Select(ToView).ToList();
    }

    public async Task<FileLocationView> AddHostFolderAsync(int projectId, string? name, bool? makeDefault, string? actor = null,
        CancellationToken ct = default)
    {
        var folder = ProjectFileStorage.SafeFolderName(name);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await EnsureProjectAsync(db, projectId, ct);
        if (await db.ProjectFileLocations.AnyAsync(l => l.ProjectId == projectId && l.Kind == FileLocationKind.HostFolder && l.RootReference == folder, ct))
            throw new ValidationException($"This project already has a host folder named {folder}.");
        Directory.CreateDirectory(storage.LocationFolder(projectId, folder));
        return await AddAsync(db, new ProjectFileLocation
        {
            ProjectId = projectId, Kind = FileLocationKind.HostFolder, Name = folder, RootReference = folder
        }, makeDefault, actor, ct);
    }

    public async Task<FileLocationView> AddGoogleDriveAsync(int projectId, string? name, string? folderUrlOrId, bool? makeDefault,
        string? actor = null, CancellationToken ct = default)
    {
        var trimmed = CleanName(name);
        var folderId = GoogleFolderId(folderUrlOrId);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await EnsureProjectAsync(db, projectId, ct);
        return await AddAsync(db, new ProjectFileLocation
        {
            ProjectId = projectId,
            Kind = FileLocationKind.GoogleDrive,
            Name = trimmed,
            RootReference = folderId,
            WebUrl = folderId == "root" ? "https://drive.google.com/drive/my-drive" : $"https://drive.google.com/drive/folders/{folderId}"
        }, makeDefault, actor, ct);
    }

    public async Task<FileLocationView> AddMicrosoftAsync(int projectId, string? name, string? folderUrl, bool? makeDefault, string? actor = null,
        CancellationToken ct = default)
    {
        var trimmed = CleanName(name);
        string? url = null;
        var kind = FileLocationKind.OneDrive;
        if (!string.IsNullOrWhiteSpace(folderUrl))
        {
            url = folderUrl.Trim();
            if (FileLinkFinder.Classify(url) is not { Kind: ProjectFileSource.MicrosoftLink })
                throw new ValidationException("That is not a SharePoint or OneDrive link.");
            var host = new Uri(url).Host.ToLowerInvariant();
            if (host.EndsWith(".sharepoint.com", StringComparison.Ordinal) && !host.EndsWith("-my.sharepoint.com", StringComparison.Ordinal))
                kind = FileLocationKind.SharePoint;
        }
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await EnsureProjectAsync(db, projectId, ct);
        return await AddAsync(db, new ProjectFileLocation
        {
            ProjectId = projectId, Kind = kind, Name = trimmed, RootReference = PendingReference, WebUrl = url
        }, makeDefault, actor, ct);
    }

    public async Task<FileLocationView> UpdateLocationAsync(int projectId, int locationId, string? name, bool? makeDefault, string? actor = null,
        CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var location = await FindLocationAsync(db, projectId, locationId, ct);
        var before = FileLocationAudit.Snapshot(location);
        // A host folder's name is its folder on disk, so it keeps it; the other kinds can be renamed.
        if (!string.IsNullOrWhiteSpace(name) && location.Kind != FileLocationKind.HostFolder) location.Name = CleanName(name);
        else if (!string.IsNullOrWhiteSpace(name) && CleanName(name) != location.Name)
            throw new ValidationException("A host folder keeps its folder name. Add a new host folder to use another name.");
        if (makeDefault == true) await MakeDefaultAsync(db, location, actor, ct);
        else if (makeDefault == false) location.IsDefault = false;
        if (FileLocationAudit.Changed(before, location))
        {
            location.UpdatedAt = time.GetUtcNow().UtcDateTime;
            FileLocationAudit.Record(db, location, "ProjectFileLocationUpdated", before, actor, $"File location '{location.Name}' updated");
        }
        await db.SaveChangesAsync(ct);
        return ToView(location);
    }

    public async Task RemoveLocationAsync(int projectId, int locationId, string? actor = null, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var location = await FindLocationAsync(db, projectId, locationId, ct);
        var before = FileLocationAudit.Snapshot(location);
        var others = (await db.ProjectFileLocations.AsNoTracking().Where(l => l.ProjectId == projectId && l.Id != locationId)
            .Select(l => l.Id).ToListAsync(ct)).ToHashSet();
        var now = time.GetUtcNow().UtcDateTime;
        int pointedBack = 0, unlinked = 0, removed = 0;
        foreach (var file in await db.ProjectFiles.Where(f => f.FileLocationId == locationId).ToListAsync(ct))
        {
            if (file.SourceKind == ProjectFileSource.Upload)
            {
                // An upload copied here points at its first copy again while that location is there; an upload
                // kept only here leaves the list. The copies themselves stay on disk or in the cloud.
                if (UploadOrigin(file.SourceReference) is { } origin && origin.LocationId != locationId && others.Contains(origin.LocationId))
                {
                    file.FileLocationId = origin.LocationId;
                    file.StoredReference = origin.Reference;
                    file.StoredUrl = file.SourceUrl;
                    file.StoredName = file.Title;
                    file.StoredMimeType = file.MimeType;
                    file.StoredSize = file.Size;
                    file.UpdatedAt = now;
                    pointedBack++;
                }
                else
                {
                    db.ProjectFiles.Remove(file);
                    removed++;
                }
                continue;
            }
            file.FileLocationId = null;
            file.StoredReference = null;
            file.StoredUrl = null;
            file.StoredName = null;
            file.StoredMimeType = null;
            file.StoredSize = null;
            file.UpdatedAt = now;
            unlinked++;
        }
        db.ProjectFileLocations.Remove(location);
        FileLocationAudit.Record(db, location, "ProjectFileLocationDeleted", before, actor,
            $"File location '{location.Name}' removed: {unlinked} file(s) no longer point at copies there, {pointedBack} upload(s) point at their first copy, "
            + $"{removed} upload(s) kept only there left the list", removed: true);
        await db.SaveChangesWithAuditAsync(Actor(actor), ct);
    }

    public async Task<string> BeginGoogleConnectAsync(int projectId, int locationId, string? returnUrl, string requestBaseUrl, CancellationToken ct = default)
    {
        if (!googleOptions.IsConfigured)
            throw new MailSyncException($"Google sign-in is not set up on this server. Set {GoogleMailOptions.ClientIdVariable} and {GoogleMailOptions.ClientSecretVariable}, then restart KanbanFlow.");
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var location = await FindLocationAsync(db, projectId, locationId, ct);
        if (location.Kind != FileLocationKind.GoogleDrive) throw new ValidationException($"{location.Name} is not a Google Drive location.");
        var redirectUri = (googleOptions.PublicBaseUrl ?? requestBaseUrl.TrimEnd('/')) + GoogleCallbackPath;
        var state = protector.ProtectState(new FileLocationOAuthState(location.Id, GmailConnectionService.SafeReturnUrl(returnUrl), redirectUri,
            Guid.NewGuid().ToString("N")), StatePurpose);
        return googleOAuth.BuildAuthorizationUrl(redirectUri, state, location.AccountAddress, GoogleDriveClient.Scope);
    }

    public async Task CompleteGoogleConnectAsync(FileLocationOAuthState state, string code, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (string.IsNullOrWhiteSpace(code)) throw new MailSyncException("Google did not return a sign-in code.");
        var tokens = await googleOAuth.ExchangeCodeAsync(code, state.RedirectUri, ct);
        if (string.IsNullOrWhiteSpace(tokens.RefreshToken))
            throw new MailSyncException("Google did not return a lasting sign-in. Remove KanbanFlow's access in your Google account settings and connect again.");
        var drive = new GoogleDriveClient(httpFactory.CreateClient(HttpClientName), (_, _) => Task.FromResult(tokens.AccessToken));
        var email = await drive.GetUserEmailAsync(ct);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var location = await db.ProjectFileLocations.FirstOrDefaultAsync(l => l.Id == state.LocationId, ct)
            ?? throw new MailSyncException("That file location no longer exists.");
        var before = FileLocationAudit.Snapshot(location);
        if (location.RootReference != "root")
        {
            // The account that signed in must reach the folder.
            var folder = await drive.GetItemAsync(location.RootReference, ct);
            if (!folder.IsFolder) throw new MailSyncException($"'{folder.Name}' is a file, not a folder.");
            location.WebUrl = folder.WebViewLink ?? location.WebUrl;
        }
        location.ProtectedCredential = protector.ProtectCredential(new StoredMailCredential(tokens.RefreshToken, tokens.Scope, time.GetUtcNow().UtcDateTime));
        location.AccountAddress = email.ToLowerInvariant();
        location.LastError = null;
        location.UpdatedAt = time.GetUtcNow().UtcDateTime;
        FileLocationAudit.Record(db, location, "ProjectFileLocationConnected", before, "Google sign-in",
            $"File location '{location.Name}' connected to Google as {location.AccountAddress}");
        await db.SaveChangesAsync(ct);
    }

    public async Task<string> BeginMicrosoftConnectAsync(int projectId, int locationId, string? returnUrl, string requestBaseUrl, CancellationToken ct = default)
    {
        if (!microsoftOptions.IsConfigured)
            throw new MailSyncException($"Microsoft sign-in is not set up on this server. Set {MicrosoftMailOptions.ClientIdVariable} and {MicrosoftMailOptions.ClientSecretVariable}, then restart KanbanFlow.");
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var location = await FindLocationAsync(db, projectId, locationId, ct);
        if (!IsMicrosoft(location)) throw new ValidationException($"{location.Name} is not a SharePoint or OneDrive location.");
        var redirectUri = (microsoftOptions.PublicBaseUrl ?? requestBaseUrl.TrimEnd('/')) + MicrosoftCallbackPath;
        MicrosoftConnectionService.RequireAllowedRedirect(redirectUri);
        var verifier = MicrosoftOAuthClient.CreateCodeVerifier();
        var state = protector.ProtectState(new FileLocationOAuthState(location.Id, GmailConnectionService.SafeReturnUrl(returnUrl), redirectUri,
            Guid.NewGuid().ToString("N"), verifier), StatePurpose);
        return microsoftOAuth.BuildAuthorizationUrl(redirectUri, state, location.AccountAddress, MicrosoftOAuthClient.CodeChallenge(verifier),
            MicrosoftDriveClient.Scopes);
    }

    public async Task CompleteMicrosoftConnectAsync(FileLocationOAuthState state, string code, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (string.IsNullOrWhiteSpace(code)) throw new MailSyncException("Microsoft did not return a sign-in code.");
        if (string.IsNullOrEmpty(state.CodeVerifier) || !state.RedirectUri.EndsWith(MicrosoftCallbackPath, StringComparison.Ordinal))
            throw new MailSyncException("This sign-in did not start as a Microsoft file location sign-in. Start again from the Files view.");
        // The token request names the scopes the sign-in asked for: the file scopes, not the mail ones.
        var tokens = await microsoftOAuth.ExchangeCodeAsync(code, state.RedirectUri, state.CodeVerifier, ct, MicrosoftDriveClient.Scopes);
        if (string.IsNullOrWhiteSpace(tokens.RefreshToken))
            throw new MailSyncException("Microsoft did not return a lasting sign-in. Connect again and accept every permission KanbanFlow asks for.");
        if (!Uri.UnescapeDataString(tokens.Scope ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Any(s => s.EndsWith("Files.ReadWrite.All", StringComparison.OrdinalIgnoreCase)))
            throw new MailSyncException("Microsoft did not grant permission to read and save files (Files.ReadWrite.All). Connect again and accept it, or ask your administrator to allow KanbanFlow.");
        var signIn = MicrosoftOAuthClient.ReadSignIn(tokens.IdToken);
        if (signIn?.Audience is { } audience && !string.Equals(audience, microsoftOptions.ClientId, StringComparison.OrdinalIgnoreCase))
            throw new MailSyncException("Microsoft returned a sign-in made for another application. Start again from the Files view.");
        var drive = new MicrosoftDriveClient(httpFactory.CreateClient(HttpClientName), (_, _) => Task.FromResult(tokens.AccessToken));
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var location = await db.ProjectFileLocations.FirstOrDefaultAsync(l => l.Id == state.LocationId, ct)
            ?? throw new MailSyncException("That file location no longer exists.");
        var before = FileLocationAudit.Snapshot(location);
        // A reconnect keeps the folder it found before; a first connect finds it from the link, or uses the person's OneDrive.
        MicrosoftDriveItem folder;
        if (location.RootReference != PendingReference && location.RootReference.Contains('/'))
        {
            var parts = location.RootReference.Split('/', 2);
            folder = await drive.GetItemAsync(parts[0], parts[1], ct);
        }
        else if (!string.IsNullOrWhiteSpace(location.WebUrl))
        {
            folder = await drive.ResolveShareAsync(location.WebUrl, ct);
        }
        else
        {
            folder = await drive.GetMyDriveRootAsync(ct);
        }
        if (!folder.IsFolder) throw new MailSyncException($"'{folder.Name}' is a file, not a folder.");
        var now = time.GetUtcNow().UtcDateTime;
        location.RootReference = folder.Reference;
        if (folder.DriveType is { } driveType)
            location.Kind = driveType == "documentLibrary" ? FileLocationKind.SharePoint : FileLocationKind.OneDrive;
        location.WebUrl = folder.WebUrl ?? location.WebUrl;
        location.ProtectedCredential = protector.ProtectCredential(new StoredMailCredential(tokens.RefreshToken, tokens.Scope, now));
        location.AccountAddress = signIn?.Email ?? signIn?.PreferredUsername;
        location.LastError = null;
        location.UpdatedAt = now;
        FileLocationAudit.Record(db, location, "ProjectFileLocationConnected", before, "Microsoft sign-in",
            $"File location '{location.Name}' connected to Microsoft" + (location.AccountAddress is { } who ? $" as {who}" : ""));
        await db.SaveChangesAsync(ct);
    }

    public async Task<IReadOnlyList<FileLocationItem>> BrowseAsync(int projectId, int locationId, string? folder, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var location = await FindLocationAsync(db, projectId, locationId, ct);
        if (location.Kind == FileLocationKind.HostFolder) return storage.List(projectId, location.RootReference, folder);
        if (IsMicrosoft(location))
        {
            var (driveId, rootId) = MicrosoftRoot(location);
            var children = await MicrosoftDriveFor(location).ListChildrenAsync(driveId, string.IsNullOrWhiteSpace(folder) ? rootId : folder.Trim(), ct);
            return children.Select(i => new FileLocationItem(i.Name, i.Id, i.IsFolder, i.Size, i.MimeType, i.ModifiedAt, i.WebUrl)).ToList();
        }
        var items = await DriveFor(location).ListChildrenAsync(string.IsNullOrWhiteSpace(folder) ? location.RootReference : folder.Trim(), ct);
        return items.Select(i => new FileLocationItem(i.Name, i.Id, i.IsFolder, i.Size, i.MimeType, i.ModifiedAt, i.WebViewLink)).ToList();
    }

    public async Task<IReadOnlyList<ProjectFileView>> ListFilesAsync(int projectId, string? source, string? query, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await EnsureProjectAsync(db, projectId, ct);
        var files = db.ProjectFiles.AsNoTracking().Where(f => f.ProjectId == projectId);
        if (!string.IsNullOrWhiteSpace(source))
        {
            if (!EnumParse.TryParseDefined<ProjectFileSource>(source.Trim(), out var kind))
                throw new ValidationException($"Invalid source: {source}. Valid values: {string.Join(", ", Enum.GetNames<ProjectFileSource>())}.");
            files = files.Where(f => f.SourceKind == kind);
        }
        if (!string.IsNullOrWhiteSpace(query))
        {
            var term = query.Trim().ToLower();
            files = files.Where(f => f.Title.ToLower().Contains(term)
                || (f.SharedByName != null && f.SharedByName.ToLower().Contains(term))
                || (f.SharedByAddress != null && f.SharedByAddress.ToLower().Contains(term)));
        }
        // Every matching file: the list, its count and the MCP answer never leave older files out.
        var rows = await files.OrderByDescending(f => f.SharedAt ?? f.CreatedAt).ThenByDescending(f => f.Id).ToListAsync(ct);
        return await ToViewsAsync(db, rows, ct);
    }

    public async Task<ProjectFileView> GetFileAsync(int projectId, int fileId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var file = await FindFileAsync(db, projectId, fileId, ct, tracked: false);
        return (await ToViewsAsync(db, [file], ct))[0];
    }

    public async Task<FileGatherResult> GatherAsync(int projectId, CancellationToken ct = default)
    {
        await using (var check = await dbFactory.CreateDbContextAsync(ct))
            await EnsureProjectAsync(check, projectId, ct);
        var added = new List<ProjectFile>();
        var already = 0;
        // Oldest first, so a file shared again later keeps the email and person that first shared it.
        var ids = new List<(int Id, DateTime SentAt)>();
        string? cursor = null;
        do
        {
            var page = await mail.ListProjectMessagesAsync(projectId, new MailMessageQuery(Limit: 200, Cursor: cursor), ct);
            cursor = page.NextCursor;
            ids.AddRange(page.Items.Select(m => (m.Id, m.SentAt)));
        } while (cursor is not null);
        foreach (var (id, _) in ids.OrderBy(m => m.SentAt).ThenBy(m => m.Id))
        {
            var (fresh, known) = await GatherMessageAsync(projectId, await mail.GetMessageAsync(id, ct, projectId), ct);
            added.AddRange(fresh);
            already += known;
        }
        var scanned = ids.Count;

        var (taskLinks, fromTasks, knownFromTasks) = await GatherTaskLinksAsync(projectId, ct);
        added.AddRange(fromTasks);
        already += knownFromTasks;

        var checkedCount = 0;
        bool googleConnected, microsoftConnected;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            googleConnected = (await ConnectedGoogleLocationsAsync(db, projectId, ct)).Count > 0;
            microsoftConnected = (await ConnectedMicrosoftLocationsAsync(db, projectId, ct)).Count > 0;
        }
        var toCheck = added.Where(f => (f.SourceKind == ProjectFileSource.GoogleLink && googleConnected)
            || (f.SourceKind == ProjectFileSource.MicrosoftLink && microsoftConnected)).Take(MaxChecksPerGather);
        foreach (var file in toCheck)
        {
            await RefreshAsync(projectId, file.Id, ct);
            checkedCount++;
        }
        return new FileGatherResult(projectId, scanned, taskLinks, added.Count, already, checkedCount);
    }

    private async Task<(List<ProjectFile> Added, int Known)> GatherMessageAsync(int projectId, MailMessageDetail detail, CancellationToken ct)
    {
        var summary = detail.Summary;
        var sharedByName = summary.ActorName ?? summary.From?.Name;
        var sharedByAddress = summary.ActorAddress ?? summary.From?.Address;
        var candidates = new List<ProjectFile>();
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var attachments = await db.MailAttachments.AsNoTracking().Where(a => a.MailMessageId == summary.Id && !a.IsInline).OrderBy(a => a.Id)
            .ToListAsync(ct);
        foreach (var attachment in attachments)
        {
            candidates.Add(new ProjectFile
            {
                ProjectId = projectId,
                Title = attachment.FileName,
                MimeType = attachment.ContentType,
                Size = attachment.Size,
                SourceKind = ProjectFileSource.MailAttachment,
                SourceReference = AttachmentPrefix + attachment.Sha256,
                MailMessageId = summary.Id,
                SharedByName = sharedByName,
                SharedByAddress = sharedByAddress,
                SharedAt = summary.SentAt,
                Access = mailStorage.Exists(attachment.StoredPath) ? ProjectFileAccess.Available : ProjectFileAccess.Missing,
                LastCheckedAt = time.GetUtcNow().UtcDateTime
            });
        }

        // A share notice names the file it shares; that title belongs to its own link only.
        string? shareReference = null;
        string? shareTitle = null;
        if (summary.Kind == nameof(MailKind.FileShare) && detail.KindDetails is { } details)
        {
            shareTitle = details.TryGetProperty("title", out var t) ? t.GetString() : null;
            var shareUrl = details.TryGetProperty("url", out var u) ? u.GetString() : null;
            shareReference = shareUrl is null ? null : FileLinkFinder.Classify(shareUrl)?.Reference;
        }
        foreach (var link in FileLinkFinder.Find(detail.BodyText, detail.BodyHtml))
        {
            var title = link.Reference == shareReference && !string.IsNullOrWhiteSpace(shareTitle) ? shareTitle : link.Title;
            candidates.Add(NewLink(projectId, link, title, summary.Id, sharedByName, sharedByAddress, summary.SentAt));
        }
        return await AddNewAsync(db, projectId, candidates, ct);
    }

    private async Task<(int Scanned, List<ProjectFile> Added, int Known)> GatherTaskLinksAsync(int projectId, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var links = await db.TaskAttachments.AsNoTracking()
            .Where(a => a.ContentType == TaskResourceService.LinkContentType && a.SourceUrl != "" && a.TaskItem.Feature.ProjectId == projectId)
            .OrderBy(a => a.Id).Select(a => new { a.SourceUrl, a.FileName, a.CreatedAt }).ToListAsync(ct);
        var candidates = new List<ProjectFile>();
        foreach (var link in links)
        {
            if (FileLinkFinder.Classify(link.SourceUrl, link.FileName) is { } found)
                candidates.Add(NewLink(projectId, found, found.Title, null, null, null, link.CreatedAt));
        }
        var (added, known) = await AddNewAsync(db, projectId, candidates, ct);
        return (links.Count, added, known);
    }

    public async Task<ProjectFileView> AddLinkAsync(int projectId, string? url, string? title, string? actor, CancellationToken ct = default)
    {
        var trimmed = url?.Trim();
        if (string.IsNullOrEmpty(trimmed) || !Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
            throw new ValidationException("Give a web address that starts with https://.");
        var cleanTitle = string.IsNullOrWhiteSpace(title) ? null : CleanName(title, 500);
        var now = time.GetUtcNow().UtcDateTime;
        var found = FileLinkFinder.Classify(trimmed, cleanTitle);
        var file = found is not null
            ? NewLink(projectId, found, cleanTitle ?? found.Title, null, Actor(actor), null, now)
            : new ProjectFile
            {
                ProjectId = projectId,
                Title = cleanTitle ?? uri.Host + uri.AbsolutePath.TrimEnd('/'),
                SourceKind = ProjectFileSource.WebLink,
                SourceReference = "web:" + trimmed,
                SourceUrl = trimmed,
                SharedByName = Actor(actor),
                SharedAt = now
            };
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await EnsureProjectAsync(db, projectId, ct);
        var existing = await db.ProjectFiles.AsNoTracking()
            .FirstOrDefaultAsync(f => f.ProjectId == projectId && f.SourceKind == file.SourceKind && f.SourceReference == file.SourceReference, ct);
        if (existing is not null) return (await ToViewsAsync(db, [existing], ct))[0];
        db.ProjectFiles.Add(file);
        try
        {
            await db.SaveChangesWithAuditAsync(Actor(actor), ct);
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            // Gathering, or another person, listed the same file a moment ago: that entry is the answer.
            db.Entry(file).State = EntityState.Detached;
            existing = await db.ProjectFiles.AsNoTracking()
                .FirstAsync(f => f.ProjectId == projectId && f.SourceKind == file.SourceKind && f.SourceReference == file.SourceReference, ct);
            return (await ToViewsAsync(db, [existing], ct))[0];
        }
        return (await ToViewsAsync(db, [file], ct))[0];
    }

    public async Task<ProjectFileView> RefreshAsync(int projectId, int fileId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var file = await FindFileAsync(db, projectId, fileId, ct, tracked: true);
        var now = time.GetUtcNow().UtcDateTime;
        switch (file.SourceKind)
        {
            case ProjectFileSource.GoogleLink:
                var googleLocations = await ConnectedGoogleLocationsAsync(db, projectId, ct);
                if (googleLocations.Count == 0)
                {
                    file.Access = ProjectFileAccess.Unknown;
                    file.AccessDetail = "Connect a Google Drive location to this project to check Google files.";
                    break;
                }
                try
                {
                    var googleId = FileLinkFinder.GoogleId(file.SourceReference)!;
                    var (item, location) = await ThroughAnyAccountAsync(googleLocations, l => DriveFor(l).GetItemAsync(googleId, ct));
                    file.Title = item.Name;
                    file.MimeType = item.MimeType;
                    file.Size = item.Size;
                    file.Access = ProjectFileAccess.Available;
                    file.AccessDetail = $"Available to {location.AccountAddress}" + (item.ModifiedAt is { } at ? $", changed {at:yyyy-MM-dd HH:mm} UTC." : ".");
                }
                catch (GoogleDriveException ex)
                {
                    file.Access = AccessFor(ex.StatusCode);
                    file.AccessDetail = ex.Message + CheckedWith(googleLocations);
                }
                catch (Exception ex) when (IsCloudOutage(ex))
                {
                    // Google could not be reached, or did not answer in time: nothing is known about the file now.
                    file.Access = ProjectFileAccess.Unknown;
                    file.AccessDetail = "Google Drive could not be reached: " + ex.Message;
                }
                catch (ValidationException ex) when (ex.Data.Contains(SignInRejected))
                {
                    // Every connected location's sign-in was refused: the file cannot be reached now, which is what the check reports.
                    file.Access = ProjectFileAccess.NoAccess;
                    file.AccessDetail = ex.Message + CheckedWith(googleLocations);
                }
                break;
            case ProjectFileSource.MicrosoftLink:
                var microsoftLocations = await ConnectedMicrosoftLocationsAsync(db, projectId, ct);
                if (microsoftLocations.Count == 0 || file.SourceUrl is null)
                {
                    file.Access = ProjectFileAccess.Unknown;
                    file.AccessDetail = "Connect a SharePoint or OneDrive location to this project to check Microsoft files.";
                    break;
                }
                try
                {
                    var sourceUrl = file.SourceUrl;
                    var (shared, microsoft) = await ThroughAnyAccountAsync(microsoftLocations, l => MicrosoftDriveFor(l).ResolveShareAsync(sourceUrl, ct));
                    file.Title = shared.Name;
                    file.MimeType = shared.IsFolder ? MicrosoftFolderMimeType : shared.MimeType;
                    file.Size = shared.Size;
                    file.Access = ProjectFileAccess.Available;
                    file.AccessDetail = $"Available to {microsoft.AccountAddress}" + (shared.ModifiedAt is { } changed ? $", changed {changed:yyyy-MM-dd HH:mm} UTC." : ".");
                }
                catch (MicrosoftDriveException ex)
                {
                    file.Access = AccessFor(ex.StatusCode);
                    file.AccessDetail = ex.Message + CheckedWith(microsoftLocations);
                }
                catch (Exception ex) when (IsCloudOutage(ex))
                {
                    file.Access = ProjectFileAccess.Unknown;
                    file.AccessDetail = "Microsoft could not be reached: " + ex.Message;
                }
                catch (ValidationException ex) when (ex.Data.Contains(SignInRejected))
                {
                    file.Access = ProjectFileAccess.NoAccess;
                    file.AccessDetail = ex.Message + CheckedWith(microsoftLocations);
                }
                break;
            case ProjectFileSource.WebLink:
                file.Access = ProjectFileAccess.Unknown;
                file.AccessDetail = "A web link opens at its source.";
                break;
            default:
                (file.Access, file.AccessDetail) = await StoredContentAccessAsync(db, file, ct);
                break;
        }
        file.LastCheckedAt = now;
        file.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
        return (await ToViewsAsync(db, [file], ct))[0];
    }

    public async Task<FileRefreshResult> RefreshAllAsync(int projectId, CancellationToken ct = default)
    {
        List<int> ids;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            await EnsureProjectAsync(db, projectId, ct);
            // Every file, the longest unchecked first.
            ids = await db.ProjectFiles.AsNoTracking().Where(f => f.ProjectId == projectId).OrderBy(f => f.LastCheckedAt ?? DateTime.MinValue)
                .ThenBy(f => f.Id).Select(f => f.Id).ToListAsync(ct);
        }
        var results = new List<ProjectFileView>();
        foreach (var id in ids) results.Add(await RefreshAsync(projectId, id, ct));
        int Count(ProjectFileAccess access) => results.Count(r => r.Access == access.ToString());
        return new FileRefreshResult(projectId, results.Count, Count(ProjectFileAccess.Available), Count(ProjectFileAccess.NoAccess),
            Count(ProjectFileAccess.Missing), Count(ProjectFileAccess.Unknown));
    }

    public async Task<ProjectFileView> SaveCopyAsync(int projectId, int fileId, int? locationId, string? format, string? actor = null,
        CancellationToken ct = default)
    {
        var asPdf = format?.Trim().ToLowerInvariant() switch
        {
            null or "" or "office" => false,
            "pdf" => true,
            _ => throw new ValidationException($"Invalid format: {format}. Valid values: office, pdf.")
        };
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var file = await FindFileAsync(db, projectId, fileId, ct, tracked: true);
        var location = await TargetLocationAsync(db, projectId, locationId, "saving a copy", ct);
        var (content, name, mime) = await CopySourceAsync(db, file, asPdf, ct);
        var (reference, url) = await StoreAsync(db, location, name, mime, content, ct);
        file.FileLocationId = location.Id;
        file.StoredReference = reference;
        file.StoredUrl = url;
        // The copy keeps its own name and type: a Google Doc saved as PDF is served and viewed as a PDF.
        file.StoredName = name;
        file.StoredMimeType = mime;
        file.StoredSize = content.LongLength;
        file.Access = ProjectFileAccess.Available;
        file.AccessDetail = null;
        file.LastCheckedAt = file.UpdatedAt = time.GetUtcNow().UtcDateTime;
        await SaveOrDiscardCopyAsync(db, location, reference, actor, ct);
        return (await ToViewsAsync(db, [file], ct))[0];
    }

    /// <summary>
    /// Saves the record of a copy just stored. When the save fails, a copy written to a server folder is removed, so a
    /// retry never leaves a second one behind; a copy already in Google Drive or SharePoint stays, as KanbanFlow never
    /// deletes there.
    /// </summary>
    private async Task SaveOrDiscardCopyAsync(AppDbContext db, ProjectFileLocation location, string reference, string? actor, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesWithAuditAsync(Actor(actor), ct);
        }
        catch when (location.Kind == FileLocationKind.HostFolder)
        {
            try
            {
                File.Delete(storage.Resolve(location.ProjectId, location.RootReference, reference));
            }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException or ValidationException)
            {
                // The save's own error is the one to report; a copy that cannot be removed now stays in the folder.
            }
            throw;
        }
    }

    public async Task<ProjectFileView> UploadAsync(int projectId, int? locationId, string fileName, string? contentType, Stream content, string? actor,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        var buffer = await ReadLimitedAsync(content, ct);
        if (buffer.Length == 0) throw new ValidationException("The file is empty.");
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await EnsureProjectAsync(db, projectId, ct);
        var location = await TargetLocationAsync(db, projectId, locationId, "uploading", ct);
        var title = MailStorage.AttachmentName(fileName);
        var name = MailStorage.SafeFileName(fileName);
        var mime = string.IsNullOrWhiteSpace(contentType) ? "application/octet-stream" : contentType.Trim();
        var (reference, url) = await StoreAsync(db, location, name, mime, buffer, ct);
        var now = time.GetUtcNow().UtcDateTime;
        var file = new ProjectFile
        {
            ProjectId = projectId,
            // The file keeps the name it was given, never shortened; the copy is stored under a safe name, which StoredName gives.
            Title = title,
            MimeType = mime,
            Size = buffer.Length,
            SourceKind = ProjectFileSource.Upload,
            SourceReference = $"upload:{location.Id}:{reference}",
            // An upload's source is its first copy: its web address, when the location gives one, stays with it.
            SourceUrl = url,
            SharedByName = Actor(actor),
            SharedAt = now,
            FileLocationId = location.Id,
            StoredReference = reference,
            StoredUrl = url,
            Access = ProjectFileAccess.Available,
            LastCheckedAt = now
        };
        file.StoredName = location.Kind == FileLocationKind.HostFolder ? Path.GetFileName(reference) : name;
        file.StoredMimeType = mime;
        file.StoredSize = buffer.LongLength;
        db.ProjectFiles.Add(file);
        await SaveOrDiscardCopyAsync(db, location, reference, actor, ct);
        return (await ToViewsAsync(db, [file], ct))[0];
    }

    public async Task<(byte[] Content, string FileName, string MimeType)> GetContentAsync(int projectId, int fileId, CancellationToken ct = default,
        bool asPdf = false)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var file = await FindFileAsync(db, projectId, fileId, ct, tracked: false);
        if (asPdf) return await PdfFormAsync(db, file, ct);
        // The project's own saved copy comes first.
        try
        {
            if (await ReadSavedCopyAsync(db, file, ct) is { } copy) return copy;
        }
        catch (Exception ex) when (IsUnavailableCopy(ex) && file.SourceKind != ProjectFileSource.Upload)
        {
            // The cloud copy is gone, no longer shared, or its location's sign-in lapsed; the file's own source still has it.
        }
        return await ReadSourceAsync(db, file, asPdf: false, ct);
    }

    public async Task<ProjectFileViewerInfo> GetViewerInfoAsync(int projectId, int fileId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var file = await FindFileAsync(db, projectId, fileId, ct, tracked: false);
        // When the saved copy supplies the bytes, its own name and type say what they are. A cloud copy is asked
        // whether it is still there, as the content then comes from the source instead, with the source's type.
        var copy = await SavedCopyLocationAsync(db, file, ct);
        if (copy is { Kind: not FileLocationKind.HostFolder } && file.SourceKind != ProjectFileSource.Upload
            && (await StoredCopyAccessAsync(db, file, ct)).Access != ProjectFileAccess.Available)
            copy = null;
        var localPath = copy is { Kind: FileLocationKind.HostFolder } host ? storage.Resolve(projectId, host.RootReference, file.StoredReference!) : null;
        // The email's own attachment only when no saved copy gives the content: a cloud copy may have been edited since.
        if (localPath is null && copy is null && file.SourceKind == ProjectFileSource.MailAttachment && await FindAttachmentAsync(db, file, ct) is { } attachment
            && mailStorage.Exists(attachment.StoredPath))
            localPath = mailStorage.Resolve(attachment.StoredPath);
        var view = (await ToViewsAsync(db, [file], ct))[0];
        var extension = Path.GetExtension(file.Title);
        var googleNative = file.SourceKind == ProjectFileSource.GoogleLink && file.MimeType is { } mime && GoogleDriveClient.Exports.ContainsKey(mime);
        var microsoftOffice = file.SourceKind == ProjectFileSource.MicrosoftLink && MicrosoftDriveClient.PdfConvertible.Contains(extension)
            && (await ConnectedMicrosoftLocationsAsync(db, projectId, ct)).Count > 0;
        string fileName, contentType;
        long size;
        if (copy is not null && file.StoredName is not null)
        {
            fileName = file.StoredName;
            contentType = file.StoredMimeType ?? file.MimeType ?? "application/octet-stream";
            size = file.StoredSize ?? file.Size ?? 0;
        }
        else
        {
            fileName = googleNative && !Path.HasExtension(file.Title) ? file.Title + GoogleDriveClient.Exports[file.MimeType!].Extension : file.Title;
            contentType = file.MimeType ?? "application/octet-stream";
            size = file.Size ?? 0;
        }
        return new ProjectFileViewerInfo(projectId, fileId, fileName, contentType, size, localPath, view.HasContent && !view.IsFolder,
            localPath is null && copy is null && (googleNative || microsoftOffice), null);
    }

    public async Task<TaskAttachment> LinkToTaskAsync(int projectId, int fileId, int taskId, string? actor, CancellationToken ct = default)
    {
        ProjectFile file;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            file = await FindFileAsync(db, projectId, fileId, ct, tracked: false);
            if (!await db.Tasks.AnyAsync(t => t.Id == taskId, ct)) throw new TaskNotFoundException(taskId);
            if (!await db.Tasks.AnyAsync(t => t.Id == taskId && t.Feature.ProjectId == projectId, ct))
                throw new ValidationException($"Task {taskId} is not in project {projectId}.");
        }
        const string Comment = "From the project's Files workspace.";
        // A cloud file, and an upload kept only in the cloud, go in as links; anything stored here goes in as itself.
        var webUrl = file.SourceKind switch
        {
            ProjectFileSource.GoogleLink or ProjectFileSource.MicrosoftLink or ProjectFileSource.WebLink => file.SourceUrl,
            ProjectFileSource.Upload => file.StoredUrl,
            _ => null
        };
        if (webUrl is not null)
            return await taskResources.AddLinkAsync(taskId, webUrl, file.Title, Comment, Actor(actor), ct);
        var (content, name, mime) = await GetContentAsync(projectId, fileId, ct);
        if (content.LongLength > TaskResourceService.MaxUploadBytes)
            throw new ValidationException($"'{name}' is larger than a task attachment can be ({TaskResourceService.MaxUploadBytes / (1024 * 1024)} MB).");
        await using var stream = new MemoryStream(content, writable: false);
        return await taskResources.UploadAttachmentAsync(taskId, name, mime, stream, Comment, Actor(actor), isInline: false, ct);
    }

    // ── Helpers ─────────────────────────────────────────────────────────

    private const string MicrosoftFolderMimeType = "application/vnd.microsoft.folder";

    /// <summary>The provider's PDF form of a cloud file; a PDF anywhere is itself.</summary>
    private async Task<(byte[] Content, string FileName, string MimeType)> PdfFormAsync(AppDbContext db, ProjectFile file, CancellationToken ct)
    {
        if (IsPdf(file)) return await GetContentAsync(file.ProjectId, file.Id, ct);
        if (string.Equals(file.StoredMimeType, "application/pdf", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                if (await ReadSavedCopyAsync(db, file, ct) is { } copy) return copy;
            }
            catch (Exception ex) when (IsUnavailableCopy(ex) && file.SourceKind != ProjectFileSource.Upload)
            {
                // The saved PDF is gone, no longer shared, or its location's sign-in lapsed; the provider still makes one.
            }
        }
        if (file.SourceKind is ProjectFileSource.GoogleLink or ProjectFileSource.MicrosoftLink)
            return await ReadSourceAsync(db, file, asPdf: true, ct);
        throw new ValidationException($"'{file.Title}' has no PDF form from its provider.");
    }

    /// <summary>A PDF by its type; by its name only when the type is unknown, so a Google Doc titled "Report.pdf" is not one.</summary>
    private static bool IsPdf(ProjectFile file) =>
        string.Equals(file.MimeType, "application/pdf", StringComparison.OrdinalIgnoreCase)
        || ((string.IsNullOrWhiteSpace(file.MimeType) || string.Equals(file.MimeType, "application/octet-stream", StringComparison.OrdinalIgnoreCase))
            && string.Equals(Path.GetExtension(file.Title), ".pdf", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The bytes a saved copy is made from: a cloud file from its provider (its PDF form when asked), an
    /// upload from its own saved copy, anything else as it is. Only a cloud file has a PDF form to save.
    /// </summary>
    private async Task<(byte[] Content, string FileName, string MimeType)> CopySourceAsync(AppDbContext db, ProjectFile file, bool asPdf,
        CancellationToken ct)
    {
        if (asPdf && file.SourceKind is not (ProjectFileSource.GoogleLink or ProjectFileSource.MicrosoftLink) && !IsPdf(file))
            throw new ValidationException($"Only a Google or Microsoft file can be saved as PDF. '{file.Title}' is copied as it is: leave the format out.");
        if (file.SourceKind == ProjectFileSource.Upload)
            return await ReadSavedCopyAsync(db, file, ct) ?? throw new ValidationException("The uploaded file is no longer in its location.");
        return await ReadSourceAsync(db, file, asPdf, ct);
    }

    /// <summary>The location of the file's saved copy when that copy can supply the bytes: on disk, or in a connected cloud location.</summary>
    private async Task<ProjectFileLocation?> SavedCopyLocationAsync(AppDbContext db, ProjectFile file, CancellationToken ct)
    {
        if (file.FileLocationId is not int locationId || file.StoredReference is null) return null;
        var location = await db.ProjectFileLocations.AsNoTracking().FirstOrDefaultAsync(l => l.Id == locationId, ct);
        return location?.Kind switch
        {
            FileLocationKind.HostFolder => File.Exists(storage.Resolve(file.ProjectId, location.RootReference, file.StoredReference)) ? location : null,
            FileLocationKind.GoogleDrive => location.ProtectedCredential is not null ? location : null,
            FileLocationKind.SharePoint or FileLocationKind.OneDrive => location.ProtectedCredential is not null && file.StoredReference.Contains('/') ? location : null,
            _ => null
        };
    }

    /// <summary>The project's own saved copy, with the copy's own name and type, or null when there is none it can read.</summary>
    private async Task<(byte[] Content, string FileName, string MimeType)?> ReadSavedCopyAsync(AppDbContext db, ProjectFile file, CancellationToken ct)
    {
        if (await SavedCopyLocationAsync(db, file, ct) is not { } location) return null;
        if (location.Kind == FileLocationKind.HostFolder)
        {
            var path = storage.Resolve(file.ProjectId, location.RootReference, file.StoredReference!);
            return (await File.ReadAllBytesAsync(path, ct), file.StoredName ?? CopyName(file.Title, Path.GetFileName(path)),
                file.StoredMimeType ?? file.MimeType ?? "application/octet-stream");
        }
        if (location.Kind == FileLocationKind.GoogleDrive)
        {
            var drive = DriveFor(location);
            return await drive.DownloadAsync(await drive.GetItemAsync(file.StoredReference!, ct), ct);
        }
        var parts = file.StoredReference!.Split('/', 2);
        var microsoft = MicrosoftDriveFor(location);
        return await microsoft.DownloadAsync(await microsoft.GetItemAsync(parts[0], parts[1], ct), ct);
    }

    private async Task<(byte[] Content, string FileName, string MimeType)> ReadSourceAsync(AppDbContext db, ProjectFile file, bool asPdf,
        CancellationToken ct)
    {
        switch (file.SourceKind)
        {
            case ProjectFileSource.MailAttachment:
                var attachment = await FindAttachmentAsync(db, file, ct)
                    ?? throw new ValidationException("The email attachment is no longer stored.");
                var (stored, path) = await mail.GetAttachmentFileAsync(attachment.MailMessageId, attachment.Id, ct);
                return (await File.ReadAllBytesAsync(path, ct), file.Title, stored.ContentType ?? "application/octet-stream");
            case ProjectFileSource.GoogleLink:
                var googleLocations = await ConnectedGoogleLocationsAsync(db, file.ProjectId, ct);
                if (googleLocations.Count == 0)
                    throw new ValidationException("Connect a Google Drive location to this project to download Google files.");
                var googleId = FileLinkFinder.GoogleId(file.SourceReference)!;
                var ((drive, item), _) = await ThroughAnyAccountAsync(googleLocations, async l =>
                {
                    var client = DriveFor(l);
                    return (client, await client.GetItemAsync(googleId, ct));
                });
                if (item.Size is long size && size > MaxCopyBytes)
                    throw new ValidationException($"'{item.Name}' is larger than {MaxCopyBytes / (1024 * 1024)} MB.");
                return await drive.DownloadAsync(item, ct, asPdf);
            case ProjectFileSource.MicrosoftLink:
                var microsoftLocations = await ConnectedMicrosoftLocationsAsync(db, file.ProjectId, ct);
                if (microsoftLocations.Count == 0)
                    throw new ValidationException("Connect a SharePoint or OneDrive location to this project to download Microsoft files.");
                var sourceUrl = file.SourceUrl!;
                var ((microsoft, shared), _) = await ThroughAnyAccountAsync(microsoftLocations, async l =>
                {
                    var client = MicrosoftDriveFor(l);
                    return (client, await client.ResolveShareAsync(sourceUrl, ct));
                });
                if (shared.Size is long sharedSize && sharedSize > MaxCopyBytes && !asPdf)
                    throw new ValidationException($"'{shared.Name}' is larger than {MaxCopyBytes / (1024 * 1024)} MB.");
                return await microsoft.DownloadAsync(shared, ct, asPdf);
            case ProjectFileSource.Upload:
                throw new ValidationException("The uploaded file is no longer in its location.");
            default:
                throw new ValidationException("A web link has no content KanbanFlow can download. Open it at its source.");
        }
    }

    private async Task<(string Reference, string? Url)> StoreAsync(AppDbContext db, ProjectFileLocation location, string name, string? mime,
        byte[] content, CancellationToken ct)
    {
        if (content.LongLength > MaxCopyBytes) throw new ValidationException($"A file is at most {MaxCopyBytes / (1024 * 1024)} MB.");
        switch (location.Kind)
        {
            case FileLocationKind.HostFolder:
                // A name a kept record still names, its file since removed from the folder, is not taken again: the new
                // file would share that record's identity, and the record would show the new file as its own.
                var named = (await db.ProjectFiles.AsNoTracking().Where(f => f.FileLocationId == location.Id && f.StoredReference != null)
                    .Select(f => f.StoredReference!).ToListAsync(ct)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                await using (var stream = new MemoryStream(content, writable: false))
                    return (await storage.SaveAsync(location.ProjectId, location.RootReference, null, name, stream, ct, named.Contains), null);
            case FileLocationKind.GoogleDrive:
                var item = await DriveFor(location).UploadAsync(location.RootReference, name, mime, content, ct);
                return (item.Id, item.WebViewLink);
            default:
                var (driveId, rootId) = MicrosoftRoot(location);
                var uploaded = await MicrosoftDriveFor(location).UploadAsync(driveId, rootId, name, mime, content, ct);
                return (uploaded.Reference, uploaded.WebUrl);
        }
    }

    private GoogleDriveClient DriveFor(ProjectFileLocation location)
    {
        var credential = protector.UnprotectCredential(location.ProtectedCredential)
            ?? throw new ValidationException($"{location.Name} is not connected to Google yet. Use Connect Google on the location.");
        string? cached = null;
        return new GoogleDriveClient(httpFactory.CreateClient(HttpClientName), async (refresh, token) =>
        {
            if (cached is not null && !refresh) return cached;
            try
            {
                cached = await googleOAuth.RefreshAccessTokenAsync(credential.RefreshToken, token);
            }
            catch (GoogleOAuthException ex) when (ex.Error is "invalid_grant" or "unauthorized_client")
            {
                throw SignInRejectedError($"Google no longer accepts the sign-in of {location.Name}. Connect it again.");
            }
            return cached;
        }, DriveRetryBase);
    }

    private static bool IsMicrosoft(ProjectFileLocation location) => location.Kind is FileLocationKind.SharePoint or FileLocationKind.OneDrive;

    private static (string DriveId, string ItemId) MicrosoftRoot(ProjectFileLocation location)
    {
        if (location.ProtectedCredential is null || !location.RootReference.Contains('/'))
            throw new ValidationException($"{location.Name} is not connected to Microsoft yet. Use Connect Microsoft on the location.");
        var parts = location.RootReference.Split('/', 2);
        return (parts[0], parts[1]);
    }

    private MicrosoftDriveClient MicrosoftDriveFor(ProjectFileLocation location)
    {
        var credential = protector.UnprotectCredential(location.ProtectedCredential)
            ?? throw new ValidationException($"{location.Name} is not connected to Microsoft yet. Use Connect Microsoft on the location.");
        string? cached = null;
        return new MicrosoftDriveClient(httpFactory.CreateClient(HttpClientName), async (refresh, token) =>
        {
            if (cached is not null && !refresh) return cached;
            MicrosoftTokens tokens;
            try
            {
                // The refresh names the scopes of the location's sign-in: the file scopes, not the mail ones.
                tokens = await microsoftOAuth.RefreshAsync(credential.RefreshToken, token, MicrosoftDriveClient.Scopes);
            }
            catch (MicrosoftOAuthException ex) when (ex.Error is "invalid_grant" or "interaction_required" or "unauthorized_client")
            {
                throw SignInRejectedError($"Microsoft no longer accepts the sign-in of {location.Name}. Connect it again.");
            }
            // Microsoft rotates refresh tokens: keep the newest, unless the location was reconnected meanwhile.
            if (!string.IsNullOrWhiteSpace(tokens.RefreshToken) && tokens.RefreshToken != credential.RefreshToken)
                await SaveRotatedAsync(location, tokens, token);
            cached = tokens.AccessToken;
            return cached;
        });
    }

    private async Task SaveRotatedAsync(ProjectFileLocation location, MicrosoftTokens tokens, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var saved = await db.ProjectFileLocations.FirstOrDefaultAsync(l => l.Id == location.Id, ct);
        if (saved is null || saved.ProtectedCredential != location.ProtectedCredential) return;
        saved.ProtectedCredential = protector.ProtectCredential(new StoredMailCredential(tokens.RefreshToken!, tokens.Scope, time.GetUtcNow().UtcDateTime));
        await db.SaveChangesAsync(ct);
    }

    /// <summary>The project's connected SharePoint and OneDrive locations, the default first.</summary>
    private static async Task<List<ProjectFileLocation>> ConnectedMicrosoftLocationsAsync(AppDbContext db, int projectId, CancellationToken ct) =>
        await db.ProjectFileLocations.AsNoTracking()
            .Where(l => l.ProjectId == projectId && (l.Kind == FileLocationKind.SharePoint || l.Kind == FileLocationKind.OneDrive)
                && l.ProtectedCredential != null && l.RootReference != PendingReference)
            .OrderByDescending(l => l.IsDefault).ThenBy(l => l.Id).ToListAsync(ct);

    /// <summary>The project's connected Google Drive locations, the default first.</summary>
    private static async Task<List<ProjectFileLocation>> ConnectedGoogleLocationsAsync(AppDbContext db, int projectId, CancellationToken ct) =>
        await db.ProjectFileLocations.AsNoTracking()
            .Where(l => l.ProjectId == projectId && l.Kind == FileLocationKind.GoogleDrive && l.ProtectedCredential != null)
            .OrderByDescending(l => l.IsDefault).ThenBy(l => l.Id).ToListAsync(ct);

    /// <summary>
    /// Reads a cloud file through each connected location of its provider in turn, the default first,
    /// until one account reaches it, so a file shared with only one of the connected accounts is still
    /// found. When none does, the most telling failure is raised: refused access over not found, and
    /// either over a sign-in the provider no longer accepts. Any other failure is raised at once.
    /// </summary>
    private static async Task<(T Value, ProjectFileLocation Location)> ThroughAnyAccountAsync<T>(IReadOnlyList<ProjectFileLocation> locations,
        Func<ProjectFileLocation, Task<T>> read)
    {
        Exception? failure = null;
        foreach (var location in locations)
        {
            try
            {
                return (await read(location), location);
            }
            catch (Exception ex) when (AccessRank(ex) is int rank)
            {
                if (failure is null || rank > AccessRank(failure)) failure = ex;
            }
        }
        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure ?? new ValidationException("No connected location to read the file through."));
        throw new System.Diagnostics.UnreachableException();
    }

    /// <summary>How much a failed read says about the file: 2 refused, 1 not found, 0 a lapsed sign-in; null for any other failure.</summary>
    private static int? AccessRank(Exception ex) => ex switch
    {
        GoogleDriveException { StatusCode: System.Net.HttpStatusCode.Forbidden } => 2,
        MicrosoftDriveException { StatusCode: System.Net.HttpStatusCode.Forbidden } => 2,
        GoogleDriveException { StatusCode: System.Net.HttpStatusCode.NotFound } => 1,
        MicrosoftDriveException { StatusCode: System.Net.HttpStatusCode.NotFound } => 1,
        GoogleDriveException { StatusCode: System.Net.HttpStatusCode.Unauthorized } => 0,
        MicrosoftDriveException { StatusCode: System.Net.HttpStatusCode.Unauthorized } => 0,
        ValidationException when ex.Data.Contains(SignInRejected) => 0,
        _ => null
    };

    /// <summary>" Checked with a, b." when more than one account was tried; "" otherwise.</summary>
    private static string CheckedWith(IReadOnlyList<ProjectFileLocation> locations) =>
        locations.Count < 2 ? "" : $" Checked with {string.Join(", ", locations.Select(l => l.AccountAddress ?? l.Name))}.";

    private static ValidationException SignInRejectedError(string message)
    {
        var error = new ValidationException(message);
        error.Data[SignInRejected] = true;
        return error;
    }

    /// <summary>The location and stored reference an upload was first saved under ("upload:{locationId}:{reference}"), or null.</summary>
    private static (int LocationId, string Reference)? UploadOrigin(string sourceReference)
    {
        var parts = sourceReference.Split(':', 3);
        return parts.Length == 3 && parts[0] == "upload" && parts[2].Length > 0
            && int.TryParse(parts[1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var locationId)
            ? (locationId, parts[2]) : null;
    }

    /// <summary>
    /// A saved copy that cannot be read now: gone or not shared at its provider, its location's sign-in no longer accepted,
    /// or the provider not reached.
    /// </summary>
    private static bool IsUnavailableCopy(Exception ex) =>
        ex is GoogleDriveException or MicrosoftDriveException || (ex is ValidationException && ex.Data.Contains(SignInRejected)) || IsCloudOutage(ex);

    /// <summary>
    /// The cloud could not be reached or did not answer in time: a network error, the HttpClient's timeout (not a caller's
    /// cancel), or a token refresh that failed for a reason other than a refused sign-in.
    /// </summary>
    internal static bool IsCloudOutage(Exception ex) =>
        ex is HttpRequestException or GoogleOAuthException or MicrosoftOAuthException || ex is TaskCanceledException { InnerException: TimeoutException };

    /// <summary>What a provider's answer says about a file: missing, refused, or (a rate limit, an outage) nothing yet.</summary>
    private static ProjectFileAccess AccessFor(System.Net.HttpStatusCode status) => status switch
    {
        System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.Gone => ProjectFileAccess.Missing,
        System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.Unauthorized => ProjectFileAccess.NoAccess,
        _ => ProjectFileAccess.Unknown
    };

    private static bool IsUniqueViolation(DbUpdateException ex) =>
        ex.InnerException is SqliteException { SqliteExtendedErrorCode: SQLitePCL.raw.SQLITE_CONSTRAINT_UNIQUE };

    private static async Task<ProjectFileLocation> TargetLocationAsync(AppDbContext db, int projectId, int? locationId, string action,
        CancellationToken ct) =>
        locationId is int id
            ? await FindLocationAsync(db, projectId, id, ct)
            : await db.ProjectFileLocations.AsNoTracking().FirstOrDefaultAsync(l => l.ProjectId == projectId && l.IsDefault, ct)
              ?? throw new ValidationException($"Choose a location, or make one the default, before {action}.");

    private static async Task<MailAttachment?> FindAttachmentAsync(AppDbContext db, ProjectFile file, CancellationToken ct)
    {
        if (!file.SourceReference.StartsWith(AttachmentPrefix, StringComparison.Ordinal)) return null;
        var hash = file.SourceReference[AttachmentPrefix.Length..];
        return await db.MailAttachments.AsNoTracking().Where(a => a.Sha256 == hash)
            .OrderByDescending(a => a.MailMessageId == file.MailMessageId).ThenBy(a => a.Id).FirstOrDefaultAsync(ct);
    }

    /// <summary>
    /// Whether a file KanbanFlow keeps itself can be read: an email attachment from mail storage, or the saved
    /// copy, on disk or asked of its cloud location, so a copy deleted or unshared there is not reported available.
    /// </summary>
    private async Task<(ProjectFileAccess Access, string? Detail)> StoredContentAccessAsync(AppDbContext db, ProjectFile file, CancellationToken ct)
    {
        if (file.SourceKind == ProjectFileSource.MailAttachment && await FindAttachmentAsync(db, file, ct) is { } attachment
            && mailStorage.Exists(attachment.StoredPath))
            return (ProjectFileAccess.Available, null);
        return await StoredCopyAccessAsync(db, file, ct);
    }

    /// <summary>Whether the file's saved copy can be read: on disk, or asked of its cloud location.</summary>
    private async Task<(ProjectFileAccess Access, string? Detail)> StoredCopyAccessAsync(AppDbContext db, ProjectFile file, CancellationToken ct)
    {
        if (file.FileLocationId is int locationId && file.StoredReference is not null
            && await db.ProjectFileLocations.AsNoTracking().FirstOrDefaultAsync(l => l.Id == locationId, ct) is { } location)
        {
            try
            {
                switch (location.Kind)
                {
                    case FileLocationKind.HostFolder:
                        if (File.Exists(storage.Resolve(file.ProjectId, location.RootReference, file.StoredReference))) return (ProjectFileAccess.Available, null);
                        break;
                    case FileLocationKind.GoogleDrive when location.ProtectedCredential is not null:
                        await DriveFor(location).GetItemAsync(file.StoredReference, ct);
                        return (ProjectFileAccess.Available, $"Saved in {location.Name}.");
                    case FileLocationKind.SharePoint or FileLocationKind.OneDrive when location.ProtectedCredential is not null && file.StoredReference.Contains('/'):
                        var parts = file.StoredReference.Split('/', 2);
                        await MicrosoftDriveFor(location).GetItemAsync(parts[0], parts[1], ct);
                        return (ProjectFileAccess.Available, $"Saved in {location.Name}.");
                    default:
                        return (ProjectFileAccess.Unknown, $"Connect {location.Name} to check the copy saved there.");
                }
            }
            catch (GoogleDriveException ex)
            {
                return (AccessFor(ex.StatusCode), ex.Message);
            }
            catch (MicrosoftDriveException ex)
            {
                return (AccessFor(ex.StatusCode), ex.Message);
            }
            catch (Exception ex) when (IsCloudOutage(ex))
            {
                return (ProjectFileAccess.Unknown, $"{location.Name} could not be reached: {ex.Message}");
            }
            catch (ValidationException ex) when (ex.Data.Contains(SignInRejected))
            {
                return (ProjectFileAccess.NoAccess, ex.Message);
            }
        }
        return (ProjectFileAccess.Missing, "The stored file is no longer on disk.");
    }

    private static ProjectFile NewLink(int projectId, FoundFileLink link, string? title, int? messageId, string? sharedByName, string? sharedByAddress,
        DateTime? sharedAt) => new()
        {
            ProjectId = projectId,
            Title = title ?? (link.IsFolder ? "Shared folder" : "Shared file"),
            MimeType = link.IsFolder && link.Kind == ProjectFileSource.GoogleLink ? GoogleDriveClient.FolderMimeType : null,
            SourceKind = link.Kind,
            SourceReference = link.Reference,
            SourceUrl = link.Url,
            MailMessageId = messageId,
            SharedByName = sharedByName,
            SharedByAddress = sharedByAddress,
            SharedAt = sharedAt
        };

    /// <summary>
    /// Lists the candidates not listed yet. Another gathering of the same project, or a person adding the
    /// same link, can list one first; the unique index then refuses the save, and what is listed is read
    /// again, so the result counts only what this call added.
    /// </summary>
    private static async Task<(List<ProjectFile> Added, int Known)> AddNewAsync(AppDbContext db, int projectId, List<ProjectFile> candidates,
        CancellationToken ct)
    {
        if (candidates.Count == 0) return ([], 0);
        var unique = candidates.DistinctBy(c => (c.SourceKind, c.SourceReference)).ToList();
        var references = unique.Select(c => c.SourceReference).Distinct().ToList();
        for (var attempt = 1; ; attempt++)
        {
            var known = (await db.ProjectFiles.AsNoTracking().Where(f => f.ProjectId == projectId && references.Contains(f.SourceReference))
                .Select(f => new { f.SourceKind, f.SourceReference }).ToListAsync(ct))
                .Select(f => (f.SourceKind, f.SourceReference)).ToHashSet();
            var fresh = unique.Where(c => !known.Contains((c.SourceKind, c.SourceReference))).ToList();
            if (fresh.Count == 0) return ([], candidates.Count);
            db.ProjectFiles.AddRange(fresh);
            try
            {
                await db.SaveChangesAsync(ct);
                return (fresh, candidates.Count - fresh.Count);
            }
            catch (DbUpdateException ex) when (attempt < 3 && IsUniqueViolation(ex))
            {
                foreach (var file in fresh)
                {
                    db.Entry(file).State = EntityState.Detached;
                    file.Id = 0;
                }
            }
        }
    }

    private async Task<FileLocationView> AddAsync(AppDbContext db, ProjectFileLocation location, bool? makeDefault, string? actor, CancellationToken ct)
    {
        var isFirst = !await db.ProjectFileLocations.AnyAsync(l => l.ProjectId == location.ProjectId, ct);
        location.CreatedAt = location.UpdatedAt = time.GetUtcNow().UtcDateTime;
        // The new location's id is known once it is saved, so it and its event commit in one transaction.
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        db.ProjectFileLocations.Add(location);
        if (makeDefault == true || (makeDefault is null && isFirst)) await MakeDefaultAsync(db, location, actor, ct);
        await db.SaveChangesAsync(ct);
        FileLocationAudit.Record(db, location, "ProjectFileLocationCreated", null, actor, $"File location '{location.Name}' added ({location.Kind})");
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return ToView(location);
    }

    /// <summary>Makes the location the project's default; the one that was the default records that it no longer is.</summary>
    private async Task MakeDefaultAsync(AppDbContext db, ProjectFileLocation location, string? actor, CancellationToken ct)
    {
        foreach (var other in await db.ProjectFileLocations.Where(l => l.ProjectId == location.ProjectId && l.IsDefault && l.Id != location.Id).ToListAsync(ct))
        {
            var before = FileLocationAudit.Snapshot(other);
            other.IsDefault = false;
            other.UpdatedAt = time.GetUtcNow().UtcDateTime;
            FileLocationAudit.Record(db, other, "ProjectFileLocationUpdated", before, actor,
                $"File location '{other.Name}' is no longer the default, '{location.Name}' is");
        }
        location.IsDefault = true;
    }

    private static async Task<ProjectFileLocation> FindLocationAsync(AppDbContext db, int projectId, int locationId, CancellationToken ct)
    {
        await EnsureProjectAsync(db, projectId, ct);
        return await db.ProjectFileLocations.FirstOrDefaultAsync(l => l.Id == locationId && l.ProjectId == projectId, ct)
            ?? throw new FileLocationNotFoundException(projectId, locationId);
    }

    private static async Task<ProjectFile> FindFileAsync(AppDbContext db, int projectId, int fileId, CancellationToken ct, bool tracked)
    {
        await EnsureProjectAsync(db, projectId, ct);
        var files = tracked ? db.ProjectFiles : db.ProjectFiles.AsNoTracking();
        return await files.FirstOrDefaultAsync(f => f.Id == fileId && f.ProjectId == projectId, ct)
            ?? throw new ProjectFileNotFoundException(projectId, fileId);
    }

    private static async Task EnsureProjectAsync(AppDbContext db, int projectId, CancellationToken ct)
    {
        if (!await db.Projects.AnyAsync(p => p.Id == projectId, ct)) throw new ProjectNotFoundException(projectId);
    }

    private static async Task<byte[]> ReadLimitedAsync(Stream content, CancellationToken ct)
    {
        await using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await content.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > MaxCopyBytes) throw new ValidationException($"A file is at most {MaxCopyBytes / (1024 * 1024)} MB.");
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    private static string GoogleFolderId(string? folderUrlOrId)
    {
        var input = folderUrlOrId?.Trim();
        if (string.IsNullOrEmpty(input) || input.Equals("root", StringComparison.OrdinalIgnoreCase)
            || input.Contains("/my-drive", StringComparison.OrdinalIgnoreCase))
            return "root";
        if (!input.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            if (input.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_')))
                throw new ValidationException("That is not a Google Drive folder link or id.");
            return input;
        }
        var link = FileLinkFinder.Classify(input);
        if (link is not { Kind: ProjectFileSource.GoogleLink }) throw new ValidationException("That is not a Google Drive folder link.");
        if (!link.IsFolder) throw new ValidationException("That link is a file, not a folder. Use the folder's link.");
        return FileLinkFinder.GoogleId(link.Reference)!;
    }

    private static string CleanName(string? name, int max = 200)
    {
        var trimmed = name?.Trim();
        if (string.IsNullOrEmpty(trimmed)) throw new ValidationException("Give the location a name.");
        if (trimmed.Length > max) throw new ValidationException($"A name is at most {max} characters; this one has {trimmed.Length}.");
        return trimmed;
    }

    private static string? Actor(string? actor) => string.IsNullOrWhiteSpace(actor) ? null : actor.Trim();

    /// <summary>
    /// The name to give a saved copy's bytes: the file's own title, unless the copy has another type
    /// (a Google Doc saved as Word), and never a "(2)" a folder added to keep names apart.
    /// </summary>
    private static string CopyName(string title, string storedName) =>
        string.Equals(Path.GetExtension(title), Path.GetExtension(storedName), StringComparison.OrdinalIgnoreCase) ? title : storedName;

    private static FileLocationView ToView(ProjectFileLocation l) => new(l.Id, l.ProjectId, l.Kind.ToString(), l.Name, l.RootReference, l.WebUrl,
        l.AccountAddress, l.Kind == FileLocationKind.HostFolder || (l.ProtectedCredential is not null && l.RootReference != PendingReference),
        l.Kind switch
        {
            FileLocationKind.GoogleDrive => $"/api/projects/{l.ProjectId}/files/locations/{l.Id}/connect/google",
            FileLocationKind.SharePoint or FileLocationKind.OneDrive => $"/api/projects/{l.ProjectId}/files/locations/{l.Id}/connect/microsoft",
            _ => null
        },
        l.IsDefault, l.LastError, l.CreatedAt, l.UpdatedAt);

    private static async Task<List<ProjectFileView>> ToViewsAsync(AppDbContext db, IReadOnlyList<ProjectFile> files, CancellationToken ct)
    {
        var messageIds = files.Select(f => f.MailMessageId).OfType<int>().Distinct().ToList();
        var subjects = messageIds.Count == 0 ? [] : await db.MailMessages.AsNoTracking().Where(m => messageIds.Contains(m.Id))
            .ToDictionaryAsync(m => m.Id, m => m.Subject, ct);
        var locationIds = files.Select(f => f.FileLocationId).OfType<int>().Distinct().ToList();
        var locations = locationIds.Count == 0 ? [] : await db.ProjectFileLocations.AsNoTracking().Where(l => locationIds.Contains(l.Id))
            .ToDictionaryAsync(l => l.Id, l => l.Name, ct);
        return files.Select(f =>
        {
            var isFolder = f.MimeType is GoogleDriveClient.FolderMimeType or MicrosoftFolderMimeType
                || (f.SourceUrl?.Contains("/:f:/", StringComparison.Ordinal) ?? false);
            var hasContent = f.StoredReference is not null || f.SourceKind == ProjectFileSource.MailAttachment
                || (f.SourceKind is ProjectFileSource.GoogleLink or ProjectFileSource.MicrosoftLink && f.Access == ProjectFileAccess.Available && !isFolder);
            return new ProjectFileView(f.Id, f.ProjectId, f.Title, f.MimeType, f.Size, f.SourceKind.ToString(), f.SourceReference, f.SourceUrl,
                f.MailMessageId, f.MailMessageId is int m ? subjects.GetValueOrDefault(m) : null, f.SharedByName, f.SharedByAddress, f.SharedAt,
                f.FileLocationId, f.FileLocationId is int l ? locations.GetValueOrDefault(l) : null, f.StoredReference, f.StoredUrl, f.Access.ToString(),
                f.AccessDetail, f.LastCheckedAt, isFolder, hasContent, $"/api/projects/{f.ProjectId}/files/{f.Id}/content", f.CreatedAt);
        }).ToList();
    }
}
