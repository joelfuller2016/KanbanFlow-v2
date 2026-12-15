using System.Text;
using System.Text.Json;
using KanbanFlow.Components.Shared;
using KanbanFlow.Models;
using KanbanFlow.Services;
using KanbanFlow.Services.ExternalSync;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace KanbanFlow.Tests;

public sealed class ProjectSyncServiceTests
{
    [Fact]
    public void SchemaPatcher_EnsureProjectSyncColumns_AddsColumnsToLegacyTable_AndIsIdempotent()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();

        using (var create = connection.CreateCommand())
        {
            create.CommandText = """
                CREATE TABLE Projects (
                    Id INTEGER NOT NULL CONSTRAINT PK_Projects PRIMARY KEY AUTOINCREMENT,
                    Name TEXT NOT NULL,
                    Description TEXT NULL,
                    Goals TEXT NULL,
                    Readme TEXT NULL,
                    CreatedAt TEXT NOT NULL,
                    UpdatedAt TEXT NOT NULL
                );
                INSERT INTO Projects (Name, CreatedAt, UpdatedAt)
                VALUES ('Legacy Project', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z');
                """;
            create.ExecuteNonQuery();
        }

        KanbanFlow.Data.SchemaPatcher.EnsureProjectSyncColumns(connection);
        KanbanFlow.Data.SchemaPatcher.EnsureProjectSyncColumns(connection);

        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var pragma = connection.CreateCommand())
        {
            pragma.CommandText = "PRAGMA table_info('Projects')";
            using var reader = pragma.ExecuteReader();
            while (reader.Read())
                columns.Add(reader.GetString(1));
        }

        Assert.Contains("SyncProvider", columns);
        Assert.Contains("SyncDirection", columns);
        Assert.Contains("SyncEnabled", columns);
        Assert.Contains("SyncIntervalHours", columns);
        Assert.Contains("SyncOrganization", columns);
        Assert.Contains("SyncProject", columns);
        Assert.Contains("SyncAssigneeFilter", columns);
        Assert.Contains("LastSyncedAtUtc", columns);
        Assert.Contains("LastSyncSummary", columns);
        Assert.Contains("LastSyncError", columns);

        using var check = connection.CreateCommand();
        check.CommandText = "SELECT SyncProvider, SyncDirection, SyncEnabled, SyncIntervalHours FROM Projects WHERE Id = 1";
        using var row = check.ExecuteReader();
        Assert.True(row.Read());
        Assert.Equal(0, row.GetInt32(0));
        Assert.Equal(0, row.GetInt32(1));
        Assert.Equal(0, row.GetInt32(2));
        Assert.Equal(24, row.GetInt32(3));
    }

    [Fact]
    public void AzureDevOpsTrackerClient_MapsStatesPrioritiesHtmlAndOrgUrls()
    {
        Assert.Equal(WorkStatus.Todo, AzureDevOpsTrackerClient.MapAzureState("New"));
        Assert.Equal(WorkStatus.Todo, AzureDevOpsTrackerClient.MapAzureState("To Do"));
        Assert.Equal(WorkStatus.InProgress, AzureDevOpsTrackerClient.MapAzureState("Active"));
        Assert.Equal(WorkStatus.Review, AzureDevOpsTrackerClient.MapAzureState("Resolved"));
        Assert.Equal(WorkStatus.Review, AzureDevOpsTrackerClient.MapAzureState("Ready for QA"));
        Assert.Equal(WorkStatus.Done, AzureDevOpsTrackerClient.MapAzureState("Closed"));
        Assert.Equal(WorkStatus.Backlog, AzureDevOpsTrackerClient.MapAzureState("Investigating"));

        Assert.Equal(TaskPriority.Critical, AzureDevOpsTrackerClient.MapAzurePriority(1));
        Assert.Equal(TaskPriority.High, AzureDevOpsTrackerClient.MapAzurePriority(2));
        Assert.Equal(TaskPriority.Medium, AzureDevOpsTrackerClient.MapAzurePriority(3));
        Assert.Equal(TaskPriority.Low, AzureDevOpsTrackerClient.MapAzurePriority(4));
        Assert.Equal(TaskPriority.Medium, AzureDevOpsTrackerClient.MapAzurePriority(null));

        var cleaned = AzureDevOpsTrackerClient.CleanHtmlToMarkdown(
            "<p>Check &amp; verify <b>email</b><script>alert(1)</script></p><ul><li>Step 1</li><li>Step 2</li></ul>");
        Assert.Equal("Check & verify email\n\n- Step 1\n- Step 2", cleaned);

        Assert.Equal(("https://dev.azure.com/example-org", "example-org"),
            AzureDevOpsTrackerClient.NormalizeOrganization("example-org"));
        Assert.Equal(("https://dev.azure.com/example-org", "example-org"),
            AzureDevOpsTrackerClient.NormalizeOrganization("https://dev.azure.com/example-org/"));
        Assert.Equal(("https://example-org.visualstudio.com", "example-org"),
            AzureDevOpsTrackerClient.NormalizeOrganization("https://example-org.visualstudio.com"));

        Assert.Throws<ValidationException>(() => AzureDevOpsTrackerClient.NormalizeOrganization("http://dev.azure.com/example-org"));
        Assert.Throws<ValidationException>(() => AzureDevOpsTrackerClient.NormalizeOrganization("https://example.com/example-org"));
    }

    [Fact]
    public void ExternalWorkItemPresentation_ResolvesAzureDevOpsAndRejectsUntrustedHosts()
    {
        var adoLink = new ExternalWorkItemLink
        {
            Id = 1,
            TaskId = 10,
            Provider = ExternalProvider.AzureDevOps,
            State = ExternalLinkState.Active,
            RepositoryExternalId = "ado:example-org/sample%20portal",
            RepositoryOwner = "example-org",
            RepositoryName = "sample portal",
            ExternalNodeId = "ado:example-org/sample%20portal:8347",
            ExternalNumber = 8347,
            Url = "https://dev.azure.com/example-org/sample%20portal/_workitems/edit/8347"
        };

        var resolved = ExternalWorkItemPresentation.FindActiveExternalWorkItem([adoLink], null);
        Assert.NotNull(resolved);
        Assert.Equal(ExternalProvider.AzureDevOps, resolved.Provider);
        Assert.Equal("ADO #8347", resolved.Label);
        Assert.Equal(adoLink.Url, resolved.Url);

        adoLink.Url = "https://evil.example.com/workitems/8347";
        Assert.Null(ExternalWorkItemPresentation.FindActiveExternalWorkItem([adoLink], null));

        var ghLink = new ExternalWorkItemLink
        {
            Id = 2,
            TaskId = 10,
            Provider = ExternalProvider.GitHub,
            State = ExternalLinkState.Active,
            RepositoryExternalId = "R_repo",
            RepositoryOwner = "joelfuller2016",
            RepositoryName = "KanbanFlow-v2",
            ExternalNodeId = "I_336",
            ExternalNumber = 336,
            Url = "https://github.com/joelfuller2016/KanbanFlow-v2/issues/336"
        };

        var ghResolved = ExternalWorkItemPresentation.FindActiveExternalWorkItem([ghLink], null);
        Assert.NotNull(ghResolved);
        Assert.Equal(ExternalProvider.GitHub, ghResolved.Provider);
        Assert.Equal("#336", ghResolved.Label);
    }

    [Fact]
    public async Task SyncProjectAsync_PullsAreaHierarchy_UpdatesIdempotently_AndLeavesLocalOnlyTasksUntouched()
    {
        using var factory = new SqliteTestFactory();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 11, 18, 0, 0, TimeSpan.Zero));
        var fakeClient = new FakeTrackerClient(ProjectSyncProvider.AzureDevOps);

        int projectId;
        int localFeatureId;
        int localTaskId;

        await using (var db = await factory.CreateDbContextAsync())
        {
            var project = new Project
            {
                Name = "Public Website Modernization",
                SyncProvider = ProjectSyncProvider.AzureDevOps,
                SyncDirection = ProjectSyncDirection.LocalOnly,
                SyncEnabled = true,
                SyncIntervalHours = 24,
                SyncOrganization = "https://dev.azure.com/example-org",
                SyncProject = "sample portal",
                SyncAssigneeFilter = "@Me"
            };
            var localFeature = new Feature
            {
                Project = project,
                Name = "Local Notes",
                SortOrder = 1
            };
            var localTask = new TaskItem
            {
                Feature = localFeature,
                Name = "Local spike note",
                Description = "Created manually on this PC",
                Status = WorkStatus.Todo,
                Priority = TaskPriority.Low,
                Assignee = "Alex Rivera",
                SortOrder = 1.0
            };

            db.Projects.Add(project);
            db.Features.Add(localFeature);
            db.Tasks.Add(localTask);
            await db.SaveChangesAsync();

            projectId = project.Id;
            localFeatureId = localFeature.Id;
            localTaskId = localTask.Id;
        }

        fakeClient.Items =
        [
            RemoteAdoItem(8347, "Sample Hub PDF Fix", WorkStatus.Todo, TaskPriority.Critical,
                "Rivera, Alex", @"sample portal\QA Testing Team\QA Bug Tracking board"),
            RemoteAdoItem(8227, "Feedback Form / Contact Us", WorkStatus.InProgress, TaskPriority.High,
                "Rivera, Alex", @"sample portal\Content Updates\About the Portal")
        ];

        using var tempAttachments = new TempAttachmentRoot();
        var service = new ProjectSyncService(
            factory,
            [fakeClient],
            new TaskAttachmentStorage(tempAttachments.Path),
            clock,
            NullLogger<ProjectSyncService>.Instance);

        // Pass 1: Initial pull creates 2 synced tasks under hierarchical Area features & preserves local task.
        var pass1 = await service.SyncProjectAsync(projectId, "sync");
        Assert.True(pass1.Succeeded);
        Assert.Equal(2, pass1.Created);
        Assert.Equal(0, pass1.Updated);
        Assert.Equal(0, pass1.Unchanged);
        Assert.Equal(1, pass1.LocalOnlyUntouched);
        Assert.Equal(0, pass1.Pushed);

        await using (var db = await factory.CreateDbContextAsync())
        {
            var features = await db.Features.Where(f => f.ProjectId == projectId).ToListAsync();
            Assert.Contains(features, f => f.Name == "QA Testing Team" && f.ParentFeatureId == null);
            var qaParent = features.Single(f => f.Name == "QA Testing Team");
            Assert.Contains(features, f => f.Name == "QA Bug Tracking board" && f.ParentFeatureId == qaParent.Id);
            Assert.DoesNotContain(features, f => f.Name.Equals("sample portal", StringComparison.OrdinalIgnoreCase));

            var links = await db.ExternalWorkItemLinks.Where(l => l.Task.Feature.ProjectId == projectId).ToListAsync();
            Assert.Equal(2, links.Count);
            Assert.All(links, l => Assert.Equal(ExternalProvider.AzureDevOps, l.Provider));

            var localTask = await db.Tasks.SingleAsync(t => t.Id == localTaskId);
            Assert.Equal(localFeatureId, localTask.FeatureId);
            Assert.Equal("Local spike note", localTask.Name);
            Assert.Equal("Created manually on this PC", localTask.Description);
        }

        // Pass 2: Idempotent re-sync produces 0 creates and 0 updates.
        clock.Advance(TimeSpan.FromHours(1));
        var pass2 = await service.SyncProjectAsync(projectId, "sync");
        Assert.True(pass2.Succeeded);
        Assert.Equal(0, pass2.Created);
        Assert.Equal(0, pass2.Updated);
        Assert.Equal(2, pass2.Unchanged);
        Assert.Equal(1, pass2.LocalOnlyUntouched);
        Assert.Equal(0, pass2.Pushed);

        // Pass 3: Remote update moves 8347 -> Review and closes/reassigns 8227 outside query filter.
        clock.Advance(TimeSpan.FromHours(1));
        fakeClient.Items =
        [
            RemoteAdoItem(8347, "Sample Hub PDF Fix", WorkStatus.Review, TaskPriority.High,
                "Rivera, Alex", @"sample portal\QA Testing Team\QA Bug Tracking board", matchesQuery: true),
            RemoteAdoItem(8227, "Feedback Form / Contact Us", WorkStatus.Done, TaskPriority.High,
                "Other Dev", @"sample portal\Content Updates\About the Portal", matchesQuery: false)
        ];

        var pass3 = await service.SyncProjectAsync(projectId, "sync");
        Assert.True(pass3.Succeeded);
        Assert.Equal(0, pass3.Created);
        Assert.Equal(2, pass3.Updated);
        Assert.Equal(1, pass3.LocalOnlyUntouched);
        Assert.Equal(0, pass3.Pushed);

        await using (var db = await factory.CreateDbContextAsync())
        {
            var closedTask = await db.Tasks
                .Include(t => t.ExternalLinks)
                .SingleAsync(t => t.ExternalLinks.Any(l => l.ExternalNumber == 8227));
            Assert.Equal(WorkStatus.Done, closedTask.Status);
            Assert.NotNull(closedTask.CompletedAt);
            Assert.Equal("Other Dev", closedTask.Assignee);

            var localTask = await db.Tasks.SingleAsync(t => t.Id == localTaskId);
            Assert.Equal(WorkStatus.Todo, localTask.Status);
            Assert.Equal("Local spike note", localTask.Name);
        }
    }

    [Fact]
    public async Task SyncProjectAsync_TwoWayMode_PullsLocallyWithoutPushing()
    {
        using var factory = new SqliteTestFactory();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 11, 18, 0, 0, TimeSpan.Zero));
        var fakeClient = new FakeTrackerClient(ProjectSyncProvider.AzureDevOps)
        {
            Items =
            [
                RemoteAdoItem(7901, "Mobile Navigation Alignment", WorkStatus.InProgress, TaskPriority.High,
                    "Rivera, Alex", @"sample portal\QA Testing Team\QA Bug Tracking board")
            ]
        };

        int projectId;
        await using (var db = await factory.CreateDbContextAsync())
        {
            var project = new Project
            {
                Name = "TwoWay Pull Safety",
                SyncProvider = ProjectSyncProvider.AzureDevOps,
                SyncDirection = ProjectSyncDirection.TwoWay,
                SyncOrganization = "https://dev.azure.com/example-org",
                SyncProject = "sample portal"
            };
            db.Projects.Add(project);
            await db.SaveChangesAsync();
            projectId = project.Id;
        }

        using var tempAttachments = new TempAttachmentRoot();
        var service = new ProjectSyncService(
            factory,
            [fakeClient],
            new TaskAttachmentStorage(tempAttachments.Path),
            clock,
            NullLogger<ProjectSyncService>.Instance);
        var result = await service.SyncProjectAsync(projectId, "User");

        Assert.True(result.Succeeded);
        Assert.Equal(ProjectSyncDirection.TwoWay, result.Direction);
        Assert.Equal(0, result.Pushed);
        Assert.Contains("Outbound push is not enabled yet", result.Summary, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SyncDueProjectsAsync_OnlyRunsEnabledProjectsWhoseIntervalHasElapsed()
    {
        using var factory = new SqliteTestFactory();
        var now = new DateTimeOffset(2026, 12, 11, 18, 0, 0, TimeSpan.Zero);
        var clock = new FakeTimeProvider(now);
        var fakeClient = new FakeTrackerClient(ProjectSyncProvider.AzureDevOps);

        int dueNeverSyncedId, dueExpiredId, freshId, disabledId;
        await using (var db = await factory.CreateDbContextAsync())
        {
            var p1 = new Project
            {
                Name = "Due Never Synced",
                SyncProvider = ProjectSyncProvider.AzureDevOps,
                SyncEnabled = true,
                SyncIntervalHours = 24,
                LastSyncedAtUtc = null
            };
            var p2 = new Project
            {
                Name = "Due Stale 25h",
                SyncProvider = ProjectSyncProvider.AzureDevOps,
                SyncEnabled = true,
                SyncIntervalHours = 24,
                LastSyncedAtUtc = now.UtcDateTime.AddHours(-25)
            };
            var p3 = new Project
            {
                Name = "Recent 4h",
                SyncProvider = ProjectSyncProvider.AzureDevOps,
                SyncEnabled = true,
                SyncIntervalHours = 24,
                LastSyncedAtUtc = now.UtcDateTime.AddHours(-4)
            };
            var p4 = new Project
            {
                Name = "Disabled",
                SyncProvider = ProjectSyncProvider.AzureDevOps,
                SyncEnabled = false,
                SyncIntervalHours = 24,
                LastSyncedAtUtc = null
            };
            db.Projects.AddRange(p1, p2, p3, p4);
            await db.SaveChangesAsync();
            dueNeverSyncedId = p1.Id;
            dueExpiredId = p2.Id;
            freshId = p3.Id;
            disabledId = p4.Id;
        }

        using var tempAttachments = new TempAttachmentRoot();
        var service = new ProjectSyncService(
            factory,
            [fakeClient],
            new TaskAttachmentStorage(tempAttachments.Path),
            clock,
            NullLogger<ProjectSyncService>.Instance);
        var ran = await service.SyncDueProjectsAsync();

        Assert.Equal(2, ran);
        Assert.Equal([dueNeverSyncedId, dueExpiredId], fakeClient.RequestedProjectIds);

        await using (var db = await factory.CreateDbContextAsync())
        {
            Assert.Equal(now.UtcDateTime, (await db.Projects.FindAsync(dueNeverSyncedId))!.LastSyncedAtUtc);
            Assert.Equal(now.UtcDateTime, (await db.Projects.FindAsync(dueExpiredId))!.LastSyncedAtUtc);
            Assert.Equal(now.UtcDateTime.AddHours(-4), (await db.Projects.FindAsync(freshId))!.LastSyncedAtUtc);
            Assert.Null((await db.Projects.FindAsync(disabledId))!.LastSyncedAtUtc);
        }
    }

    private static RemoteWorkItem RemoteAdoItem(
        int id,
        string title,
        WorkStatus status,
        TaskPriority priority,
        string? assignee,
        string? areaPath,
        bool matchesQuery = true) =>
        new(
            Provider: ExternalProvider.AzureDevOps,
            ExternalNumber: id,
            ExternalNodeId: $"ado:example-org/sample portal:{id}",
            RepositoryExternalId: "ado:example-org/sample portal",
            RepositoryOwner: "example-org",
            RepositoryName: "sample portal",
            Title: title,
            Description: $"**Azure DevOps:** #{id}",
            WorkItemType: "Bug",
            RemoteState: status.ToString(),
            MappedStatus: status,
            MappedPriority: priority,
            Assignee: assignee,
            AreaPath: areaPath,
            IterationPath: "sample portal",
            Tags: null,
            WebUrl: $"https://dev.azure.com/example-org/sample%20portal/_workitems/edit/{id}",
            ChangedAtUtc: DateTime.UtcNow,
            MatchesQuery: matchesQuery);

    [Fact]
    public void SchemaPatcher_EnsureTaskAttachmentsTable_CreatesTableAndUniqueIndex_Idempotently()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();

        using (var create = connection.CreateCommand())
        {
            create.CommandText = """
                PRAGMA foreign_keys = ON;
                CREATE TABLE Tasks (
                    Id INTEGER NOT NULL CONSTRAINT PK_Tasks PRIMARY KEY AUTOINCREMENT,
                    Name TEXT NOT NULL
                );
                INSERT INTO Tasks (Id, Name) VALUES (1, 'Seeded Task');
                CREATE TABLE TaskAttachments (
                    Id INTEGER NOT NULL CONSTRAINT PK_TaskAttachments PRIMARY KEY AUTOINCREMENT,
                    TaskItemId INTEGER NOT NULL,
                    CONSTRAINT FK_TaskAttachments_TaskItems_TaskItemId FOREIGN KEY (TaskItemId)
                        REFERENCES TaskItems (Id) ON DELETE CASCADE
                );
                """;
            create.ExecuteNonQuery();
        }

        KanbanFlow.Data.SchemaPatcher.EnsureTaskAttachmentsTable(connection);
        KanbanFlow.Data.SchemaPatcher.EnsureTaskAttachmentsTable(connection);

        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var pragma = connection.CreateCommand())
        {
            pragma.CommandText = "PRAGMA table_info('TaskAttachments')";
            using var reader = pragma.ExecuteReader();
            while (reader.Read())
                columns.Add(reader.GetString(1));
        }

        Assert.Contains("Id", columns);
        Assert.Contains("TaskItemId", columns);
        Assert.Contains("ExternalAttachmentId", columns);
        Assert.Contains("SourceUrl", columns);
        Assert.Contains("FileName", columns);
        Assert.Contains("ContentType", columns);
        Assert.Contains("SizeBytes", columns);
        Assert.Contains("RelativePath", columns);
        Assert.Contains("IsInline", columns);
        Assert.Contains("Comment", columns);
        Assert.Contains("CreatedAt", columns);

        var indexes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var idx = connection.CreateCommand())
        {
            idx.CommandText = "PRAGMA index_list('TaskAttachments')";
            using var reader = idx.ExecuteReader();
            while (reader.Read())
                indexes.Add(reader.GetString(1));
        }

        Assert.Contains("IX_TaskAttachments_TaskItemId_ExternalAttachmentId", indexes);

        using var insert = connection.CreateCommand();
        insert.CommandText = """
            INSERT INTO TaskAttachments
                (TaskItemId, ExternalAttachmentId, SourceUrl, FileName, ContentType, SizeBytes, RelativePath, IsInline, CreatedAt)
            VALUES
                (1, 'att-1', 'https://dev.azure.com/example-org/shot.png', 'shot.png', 'image/png', 8, 'tasks/1/att-1-shot.png', 0, '2026-12-11T18:00:00Z');
            """;
        Assert.Equal(1, insert.ExecuteNonQuery());
    }

    [Fact]
    public void AzureDevOpsTrackerClient_ConvertHtmlToMarkdown_And_ParseUpdateRevision_HandlesImagesLinksAndInitialState()
    {
        var imgGuid1 = "11111111-1111-1111-1111-111111111111";
        var imgGuid2 = "22222222-2222-2222-2222-222222222222";
        var html =
            $"""
            <p>See &amp; verify screenshot:</p>
            <p><img src="/example-org/proj/_apis/wit/attachments/{imgGuid1}?fileName=shot1.png&amp;download=true" alt="Shot 1"></p>
            <p><a href="https://dev.azure.com/example-org/proj/_apis/wit/attachments/{imgGuid2}?fileName=thumb.png"><img src="https://dev.azure.com/example-org/proj/_apis/wit/attachments/{imgGuid2}?fileName=thumb.png" alt="Thumb"></a></p>
            <p>More info: <a href="https://example.org/docs">Spec &amp; Notes</a></p>
            """;

        var md = AzureDevOpsTrackerClient.ConvertHtmlToMarkdown(
            html,
            resolveImageUrl: (guid, url) => guid is not null ? $"/api/attachments/{guid}" : url,
            orgRootUrl: "https://dev.azure.com/example-org");

        Assert.Contains("See & verify screenshot:", md, StringComparison.Ordinal);
        Assert.Contains($"![Shot 1](/api/attachments/{imgGuid1})", md, StringComparison.Ordinal);
        Assert.Contains($"![Thumb](/api/attachments/{imgGuid2})", md, StringComparison.Ordinal);
        Assert.Contains("[Spec & Notes](https://example.org/docs)", md, StringComparison.Ordinal);

        using var rev1Doc = JsonDocument.Parse("""
            {
                "rev": 1,
                "revisedDate": "9999-01-01T00:00:00Z",
                "revisedBy": { "displayName": "Morgan Lee" },
                "fields": {
                    "System.ChangedDate": { "newValue": "2026-10-08T14:00:00Z" },
                    "System.Title": { "newValue": "Sample bug" },
                    "System.State": { "newValue": "New" },
                    "Microsoft.VSTS.Common.Priority": { "newValue": 2 }
                }
            }
            """);
        var rev1 = AzureDevOpsTrackerClient.ParseUpdateRevision(8347, rev1Doc.RootElement);
        Assert.NotNull(rev1);
        Assert.Equal("ado:8347:rev:1", rev1.EntityKey);
        Assert.Equal("Morgan Lee", rev1.Actor);
        Assert.Contains("ADO rev #1 (Created):", rev1.Message, StringComparison.Ordinal);
        using var rev1Before = JsonDocument.Parse(rev1.BeforeJson!);
        Assert.Equal(JsonValueKind.Null, rev1Before.RootElement.GetProperty("status").ValueKind);

        using var rev2Doc = JsonDocument.Parse("""
            {
                "rev": 2,
                "revisedDate": "2026-10-09T15:30:00Z",
                "revisedBy": { "displayName": "Alex Rivera" },
                "fields": {
                    "System.State": { "oldValue": "New", "newValue": "Active" },
                    "System.AssignedTo": { "oldValue": null, "newValue": { "displayName": "Alex Rivera" } }
                }
            }
            """);
        var rev2 = AzureDevOpsTrackerClient.ParseUpdateRevision(8347, rev2Doc.RootElement);
        Assert.NotNull(rev2);
        Assert.Contains("State New -> Active", rev2.Message, StringComparison.Ordinal);
        Assert.Contains("Assignee: Alex Rivera", rev2.Message, StringComparison.Ordinal);
        using var rev2Before = JsonDocument.Parse(rev2.BeforeJson!);
        using var rev2After = JsonDocument.Parse(rev2.AfterJson!);
        Assert.Equal("Todo", rev2Before.RootElement.GetProperty("status").GetString());
        Assert.Equal("InProgress", rev2After.RootElement.GetProperty("status").GetString());
    }

    [Fact]
    public void TaskAttachmentStorage_And_MarkdownRenderer_EnforceSafeInlineTypesAndRenderAttachmentImages()
    {
        Assert.Equal("image/png", TaskAttachmentStorage.GuessContentType("capture.PNG"));
        Assert.Equal("video/mp4", TaskAttachmentStorage.GuessContentType("recording.mp4"));
        Assert.Equal("application/pdf", TaskAttachmentStorage.GuessContentType("spec.pdf"));
        Assert.Equal("application/octet-stream", TaskAttachmentStorage.GuessContentType("diagram.svg", "image/svg+xml"));
        Assert.Equal("application/octet-stream", TaskAttachmentStorage.GuessContentType("page.html", "text/html"));

        Assert.True(TaskAttachmentStorage.IsSafeInlineContentType("image/png"));
        Assert.True(TaskAttachmentStorage.IsSafeInlineContentType("video/mp4"));
        Assert.True(TaskAttachmentStorage.IsSafeInlineContentType("application/pdf"));
        Assert.False(TaskAttachmentStorage.IsSafeInlineContentType("image/svg+xml"));
        Assert.False(TaskAttachmentStorage.IsSafeInlineContentType("text/html"));
        Assert.False(TaskAttachmentStorage.IsSafeInlineContentType("application/octet-stream"));

        var renderer = new MarkdownRenderer();
        var html = renderer.RenderToSafeHtml("Screenshot below:\n\n![shot](/api/attachments/42)\n\n<!-- ado-comment:7 -->");
        Assert.Contains("src=\"/api/attachments/42\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("ado-comment:7", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SyncProjectAsync_PullsAttachmentsInlineImagesCommentsAndHistory_Idempotently()
    {
        using var factory = new SqliteTestFactory();
        using var tempAttachments = new TempAttachmentRoot();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 11, 18, 0, 0, TimeSpan.Zero));
        var pdfGuid = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
        var pngGuid = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb";

        var fakeClient = new FakeTrackerClient(ProjectSyncProvider.AzureDevOps);
        fakeClient.AttachmentPayloads[pdfGuid] = (Encoding.ASCII.GetBytes("%PDF-1.4\n%test"), "application/pdf");
        fakeClient.AttachmentPayloads[pngGuid] = ([137, 80, 78, 71, 13, 10, 26, 10], "image/png");

        int projectId;
        int localTaskId;
        await using (var db = await factory.CreateDbContextAsync())
        {
            var project = new Project
            {
                Name = "Rich Sync Pull",
                SyncProvider = ProjectSyncProvider.AzureDevOps,
                SyncDirection = ProjectSyncDirection.LocalOnly,
                SyncEnabled = true,
                SyncIntervalHours = 24,
                SyncOrganization = "https://dev.azure.com/example-org",
                SyncProject = "sample portal",
                SyncAssigneeFilter = "@Me"
            };
            var localFeature = new Feature { Project = project, Name = "Local Notes", SortOrder = 1 };
            var localTask = new TaskItem
            {
                Feature = localFeature,
                Name = "Local manual ticket",
                Description = "Stay untouched",
                Status = WorkStatus.Todo,
                Priority = TaskPriority.Low,
                Assignee = "Alex Rivera",
                SortOrder = 1.0
            };
            db.Projects.Add(project);
            db.Features.Add(localFeature);
            db.Tasks.Add(localTask);
            await db.SaveChangesAsync();
            projectId = project.Id;
            localTaskId = localTask.Id;
        }

        var descHtml = $"<p>Document PDF broken</p><p><img src=\"https://dev.azure.com/example-org/proj/_apis/wit/attachments/{pngGuid}?fileName=shot.png\" alt=\"Shot\"></p>";
        var commentHtml = $"<p>Re-tested with screenshot:</p><p><img src=\"https://dev.azure.com/example-org/proj/_apis/wit/attachments/{pngGuid}?fileName=shot.png\" alt=\"Proof\"></p>";

        var remoteItem = new RemoteWorkItem(
            Provider: ExternalProvider.AzureDevOps,
            ExternalNumber: 8347,
            ExternalNodeId: "ado:example-org/sample portal:8347",
            RepositoryExternalId: "ado:example-org/sample portal",
            RepositoryOwner: "example-org",
            RepositoryName: "sample portal",
            Title: "Sample Hub PDF Fix",
            Description: "initial placeholder",
            WorkItemType: "Bug",
            RemoteState: "Active",
            MappedStatus: WorkStatus.InProgress,
            MappedPriority: TaskPriority.High,
            Assignee: "Alex Rivera",
            AreaPath: @"sample portal\QA Testing Team\QA Bug Tracking board",
            IterationPath: "sample portal",
            Tags: "QA",
            WebUrl: "https://dev.azure.com/example-org/sample%20portal/_workitems/edit/8347",
            ChangedAtUtc: new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc),
            MatchesQuery: true,
            Metadata: new RemoteWorkItemMetadata(
                Reason: "Accepted",
                Severity: "2 - High",
                CreatedBy: "Morgan Lee",
                CreatedAtUtc: new DateTime(2026, 10, 8, 14, 0, 0, DateTimeKind.Utc),
                ChangedBy: "Alex Rivera",
                RawDescriptionHtml: descHtml),
            Attachments:
            [
                new RemoteAttachmentRef(pdfGuid, $"https://dev.azure.com/example-org/proj/_apis/wit/attachments/{pdfGuid}?fileName=Document.pdf", "Document.pdf", "application/pdf", 14, IsInline: false, Comment: "Test packet"),
                new RemoteAttachmentRef(pngGuid, $"https://dev.azure.com/example-org/proj/_apis/wit/attachments/{pngGuid}?fileName=shot.png", "shot.png", "image/png", 8, IsInline: true)
            ],
            RelatedLinks:
            [
                new RemoteRelatedLink("Tested By", 643, "https://dev.azure.com/example-org/sample%20portal/_workitems/edit/643")
            ],
            Comments:
            [
                new RemoteComment(9001, "Morgan Lee", new DateTime(2026, 10, 9, 10, 0, 0, DateTimeKind.Utc), "Re-tested", commentHtml)
            ],
            History:
            [
                new RemoteHistoryEntry(1, "ado:8347:rev:1", "Morgan Lee", new DateTime(2026, 10, 8, 14, 0, 0, DateTimeKind.Utc),
                    "ADO rev #1 (Created): State: New", "{\"status\":null,\"adoState\":null}", "{\"status\":\"Todo\",\"adoState\":\"New\"}"),
                new RemoteHistoryEntry(2, "ado:8347:rev:2", "Alex Rivera", new DateTime(2026, 10, 9, 11, 0, 0, DateTimeKind.Utc),
                    "ADO rev #2: State New -> Active", "{\"status\":\"Todo\",\"adoState\":\"New\"}", "{\"status\":\"InProgress\",\"adoState\":\"Active\"}")
            ]);

        fakeClient.Items = [remoteItem];

        var storage = new TaskAttachmentStorage(tempAttachments.Path);
        var service = new ProjectSyncService(factory, [fakeClient], storage, clock, NullLogger<ProjectSyncService>.Instance);

        var pass1 = await service.SyncProjectAsync(projectId, "Alex Rivera");
        Assert.True(pass1.Succeeded);
        Assert.Equal(1, pass1.Created);
        Assert.Equal(0, pass1.Pushed);
        Assert.Equal(2, pass1.AttachmentsSynced);
        Assert.Equal(1, pass1.CommentsSynced);
        Assert.Equal(2, pass1.HistoryEventsSynced);
        Assert.Equal(1, pass1.LocalOnlyUntouched);
        Assert.Equal(2, fakeClient.DownloadCallCount);

        int syncedTaskId;
        int pngAttachmentId;
        await using (var db = await factory.CreateDbContextAsync())
        {
            var syncedTask = await db.Tasks
                .Include(t => t.Attachments)
                .Include(t => t.Comments)
                .Include(t => t.ExternalLinks)
                .SingleAsync(t => t.ExternalLinks.Any(l => l.ExternalNumber == 8347));
            syncedTaskId = syncedTask.Id;

            Assert.Equal(2, syncedTask.Attachments.Count);
            var pngAtt = syncedTask.Attachments.Single(a => a.ExternalAttachmentId == pngGuid);
            var pdfAtt = syncedTask.Attachments.Single(a => a.ExternalAttachmentId == pdfGuid);
            pngAttachmentId = pngAtt.Id;
            Assert.True(storage.TryResolveExistingFile(pngAtt.RelativePath, out var pngFullPath));
            Assert.True(storage.TryResolveExistingFile(pdfAtt.RelativePath, out var pdfFullPath));
            Assert.True(File.Exists(pngFullPath));
            Assert.True(File.Exists(pdfFullPath));

            Assert.Contains($"/api/attachments/{pngAttachmentId}", syncedTask.Description!, StringComparison.Ordinal);
            Assert.DoesNotContain("ado-att://", syncedTask.Description!, StringComparison.Ordinal);
            Assert.Contains("Tested By", syncedTask.Description!, StringComparison.Ordinal);
            Assert.Contains("#643", syncedTask.Description!, StringComparison.Ordinal);

            var syncedComment = Assert.Single(syncedTask.Comments);
            Assert.Equal("Morgan Lee", syncedComment.Author);
            Assert.Contains($"/api/attachments/{pngAttachmentId}", syncedComment.Text, StringComparison.Ordinal);
            Assert.Contains("<!-- ado-comment:9001 -->", syncedComment.Text, StringComparison.Ordinal);

            var events = await db.ActivityEvents
                .Where(e => e.TaskId == syncedTaskId && e.EntityKey != null && e.EntityKey.StartsWith("ado:8347:rev:"))
                .OrderBy(e => e.CreatedAt)
                .ToListAsync();
            Assert.Equal(2, events.Count);
            Assert.Equal("ado:8347:rev:1", events[0].EntityKey);
            Assert.Equal("TaskCreated", events[0].EventType);
            Assert.Equal("ado:8347:rev:2", events[1].EntityKey);
            Assert.Equal("TaskStatusChanged", events[1].EventType);

            // Add a local comment on the synced task to prove re-sync preserves local comments untouched.
            db.TaskComments.Add(new TaskComment
            {
                TaskItemId = syncedTaskId,
                Text = "Local follow-up note by Alex",
                Author = "Alex Rivera",
                Type = CommentType.Note,
                CreatedAt = clock.GetUtcNow().UtcDateTime
            });
            await db.SaveChangesAsync();
        }

        // Pass 2: Re-syncing identical payload must be 100% idempotent (0 downloads, 0 dup rows, local note intact).
        clock.Advance(TimeSpan.FromHours(1));
        var pass2 = await service.SyncProjectAsync(projectId, "Alex Rivera");
        Assert.True(pass2.Succeeded);
        Assert.Equal(0, pass2.Created);
        Assert.Equal(0, pass2.Updated);
        Assert.Equal(1, pass2.Unchanged);
        Assert.Equal(0, pass2.AttachmentsSynced);
        Assert.Equal(0, pass2.CommentsSynced);
        Assert.Equal(0, pass2.HistoryEventsSynced);
        Assert.Equal(0, pass2.Pushed);
        Assert.Equal(2, fakeClient.DownloadCallCount);

        await using (var db = await factory.CreateDbContextAsync())
        {
            Assert.Equal(2, await db.TaskAttachments.CountAsync(a => a.TaskItemId == syncedTaskId));
            var comments = await db.TaskComments.Where(c => c.TaskItemId == syncedTaskId).ToListAsync();
            Assert.Equal(2, comments.Count);
            Assert.Contains(comments, c => c.Text == "Local follow-up note by Alex");
            Assert.Equal(2, await db.ActivityEvents.CountAsync(e =>
                e.TaskId == syncedTaskId && e.EntityKey != null && e.EntityKey.StartsWith("ado:8347:rev:")));

            var localTask = await db.Tasks.SingleAsync(t => t.Id == localTaskId);
            Assert.Equal("Local manual ticket", localTask.Name);
        }
    }

    [Fact]
    public async Task SyncProjectAsync_SerializesConcurrentSyncsPerProject_WithoutDuplicateInserts()
    {
        using var factory = new SqliteTestFactory();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 11, 18, 0, 0, TimeSpan.Zero));
        var fakeClient = new FakeTrackerClient(ProjectSyncProvider.AzureDevOps)
        {
            Items =
            [
                RemoteAdoItem(9101, "Concurrent Sync Safety", WorkStatus.Todo, TaskPriority.High,
                    "Alex Rivera", @"sample portal\Sprint 1")
            ],
            OnBeforeFetchAsync = async ct => await Task.Delay(75, ct)
        };

        int projectId;
        await using (var db = await factory.CreateDbContextAsync())
        {
            var project = new Project
            {
                Name = "Concurrent Sync Project",
                SyncProvider = ProjectSyncProvider.AzureDevOps,
                SyncDirection = ProjectSyncDirection.LocalOnly,
                SyncOrganization = "https://dev.azure.com/example-org",
                SyncProject = "sample portal"
            };
            db.Projects.Add(project);
            await db.SaveChangesAsync();
            projectId = project.Id;
        }

        using var tempAttachments = new TempAttachmentRoot();
        var service = new ProjectSyncService(
            factory,
            [fakeClient],
            new TaskAttachmentStorage(tempAttachments.Path),
            clock,
            NullLogger<ProjectSyncService>.Instance);

        var results = await Task.WhenAll(
            service.SyncProjectAsync(projectId, "Alex Rivera"),
            service.SyncProjectAsync(projectId, "Alex Rivera"));

        Assert.All(results, r =>
        {
            Assert.True(r.Succeeded);
            Assert.Null(r.Error);
        });
        Assert.Equal(1, fakeClient.MaxConcurrentFetches);
        Assert.Equal(2, fakeClient.RequestedProjectIds.Count);

        await using (var verifyDb = await factory.CreateDbContextAsync())
        {
            Assert.Equal(1, await verifyDb.Tasks.CountAsync(t => t.Feature.ProjectId == projectId));
            Assert.Equal(1, await verifyDb.ExternalWorkItemLinks.CountAsync());
            var savedProject = await verifyDb.Projects.SingleAsync(p => p.Id == projectId);
            Assert.Null(savedProject.LastSyncError);
        }
    }

    private sealed class FakeTrackerClient(ProjectSyncProvider provider) : IExternalTrackerClient
    {
        private int concurrentFetches;
        private int maxConcurrentFetches;

        public ProjectSyncProvider Provider { get; } = provider;
        public List<RemoteWorkItem> Items { get; set; } = [];
        public List<int> RequestedProjectIds { get; } = [];
        public Dictionary<string, (byte[] Bytes, string ContentType)> AttachmentPayloads { get; } = new(StringComparer.OrdinalIgnoreCase);
        public int DownloadCallCount { get; private set; }
        public Func<CancellationToken, Task>? OnBeforeFetchAsync { get; set; }
        public int MaxConcurrentFetches => Volatile.Read(ref maxConcurrentFetches);

        public async Task<IReadOnlyList<RemoteWorkItem>> FetchWorkItemsAsync(
            Project project,
            IReadOnlyCollection<int> trackedExternalNumbers,
            CancellationToken ct)
        {
            var active = Interlocked.Increment(ref concurrentFetches);
            try
            {
                while (true)
                {
                    var observed = Volatile.Read(ref maxConcurrentFetches);
                    if (active <= observed)
                        break;
                    if (Interlocked.CompareExchange(ref maxConcurrentFetches, active, observed) == observed)
                        break;
                }

                RequestedProjectIds.Add(project.Id);
                if (OnBeforeFetchAsync is not null)
                    await OnBeforeFetchAsync(ct).ConfigureAwait(false);
                return Items;
            }
            finally
            {
                Interlocked.Decrement(ref concurrentFetches);
            }
        }

        public Task<DownloadedAttachmentContent?> DownloadAttachmentAsync(
            Project project,
            RemoteAttachmentRef attachment,
            CancellationToken ct)
        {
            DownloadCallCount++;
            if (!AttachmentPayloads.TryGetValue(attachment.ExternalAttachmentId, out var payload))
                return Task.FromResult<DownloadedAttachmentContent?>(null);

            return Task.FromResult<DownloadedAttachmentContent?>(
                new DownloadedAttachmentContent(
                    new MemoryStream(payload.Bytes, writable: false),
                    payload.ContentType,
                    attachment.FileName));
        }
    }

    private sealed class TempAttachmentRoot : IDisposable
    {
        public TempAttachmentRoot()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"kanbanflow-att-test-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Path))
                    Directory.Delete(Path, recursive: true);
            }
            catch
            {
                // Ignore temp cleanup failure on test teardown.
            }
        }
    }
}
