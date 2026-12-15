using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using KanbanFlow.Data;
using KanbanFlow.Models;
using KanbanFlow.Services;
using KanbanFlow.Services.ExternalSync;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace KanbanFlow.Tests;

public sealed class TaskHierarchyAndFolderTests
{
    [Fact]
    public void SchemaPatcher_EnsureTaskHierarchyAndResourcesSchema_AddsParentTaskAndDocLinksIdempotently()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();

        using (var setup = connection.CreateCommand())
        {
            setup.CommandText = """
                PRAGMA foreign_keys = ON;
                CREATE TABLE Projects (
                    Id INTEGER NOT NULL CONSTRAINT PK_Projects PRIMARY KEY AUTOINCREMENT,
                    Name TEXT NOT NULL
                );
                CREATE TABLE Features (
                    Id INTEGER NOT NULL CONSTRAINT PK_Features PRIMARY KEY AUTOINCREMENT,
                    ProjectId INTEGER NOT NULL,
                    Name TEXT NOT NULL
                );
                CREATE TABLE Tasks (
                    Id INTEGER NOT NULL CONSTRAINT PK_Tasks PRIMARY KEY AUTOINCREMENT,
                    FeatureId INTEGER NOT NULL,
                    Name TEXT NOT NULL,
                    Status INTEGER NOT NULL,
                    Priority INTEGER NOT NULL,
                    SortOrder REAL NOT NULL,
                    CreatedAt TEXT NOT NULL,
                    UpdatedAt TEXT NOT NULL
                );
                INSERT INTO Projects (Id, Name) VALUES (1, 'P1');
                INSERT INTO Features (Id, ProjectId, Name) VALUES (1, 1, 'F1');
                """;
            setup.ExecuteNonQuery();
        }

        SchemaPatcher.EnsureProjectDocumentsTable(connection);
        SchemaPatcher.EnsureTaskHierarchyAndResourcesSchema(connection);
        SchemaPatcher.EnsureTaskHierarchyAndResourcesSchema(connection);

        var taskColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var pragma = connection.CreateCommand())
        {
            pragma.CommandText = "PRAGMA table_info('Tasks')";
            using var reader = pragma.ExecuteReader();
            while (reader.Read())
                taskColumns.Add(reader.GetString(1));
        }

        var linkColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var pragmaLinks = connection.CreateCommand())
        {
            pragmaLinks.CommandText = "PRAGMA table_info('TaskDocumentLinks')";
            using var reader = pragmaLinks.ExecuteReader();
            while (reader.Read())
                linkColumns.Add(reader.GetString(1));
        }

        Assert.Contains("ParentTaskId", taskColumns);
        Assert.Contains("TaskItemId", linkColumns);
        Assert.Contains("ProjectDocumentId", linkColumns);
    }

    [Fact]
    public async Task TaskService_MultiDepthHierarchy_EnforcesCyclesCascadesFeaturesAndDeletesLeafFirst()
    {
        using var factory = new SqliteTestFactory();
        var taskSvc = new TaskService(factory);

        int featureAId, featureBId, otherFeatureId;
        await using (var db = factory.CreateDbContext())
        {
            var p1 = new Project { Name = "Hierarchy Project" };
            var f1 = new Feature { Name = "Phase A", Project = p1 };
            var f2 = new Feature { Name = "Phase B", Project = p1 };
            var p2 = new Project { Name = "Other Project" };
            var fOther = new Feature { Name = "Other Phase", Project = p2 };
            db.AddRange(p1, f1, f2, p2, fOther);
            await db.SaveChangesAsync();
            featureAId = f1.Id;
            featureBId = f2.Id;
            otherFeatureId = fOther.Id;
        }

        var root = await taskSvc.CreateAsync(new TaskCreate(featureAId, "Root milestone", Status: WorkStatus.Todo), "tester");
        var level1 = await taskSvc.CreateAsync(new TaskCreate(featureAId, "Child task L1", Status: WorkStatus.Todo, ParentTaskId: root.Id), "tester");
        var level2 = await taskSvc.CreateAsync(new TaskCreate(featureAId, "Grandchild task L2", Status: WorkStatus.Todo, ParentTaskId: level1.Id), "tester");
        var level3 = await taskSvc.CreateAsync(new TaskCreate(featureAId, "Great-grandchild task L3", Status: WorkStatus.Done, ParentTaskId: level2.Id), "tester");

        Assert.Null(root.ParentTaskId);
        Assert.Equal(root.Id, level1.ParentTaskId);
        Assert.Equal(level1.Id, level2.ParentTaskId);
        Assert.Equal(level2.Id, level3.ParentTaskId);

        // Self-parent, cycle, and cross-project parent rejections
        await Assert.ThrowsAsync<ValidationException>(() =>
            taskSvc.UpdateAsync(root.Id, new TaskUpdate(ParentTaskId: root.Id), "tester"));
        await Assert.ThrowsAsync<ValidationException>(() =>
            taskSvc.UpdateAsync(root.Id, new TaskUpdate(ParentTaskId: level3.Id), "tester"));
        await Assert.ThrowsAsync<ValidationException>(() =>
            taskSvc.CreateAsync(new TaskCreate(otherFeatureId, "Cross project child", ParentTaskId: root.Id), "tester"));

        // Feature reassignment cascades to every nested child task
        await taskSvc.ReassignToFeatureAsync(root.Id, featureBId, "tester");
        await using (var checkDb = factory.CreateDbContext())
        {
            var subtreeFeatureIds = await checkDb.Tasks
                .Where(t => t.Id == root.Id || t.Id == level1.Id || t.Id == level2.Id || t.Id == level3.Id)
                .Select(t => t.FeatureId)
                .Distinct()
                .ToListAsync();
            Assert.Equal([featureBId], subtreeFeatureIds);
        }

        // Leaf-first subtree deletion succeeds under SQLite FK enforcement
        await taskSvc.DeleteAsync(level1.Id, "tester");
        await using (var afterDeleteDb = factory.CreateDbContext())
        {
            Assert.True(await afterDeleteDb.Tasks.AnyAsync(t => t.Id == root.Id));
            Assert.False(await afterDeleteDb.Tasks.AnyAsync(t => t.Id == level1.Id));
            Assert.False(await afterDeleteDb.Tasks.AnyAsync(t => t.Id == level2.Id));
            Assert.False(await afterDeleteDb.Tasks.AnyAsync(t => t.Id == level3.Id));
        }
    }

    [Fact]
    public async Task TaskService_PromoteSubtasksToChildTasks_PreservesNestingAndCompletion()
    {
        using var factory = new SqliteTestFactory();
        var taskSvc = new TaskService(factory);

        int projectId, parentTaskId;
        await using (var db = factory.CreateDbContext())
        {
            var project = new Project { Name = "Promote Project" };
            var feature = new Feature { Name = "Phase 1", Project = project };
            var task = new TaskItem { Name = "Parent Milestone", Feature = feature, Priority = TaskPriority.High, Assignee = "Alex" };
            db.AddRange(project, feature, task);
            await db.SaveChangesAsync();

            var subRoot1 = new Subtask { TaskItemId = task.Id, Text = "Step A", Completed = true, SortOrder = 0 };
            var subRoot2 = new Subtask { TaskItemId = task.Id, Text = "Step B", Completed = false, SortOrder = 1 };
            db.Subtasks.AddRange(subRoot1, subRoot2);
            await db.SaveChangesAsync();

            var subNested = new Subtask { TaskItemId = task.Id, ParentSubtaskId = subRoot1.Id, Text = "Nested A1", Completed = false, SortOrder = 0 };
            db.Subtasks.Add(subNested);
            await db.SaveChangesAsync();

            projectId = project.Id;
            parentTaskId = task.Id;
        }

        var promotedCount = await taskSvc.PromoteSubtasksToChildTasksAsync(projectId, parentTaskId, "tester");
        Assert.Equal(3, promotedCount);

        await using (var verify = factory.CreateDbContext())
        {
            Assert.Empty(await verify.Subtasks.Where(s => s.TaskItemId == parentTaskId).ToListAsync());

            var promotedTasks = await verify.Tasks
                .Where(t => t.ParentTaskId != null)
                .OrderBy(t => t.SortOrder)
                .ThenBy(t => t.Id)
                .ToListAsync();

            Assert.Equal(3, promotedTasks.Count);

            var stepA = Assert.Single(promotedTasks, t => t.Name == "Step A");
            var stepB = Assert.Single(promotedTasks, t => t.Name == "Step B");
            var nested = Assert.Single(promotedTasks, t => t.Name == "Nested A1");

            Assert.Equal(parentTaskId, stepA.ParentTaskId);
            Assert.Equal(WorkStatus.Done, stepA.Status);
            Assert.Equal(TaskPriority.High, stepA.Priority);
            Assert.Equal("Alex", stepA.Assignee);

            Assert.Equal(parentTaskId, stepB.ParentTaskId);
            Assert.Equal(WorkStatus.Todo, stepB.Status);

            Assert.Equal(stepA.Id, nested.ParentTaskId);
            Assert.Equal(WorkStatus.Todo, nested.Status);
        }

        // Idempotent second call returns 0
        Assert.Equal(0, await taskSvc.PromoteSubtasksToChildTasksAsync(projectId, parentTaskId, "tester"));
    }

    [Fact]
    public async Task TaskResourceService_And_TaskFolderHierarchy_InheritParentAttachmentsAndDocs()
    {
        using var factory = new SqliteTestFactory();
        var storageRoot = Path.Combine(Path.GetTempPath(), $"kf-att-test-{Guid.NewGuid():N}");
        try
        {
            var storage = new TaskAttachmentStorage(storageRoot);
            var taskSvc = new TaskService(factory);
            var resourceSvc = new TaskResourceService(factory, storage);

            int projectId, featureId, otherProjectDocId;
            await using (var db = factory.CreateDbContext())
            {
                var p1 = new Project { Name = "Docs Project" };
                var f1 = new Feature { Name = "F1", Project = p1 };
                var p2 = new Project { Name = "Foreign Project" };
                var foreignDoc = new ProjectDocument { Project = p2, Title = "Foreign Doc", Content = "Private" };
                db.AddRange(p1, f1, p2, foreignDoc);
                await db.SaveChangesAsync();

                projectId = p1.Id;
                featureId = f1.Id;
                otherProjectDocId = foreignDoc.Id;
            }

            var root = await taskSvc.CreateAsync(new TaskCreate(featureId, "Root Task"), "tester");
            var child = await taskSvc.CreateAsync(new TaskCreate(featureId, "Subtask L1", ParentTaskId: root.Id), "tester");
            var grandChild = await taskSvc.CreateAsync(new TaskCreate(featureId, "Subtask L2", ParentTaskId: child.Id), "tester");

            // Upload file on root + child
            await using var rootStream = new MemoryStream(Encoding.UTF8.GetBytes("root spec bytes"));
            var rootAtt = await resourceSvc.UploadAttachmentAsync(root.Id, "architecture.txt", "text/plain", rootStream, actor: "tester");
            Assert.StartsWith("local:", rootAtt.ExternalAttachmentId);
            Assert.True(storage.TryResolveExistingFile(rootAtt.RelativePath, out var rootFullPath));
            Assert.True(File.Exists(rootFullPath));

            // Empty file validation
            await using var emptyStream = new MemoryStream([]);
            await Assert.ThrowsAsync<ValidationException>(() =>
                resourceSvc.UploadAttachmentAsync(root.Id, "empty.txt", "text/plain", emptyStream, actor: "tester"));

            // Create & link doc on root, link another on child, reject cross-project doc
            var (rootDoc, _) = await resourceSvc.CreateAndLinkDocumentAsync(root.Id, "Deployment Runbook", "Runbook", "# Steps", "tester");
            var (childDoc, _) = await resourceSvc.CreateAndLinkDocumentAsync(child.Id, "Subtask Checklist", "Guide", "# Checklist", "tester");

            await Assert.ThrowsAsync<ValidationException>(() =>
                resourceSvc.LinkDocumentAsync(child.Id, otherProjectDocId, "tester"));

            // Build TaskFolderHierarchy from depth-2 grandchild perspective
            await using var loadDb = factory.CreateDbContext();
            var allTasks = await loadDb.Tasks
                .Where(t => t.Feature.ProjectId == projectId)
                .Include(t => t.Attachments)
                .Include(t => t.DocumentLinks).ThenInclude(l => l.ProjectDocument)
                .AsSplitQuery()
                .ToListAsync();
            var allDocs = await loadDb.ProjectDocuments.Where(d => d.ProjectId == projectId).ToListAsync();

            var snapshot = TaskFolderHierarchy.Build(grandChild.Id, allTasks, allDocs);
            Assert.NotNull(snapshot);
            Assert.Equal([root.Id, child.Id], snapshot!.Ancestors.Select(a => a.Task.Id).ToArray());
            Assert.Single(snapshot.InheritedAttachments);
            Assert.Equal(root.Id, snapshot.InheritedAttachments[0].SourceTaskId);
            Assert.Equal("architecture.txt", snapshot.InheritedAttachments[0].Attachment.FileName);

            Assert.Equal(2, snapshot.InheritedDocuments.Count);
            Assert.Contains(snapshot.InheritedDocuments, d => d.Document.Id == rootDoc.Id && d.SourceTaskId == root.Id);
            Assert.Contains(snapshot.InheritedDocuments, d => d.Document.Id == childDoc.Id && d.SourceTaskId == child.Id);

            // Root view shows recursive descendants + subtree attachment/doc totals
            var rootSnapshot = TaskFolderHierarchy.Build(root.Id, allTasks, allDocs)!;
            Assert.Equal(2, rootSnapshot.CurrentFolder.TotalDescendants);
            Assert.Equal(1, rootSnapshot.CurrentFolder.TotalAttachmentsInSubtree);
            Assert.Equal(2, rootSnapshot.CurrentFolder.TotalDocumentsInSubtree);

            // Deleting attachment cleans up file on disk & DB row
            Assert.True(await resourceSvc.DeleteAttachmentAsync(rootAtt.Id, "tester"));
            Assert.False(File.Exists(rootFullPath));
        }
        finally
        {
            if (Directory.Exists(storageRoot))
                Directory.Delete(storageRoot, recursive: true);
        }
    }

    [Fact]
    public async Task TaskHierarchyEndpoints_UploadAttachmentLinkDocsAndFolderTreeWorkEndToEnd()
    {
        using var factory = new SqliteFileTestFactory();
        var storageRoot = Path.Combine(Path.GetTempPath(), $"kf-api-att-{Guid.NewGuid():N}");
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
                var project = new Project { Name = "API Hierarchy" };
                var feature = new Feature { Name = "Phase 1", Project = project };
                db.AddRange(project, feature);
                await db.SaveChangesAsync();
                featureId = feature.Id;
            }

            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

            var createParent = await client.PostAsJsonAsync($"/api/features/{featureId}/tasks", new
            {
                name = "API Root",
                status = "Todo",
                priority = "High"
            });
            Assert.Equal(HttpStatusCode.Created, createParent.StatusCode);
            var parentId = (await createParent.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32();

            var createChild = await client.PostAsJsonAsync($"/api/tasks/{parentId}/child-tasks", new
            {
                name = "API Child"
            });
            Assert.Equal(HttpStatusCode.Created, createChild.StatusCode);
            var childJson = await createChild.Content.ReadFromJsonAsync<JsonElement>();
            var childId = childJson.GetProperty("id").GetInt32();
            Assert.Equal(parentId, childJson.GetProperty("parentTaskId").GetInt32());

            using var form = new MultipartFormDataContent();
            var bytes = new ByteArrayContent(Encoding.UTF8.GetBytes("hello folder world"));
            bytes.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
            form.Add(bytes, "file", "notes.txt");
            var uploadRes = await client.PostAsync($"/api/tasks/{parentId}/attachments", form);
            Assert.Equal(HttpStatusCode.Created, uploadRes.StatusCode);

            var docRes = await client.PostAsJsonAsync($"/api/tasks/{parentId}/documents", new
            {
                title = "API Runbook",
                category = "Guide",
                content = "## Steps"
            });
            Assert.Equal(HttpStatusCode.Created, docRes.StatusCode);

            var folderRes = await client.GetAsync($"/api/tasks/{childId}/folder");
            Assert.Equal(HttpStatusCode.OK, folderRes.StatusCode);
            var folderJson = await folderRes.Content.ReadFromJsonAsync<JsonElement>();

            Assert.Equal(1, folderJson.GetProperty("inheritedAttachments").GetArrayLength());
            Assert.Equal("notes.txt", folderJson.GetProperty("inheritedAttachments")[0].GetProperty("attachment").GetProperty("fileName").GetString());
            Assert.Equal(1, folderJson.GetProperty("inheritedDocuments").GetArrayLength());
            Assert.Equal("API Runbook", folderJson.GetProperty("inheritedDocuments")[0].GetProperty("document").GetProperty("title").GetString());
        }
        finally
        {
            await app.StopAsync();
            if (Directory.Exists(storageRoot))
                Directory.Delete(storageRoot, recursive: true);
        }
    }

    [Fact]
    public void TaskCompletionOrdering_ComputeRanks_RanksTopLevelTasksOnly()
    {
        var tasks = new List<TaskItem>
        {
            new() { Id = 1, FeatureId = 1, Name = "Root 1", SortOrder = 0 },
            new() { Id = 2, FeatureId = 1, ParentTaskId = 1, Name = "Subtask 1.1", SortOrder = 0 },
            new() { Id = 3, FeatureId = 1, Name = "Root 2", SortOrder = 1 }
        };

        var ranks = TaskCompletionOrdering.ComputeRanks(tasks);

        Assert.Equal(2, ranks.Count);
        Assert.Equal(1, ranks[1]);
        Assert.Equal(2, ranks[3]);
        Assert.False(ranks.ContainsKey(2));
    }

    [Fact]
    public async Task TaskService_CrossFeatureMoveOfChildTask_PromotesToRoot_SoSourceFeatureDeletesCleanly()
    {
        using var factory = new SqliteTestFactory();
        var taskSvc = new TaskService(factory);

        int featureAId;
        int featureBId;
        await using (var db = await factory.CreateDbContextAsync())
        {
            var project = new Project { Name = "Cross Feature Subtask Move" };
            var featureA = new Feature { Name = "Feature A", SortOrder = 1, Project = project };
            var featureB = new Feature { Name = "Feature B", SortOrder = 2, Project = project };
            db.AddRange(project, featureA, featureB);
            await db.SaveChangesAsync();
            featureAId = featureA.Id;
            featureBId = featureB.Id;
        }

        var parent = await taskSvc.CreateAsync(new TaskCreate(featureAId, "Parent Task"), "Alex Rivera");
        var child1 = await taskSvc.CreateAsync(new TaskCreate(featureAId, "Child 1", ParentTaskId: parent.Id), "Alex Rivera");
        var grandchild1 = await taskSvc.CreateAsync(new TaskCreate(featureAId, "Grandchild 1", ParentTaskId: child1.Id), "Alex Rivera");
        var child2 = await taskSvc.CreateAsync(new TaskCreate(featureAId, "Child 2", ParentTaskId: parent.Id), "Alex Rivera");

        var reassigned = await taskSvc.ReassignToFeatureAsync(child1.Id, featureBId, "Alex Rivera");
        Assert.Equal(featureBId, reassigned.FeatureId);
        Assert.Null(reassigned.ParentTaskId);

        var movedInOutline = await taskSvc.MoveInOutlineAsync(child2.Id, featureBId, beforeTaskId: 0, "Alex Rivera");
        Assert.Equal(featureBId, movedInOutline.FeatureId);
        Assert.Null(movedInOutline.ParentTaskId);

        await using (var verifyDb = await factory.CreateDbContextAsync())
        {
            var reloadedGrandchild = await verifyDb.Tasks.SingleAsync(t => t.Id == grandchild1.Id);
            Assert.Equal(featureBId, reloadedGrandchild.FeatureId);
            Assert.Equal(child1.Id, reloadedGrandchild.ParentTaskId);

            await ProjectGraphDeleter.DeleteFeatureTreeAsync(verifyDb, featureAId);
            await verifyDb.SaveChangesAsync();

            Assert.False(await verifyDb.Features.AnyAsync(f => f.Id == featureAId));
            Assert.True(await verifyDb.Tasks.AnyAsync(t => t.Id == child1.Id && t.FeatureId == featureBId));
            Assert.True(await verifyDb.Tasks.AnyAsync(t => t.Id == grandchild1.Id && t.FeatureId == featureBId));
            Assert.True(await verifyDb.Tasks.AnyAsync(t => t.Id == child2.Id && t.FeatureId == featureBId));
        }
    }

    [Fact]
    public async Task UploadAttachmentAsync_RejectsInvalidInputBeforeReadingStreamAndRejectsOversizedWithoutSaving()
    {
        using var factory = new SqliteTestFactory();
        var storageRoot = Path.Combine(Path.GetTempPath(), $"kf-upload-guard-{Guid.NewGuid():N}");
        var storage = new TaskAttachmentStorage(storageRoot);
        var svc = new TaskResourceService(factory, storage);

        int existingTaskId;
        await using (var db = await factory.CreateDbContextAsync())
        {
            var project = new Project { Name = "Upload Guard Project" };
            var feature = new Feature { Name = "Phase 1", Project = project };
            var task = new TaskItem { Name = "Task 1", Feature = feature, Status = WorkStatus.Todo };
            db.AddRange(project, feature, task);
            await db.SaveChangesAsync();
            existingTaskId = task.Id;
        }

        try
        {
            using var blankStream = new CountingReadStream(16);
            await Assert.ThrowsAsync<ValidationException>(() =>
                svc.UploadAttachmentAsync(existingTaskId, "   ", "text/plain", blankStream));
            Assert.Equal(0, blankStream.ReadCount);

            using var missingTaskStream = new CountingReadStream(16);
            await Assert.ThrowsAsync<TaskNotFoundException>(() =>
                svc.UploadAttachmentAsync(999999, "valid.txt", "text/plain", missingTaskStream));
            Assert.Equal(0, missingTaskStream.ReadCount);

            using var oversizedStream = new CountingReadStream(TaskResourceService.MaxUploadBytes + 1);
            await Assert.ThrowsAsync<ValidationException>(() =>
                svc.UploadAttachmentAsync(existingTaskId, "too-big.bin", "application/octet-stream", oversizedStream));
            Assert.True(oversizedStream.ReadCount > 0);
            Assert.False(Directory.Exists(storageRoot) && Directory.GetFiles(storageRoot, "*", SearchOption.AllDirectories).Length > 0);

            await using var verifyDb = await factory.CreateDbContextAsync();
            Assert.Empty(await verifyDb.TaskAttachments.ToListAsync());
        }
        finally
        {
            if (Directory.Exists(storageRoot))
                Directory.Delete(storageRoot, recursive: true);
        }
    }

    private sealed class CountingReadStream(long length) : Stream
    {
        private long position;
        public int ReadCount { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count)
        {
            ReadCount++;
            var remaining = length - position;
            if (remaining <= 0) return 0;
            var toCopy = (int)Math.Min(count, remaining);
            Array.Clear(buffer, offset, toCopy);
            position += toCopy;
            return toCopy;
        }
    }
}
