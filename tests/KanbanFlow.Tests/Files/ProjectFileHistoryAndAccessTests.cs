using System.Text;
using KanbanFlow.Components.Shared;
using KanbanFlow.Models.Files;
using KanbanFlow.Services;
using KanbanFlow.Services.Files;
using KanbanFlow.Tests.Mail;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Tests.Files;

/// <summary>
/// The Files workspace's history, sign-in scopes, saved-copy formats, uploads, accounts and overlapping
/// writes (KF-41), over real SQLite and folders with the providers answered by test doubles.
/// </summary>
public sealed class ProjectFileHistoryAndAccessTests
{
    private const string Me = FileTestKit.Me;

    [Fact]
    public async Task ChangesAPersonMakes_AreInTheProjectHistory_AndLocationEventsNeverHoldTheSignIn()
    {
        using var kit = new FileTestKit();
        var (project, _) = await kit.ProjectWithMailAsync();
        var host = await kit.Files.AddHostFolderAsync(project, "Project files", null, "Alex Rivera");
        var archive = await kit.Files.AddHostFolderAsync(project, "Archive", null, "Alex Rivera");
        await kit.Files.UpdateLocationAsync(project, archive.Id, null, true, "Sam Patel");
        await kit.Files.UpdateLocationAsync(project, archive.Id, null, true, "Sam Patel"); // no change, no event
        var drive = await kit.Files.AddGoogleDriveAsync(project, "Project Drive", null, false, "Alex Rivera");
        await kit.ConnectAsync(project, drive.Id);
        var link = await kit.Files.AddLinkAsync(project, "https://example.com/handbook", "Handbook", "Alex Rivera");
        var upload = await kit.Files.UploadAsync(project, host.Id, "notes.md", "text/markdown", new MemoryStream("# Notes"u8.ToArray()), "Alex Rivera");
        await kit.Files.SaveCopyAsync(project, upload.Id, archive.Id, null, "Sam Patel");
        await kit.Files.RemoveLocationAsync(project, archive.Id, "Sam Patel");

        await using var db = kit.Mail.Db.CreateDbContext();
        var events = await db.ActivityEvents.AsNoTracking().Where(e => e.ProjectId == project).OrderBy(e => e.Id).ToListAsync();
        Assert.Equal(
        [
            ("ProjectFileLocationCreated", host.Id, "Alex Rivera"),
            ("ProjectFileLocationCreated", archive.Id, "Alex Rivera"),
            ("ProjectFileLocationUpdated", host.Id, "Sam Patel"),
            ("ProjectFileLocationUpdated", archive.Id, "Sam Patel"),
            ("ProjectFileLocationCreated", drive.Id, "Alex Rivera"),
            ("ProjectFileLocationConnected", drive.Id, "Google sign-in"),
            ("ProjectFileLocationDeleted", archive.Id, "Sam Patel")
        ], events.Where(e => e.EntityType == nameof(ProjectFileLocation)).Select(e => (e.EventType, e.EntityId, e.Actor!)).ToList());
        Assert.All(events.Where(e => e.EntityType == nameof(ProjectFileLocation)), e =>
        {
            var json = (e.BeforeJson ?? "") + (e.AfterJson ?? "");
            Assert.DoesNotContain("credential", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("drive-refresh", json, StringComparison.Ordinal);
        });
        var connected = events.Single(e => e.EventType == "ProjectFileLocationConnected");
        Assert.Contains("\"connected\":false", connected.BeforeJson);
        Assert.Contains("\"connected\":true", connected.AfterJson);
        Assert.Null(events.Single(e => e.EventType == "ProjectFileLocationDeleted").AfterJson);

        Assert.Contains(events, e => e.EventType == "ProjectFileCreated" && e.EntityId == link.Id && e.Actor == "Alex Rivera");
        Assert.Contains(events, e => e.EventType == "ProjectFileCreated" && e.EntityId == upload.Id && e.Actor == "Alex Rivera");
        var moves = events.Where(e => e.EventType == "ProjectFileUpdated" && e.EntityId == upload.Id).ToList();
        Assert.Equal(2, moves.Count);
        Assert.All(moves, e => Assert.Equal("Sam Patel", e.Actor));
        Assert.Contains($"\"fileLocationId\":{archive.Id}", moves[0].AfterJson);
        Assert.Contains($"\"fileLocationId\":{host.Id}", moves[1].AfterJson);
    }

    [Fact]
    public async Task GatheringAndChecks_ListWhatTheMailHolds_WithoutHistoryEvents()
    {
        using var kit = new FileTestKit();
        var (project, account) = await kit.ProjectWithMailAsync();
        await kit.Mail.ImportAsync(account, SampleMail.Build("Jordan Ellis <jordan.ellis@example.edu>", Me, "Scope draft", "Draft attached.",
            attachments: [("scope-draft.txt", "text/plain", "Draft scope"u8.ToArray())]));

        await kit.Files.GatherAsync(project);
        await kit.Files.RefreshAllAsync(project);

        await using var db = kit.Mail.Db.CreateDbContext();
        Assert.Single(await db.ProjectFiles.AsNoTracking().Where(f => f.ProjectId == project).ToListAsync());
        Assert.False(await db.ActivityEvents.AnyAsync(e => e.ProjectId == project && e.EntityType == nameof(ProjectFile)));
    }

    [Fact]
    public async Task MicrosoftLocations_NameTheFileScopes_WhenSigningInAndRefreshing()
    {
        using var kit = new FileTestKit();
        var (project, _) = await kit.ProjectWithMailAsync();
        kit.Microsoft.Add("me-drive", "root", "OneDrive", null, folder: true);
        var location = await kit.Files.AddMicrosoftAsync(project, "My OneDrive", null, null);

        await kit.ConnectAsync(project, location.Id, microsoft: true);
        await kit.Files.BrowseAsync(project, location.Id, null);

        Assert.True(kit.Microsoft.TokenScopes.Count >= 2, "the code exchange and at least one refresh");
        Assert.All(kit.Microsoft.TokenScopes, scope =>
        {
            Assert.Equal(MicrosoftDriveClient.Scopes, scope);
            Assert.DoesNotContain("Mail.Read", scope, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task CloudFiles_AreCheckedAndReadThroughWhicheverConnectedAccountReachesThem()
    {
        using var kit = new FileTestKit();
        var (project, _) = await kit.ProjectWithMailAsync();
        kit.Google.Add("samnotes12345678", "Sam notes.pdf", "application/pdf", null, "%PDF sam");
        kit.Google.OnlyVisibleTo["samnotes12345678"] = "drive-refresh-second";
        kit.Google.Accounts["drive-refresh-second"] = "sam@example.org";
        kit.Google.Add("nobody123456789", "Nobody.pdf", "application/pdf");
        kit.Google.OnlyVisibleTo["nobody123456789"] = "drive-refresh-elsewhere";
        var first = await kit.Files.AddGoogleDriveAsync(project, "Project Drive", null, true);
        var second = await kit.Files.AddGoogleDriveAsync(project, "Sam's Drive", null, false);
        await kit.ConnectAsync(project, first.Id);
        await kit.ConnectAsync(project, second.Id, code: "second");
        var notes = await kit.Files.AddLinkAsync(project, "https://drive.google.com/file/d/samnotes12345678/view", null, "Alex Rivera");
        var nobody = await kit.Files.AddLinkAsync(project, "https://drive.google.com/file/d/nobody123456789/view", null, "Alex Rivera");

        var checkedNotes = await kit.Files.RefreshAsync(project, notes.Id);
        var checkedNobody = await kit.Files.RefreshAsync(project, nobody.Id);

        Assert.Equal(("Sam notes.pdf", "Available"), (checkedNotes.Title, checkedNotes.Access));
        Assert.StartsWith("Available to sam@example.org", checkedNotes.AccessDetail);
        Assert.Equal("%PDF sam", Encoding.UTF8.GetString((await kit.Files.GetContentAsync(project, notes.Id)).Content));
        Assert.Equal("Missing", checkedNobody.Access);
        Assert.EndsWith("Checked with owner@example.com, sam@example.org.", checkedNobody.AccessDetail);
    }

    [Fact]
    public async Task AGoogleDocSavedAsPdf_IsServedAndViewedAsThePdfCopy()
    {
        using var kit = new FileTestKit();
        var (project, _) = await kit.ProjectWithMailAsync();
        kit.Google.Add(FileTestKit.GoogleDocId, "Budget plan", "application/vnd.google-apps.document");
        var drive = await kit.Files.AddGoogleDriveAsync(project, "Project Drive", null, false);
        await kit.ConnectAsync(project, drive.Id);
        var host = await kit.Files.AddHostFolderAsync(project, "Project files", true);
        var doc = await kit.Files.AddLinkAsync(project, $"https://docs.google.com/document/d/{FileTestKit.GoogleDocId}/edit", null, "Alex Rivera");
        await kit.Files.RefreshAsync(project, doc.Id);

        var saved = await kit.Files.SaveCopyAsync(project, doc.Id, host.Id, "pdf", "Alex Rivera");

        Assert.Equal("Budget plan.pdf", saved.StoredReference);
        var content = await kit.Files.GetContentAsync(project, doc.Id);
        Assert.Equal(("Budget plan.pdf", "application/pdf"), (content.FileName, content.MimeType));
        Assert.Equal("exported Budget plan as application/pdf", Encoding.UTF8.GetString(content.Content));
        var info = await kit.Files.GetViewerInfoAsync(project, doc.Id);
        Assert.Equal(("Budget plan.pdf", "application/pdf", false), (info.FileName, info.ContentType, info.HasProviderPdf));
        Assert.NotNull(info.LocalPath);
        Assert.Equal(content.Content.Length, info.Size);
        // The PDF form is the saved copy itself: Google is not asked again.
        var requests = kit.Google.Requests.Count;
        Assert.Equal(content.Content, (await kit.Files.GetContentAsync(project, doc.Id, asPdf: true)).Content);
        Assert.Equal(requests, kit.Google.Requests.Count);
    }

    [Fact]
    public async Task AnUpload_IsCopiedFromItsSavedCopy_AndFallsBackToItsFirstCopy()
    {
        using var kit = new FileTestKit();
        var (project, _) = await kit.ProjectWithMailAsync();
        var first = await kit.Files.AddHostFolderAsync(project, "Project files", true);
        var archive = await kit.Files.AddHostFolderAsync(project, "Archive", false);
        var upload = await kit.Files.UploadAsync(project, first.Id, "notes.md", "text/markdown", new MemoryStream("# Notes"u8.ToArray()), "Alex Rivera");

        var copied = await kit.Files.SaveCopyAsync(project, upload.Id, archive.Id, null, "Alex Rivera");

        Assert.Equal(("Archive", "notes.md"), (copied.FileLocationName, copied.StoredReference));
        Assert.Equal(["notes.md"], (await kit.Files.BrowseAsync(project, archive.Id, null)).Select(i => i.Name));
        Assert.Equal(("notes.md", "text/markdown"), ((await kit.Files.GetContentAsync(project, upload.Id)).FileName,
            (await kit.Files.GetContentAsync(project, upload.Id)).MimeType));
        var notPdf = await Assert.ThrowsAsync<ValidationException>(() => kit.Files.SaveCopyAsync(project, upload.Id, archive.Id, "pdf", "Alex Rivera"));
        Assert.Contains("copied as it is", notPdf.Message);

        // Removing the copy's location points the upload at its first copy again.
        await kit.Files.RemoveLocationAsync(project, archive.Id, "Alex Rivera");
        var back = await kit.Files.GetFileAsync(project, upload.Id);
        Assert.Equal(("Project files", "notes.md"), (back.FileLocationName, back.StoredReference));
        Assert.Equal("# Notes", Encoding.UTF8.GetString((await kit.Files.GetContentAsync(project, upload.Id)).Content));

        // Copied elsewhere, it outlives its first location; losing its last copy, it leaves the list.
        var shared = await kit.Files.AddHostFolderAsync(project, "Shared", false);
        await kit.Files.SaveCopyAsync(project, upload.Id, shared.Id, null, "Alex Rivera");
        await kit.Files.RemoveLocationAsync(project, first.Id, "Alex Rivera");
        Assert.Equal("Shared", (await kit.Files.GetFileAsync(project, upload.Id)).FileLocationName);
        await kit.Files.RemoveLocationAsync(project, shared.Id, "Alex Rivera");
        Assert.Empty(await kit.Files.ListFilesAsync(project, "Upload", null));
    }

    [Fact]
    public async Task AnUploadInTheCloud_KeepsItsWebAddress_WhenItPointsAtItsFirstCopyAgain()
    {
        using var kit = new FileTestKit();
        var (project, _) = await kit.ProjectWithMailAsync();
        kit.Google.Add("folder1234567890", "Registrar", "application/vnd.google-apps.folder");
        var drive = await kit.Files.AddGoogleDriveAsync(project, "Project Drive", "https://drive.google.com/drive/u/0/folders/folder1234567890", true);
        await kit.ConnectAsync(project, drive.Id);
        var archive = await kit.Files.AddHostFolderAsync(project, "Archive", false);
        var upload = await kit.Files.UploadAsync(project, drive.Id, "notes.md", "text/markdown", new MemoryStream("# Notes"u8.ToArray()), "Alex Rivera");
        Assert.StartsWith("https://drive.google.com/file/d/", upload.SourceUrl);
        Assert.Equal(upload.SourceUrl, upload.StoredUrl);

        var copied = await kit.Files.SaveCopyAsync(project, upload.Id, archive.Id, null, "Alex Rivera");
        Assert.Null(copied.StoredUrl);
        await kit.Files.RemoveLocationAsync(project, archive.Id, "Alex Rivera");

        var back = await kit.Files.GetFileAsync(project, upload.Id);
        Assert.Equal(("Project Drive", upload.SourceUrl), (back.FileLocationName, back.StoredUrl));
    }

    [Fact]
    public async Task Gathering_ThatMeetsAFileListedAMomentAgo_AddsTheRestAndCountsItAsListed()
    {
        using var kit = new FileTestKit();
        var (project, account) = await kit.ProjectWithMailAsync();
        await kit.Mail.ImportAsync(account, SampleMail.Build("Jordan Ellis <jordan.ellis@example.edu>", Me, "Scope and budget",
            $"Draft attached. Budget: https://docs.google.com/document/d/{FileTestKit.GoogleDocId}/edit",
            attachments: [("scope-draft.txt", "text/plain", "Draft scope"u8.ToArray())]));
        var racing = new RacingDbFactory(kit.Mail.Db)
        {
            ListFirst = new ProjectFile
            {
                ProjectId = project,
                Title = "Listed first",
                SourceKind = ProjectFileSource.GoogleLink,
                SourceReference = "google:" + FileTestKit.GoogleDocId,
                SourceUrl = $"https://docs.google.com/document/d/{FileTestKit.GoogleDocId}/edit"
            }
        };

        var result = await kit.FilesOver(racing).GatherAsync(project);

        Assert.True(racing.Raced);
        Assert.Equal((1, 1), (result.Added, result.AlreadyListed));
        var files = await kit.Files.ListFilesAsync(project, null, null);
        Assert.Equal(["Listed first", "scope-draft.txt"], files.Select(f => f.Title).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task AddingALinkListedAMomentAgo_ReturnsThatEntry_WithoutAHistoryEvent()
    {
        using var kit = new FileTestKit();
        var (project, _) = await kit.ProjectWithMailAsync();
        var url = $"https://docs.google.com/document/d/{FileTestKit.GoogleDocId}/edit";
        var racing = new RacingDbFactory(kit.Mail.Db)
        {
            ListFirst = new ProjectFile
            {
                ProjectId = project,
                Title = "Listed first",
                SourceKind = ProjectFileSource.GoogleLink,
                SourceReference = "google:" + FileTestKit.GoogleDocId,
                SourceUrl = url
            }
        };

        var added = await kit.FilesOver(racing).AddLinkAsync(project, url, "Budget plan", "Alex Rivera");

        Assert.True(racing.Raced);
        Assert.Equal("Listed first", added.Title);
        Assert.Equal(added.Id, Assert.Single(await kit.Files.ListFilesAsync(project, null, null)).Id);
        await using var db = kit.Mail.Db.CreateDbContext();
        Assert.False(await db.ActivityEvents.AnyAsync(e => e.ProjectId == project && e.EntityType == nameof(ProjectFile)));
    }

    [Fact]
    public async Task AHostFolderNameOverTheLimit_IsRefused_NotShortened()
    {
        using var kit = new FileTestKit();
        var (project, _) = await kit.ProjectWithMailAsync();

        var error = await Assert.ThrowsAsync<ValidationException>(() =>
            kit.Files.AddHostFolderAsync(project, new string('f', ProjectFileStorage.MaxFolderNameLength + 1), null));
        var longest = await kit.Files.AddHostFolderAsync(project, new string('f', ProjectFileStorage.MaxFolderNameLength), null);

        Assert.Contains($"at most {ProjectFileStorage.MaxFolderNameLength} characters", error.Message);
        Assert.Equal(ProjectFileStorage.MaxFolderNameLength, longest.Name.Length);
        Assert.Single(await kit.Files.ListLocationsAsync(project));
    }

    [Fact]
    public void ALinksTitleInTheEmail_IsKeptWhole()
    {
        var title = string.Join(' ', Enumerable.Repeat("Registrar budget plan for the next three years", 10));
        var found = Assert.Single(FileLinkFinder.Find(null,
            $"<a href=\"https://docs.google.com/document/d/{FileTestKit.GoogleDocId}/edit\">{title}</a>"));

        Assert.Equal(title, found.Title);
    }

    [Fact]
    public async Task CheckAll_ChecksEveryFile_PastFiveHundred()
    {
        using var kit = new FileTestKit();
        var (project, _) = await kit.ProjectWithMailAsync();
        await using (var db = kit.Mail.Db.CreateDbContext())
        {
            db.ProjectFiles.AddRange(Enumerable.Range(1, 501).Select(i => new ProjectFile
            {
                ProjectId = project,
                Title = $"Page {i}",
                SourceKind = ProjectFileSource.WebLink,
                SourceReference = $"web:https://example.com/page/{i}",
                SourceUrl = $"https://example.com/page/{i}"
            }));
            await db.SaveChangesAsync();
        }

        var result = await kit.Files.RefreshAllAsync(project);

        Assert.Equal(501, result.Checked);
        await using var after = kit.Mail.Db.CreateDbContext();
        Assert.False(await after.ProjectFiles.AnyAsync(f => f.ProjectId == project && f.LastCheckedAt == null));
    }

    [Fact]
    public async Task ACloudFileWithASavedCopy_StillOpens_WhenItsSourceIsGone()
    {
        using var kit = new FileTestKit();
        var (project, _) = await kit.ProjectWithMailAsync();
        kit.Google.Add(FileTestKit.GoogleDocId, "Budget plan", "application/vnd.google-apps.document");
        var drive = await kit.Files.AddGoogleDriveAsync(project, "Project Drive", null, false);
        await kit.ConnectAsync(project, drive.Id);
        var host = await kit.Files.AddHostFolderAsync(project, "Project files", true);
        var doc = await kit.Files.AddLinkAsync(project, $"https://docs.google.com/document/d/{FileTestKit.GoogleDocId}/edit", null, "Alex Rivera");
        await kit.Files.RefreshAsync(project, doc.Id);
        await kit.Files.SaveCopyAsync(project, doc.Id, host.Id, "pdf", "Alex Rivera");

        kit.Google.Items.Remove(FileTestKit.GoogleDocId);
        var gone = await kit.Files.RefreshAsync(project, doc.Id);

        Assert.Equal("Missing", gone.Access);
        Assert.True(ProjectFilesView.CanView(gone));
        var info = await kit.Files.GetViewerInfoAsync(project, doc.Id);
        Assert.Equal(("Budget plan.pdf", "application/pdf"), (info.FileName, info.ContentType));
        Assert.NotNull(info.LocalPath);
        Assert.False(ProjectFilesView.CanView(gone with { StoredReference = null, StoredUrl = null, FileLocationId = null }));
    }

    [Fact]
    public async Task TheFileList_HoldsEveryFile_PastAThousand()
    {
        using var kit = new FileTestKit();
        var (project, _) = await kit.ProjectWithMailAsync();
        await using (var db = kit.Mail.Db.CreateDbContext())
        {
            db.ProjectFiles.AddRange(Enumerable.Range(1, 1001).Select(i => new ProjectFile
            {
                ProjectId = project,
                Title = $"Page {i}",
                SourceKind = ProjectFileSource.WebLink,
                SourceReference = $"web:https://example.com/page/{i}",
                SourceUrl = $"https://example.com/page/{i}"
            }));
            await db.SaveChangesAsync();
        }

        Assert.Equal(1001, (await kit.Files.ListFilesAsync(project, null, null)).Count);
    }

    [Fact]
    public async Task CheckingAnUploadInTheCloud_AsksItsLocation()
    {
        using var kit = new FileTestKit();
        var (project, _) = await kit.ProjectWithMailAsync();
        kit.Google.Add("folder1234567890", "Registrar", "application/vnd.google-apps.folder");
        var drive = await kit.Files.AddGoogleDriveAsync(project, "Project Drive", "https://drive.google.com/drive/u/0/folders/folder1234567890", true);
        await kit.ConnectAsync(project, drive.Id);
        var upload = await kit.Files.UploadAsync(project, drive.Id, "notes.md", "text/markdown", new MemoryStream("# Notes"u8.ToArray()), "Alex Rivera");
        Assert.Equal("Available", (await kit.Files.RefreshAsync(project, upload.Id)).Access);

        kit.Google.Forbidden.Add(upload.StoredReference!);
        Assert.Equal("NoAccess", (await kit.Files.RefreshAsync(project, upload.Id)).Access);
        kit.Google.Forbidden.Clear();
        kit.Google.Items.Remove(upload.StoredReference!);
        var gone = await kit.Files.RefreshAsync(project, upload.Id);

        Assert.Equal("Missing", gone.Access);
        Assert.Contains("File not found", gone.AccessDetail);
    }

    [Fact]
    public async Task AnAttachmentWhoseCloudCopyIsGone_StillComesFromTheEmail()
    {
        using var kit = new FileTestKit();
        var (project, account) = await kit.ProjectWithMailAsync();
        kit.Google.Add("folder1234567890", "Registrar", "application/vnd.google-apps.folder");
        var drive = await kit.Files.AddGoogleDriveAsync(project, "Project Drive", "https://drive.google.com/drive/u/0/folders/folder1234567890", true);
        await kit.ConnectAsync(project, drive.Id);
        await kit.Mail.ImportAsync(account, SampleMail.Build("Jordan Ellis <jordan.ellis@example.edu>", Me, "Scope draft", "Draft attached.",
            attachments: [("scope-draft.txt", "text/plain", "Draft scope"u8.ToArray())]));
        await kit.Files.GatherAsync(project);
        var attachment = Assert.Single(await kit.Files.ListFilesAsync(project, "MailAttachment", null));
        var saved = await kit.Files.SaveCopyAsync(project, attachment.Id, drive.Id, null, "Alex Rivera");

        kit.Google.Items.Remove(saved.StoredReference!);

        Assert.Equal("Available", (await kit.Files.RefreshAsync(project, attachment.Id)).Access);
        Assert.Equal("Draft scope", Encoding.UTF8.GetString((await kit.Files.GetContentAsync(project, attachment.Id)).Content));
    }

    [Fact]
    public async Task BrowsingAFolder_ReadsEveryPage_AndARepeatedPageFailsInsteadOfShowingPart()
    {
        using var kit = new FileTestKit();
        var (project, _) = await kit.ProjectWithMailAsync();
        kit.Google.Add("folder1234567890", "Registrar", "application/vnd.google-apps.folder");
        foreach (var i in Enumerable.Range(1, 25)) kit.Google.Add($"file{i:D10}", $"Report {i:D2}.pdf", "application/pdf", "folder1234567890");
        var drive = await kit.Files.AddGoogleDriveAsync(project, "Project Drive", "https://drive.google.com/drive/u/0/folders/folder1234567890", true);
        await kit.ConnectAsync(project, drive.Id);
        kit.Google.ListPageSize = 1;

        Assert.Equal(25, (await kit.Files.BrowseAsync(project, drive.Id, null)).Count);

        kit.Google.RepeatedPageToken = "7";
        var error = await Assert.ThrowsAsync<GoogleDriveException>(() => kit.Files.BrowseAsync(project, drive.Id, null));
        Assert.Contains("incomplete", error.Message);
    }

    [Fact]
    public async Task AFileWhoseCloudCopyIsGone_OpensFromItsSourceWithTheSourcesType()
    {
        using var kit = new FileTestKit();
        var (project, _) = await kit.ProjectWithMailAsync();
        kit.Google.Add("folder1234567890", "Registrar", "application/vnd.google-apps.folder");
        kit.Google.Add(FileTestKit.GoogleDocId, "Budget plan", "application/vnd.google-apps.document");
        var drive = await kit.Files.AddGoogleDriveAsync(project, "Project Drive", "https://drive.google.com/drive/u/0/folders/folder1234567890", true);
        await kit.ConnectAsync(project, drive.Id);
        var doc = await kit.Files.AddLinkAsync(project, $"https://docs.google.com/document/d/{FileTestKit.GoogleDocId}/edit", null, "Alex Rivera");
        await kit.Files.RefreshAsync(project, doc.Id);
        var saved = await kit.Files.SaveCopyAsync(project, doc.Id, drive.Id, "pdf", "Alex Rivera");
        Assert.Equal("Budget plan.pdf", (await kit.Files.GetViewerInfoAsync(project, doc.Id)).FileName);

        kit.Google.Items.Remove(saved.StoredReference!);
        var info = await kit.Files.GetViewerInfoAsync(project, doc.Id);
        var content = await kit.Files.GetContentAsync(project, doc.Id);
        // The viewer then asks for the provider's PDF form, which no longer depends on the deleted copy.
        var pdf = await kit.Files.GetContentAsync(project, doc.Id, asPdf: true);

        Assert.Equal(("Budget plan.docx", true), (info.FileName, info.HasProviderPdf));
        Assert.Equal("Budget plan.docx", content.FileName);
        Assert.Equal("exported Budget plan as application/pdf", Encoding.UTF8.GetString(pdf.Content));
    }

    [Fact]
    public async Task AnAttachmentWhoseCopyLocationsSignInLapsed_StillComesFromTheEmail()
    {
        using var kit = new FileTestKit();
        var (project, account) = await kit.ProjectWithMailAsync();
        kit.Google.Add("folder1234567890", "Registrar", "application/vnd.google-apps.folder");
        var drive = await kit.Files.AddGoogleDriveAsync(project, "Project Drive", "https://drive.google.com/drive/u/0/folders/folder1234567890", true);
        await kit.ConnectAsync(project, drive.Id);
        await kit.Mail.ImportAsync(account, SampleMail.Build("Jordan Ellis <jordan.ellis@example.edu>", Me, "Scope draft", "Draft attached.",
            attachments: [("scope-draft.txt", "text/plain", "Draft scope"u8.ToArray())]));
        await kit.Files.GatherAsync(project);
        var attachment = Assert.Single(await kit.Files.ListFilesAsync(project, "MailAttachment", null));
        await kit.Files.SaveCopyAsync(project, attachment.Id, drive.Id, null, "Alex Rivera");

        kit.Google.RevokedRefreshTokens.Add("drive-refresh");

        Assert.Equal("Draft scope", Encoding.UTF8.GetString((await kit.Files.GetContentAsync(project, attachment.Id)).Content));
        Assert.Equal("Available", (await kit.Files.RefreshAsync(project, attachment.Id)).Access);
    }

    [Fact]
    public async Task CloudFilesWhoseSignInLapsed_AreCheckedAsNoAccess_AndCheckingAndGatheringGoOn()
    {
        using var kit = new FileTestKit();
        var (project, account) = await kit.ProjectWithMailAsync();
        kit.Google.Add("budget1234567890", "Budget.pdf", "application/pdf");
        kit.Google.Add("minutes123456789", "Minutes.pdf", "application/pdf");
        var drive = await kit.Files.AddGoogleDriveAsync(project, "Project Drive", null, true);
        await kit.ConnectAsync(project, drive.Id);
        var budget = await kit.Files.AddLinkAsync(project, "https://drive.google.com/file/d/budget1234567890/view", null, "Alex Rivera");
        await kit.Files.AddLinkAsync(project, "https://drive.google.com/file/d/minutes123456789/view", null, "Alex Rivera");
        kit.Google.RevokedRefreshTokens.Add("drive-refresh");

        var one = await kit.Files.RefreshAsync(project, budget.Id);
        var all = await kit.Files.RefreshAllAsync(project);

        Assert.Equal("NoAccess", one.Access);
        Assert.Contains("no longer accepts the sign-in", one.AccessDetail);
        Assert.Equal((2, 2), (all.Checked, all.NoAccess));
        await kit.Mail.ImportAsync(account, SampleMail.Build("Jordan Ellis <jordan.ellis@example.edu>", Me, "Plan",
            "The plan: https://drive.google.com/file/d/plan123456789012/view"));
        var gathered = await kit.Files.GatherAsync(project);
        Assert.Equal((1, 1), (gathered.Added, gathered.Checked));
    }

    [Fact]
    public async Task AnUpload_KeepsItsWholeName_AndOnlyItsStoredCopyGetsASafeName()
    {
        using var kit = new FileTestKit();
        var (project, _) = await kit.ProjectWithMailAsync();
        var host = await kit.Files.AddHostFolderAsync(project, "Project files", null);
        const string name = "Admissions portal transcript upload step requirements and acceptance notes for the January release with registrar and finance office sign-off v2.txt";
        Assert.True(name.Length > 120);

        var uploaded = await kit.Files.UploadAsync(project, host.Id, name, "text/plain", new MemoryStream("Notes"u8.ToArray()), "Alex Rivera");

        Assert.Equal(name, uploaded.Title);
        Assert.Equal(name, (await kit.Files.GetFileAsync(project, uploaded.Id)).Title);
        Assert.True(uploaded.StoredReference!.Length <= 120, uploaded.StoredReference);
        Assert.Equal("Notes", Encoding.UTF8.GetString((await kit.Files.GetContentAsync(project, uploaded.Id)).Content));
    }

    [Fact]
    public async Task AnUploadWhoseRecordFailsToSave_LeavesNoCopyInTheFolder()
    {
        using var kit = new FileTestKit();
        var (project, _) = await kit.ProjectWithMailAsync();
        var host = await kit.Files.AddHostFolderAsync(project, "Project files", null);
        var failing = kit.FilesOver(new FailingFileSaves(kit.Mail.Db));

        await Assert.ThrowsAnyAsync<Exception>(() =>
            failing.UploadAsync(project, host.Id, "minutes.txt", "text/plain", new MemoryStream("Minutes"u8.ToArray()), "Alex Rivera"));

        Assert.Empty(await kit.Files.BrowseAsync(project, host.Id, null));
        Assert.Empty(await kit.Files.ListFilesAsync(project, null, null));
    }

    /// <summary>A database whose saves of a new workspace file fail (test double: test project only).</summary>
    private sealed class FailingFileSaves(SqliteTestFactory inner) : IDbContextFactory<KanbanFlow.Data.AppDbContext>
    {
        private sealed class Refuse : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
        {
            public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(
                Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData,
                Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
                eventData.Context!.ChangeTracker.Entries<ProjectFile>().Any(e => e.State == EntityState.Added)
                    ? throw new DbUpdateException("The database is busy.")
                    : base.SavingChangesAsync(eventData, result, cancellationToken);
        }

        public KanbanFlow.Data.AppDbContext CreateDbContext() =>
            new(new DbContextOptionsBuilder<KanbanFlow.Data.AppDbContext>(inner.Options).AddInterceptors(new Refuse()).Options);

        public Task<KanbanFlow.Data.AppDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) => Task.FromResult(CreateDbContext());
    }

    [Fact]
    public async Task AGoogleDocTitledLikeAPdf_IsExportedAsAPdf_NotServedAsOne()
    {
        using var kit = new FileTestKit();
        var (project, _) = await kit.ProjectWithMailAsync();
        kit.Google.Add("reportdoc1234567", "Report.pdf", "application/vnd.google-apps.document", null, "Report body");
        var drive = await kit.Files.AddGoogleDriveAsync(project, "Project Drive", null, true);
        await kit.ConnectAsync(project, drive.Id);
        var report = await kit.Files.AddLinkAsync(project, "https://docs.google.com/document/d/reportdoc1234567/edit", null, "Alex Rivera");
        await kit.Files.RefreshAsync(project, report.Id);

        var pdf = await kit.Files.GetContentAsync(project, report.Id, asPdf: true);

        Assert.Equal("exported Report.pdf as application/pdf", Encoding.UTF8.GetString(pdf.Content));
    }

    [Fact]
    public void ALinksTextThatOnlySaysWhereToClick_IsNotItsTitle()
    {
        var url = $"https://docs.google.com/document/d/{FileTestKit.GoogleDocId}/edit";

        Assert.Null(Assert.Single(FileLinkFinder.Find(null, $"The budget is <a href=\"{url}\">here</a>.")).Title);
        Assert.Null(Assert.Single(FileLinkFinder.Find(null, $"<a href=\"{url}\">Click here!</a>")).Title);
        Assert.Equal("Budget plan", Assert.Single(FileLinkFinder.Find(null, $"<a href=\"{url}\">Budget plan</a>")).Title);
    }

    [Fact]
    public async Task DeletingAProject_RecordsTheRemovalOfItsFilesAndLocations()
    {
        using var kit = new FileTestKit();
        var (project, _) = await kit.ProjectWithMailAsync();
        var host = await kit.Files.AddHostFolderAsync(project, "Project files", null);
        await kit.Files.AddLinkAsync(project, "https://www.example.edu/registrar/policy", "Registrar policy", "Alex Rivera");
        await kit.Files.UploadAsync(project, host.Id, "minutes.txt", "text/plain", new MemoryStream("Minutes"u8.ToArray()), "Alex Rivera");

        await new TaskService(kit.Mail.Db).DeleteProjectAsync(project, "test-deleter");

        await using var db = kit.Mail.Db.CreateDbContext();
        Assert.False(await db.ProjectFiles.AnyAsync());
        Assert.False(await db.ProjectFileLocations.AnyAsync());
        Assert.Equal(2, await db.ActivityEvents.CountAsync(a => a.EventType == "ProjectFileDeleted" && a.Actor == "test-deleter"));
        Assert.Equal(1, await db.ActivityEvents.CountAsync(a => a.EventType == "ProjectFileLocationDeleted" && a.Actor == "test-deleter"));
    }

    [Fact]
    public async Task NamesAndTitlesAPersonGives_AreNeverShortened_TooLongIsRefused()
    {
        using var kit = new FileTestKit();
        var (project, _) = await kit.ProjectWithMailAsync();

        var name = await Assert.ThrowsAsync<ValidationException>(() => kit.Files.AddGoogleDriveAsync(project, new string('n', 201), null, null));
        var title = await Assert.ThrowsAsync<ValidationException>(() =>
            kit.Files.AddLinkAsync(project, "https://example.com/handbook", new string('t', 501), "Alex Rivera"));

        Assert.Contains("at most 200 characters", name.Message);
        Assert.Contains("at most 500 characters", title.Message);
        Assert.Empty(await kit.Files.ListLocationsAsync(project));
        Assert.Empty(await kit.Files.ListFilesAsync(project, null, null));
    }
}
