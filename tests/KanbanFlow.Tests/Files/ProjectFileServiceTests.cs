using System.Text;
using System.Web;
using KanbanFlow.Data;
using KanbanFlow.Models;
using KanbanFlow.Models.Files;
using KanbanFlow.Services;
using KanbanFlow.Services.ExternalSync;
using KanbanFlow.Services.Files;
using KanbanFlow.Services.Mail;
using KanbanFlow.Tests.Mail;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Tests.Files;

/// <summary>
/// The project Files workspace (KF-41) over real SQLite and folders, with Google Drive and Microsoft
/// Graph answered by test doubles.
/// </summary>
internal sealed class FileTestKit : IDisposable
{
    public const string Me = "projects@example.com";
    public const string GoogleDocId = "1AbCdEfGhIjKlMnOpQrStUvWxYz0123456789abcde";
    public const string SharePointDoc = "https://contoso.sharepoint.com/:w:/s/registrar/EaBcDeFgHiJk?e=x1";
    public const string SharePointFolder = "https://contoso.sharepoint.com/:f:/s/registrar/EfOlDeRlInK?e=x2";

    private readonly FakeHttpClientFactory _http;
    private readonly GoogleMailOptions _googleOptions = new("google-client", "google-secret", "http://localhost:5000");
    private readonly MicrosoftMailOptions _microsoftOptions = new(FakeMicrosoftDrive.ClientId, "ms-secret", "common", "http://localhost:5000");

    public FileTestKit()
    {
        _http = new FakeHttpClientFactory(new RoutingHandler(Google, Microsoft));
        Storage = new ProjectFileStorage(Mail.Root);
        TaskStorage = new TaskAttachmentStorage(Path.Combine(Mail.Root, "tasks"));
        Tasks = new TaskResourceService(Mail.Db, TaskStorage);
        Files = FilesOver(Mail.Db);
    }

    /// <summary>The workspace service over another context factory of the same database, with the same doubles.</summary>
    public ProjectFileService FilesOver(IDbContextFactory<AppDbContext> db) =>
        new(db, Storage, Mail.Storage, Mail.Queries, Tasks, new GoogleOAuthClient(_http, _googleOptions), _googleOptions,
            new MicrosoftOAuthClient(_http, _microsoftOptions), _microsoftOptions, Protector, _http, TimeProvider.System);

    public MailTestKit Mail { get; } = new();
    public FakeGoogleDrive Google { get; } = new();
    public FakeMicrosoftDrive Microsoft { get; } = new();
    public MailCredentialProtector Protector { get; } = new(new EphemeralDataProtectionProvider());
    public ProjectFileStorage Storage { get; }
    public TaskAttachmentStorage TaskStorage { get; }
    public TaskResourceService Tasks { get; }
    public ProjectFileService Files { get; }

    public async Task<(int Project, int Account)> ProjectWithMailAsync(bool allMail = true)
    {
        var project = await Mail.CreateProjectAsync("Registrar systems");
        var account = await Mail.CreateAccountAsync(Me);
        await Mail.AddBindingAsync(project, account, allMail: allMail);
        return (project, account);
    }

    public async Task<int> TaskAsync(int projectId, string name = "Review the scope")
    {
        await using var db = Mail.Db.CreateDbContext();
        var feature = new Feature { ProjectId = projectId, Name = "Delivery" };
        db.Features.Add(feature);
        await db.SaveChangesAsync();
        var task = new TaskItem { FeatureId = feature.Id, Name = name };
        db.Tasks.Add(task);
        await db.SaveChangesAsync();
        return task.Id;
    }

    /// <summary>
    /// Signs a location in through the real OAuth state round trip, against the doubles. Another Google
    /// <paramref name="code"/> signs in as another account (<see cref="FakeGoogleDrive.Accounts"/>).
    /// </summary>
    public async Task ConnectAsync(int projectId, int locationId, bool microsoft = false, string code = "code")
    {
        var url = microsoft
            ? await Files.BeginMicrosoftConnectAsync(projectId, locationId, $"/project/{projectId}?view=files", "http://localhost:5000")
            : await Files.BeginGoogleConnectAsync(projectId, locationId, $"/project/{projectId}?view=files", "http://localhost:5000");
        var state = Protector.UnprotectState<FileLocationOAuthState>(HttpUtility.ParseQueryString(new Uri(url).Query)["state"], ProjectFileService.StatePurpose)!;
        if (microsoft) await Files.CompleteMicrosoftConnectAsync(state, code);
        else await Files.CompleteGoogleConnectAsync(state, code);
    }

    public void Dispose() => Mail.Dispose();
}

public sealed class ProjectFileServiceTests
{
    private const string Me = FileTestKit.Me;

    [Fact]
    public async Task HostFolders_TheFirstIsTheDefault_NamesAreUnique_AndPathsStayInside()
    {
        using var kit = new FileTestKit();
        var (project, _) = await kit.ProjectWithMailAsync();

        var first = await kit.Files.AddHostFolderAsync(project, "Shared files", null);
        var second = await kit.Files.AddHostFolderAsync(project, "Archive", null);

        Assert.True(first.IsDefault);
        Assert.False(second.IsDefault);
        Assert.True(first.Connected);
        Assert.True(Directory.Exists(kit.Storage.LocationFolder(project, "Shared files")));
        await Assert.ThrowsAsync<ValidationException>(() => kit.Files.AddHostFolderAsync(project, "Shared files", null));
        await Assert.ThrowsAsync<ValidationException>(() => kit.Files.UpdateLocationAsync(project, first.Id, "Renamed", null));
        var switched = await kit.Files.UpdateLocationAsync(project, second.Id, null, true);
        Assert.True(switched.IsDefault);
        Assert.Single(await kit.Files.ListLocationsAsync(project), l => l.IsDefault);
        Assert.Throws<ValidationException>(() => kit.Storage.Resolve(project, "Archive", "../Shared files/x.txt"));
        Assert.Equal("a_b_c", ProjectFileStorage.SafeFolderName("a/b\\c"));
        await Assert.ThrowsAsync<FileLocationNotFoundException>(() => kit.Files.BrowseAsync(project, 999, null));
    }

    [Fact]
    public async Task Gathering_ListsEachAttachmentAndCloudLinkOnce_WithWhereItCameFrom()
    {
        using var kit = new FileTestKit();
        var (project, account) = await kit.ProjectWithMailAsync();
        var scope = Encoding.UTF8.GetBytes("Draft scope (sample)");
        await kit.Mail.ImportAsync(account, SampleMail.Build("Jordan Ellis <jordan.ellis@example.edu>", Me, "Scope draft", "Draft attached.",
            attachments: [("scope-draft.txt", "text/plain", scope)]));
        // The same file again, under another name, from someone else: still one file.
        await kit.Mail.ImportAsync(account, SampleMail.Build("Sam Patel <sam.patel@example.edu>", Me, "Fwd: Scope draft", "Forwarding.",
            date: SampleMail.BaseDate.AddHours(2), attachments: [("scope (copy).txt", "text/plain", scope)]));
        await kit.Mail.ImportAsync(account, SampleMail.Build("\"Jordan Ellis (via Google Drive)\" <drive-shares-dm-noreply@google.com>", Me,
            "Document shared with you: \"Budget plan\"", $"Jordan Ellis shared a document.\nhttps://docs.google.com/document/d/{FileTestKit.GoogleDocId}/edit?usp=sharing",
            date: SampleMail.BaseDate.AddHours(3)));
        await kit.Mail.ImportAsync(account, SampleMail.Build("Morgan Diaz <m.diaz@example.edu>", Me, "Registrar folder",
            $"The folder: {FileTestKit.SharePointFolder}\nAnd the same doc: https://drive.google.com/file/d/{FileTestKit.GoogleDocId}/view",
            date: SampleMail.BaseDate.AddHours(4),
            html: $"<p>See <a href=\"{FileTestKit.SharePointDoc}\">the intake form</a>.</p>"));
        var taskId = await kit.TaskAsync(project);
        await kit.Tasks.AddLinkAsync(taskId, "https://docs.google.com/spreadsheets/d/1ZyXwVuTsRqPoNmLkJiHgFeDcBa9876543210zyxwv/edit", "Budget sheet", null, "test");

        var result = await kit.Files.GatherAsync(project);
        var again = await kit.Files.GatherAsync(project);

        Assert.Equal((4, 1, 5), (result.EmailsScanned, result.TaskLinksScanned, result.Added));
        Assert.Equal(0, again.Added);
        Assert.Equal(7, again.AlreadyListed);
        var files = await kit.Files.ListFilesAsync(project, null, null);
        Assert.Equal(5, files.Count);
        var attachment = Assert.Single(files, f => f.SourceKind == "MailAttachment");
        Assert.Equal(("scope-draft.txt", "Jordan Ellis", "jordan.ellis@example.edu", "Available"),
            (attachment.Title, attachment.SharedByName, attachment.SharedByAddress, attachment.Access));
        Assert.Equal("Scope draft", attachment.MailSubject);
        var doc = Assert.Single(files, f => f.SourceReference == "google:" + FileTestKit.GoogleDocId);
        Assert.Equal(("Budget plan", "Jordan Ellis", "GoogleLink"), (doc.Title, doc.SharedByName, doc.SourceKind));
        Assert.Equal("Unknown", doc.Access); // no Google location is connected yet
        var folder = Assert.Single(files, f => f.SourceUrl == FileTestKit.SharePointFolder);
        Assert.True(folder.IsFolder);
        Assert.Equal("the intake form", Assert.Single(files, f => f.SourceUrl == FileTestKit.SharePointDoc).Title);
        var sheet = Assert.Single(files, f => f.Title == "Budget sheet");
        Assert.Null(sheet.MailMessageId);
        Assert.Equal(2, (await kit.Files.ListFilesAsync(project, "MicrosoftLink", null)).Count);
        Assert.Equal(2, (await kit.Files.ListFilesAsync(project, null, "morgan")).Count); // the folder and the form Morgan shared
        await Assert.ThrowsAsync<ValidationException>(() => kit.Files.ListFilesAsync(project, "Fax", null));
    }

    [Fact]
    public async Task Gathering_ReadsOnlyTheProjectsMail()
    {
        using var kit = new FileTestKit();
        var (project, account) = await kit.ProjectWithMailAsync(allMail: false);
        await kit.Mail.ImportAsync(account, SampleMail.Build("Jordan Ellis <jordan.ellis@example.edu>", Me, "Not linked", "x",
            attachments: [("a.txt", "text/plain", [1, 2, 3])]));

        var result = await kit.Files.GatherAsync(project);

        Assert.Equal((0, 0), (result.EmailsScanned, result.Added));
    }

    [Fact]
    public async Task CopiesUploadsAndTaskLinks_WorkWithAHostFolder()
    {
        using var kit = new FileTestKit();
        var (project, account) = await kit.ProjectWithMailAsync();
        await kit.Mail.ImportAsync(account, SampleMail.Build("Jordan Ellis <jordan.ellis@example.edu>", Me, "Form", "Attached.",
            attachments: [("access-form.txt", "text/plain", Encoding.UTF8.GetBytes("Access request form"))]));
        await kit.Files.GatherAsync(project);
        var attachment = Assert.Single(await kit.Files.ListFilesAsync(project, "MailAttachment", null));
        await Assert.ThrowsAsync<ValidationException>(() => kit.Files.SaveCopyAsync(project, attachment.Id, null, null));
        var host = await kit.Files.AddHostFolderAsync(project, "Project files", null);

        var copy = await kit.Files.SaveCopyAsync(project, attachment.Id, null, null);
        var copyAgain = await kit.Files.SaveCopyAsync(project, attachment.Id, host.Id, null);
        var uploaded = await kit.Files.UploadAsync(project, null, "notes.md", "text/markdown", new MemoryStream(Encoding.UTF8.GetBytes("# Notes")), "Alex Rivera");

        Assert.Equal(("Project files", "access-form.txt"), (copy.FileLocationName, copy.StoredReference));
        Assert.Equal("access-form (2).txt", copyAgain.StoredReference);
        Assert.Equal(("Upload", "Alex Rivera", "notes.md"), (uploaded.SourceKind, uploaded.SharedByName, uploaded.Title));
        var listing = await kit.Files.BrowseAsync(project, host.Id, null);
        Assert.Equal(["access-form (2).txt", "access-form.txt", "notes.md"], listing.Select(i => i.Name));
        Assert.Equal("# Notes", Encoding.UTF8.GetString((await kit.Files.GetContentAsync(project, uploaded.Id)).Content));
        await Assert.ThrowsAsync<ValidationException>(() => kit.Files.GetContentAsync(project, uploaded.Id, asPdf: true));
        await Assert.ThrowsAsync<ValidationException>(() =>
            kit.Files.UploadAsync(project, null, "empty.txt", "text/plain", new MemoryStream(), "Alex Rivera"));

        var taskId = await kit.TaskAsync(project);
        var stored = await kit.Files.LinkToTaskAsync(project, attachment.Id, taskId, "Alex Rivera");
        Assert.Equal("access-form.txt", stored.FileName);
        Assert.True(kit.TaskStorage.TryResolveExistingFile(stored.RelativePath, out _));
        var otherProject = await kit.Mail.CreateProjectAsync("Other");
        var otherTask = await kit.TaskAsync(otherProject);
        await Assert.ThrowsAsync<ValidationException>(() => kit.Files.LinkToTaskAsync(project, attachment.Id, otherTask, "Alex Rivera"));
        await Assert.ThrowsAsync<TaskNotFoundException>(() => kit.Files.LinkToTaskAsync(project, attachment.Id, 9999, "Alex Rivera"));

        // Removing the location keeps the files on disk and forgets the upload that lived only there.
        await kit.Files.RemoveLocationAsync(project, host.Id);
        Assert.True(File.Exists(kit.Storage.Resolve(project, "Project files", "notes.md")));
        var remaining = await kit.Files.ListFilesAsync(project, null, null);
        Assert.Equal("access-form.txt", Assert.Single(remaining).Title);
        Assert.Null(remaining[0].StoredReference);
    }

    [Fact]
    public async Task Links_AreRecognizedAndKeptOnce()
    {
        using var kit = new FileTestKit();
        var (project, _) = await kit.ProjectWithMailAsync();

        var google = await kit.Files.AddLinkAsync(project, $"https://docs.google.com/presentation/d/{FileTestKit.GoogleDocId}/edit", "Deck", "Alex Rivera");
        var same = await kit.Files.AddLinkAsync(project, $"https://drive.google.com/open?id={FileTestKit.GoogleDocId}", null, "Alex Rivera");
        var web = await kit.Files.AddLinkAsync(project, "https://example.edu/policies/records", null, "Alex Rivera");

        Assert.Equal(("GoogleLink", "Deck"), (google.SourceKind, google.Title));
        Assert.Equal(google.Id, same.Id);
        Assert.Equal(("WebLink", "example.edu/policies/records"), (web.SourceKind, web.Title));
        await Assert.ThrowsAsync<ValidationException>(() => kit.Files.AddLinkAsync(project, "ftp://example.edu/x", null, "Alex Rivera"));
        var taskId = await kit.TaskAsync(project);
        var link = await kit.Files.LinkToTaskAsync(project, google.Id, taskId, "Alex Rivera");
        Assert.Equal(TaskResourceService.LinkContentType, link.ContentType);
        Assert.Equal($"https://docs.google.com/presentation/d/{FileTestKit.GoogleDocId}/edit", link.SourceUrl);
    }

    [Fact]
    public async Task GoogleDrive_ConnectsChecksExportsAndSavesIntoItsFolder()
    {
        using var kit = new FileTestKit();
        var (project, _) = await kit.ProjectWithMailAsync();
        kit.Google.Add("folder1234567890", "Registrar", "application/vnd.google-apps.folder");
        kit.Google.Add(FileTestKit.GoogleDocId, "Budget plan", "application/vnd.google-apps.document");
        kit.Google.Add("pdf12345678901", "Policy.pdf", "application/pdf", "folder1234567890", "%PDF-1.7 sample");
        kit.Google.Add("gone1234567890", "Gone", "application/pdf");
        kit.Google.Items.Remove("gone1234567890");
        kit.Google.Add("secret12345678", "Secret.docx", "application/vnd.openxmlformats-officedocument.wordprocessingml.document");
        kit.Google.Forbidden.Add("secret12345678");
        var drive = await kit.Files.AddGoogleDriveAsync(project, "Project Drive", "https://drive.google.com/drive/u/0/folders/folder1234567890", true);
        Assert.False(drive.Connected);
        Assert.Equal($"/api/projects/{project}/files/locations/{drive.Id}/connect/google", drive.ConnectUrl);
        await Assert.ThrowsAsync<ValidationException>(() => kit.Files.BrowseAsync(project, drive.Id, null));
        await Assert.ThrowsAsync<ValidationException>(() =>
            kit.Files.AddGoogleDriveAsync(project, "A file", $"https://docs.google.com/document/d/{FileTestKit.GoogleDocId}/edit", null));

        await kit.ConnectAsync(project, drive.Id);

        var connected = Assert.Single(await kit.Files.ListLocationsAsync(project));
        Assert.True(connected.Connected);
        Assert.Equal("owner@example.com", connected.AccountAddress);
        Assert.Equal("Policy.pdf", Assert.Single(await kit.Files.BrowseAsync(project, drive.Id, null)).Name);

        var doc = await kit.Files.AddLinkAsync(project, $"https://docs.google.com/document/d/{FileTestKit.GoogleDocId}/edit", null, "Alex Rivera");
        var gone = await kit.Files.AddLinkAsync(project, "https://drive.google.com/file/d/gone1234567890/view", null, "Alex Rivera");
        var secret = await kit.Files.AddLinkAsync(project, "https://drive.google.com/file/d/secret12345678/view", null, "Alex Rivera");
        var checkedDoc = await kit.Files.RefreshAsync(project, doc.Id);
        Assert.Equal(("Budget plan", "Available"), (checkedDoc.Title, checkedDoc.Access));
        Assert.Equal("Missing", (await kit.Files.RefreshAsync(project, gone.Id)).Access);
        Assert.Equal("NoAccess", (await kit.Files.RefreshAsync(project, secret.Id)).Access);

        var asWord = await kit.Files.SaveCopyAsync(project, doc.Id, null, "office");
        Assert.Equal("Project Drive", asWord.FileLocationName);
        var uploaded = kit.Google.Items[asWord.StoredReference!];
        Assert.Equal(("Budget plan.docx", "folder1234567890"), (uploaded.Name, uploaded.Parent));
        var pdf = await kit.Files.GetContentAsync(project, doc.Id, asPdf: true);
        Assert.Equal("exported Budget plan as application/pdf", Encoding.UTF8.GetString(pdf.Content));
        var info = await kit.Files.GetViewerInfoAsync(project, doc.Id);
        // The Word copy saved in Drive supplies the bytes, so the viewer opens it rather than the source's PDF form.
        Assert.Equal(("Budget plan.docx", false), (info.FileName, info.HasProviderPdf));
        await Assert.ThrowsAsync<ValidationException>(() => kit.Files.SaveCopyAsync(project, doc.Id, null, "rtf"));
    }

    /// <summary>A project with mail and a connected Google Drive location over the fake drive's folder.</summary>
    private static async Task<(int Project, int Account, int Drive)> WithDriveAsync(FileTestKit kit)
    {
        var (project, account) = await kit.ProjectWithMailAsync();
        kit.Google.Add("folder1234567890", "Registrar", "application/vnd.google-apps.folder");
        var drive = await kit.Files.AddGoogleDriveAsync(project, "Project Drive", "https://drive.google.com/drive/u/0/folders/folder1234567890", true);
        await kit.ConnectAsync(project, drive.Id);
        kit.Files.DriveRetryBase = TimeSpan.FromMilliseconds(1);
        return (project, account, drive.Id);
    }

    private static async Task<ProjectFileView> SavedNotesAsync(FileTestKit kit, int project, int account, int drive)
    {
        await kit.Mail.ImportAsync(account, SampleMail.Build("Morgan Diaz <m.diaz@example.edu>", Me, "Notes", "See attached.",
            attachments: [("notes.md", "text/markdown", Encoding.UTF8.GetBytes("# Call notes"))]));
        await kit.Files.GatherAsync(project);
        var notes = Assert.Single(await kit.Files.ListFilesAsync(project, "MailAttachment", null));
        return await kit.Files.SaveCopyAsync(project, notes.Id, drive, null);
    }

    [Fact]
    public async Task AnEmailAttachmentSavedInDrive_OpensFromThatCopy_NotFromTheEmailsOwnFile()
    {
        using var kit = new FileTestKit();
        var (project, account, drive) = await WithDriveAsync(kit);
        var notes = await SavedNotesAsync(kit, project, account, drive);

        var info = await kit.Files.GetViewerInfoAsync(project, notes.Id);

        // The Drive copy gives the content, which Download returns: the viewer must not read the email's own file instead.
        Assert.Null(info.LocalPath);
        Assert.Equal("uploaded", Encoding.UTF8.GetString((await kit.Files.GetContentAsync(project, notes.Id)).Content)); // the fake Drive copy
    }

    [Fact]
    public async Task AFileWhoseDriveCopyCannotBeReached_StillOpens_FromTheEmailItCameIn()
    {
        using var kit = new FileTestKit();
        var (project, account, drive) = await WithDriveAsync(kit);
        var notes = await SavedNotesAsync(kit, project, account, drive);
        kit.Google.Unreachable.Add(notes.StoredReference!);

        var info = await kit.Files.GetViewerInfoAsync(project, notes.Id);
        var content = await kit.Files.GetContentAsync(project, notes.Id);

        Assert.NotNull(info.LocalPath); // the email's own attachment, as the copy cannot be asked
        Assert.Equal("# Call notes", Encoding.UTF8.GetString(content.Content));
        Assert.Equal("Available", (await kit.Files.RefreshAsync(project, notes.Id)).Access); // the email still holds it
    }

    [Fact]
    public async Task AFileInDriveThatIsNotAGoogleDoc_HasNoPdfFormThere()
    {
        using var kit = new FileTestKit();
        var (project, _, _) = await WithDriveAsync(kit);
        kit.Google.Add("docx1234567890", "Intake.docx", "application/vnd.openxmlformats-officedocument.wordprocessingml.document");
        var link = await kit.Files.AddLinkAsync(project, "https://drive.google.com/file/d/docx1234567890/view", null, "Alex Rivera");
        await kit.Files.RefreshAsync(project, link.Id);

        await Assert.ThrowsAsync<ValidationException>(() => kit.Files.GetContentAsync(project, link.Id, asPdf: true));
        await Assert.ThrowsAsync<ValidationException>(() => kit.Files.SaveCopyAsync(project, link.Id, null, "pdf"));
    }

    [Fact]
    public async Task AnUploadToDriveOverFiveMegabytes_GoesInAResumableSession_WithAllItsBytes()
    {
        using var kit = new FileTestKit();
        var (project, _, drive) = await WithDriveAsync(kit);
        var large = new byte[GoogleDriveClient.MultipartLimitBytes + 1024];
        Random.Shared.NextBytes(large);

        var uploaded = await kit.Files.UploadAsync(project, drive, "scan.pdf", "application/pdf", new MemoryStream(large), "Alex Rivera");

        Assert.Equal(1, kit.Google.ResumableUploads);
        var stored = kit.Google.Items[uploaded.StoredReference!];
        Assert.Equal(("scan.pdf", "folder1234567890"), (stored.Name, stored.Parent));
        Assert.Equal(large, stored.Content);
    }

    [Fact]
    public async Task ADriveRateLimit_IsWaitedOut_AndOneThatLastsIsUnknownNotNoAccess()
    {
        using var kit = new FileTestKit();
        var (project, _, _) = await WithDriveAsync(kit);
        kit.Google.Add("brief123456789", "Brief.pdf", "application/pdf");
        kit.Google.Add("plan1234567890", "Plan.pdf", "application/pdf");
        kit.Google.RateLimited["brief123456789"] = 2;
        kit.Google.RateLimited["plan1234567890"] = int.MaxValue;
        var brief = await kit.Files.AddLinkAsync(project, "https://drive.google.com/file/d/brief123456789/view", null, "Alex Rivera");
        var plan = await kit.Files.AddLinkAsync(project, "https://drive.google.com/file/d/plan1234567890/view", null, "Alex Rivera");

        Assert.Equal("Available", (await kit.Files.RefreshAsync(project, brief.Id)).Access);
        var limited = await kit.Files.RefreshAsync(project, plan.Id);

        Assert.Equal("Unknown", limited.Access);
        Assert.Contains("limiting requests", limited.AccessDetail);
    }

    [Fact]
    public async Task OneDriveFileThatCannotBeReached_IsUnknown_AndGatherAndCheckAllGoOn()
    {
        using var kit = new FileTestKit();
        var (project, account, _) = await WithDriveAsync(kit);
        kit.Google.Add("reach123456789", "Reached.pdf", "application/pdf");
        kit.Google.Add("lost1234567890", "Lost.pdf", "application/pdf");
        kit.Google.Unreachable.Add("lost1234567890");
        await kit.Mail.ImportAsync(account, SampleMail.Build("Morgan Diaz <m.diaz@example.edu>", Me, "Two files",
            "https://drive.google.com/file/d/lost1234567890/view and https://drive.google.com/file/d/reach123456789/view"));

        var gathered = await kit.Files.GatherAsync(project);
        var all = await kit.Files.RefreshAllAsync(project);

        Assert.Equal(2, gathered.Added);
        var files = await kit.Files.ListFilesAsync(project, "GoogleLink", null);
        Assert.Equal("Unknown", files.Single(f => f.SourceReference.Contains("lost1234567890")).Access);
        Assert.Equal("Available", files.Single(f => f.SourceReference.Contains("reach123456789")).Access);
        Assert.Equal(2, all.Checked);
    }

    [Fact]
    public async Task AReuploadUnderANameFreedOnDisk_GetsANewName_AndBothRecordsStay()
    {
        using var kit = new FileTestKit();
        var (project, _) = await kit.ProjectWithMailAsync();
        var host = await kit.Files.AddHostFolderAsync(project, "Shared files", null);
        await kit.Files.UploadAsync(project, host.Id, "report.pdf", "application/pdf", new MemoryStream(Encoding.ASCII.GetBytes("%PDF-1 first")), "Alex Rivera");
        // The file is removed from the server folder outside KanbanFlow; its record stays, now missing.
        File.Delete(Path.Combine(kit.Storage.LocationFolder(project, "Shared files"), "report.pdf"));

        var second = await kit.Files.UploadAsync(project, host.Id, "report.pdf", "application/pdf",
            new MemoryStream(Encoding.ASCII.GetBytes("%PDF-1 second")), "Alex Rivera");

        Assert.Equal("report (2).pdf", second.StoredReference);
        Assert.Equal(2, (await kit.Files.ListFilesAsync(project, "Upload", null)).Count);
    }

    [Fact]
    public async Task SharePoint_ConnectsToAFolderLink_BrowsesChecksAndSaves()
    {
        using var kit = new FileTestKit();
        var (project, account) = await kit.ProjectWithMailAsync();
        kit.Microsoft.Add("site-drive", "folderA", "Registrar", null, folder: true);
        kit.Microsoft.Add("site-drive", "docB", "Intake form.docx", "folderA",
            mime: "application/vnd.openxmlformats-officedocument.wordprocessingml.document");
        kit.Microsoft.Shares[FileTestKit.SharePointFolder] = "site-drive/folderA";
        kit.Microsoft.Shares[FileTestKit.SharePointDoc] = "site-drive/docB";
        var location = await kit.Files.AddMicrosoftAsync(project, "Registrar library", FileTestKit.SharePointFolder, true);
        Assert.Equal(("SharePoint", false, ProjectFileService.PendingReference), (location.Kind, location.Connected, location.RootReference));
        await Assert.ThrowsAsync<ValidationException>(() => kit.Files.AddMicrosoftAsync(project, "Not Microsoft", "https://example.com/folder", null));

        await kit.ConnectAsync(project, location.Id, microsoft: true);

        var connected = Assert.Single(await kit.Files.ListLocationsAsync(project));
        Assert.Equal(("SharePoint", true, "site-drive/folderA", "pat@contoso.example"),
            (connected.Kind, connected.Connected, connected.RootReference, connected.AccountAddress));
        Assert.Equal("Intake form.docx", Assert.Single(await kit.Files.BrowseAsync(project, location.Id, null)).Name);

        await kit.Mail.ImportAsync(account, SampleMail.Build("Morgan Diaz <m.diaz@example.edu>", Me, "Intake form", $"Here: {FileTestKit.SharePointDoc}",
            attachments: [("notes.txt", "text/plain", Encoding.UTF8.GetBytes("call notes"))]));
        await kit.Files.GatherAsync(project);
        var form = Assert.Single(await kit.Files.ListFilesAsync(project, "MicrosoftLink", null));
        Assert.Equal(("Intake form.docx", "Available"), (form.Title, form.Access)); // checked while gathering
        Assert.Equal("pdf of Intake form.docx", Encoding.UTF8.GetString((await kit.Files.GetContentAsync(project, form.Id, asPdf: true)).Content));
        Assert.True((await kit.Files.GetViewerInfoAsync(project, form.Id)).HasProviderPdf);

        var notes = Assert.Single(await kit.Files.ListFilesAsync(project, "MailAttachment", null));
        var saved = await kit.Files.SaveCopyAsync(project, notes.Id, null, null);
        Assert.StartsWith("site-drive/up", saved.StoredReference);
        Assert.Equal("call notes", Encoding.UTF8.GetString((await kit.Files.GetContentAsync(project, notes.Id)).Content));

        // An email attachment saved in SharePoint still goes into a task's folder as itself, not as a link.
        var taskId = await kit.TaskAsync(project);
        var onTask = await kit.Files.LinkToTaskAsync(project, notes.Id, taskId, "Alex Rivera");
        Assert.Equal(("notes.txt", "text/plain"), (onTask.FileName, onTask.ContentType));

        // Microsoft rotates refresh tokens; the newest is kept.
        await using (var db = kit.Mail.Db.CreateDbContext())
        {
            var credential = kit.Protector.UnprotectCredential((await db.ProjectFileLocations.SingleAsync()).ProtectedCredential);
            Assert.StartsWith("ms-refresh-", credential!.RefreshToken);
            Assert.NotEqual("ms-refresh-0", credential.RefreshToken);
        }

        // Connecting again keeps the folder and its kind.
        await kit.ConnectAsync(project, location.Id, microsoft: true);
        var reconnected = Assert.Single(await kit.Files.ListLocationsAsync(project));
        Assert.Equal(("SharePoint", "site-drive/folderA"), (reconnected.Kind, reconnected.RootReference));
        Assert.DoesNotContain(kit.Microsoft.Requests, r => r.Uri.AbsolutePath.EndsWith("/me/drive/root", StringComparison.Ordinal));

    }

    [Fact]
    public async Task MicrosoftSignInWithoutFilePermission_IsRefused()
    {
        using var kit = new FileTestKit();
        var (project, _) = await kit.ProjectWithMailAsync();
        kit.Microsoft.GrantedScope = "openid profile email offline_access";
        var location = await kit.Files.AddMicrosoftAsync(project, "My OneDrive", null, null);

        var error = await Assert.ThrowsAsync<MailSyncException>(() => kit.ConnectAsync(project, location.Id, microsoft: true));

        Assert.Contains("Files.ReadWrite.All", error.Message);
        Assert.False(Assert.Single(await kit.Files.ListLocationsAsync(project)).Connected);
    }
}
