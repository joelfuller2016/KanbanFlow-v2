using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using KanbanFlow.Data;
using KanbanFlow.Models;
using KanbanFlow.Services;
using KanbanFlow.Services.ExternalSync;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace KanbanFlow.Tests;

public sealed class TaskFolderExplorerTests
{
    [Theory]
    [InlineData("spec.pdf", "application/pdf", null, "pdf", "PDF")]
    [InlineData("budget.xlsx", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", null, "spreadsheet", "XLSX")]
    [InlineData("export.csv", "text/csv", null, "spreadsheet", "CSV")]
    [InlineData("proposal.docx", "application/vnd.openxmlformats-officedocument.wordprocessingml.document", null, "word", "DOCX")]
    [InlineData("deck.pptx", "application/vnd.openxmlformats-officedocument.presentationml.presentation", null, "presentation", "PPTX")]
    [InlineData("diagram.png", "image/png", null, "image", "PNG")]
    [InlineData("walkthrough.mp4", "video/mp4", null, "video", "MP4")]
    [InlineData("call.mp3", "audio/mpeg", null, "audio", "MP3")]
    [InlineData("query.sql", "application/octet-stream", null, "code", "SQL")]
    [InlineData("schema.json", "application/json", null, "code", "JSON")]
    [InlineData("README.md", "text/plain", null, "markdown", "MD")]
    [InlineData("release.zip", "application/zip", null, "archive", "ZIP")]
    [InlineData("backup.bin", "application/octet-stream", null, "file", "BIN")]
    [InlineData("Architecture Portal", "text/uri-list", "https://example.com/arch", "link", "LINK")]
    public void TaskFolderIcons_ForFile_ClassifiesFiletypesAndLinks(
        string fileName,
        string contentType,
        string? sourceUrl,
        string expectedKind,
        string expectedBadge)
    {
        var icon = TaskFolderIcons.ForFile(fileName, contentType, sourceUrl);
        Assert.Equal(expectedKind, icon.Kind);
        Assert.Equal(expectedBadge, icon.BadgeText);
        Assert.False(string.IsNullOrWhiteSpace(icon.ColorHex));
    }

    [Fact]
    public void TaskFolderIcons_FolderStates_DifferentiateRootSubfolderAndLeaf()
    {
        var phase = TaskFolderIcons.ForPhaseFolder("#7c3aed");
        var phaseFallback = TaskFolderIcons.ForPhaseFolder();
        var rootOpen = TaskFolderIcons.ForTaskFolder(isRoot: true, isExpanded: true, hasChildren: true, isDone: false);
        var rootClosed = TaskFolderIcons.ForTaskFolder(isRoot: true, isExpanded: false, hasChildren: true, isDone: false);
        var subOpen = TaskFolderIcons.ForTaskFolder(isRoot: false, isExpanded: true, hasChildren: true, isDone: false);
        var subDone = TaskFolderIcons.ForTaskFolder(isRoot: false, isExpanded: false, hasChildren: true, isDone: true);
        var leaf = TaskFolderIcons.ForTaskFolder(isRoot: false, isExpanded: false, hasChildren: false, isDone: false);
        var doc = TaskFolderIcons.ForDocument();

        Assert.Equal("phase-folder", phase.Kind);
        Assert.Equal("PHASE", phase.BadgeText);
        Assert.Equal("#7c3aed", phase.ColorHex);
        Assert.Equal("#2563eb", phaseFallback.ColorHex);
        Assert.Equal("task-folder-open", rootOpen.Kind);
        Assert.Equal("task-folder", rootClosed.Kind);
        Assert.Equal("subtask-folder-open", subOpen.Kind);
        Assert.Equal("subtask-folder", subDone.Kind);
        Assert.Equal("#16a34a", subDone.ColorHex);
        Assert.Equal("subtask-leaf", leaf.Kind);
        Assert.Equal("wiki-doc", doc.Kind);
        Assert.Equal("DOC", doc.BadgeText);
    }

    [Fact]
    public async Task TaskFolderHierarchy_BuildPhaseFlow_ResolvesPhaseAncestrySiblingsAndTopLevelPromotion()
    {
        using var factory = new SqliteTestFactory();
        var storageRoot = Path.Combine(Path.GetTempPath(), $"kf-phase-flow-{Guid.NewGuid():N}");
        try
        {
            var storage = new TaskAttachmentStorage(storageRoot);
            var taskSvc = new TaskService(factory);
            var resourceSvc = new TaskResourceService(factory, storage);

            int projectId, parentFeatureId, phaseId, otherPhaseId;
            await using (var db = factory.CreateDbContext())
            {
                var p = new Project { Name = "Phase Flow Project" };
                var parentFeat = new Feature { Name = "Program Track", Project = p, SortOrder = 1 };
                db.AddRange(p, parentFeat);
                await db.SaveChangesAsync();

                var phase = new Feature { Name = "Phase 2: Execution", Project = p, ParentFeatureId = parentFeat.Id, SortOrder = 2 };
                var otherPhase = new Feature { Name = "Phase 3: Release", Project = p, SortOrder = 3 };
                db.AddRange(phase, otherPhase);
                await db.SaveChangesAsync();

                projectId = p.Id;
                parentFeatureId = parentFeat.Id;
                phaseId = phase.Id;
                otherPhaseId = otherPhase.Id;
            }

            var rootA = await taskSvc.CreateAsync(new TaskCreate(phaseId, "A: First Deliverable", Status: WorkStatus.Done), "tester");
            var rootB = await taskSvc.CreateAsync(new TaskCreate(phaseId, "B: Second Deliverable"), "tester");
            var childB1 = await taskSvc.CreateAsync(new TaskCreate(phaseId, "B1: Child Folder", ParentTaskId: rootB.Id), "tester");
            var grandB1a = await taskSvc.CreateAsync(new TaskCreate(phaseId, "B1a: Deep Leaf", Status: WorkStatus.Done, ParentTaskId: childB1.Id), "tester");
            var otherPhaseTask = await taskSvc.CreateAsync(new TaskCreate(otherPhaseId, "Other Phase Item"), "tester");

            await resourceSvc.AddLinkAsync(rootA.Id, "https://example.com/spec", "Spec Link", actor: "tester");
            await resourceSvc.CreateAndLinkDocumentAsync(childB1.Id, "Child Runbook", "Runbook", "# Steps", actor: "tester");

            // Promote grandB1a to top-level inside Phase 2 and place before rootA
            await taskSvc.MoveChildTaskAsync(grandB1a.Id, newParentTaskId: null, beforeTaskId: rootA.Id, actor: "tester");
            // Nest grandB1a back under childB1 so ActiveAncestorIds has depth 2
            await taskSvc.MoveChildTaskAsync(grandB1a.Id, newParentTaskId: childB1.Id, beforeTaskId: 0, actor: "tester");

            await using var readDb = factory.CreateDbContext();
            var allFeatures = await readDb.Features.Where(f => f.ProjectId == projectId).ToListAsync();
            var allDocs = await readDb.ProjectDocuments.Where(d => d.ProjectId == projectId).ToListAsync();
            var allTasks = await readDb.Tasks
                .Where(t => t.Feature.ProjectId == projectId)
                .Include(t => t.Attachments)
                .Include(t => t.DocumentLinks).ThenInclude(l => l.ProjectDocument)
                .AsSplitQuery()
                .ToListAsync();

            var tree = TaskFolderHierarchy.BuildPhaseFlow(grandB1a.Id, allTasks, allFeatures, allDocs);
            Assert.NotNull(tree);
            Assert.Equal(phaseId, tree!.FeatureId);
            Assert.Equal("Phase 2: Execution", tree.FeatureName);
            Assert.Equal(["Program Track"], tree.ParentFeaturePath);
            Assert.Equal(4, tree.TotalTasks);
            Assert.Equal(2, tree.CompletedTasks);
            Assert.Equal(1, tree.TotalAttachments);
            Assert.Equal(1, tree.TotalDocuments);
            Assert.Equal([rootB.Id, childB1.Id], tree.ActiveAncestorIds.OrderBy(x => x).ToArray());

            // Other phase's tasks stay excluded from Phase 2 tree
            Assert.Equal([rootA.Id, rootB.Id], tree.RootTasks.Select(r => r.Task.Id).ToArray());
            Assert.DoesNotContain(tree.RootTasks, r => r.Task.Id == otherPhaseTask.Id);
            Assert.Equal([childB1.Id], tree.RootTasks[1].Children.Select(c => c.Task.Id).ToArray());
            Assert.Equal([grandB1a.Id], tree.RootTasks[1].Children[0].Children.Select(g => g.Task.Id).ToArray());

            // Top-level Phase promotion test: move childB1 directly to Phase root before rootA
            await taskSvc.MoveChildTaskAsync(childB1.Id, newParentTaskId: null, beforeTaskId: rootA.Id, actor: "tester");
            await using var verifyDb = factory.CreateDbContext();
            var reloadedTasks = await verifyDb.Tasks.Where(t => t.Feature.ProjectId == projectId).ToListAsync();
            var promotedTree = TaskFolderHierarchy.BuildPhaseFlow(childB1.Id, reloadedTasks, allFeatures, allDocs)!;
            Assert.Equal([childB1.Id, rootA.Id, rootB.Id], promotedTree.RootTasks.Select(r => r.Task.Id).ToArray());
            Assert.Empty(promotedTree.ActiveAncestorIds);
        }
        finally
        {
            if (Directory.Exists(storageRoot))
                Directory.Delete(storageRoot, recursive: true);
        }
    }

    [Fact]
    public void TaskFolderHierarchy_BuildPhaseFlow_HandlesTaskCyclesSafely()
    {
        var feat = new Feature { Id = 10, ProjectId = 1, Name = "Cyclic Phase", SortOrder = 1 };
        var t1 = new TaskItem { Id = 1, FeatureId = 10, Feature = feat, Name = "Task 1", ParentTaskId = 2, SortOrder = 1 };
        var t2 = new TaskItem { Id = 2, FeatureId = 10, Feature = feat, Name = "Task 2", ParentTaskId = 1, SortOrder = 2 };

        var tree = TaskFolderHierarchy.BuildPhaseFlow(1, [t1, t2], [feat], []);
        Assert.NotNull(tree);
        Assert.Equal(2, tree!.TotalTasks);
        Assert.Contains(tree.RootTasks, r => r.Task.Id == 1);
    }

    [Fact]
    public async Task TaskService_MoveChildTaskAsync_ReordersNestsPromotesAndRejectsCycles()
    {
        using var factory = new SqliteTestFactory();
        var taskSvc = new TaskService(factory);

        int projectId, featureId;
        await using (var db = factory.CreateDbContext())
        {
            var project = new Project { Name = "Explorer Move Project" };
            var feature = new Feature { Name = "Phase 1", Project = project };
            db.AddRange(project, feature);
            await db.SaveChangesAsync();
            projectId = project.Id;
            featureId = feature.Id;
        }

        var root = await taskSvc.CreateAsync(new TaskCreate(featureId, "Root Milestone"), "tester");
        var childA = await taskSvc.CreateAsync(new TaskCreate(featureId, "Child A", ParentTaskId: root.Id), "tester");
        var childB = await taskSvc.CreateAsync(new TaskCreate(featureId, "Child B", ParentTaskId: root.Id), "tester");
        var grandC = await taskSvc.CreateAsync(new TaskCreate(featureId, "Grandchild C", ParentTaskId: childA.Id), "tester");

        // 1. Reorder childB before childA
        await taskSvc.MoveChildTaskAsync(childB.Id, root.Id, childA.Id, "tester");
        await using (var db1 = factory.CreateDbContext())
        {
            var siblings = TaskOrdering.Order(await db1.Tasks.Where(t => t.ParentTaskId == root.Id).ToListAsync());
            Assert.Equal([childB.Id, childA.Id], siblings.Select(s => s.Id).ToArray());
        }

        // 2. No-op drop does not mutate SortOrder or add audit noise
        double preSort;
        int preEventCount;
        await using (var dbPre = factory.CreateDbContext())
        {
            preSort = (await dbPre.Tasks.FirstAsync(t => t.Id == childB.Id)).SortOrder;
            preEventCount = await dbPre.ActivityEvents.CountAsync(e => e.ProjectId == projectId);
        }
        await taskSvc.MoveChildTaskAsync(childB.Id, root.Id, childA.Id, "tester");
        await using (var dbPost = factory.CreateDbContext())
        {
            Assert.Equal(preSort, (await dbPost.Tasks.FirstAsync(t => t.Id == childB.Id)).SortOrder);
            Assert.Equal(preEventCount, await dbPost.ActivityEvents.CountAsync(e => e.ProjectId == projectId));
        }

        // 3. Reject cycle (nesting childA inside its own descendant grandC) and self-parenting
        await Assert.ThrowsAsync<ValidationException>(() =>
            taskSvc.MoveChildTaskAsync(childA.Id, grandC.Id, 0, "tester"));
        await Assert.ThrowsAsync<ValidationException>(() =>
            taskSvc.MoveChildTaskAsync(childA.Id, childA.Id, 0, "tester"));

        // 4. Nest childB inside childA
        await taskSvc.MoveChildTaskAsync(childB.Id, childA.Id, 0, "tester");
        await using (var db2 = factory.CreateDbContext())
        {
            var nested = TaskOrdering.Order(await db2.Tasks.Where(t => t.ParentTaskId == childA.Id).ToListAsync());
            Assert.Equal([grandC.Id, childB.Id], nested.Select(n => n.Id).ToArray());
        }

        // 5. Promote grandC directly under root
        await taskSvc.MoveChildTaskAsync(grandC.Id, root.Id, 0, "tester");
        await using (var db3 = factory.CreateDbContext())
        {
            var roots = TaskOrdering.Order(await db3.Tasks.Where(t => t.ParentTaskId == root.Id).ToListAsync());
            Assert.Equal([childA.Id, grandC.Id], roots.Select(r => r.Id).ToArray());
        }
    }

    [Fact]
    public async Task TaskResourceService_AddLinkAsync_ValidatesInheritsAndDeletesCleanly()
    {
        using var factory = new SqliteTestFactory();
        var storageRoot = Path.Combine(Path.GetTempPath(), $"kf-link-test-{Guid.NewGuid():N}");
        try
        {
            var storage = new TaskAttachmentStorage(storageRoot);
            var taskSvc = new TaskService(factory);
            var resourceSvc = new TaskResourceService(factory, storage);

            int projectId, featureId;
            await using (var db = factory.CreateDbContext())
            {
                var p = new Project { Name = "Link Project" };
                var f = new Feature { Name = "Phase 1", Project = p };
                db.AddRange(p, f);
                await db.SaveChangesAsync();
                projectId = p.Id;
                featureId = f.Id;
            }

            var root = await taskSvc.CreateAsync(new TaskCreate(featureId, "Root Folder"), "tester");
            var child = await taskSvc.CreateAsync(new TaskCreate(featureId, "Subtask Folder", ParentTaskId: root.Id), "tester");
            var grandChild = await taskSvc.CreateAsync(new TaskCreate(featureId, "Nested Leaf", ParentTaskId: child.Id), "tester");

            var customLink = await resourceSvc.AddLinkAsync(root.Id, "https://docs.example.com/runbook", "Ops Runbook", actor: "tester");
            var autoTitleLink = await resourceSvc.AddLinkAsync(child.Id, "http://portal.example.org/status/page", actor: "tester");

            Assert.True(TaskResourceService.IsLinkAttachment(customLink));
            Assert.Equal("Ops Runbook", customLink.FileName);
            Assert.Equal("https://docs.example.com/runbook", customLink.SourceUrl);
            Assert.Equal(TaskResourceService.LinkContentType, customLink.ContentType);

            Assert.True(TaskResourceService.IsLinkAttachment(autoTitleLink));
            Assert.Equal("portal.example.org/status/page", autoTitleLink.FileName);

            // Reject invalid or unsafe link schemes
            await Assert.ThrowsAsync<ValidationException>(() => resourceSvc.AddLinkAsync(root.Id, "", actor: "tester"));
            await Assert.ThrowsAsync<ValidationException>(() => resourceSvc.AddLinkAsync(root.Id, "javascript:alert(1)", actor: "tester"));
            await Assert.ThrowsAsync<ValidationException>(() => resourceSvc.AddLinkAsync(root.Id, "file:///C:/temp/secret.txt", actor: "tester"));

            // Inherited downward into grandchild
            await using (var db = factory.CreateDbContext())
            {
                var allTasks = await db.Tasks
                    .Where(t => t.Feature.ProjectId == projectId)
                    .Include(t => t.Attachments)
                    .Include(t => t.DocumentLinks)
                    .AsSplitQuery()
                    .ToListAsync();

                var snapshot = TaskFolderHierarchy.Build(grandChild.Id, allTasks, []);
                Assert.NotNull(snapshot);
                Assert.Equal(2, snapshot!.InheritedAttachments.Count);
                Assert.All(snapshot.InheritedAttachments, item => Assert.True(TaskResourceService.IsLinkAttachment(item.Attachment)));
            }

            // Delete removes DB record cleanly without local file side effects
            Assert.True(await resourceSvc.DeleteAttachmentAsync(customLink.Id, "tester"));
            await using (var verifyDb = factory.CreateDbContext())
            {
                Assert.False(await verifyDb.TaskAttachments.AnyAsync(a => a.Id == customLink.Id));
            }
        }
        finally
        {
            if (Directory.Exists(storageRoot))
                Directory.Delete(storageRoot, recursive: true);
        }
    }

    [Fact]
    public async Task TaskFolderExplorerEndpoints_LinksRedirectsAndMoveInFolderWorkEndToEnd()
    {
        using var factory = new SqliteFileTestFactory();
        var storageRoot = Path.Combine(Path.GetTempPath(), $"kf-explorer-api-{Guid.NewGuid():N}");
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddDbContextFactory<AppDbContext>(o => o.UseSqlite(factory.ConnectionString));
        builder.Services.AddSingleton(new ClaimTtlSetting(ClaimPolicy.DefaultTtl));
        builder.Services.AddSingleton(new TaskAttachmentStorage(storageRoot));
        builder.Services.AddScoped<ITaskService, TaskService>();
        builder.Services.AddScoped<ITaskResourceService, TaskResourceService>();
        builder.Services.AddScoped<ITaskDependencyService, TaskDependencyService>();
        builder.Services.AddScoped<IIdeaService, IdeaService>();
        builder.Services.AddScoped<IMemoryService, MemoryService>();
        builder.Services.AddScoped<IExternalWorkItemService, ExternalWorkItemService>();
        builder.Services.AddSingleton<IMemorySearch>(_ => throw new NotSupportedException());

        await using var app = builder.Build();
        app.MapApiEndpoints();
        await app.StartAsync();

        try
        {
            int featureId;
            await using (var db = factory.CreateDbContext())
            {
                var project = new Project { Name = "Explorer API Project" };
                var feature = new Feature { Name = "Phase 1", Project = project };
                db.AddRange(project, feature);
                await db.SaveChangesAsync();
                featureId = feature.Id;
            }

            using var handler = new HttpClientHandler { AllowAutoRedirect = false };
            using var client = new HttpClient(handler) { BaseAddress = new Uri(app.Urls.Single()) };

            var rootRes = await client.PostAsJsonAsync($"/api/features/{featureId}/tasks", new { name = "Root" });
            var rootId = (await rootRes.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32();

            var sub1Res = await client.PostAsJsonAsync($"/api/tasks/{rootId}/child-tasks", new { name = "Sub 1" });
            var sub1Id = (await sub1Res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32();

            var sub2Res = await client.PostAsJsonAsync($"/api/tasks/{rootId}/child-tasks", new { name = "Sub 2" });
            var sub2Id = (await sub2Res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32();

            // Attach link via POST /api/tasks/{id}/links
            var linkRes = await client.PostAsJsonAsync($"/api/tasks/{rootId}/links", new
            {
                url = "https://learn.microsoft.com/dotnet",
                title = ".NET Documentation",
                actor = "tester"
            });
            Assert.Equal(HttpStatusCode.Created, linkRes.StatusCode);
            var linkJson = await linkRes.Content.ReadFromJsonAsync<JsonElement>();
            var linkAttId = linkJson.GetProperty("id").GetInt32();
            Assert.True(linkJson.GetProperty("isLink").GetBoolean());
            Assert.Equal("https://learn.microsoft.com/dotnet", linkJson.GetProperty("sourceUrl").GetString());

            // GET /api/attachments/{id} redirects directly to the web link URL
            var redirectRes = await client.GetAsync($"/api/attachments/{linkAttId}");
            Assert.Equal(HttpStatusCode.Redirect, redirectRes.StatusCode);
            Assert.Equal("https://learn.microsoft.com/dotnet", redirectRes.Headers.Location?.ToString());

            // PATCH /api/tasks/{id}/move-in-folder nests sub2 inside sub1
            var moveRes = await client.PatchAsJsonAsync($"/api/tasks/{sub2Id}/move-in-folder", new
            {
                parentTaskId = sub1Id,
                beforeTaskId = 0,
                actor = "tester"
            });
            Assert.Equal(HttpStatusCode.OK, moveRes.StatusCode);
            var moveJson = await moveRes.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(sub1Id, moveJson.GetProperty("parentTaskId").GetInt32());

            // Folder endpoint on sub2 shows inherited web link + subtree nesting
            var folderRes = await client.GetAsync($"/api/tasks/{sub2Id}/folder");
            Assert.Equal(HttpStatusCode.OK, folderRes.StatusCode);
            var folderJson = await folderRes.Content.ReadFromJsonAsync<JsonElement>();
            var inheritedAtt = folderJson.GetProperty("inheritedAttachments")[0].GetProperty("attachment");
            Assert.True(inheritedAtt.GetProperty("isLink").GetBoolean());
            Assert.Equal("https://learn.microsoft.com/dotnet", inheritedAtt.GetProperty("sourceUrl").GetString());
        }
        finally
        {
            await app.StopAsync();
            if (Directory.Exists(storageRoot))
                Directory.Delete(storageRoot, recursive: true);
        }
    }
}
