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

namespace KanbanFlow.Tests;

public sealed class FleetAssignCapacityTests
{
    [Fact]
    public async Task OtherProjectLeasesDoNotConsumeThisProjectsMaxLanes()
    {
        using var factory = new SqliteFileTestFactory();
        int projectA, projectB, a1, a2, a3, b1, b2, b3;
        await using (var db = factory.CreateDbContext())
        {
            var seededA = SeedProject(db, "Project 2", 3);
            var seededB = SeedProject(db, "Project 10", 3);
            await db.SaveChangesAsync();
            (projectA, a1, a2, a3) = (seededA.Project.Id, seededA.Tasks[0].Id, seededA.Tasks[1].Id, seededA.Tasks[2].Id);
            (projectB, b1, b2, b3) = (seededB.Project.Id, seededB.Tasks[0].Id, seededB.Tasks[1].Id, seededB.Tasks[2].Id);
        }

        var store = new FleetAssignmentStore(factory);
        await store.HeartbeatAsync(new("pc:T00FJLE", "T00FJLE"));
        await store.UpsertAsync(new("pc:T00FJLE", projectA, 2, 1, ["Claude", "Codex"], true));
        await store.UpsertAsync(new("pc:T00FJLE", projectB, 2, 1, ["Claude", "Codex"], true));
        var beats = new FleetHeartbeatStore(factory, TimeProvider.System, new FleetWorkerOptions());
        await beats.RecordAsync(new("T00FJLE", 10, 8, 40, 1, 1, null, null, null, false, "ok", null), default);

        await using var app = await StartAssignAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        Assert.Equal(HttpStatusCode.OK, (await AssignAsync(client, b1, "pc:T00FJLE")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await AssignAsync(client, b2, "pc:T00FJLE")).StatusCode);
        var brewOverflow = await AssignAsync(client, b3, "pc:T00FJLE");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, brewOverflow.StatusCode);

        var firstA = await AssignAsync(client, a1, "pc:T00FJLE");
        Assert.Equal(HttpStatusCode.OK, firstA.StatusCode);
        using var firstDoc = JsonDocument.Parse(await firstA.Content.ReadAsStringAsync());
        var firstLane = firstDoc.RootElement.GetProperty("laneId").GetString();

        var autoA = await client.PostAsJsonAsync("/api/fleet/assign", new
        {
            taskId = a2,
            machineId = "auto",
            engine = "codex",
            actor = "tester",
            mode = "assign"
        });
        Assert.Equal(HttpStatusCode.OK, autoA.StatusCode);
        using var autoDoc = JsonDocument.Parse(await autoA.Content.ReadAsStringAsync());
        Assert.Equal("pc:T00FJLE", autoDoc.RootElement.GetProperty("machineId").GetString());
        var secondLane = autoDoc.RootElement.GetProperty("laneId").GetString();
        Assert.False(string.Equals(firstLane, secondLane, StringComparison.OrdinalIgnoreCase));

        var overflowA = await AssignAsync(client, a3, "pc:T00FJLE");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, overflowA.StatusCode);
        using var overflowDoc = JsonDocument.Parse(await overflowA.Content.ReadAsStringAsync());
        Assert.Contains("has no free lanes", overflowDoc.RootElement.GetProperty("message").GetString());

        await using (var db = factory.CreateDbContext())
        {
            var lanes = await db.FleetTaskLeases.Select(l => l.LaneId).ToListAsync();
            Assert.Equal(lanes.Count, lanes.Distinct(StringComparer.OrdinalIgnoreCase).Count());
            Assert.Equal(4, lanes.Count);
        }
    }

    [Fact]
    public async Task MachineWideHardCapStillBlocksWhenProjectLanesRemain()
    {
        using var factory = new SqliteFileTestFactory();
        int projectA, extraTask;
        var otherTasks = new List<int>();
        await using (var db = factory.CreateDbContext())
        {
            var seededA = SeedProject(db, "Cap A", 1);
            var others = Enumerable.Range(0, FleetAssignmentStore.MaxLaneCap)
                .Select(i => SeedProject(db, $"Cap other {i}", 1))
                .ToArray();
            await db.SaveChangesAsync();
            projectA = seededA.Project.Id;
            extraTask = seededA.Tasks[0].Id;
            otherTasks.AddRange(others.Select(s => s.Tasks[0].Id));
        }

        var store = new FleetAssignmentStore(factory);
        await store.HeartbeatAsync(new("pc:T00FJLE", "T00FJLE"));
        await store.UpsertAsync(new("pc:T00FJLE", projectA, 2, 1, ["Claude", "Codex"], true));
        await using (var db = factory.CreateDbContext())
        {
            var projectIds = await db.Tasks.Where(t => otherTasks.Contains(t.Id))
                .Select(t => t.Feature.ProjectId).Distinct().ToListAsync();
            foreach (var projectId in projectIds)
                await store.UpsertAsync(new("pc:T00FJLE", projectId, 1, 0, ["Claude", "Codex"], true));
        }

        await using var app = await StartAssignAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        foreach (var taskId in otherTasks)
            Assert.Equal(HttpStatusCode.OK, (await AssignAsync(client, taskId, "pc:T00FJLE")).StatusCode);

        var blocked = await AssignAsync(client, extraTask, "pc:T00FJLE");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, blocked.StatusCode);
        using var doc = JsonDocument.Parse(await blocked.Content.ReadAsStringAsync());
        Assert.Contains("has no free lanes", doc.RootElement.GetProperty("message").GetString());
    }

    [Fact]
    public async Task RollbackReleaseRestoresTheStatusHeldBeforeTheClaim()
    {
        using var factory = new SqliteFileTestFactory();
        int projectId, todoId, backlogId;
        await using (var db = factory.CreateDbContext())
        {
            FleetWorkQueueSchema.EnsureSchema(db);
            FleetHandoffPipelineSchema.EnsureSchema(db);
            var project = new Project { Name = "Rollback status", ReadinessPolicy = ReadinessPolicy.Off, FleetQueueOnly = true };
            var feature = new Feature { Name = "Work", Project = project };
            var todo = new TaskItem { Name = "Todo card", Status = WorkStatus.Todo, Feature = feature };
            var backlog = new TaskItem { Name = "Backlog card", Status = WorkStatus.Backlog, Feature = feature };
            db.AddRange(project, feature, todo, backlog);
            await db.SaveChangesAsync();
            db.FleetCardBriefs.Add(Brief(todo.Id));
            db.FleetCardBriefs.Add(Brief(backlog.Id));
            await db.SaveChangesAsync();
            projectId = project.Id;
            todoId = todo.Id;
            backlogId = backlog.Id;
        }

        var store = new FleetAssignmentStore(factory);
        await store.HeartbeatAsync(new("pc:Dell", "Dell"));
        await store.UpsertAsync(new("pc:Dell", projectId, 2, 1, ["Claude", "Codex"], true));
        var beats = new FleetHeartbeatStore(factory, TimeProvider.System, new FleetWorkerOptions());
        await beats.RecordAsync(new("Dell", 10, 8, 40, 1, 1, null, null, null, false, "ok", null), default);

        await using var app = await StartQueueAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        await ClaimQueuedAsync(client, projectId, todoId, "De-codex-1");
        await using (var db = factory.CreateDbContext())
            Assert.Equal(WorkStatus.InProgress, (await db.Tasks.SingleAsync(t => t.Id == todoId)).Status);

        await using (var scope = app.Services.CreateAsyncScope())
        {
            var leases = scope.ServiceProvider.GetRequiredService<FleetLeaseStore>();
            var lease = await leases.GetAsync(todoId);
            Assert.NotNull(lease);
            await leases.ReleaseAsync(todoId, new(lease.MachineId, lease.LaneId, Rollback: true));
        }

        await using (var db = factory.CreateDbContext())
        {
            var task = await db.Tasks.SingleAsync(t => t.Id == todoId);
            Assert.Equal(WorkStatus.Todo, task.Status);
            Assert.True(string.IsNullOrWhiteSpace(task.ClaimedBy));
            var item = Assert.Single(await db.FleetWorkQueueItems.Where(i => i.TaskId == todoId).ToListAsync());
            Assert.Equal(FleetWorkQueueStatuses.Queued, item.Status);
        }

        await ClaimQueuedAsync(client, projectId, backlogId, "De-codex-2");
        await using (var db = factory.CreateDbContext())
            Assert.Equal(WorkStatus.InProgress, (await db.Tasks.SingleAsync(t => t.Id == backlogId)).Status);

        await using (var scope = app.Services.CreateAsyncScope())
        {
            var leases = scope.ServiceProvider.GetRequiredService<FleetLeaseStore>();
            var lease = await leases.GetAsync(backlogId);
            Assert.NotNull(lease);
            await leases.ReleaseAsync(backlogId, new(lease.MachineId, lease.LaneId, Rollback: true));
        }

        await using (var db = factory.CreateDbContext())
        {
            var task = await db.Tasks.SingleAsync(t => t.Id == backlogId);
            Assert.Equal(WorkStatus.Backlog, task.Status);
        }
    }

    [Fact]
    public async Task RollbackReleaseRestoresAnUnqueuedClaimToTodo()
    {
        using var factory = new SqliteFileTestFactory();
        int taskId;
        await using (var db = factory.CreateDbContext())
        {
            var project = new Project { Name = "Unqueued rollback", ReadinessPolicy = ReadinessPolicy.Off, FleetQueueOnly = false };
            var feature = new Feature { Name = "Work", Project = project };
            var task = new TaskItem { Name = "Solo", Status = WorkStatus.Todo, Feature = feature };
            db.AddRange(project, feature, task);
            await db.SaveChangesAsync();
            taskId = task.Id;
            var store = new FleetAssignmentStore(factory);
            await store.HeartbeatAsync(new("pc:Dell", "Dell"));
            await store.UpsertAsync(new("pc:Dell", project.Id, 2, 1, ["Claude", "Codex"], true));
        }

        await using var app = await StartQueueAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var claimed = await client.PostAsJsonAsync("/api/fleet/assign", new
        {
            taskId,
            machineId = "pc:Dell",
            engine = "codex",
            laneId = "De-codex-1",
            actor = "rollback-tester",
            mode = "claim"
        });
        Assert.Equal(HttpStatusCode.OK, claimed.StatusCode);

        await using (var db = factory.CreateDbContext())
            Assert.Equal(WorkStatus.InProgress, (await db.Tasks.SingleAsync(t => t.Id == taskId)).Status);

        await using (var scope = app.Services.CreateAsyncScope())
        {
            var leases = scope.ServiceProvider.GetRequiredService<FleetLeaseStore>();
            var lease = await leases.GetAsync(taskId);
            Assert.NotNull(lease);
            await leases.ReleaseAsync(taskId, new(lease.MachineId, lease.LaneId, Rollback: true));
        }

        await using (var db = factory.CreateDbContext())
        {
            var task = await db.Tasks.SingleAsync(t => t.Id == taskId);
            Assert.Equal(WorkStatus.Todo, task.Status);
        }
    }

    private static (Project Project, TaskItem[] Tasks) SeedProject(AppDbContext db, string name, int cards)
    {
        var project = new Project { Name = name, ReadinessPolicy = ReadinessPolicy.Off, FleetQueueOnly = false };
        var feature = new Feature { Name = "Work", Project = project };
        db.Add(project);
        db.Add(feature);
        var tasks = Enumerable.Range(1, cards)
            .Select(i => new TaskItem { Name = $"{name} {i}", Status = WorkStatus.Todo, Feature = feature })
            .ToArray();
        db.Tasks.AddRange(tasks);
        return (project, tasks);
    }

    private static FleetCardBrief Brief(int taskId) => new()
    {
        TaskId = taskId,
        Goal = "Ship the card",
        FilesToTouch = "src/",
        TestPlan = "dotnet test",
        DoneWhen = "Tests pass",
        UpdatedBy = "owner"
    };

    private static Task<HttpResponseMessage> AssignAsync(HttpClient client, int taskId, string machineId) =>
        client.PostAsJsonAsync("/api/fleet/assign", new
        {
            taskId,
            machineId,
            engine = "codex",
            actor = "tester",
            mode = "assign"
        });

    private static async Task ClaimQueuedAsync(HttpClient client, int projectId, int taskId, string laneId)
    {
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(
            $"/api/projects/{projectId}/fleet-queue", new { taskId })).StatusCode);
        var claimed = await client.PostAsJsonAsync("/api/fleet/assign", new
        {
            taskId,
            machineId = "pc:Dell",
            engine = "codex",
            laneId,
            actor = "rollback-tester",
            mode = "claim",
            ownerAssigned = true
        });
        Assert.Equal(HttpStatusCode.OK, claimed.StatusCode);
    }

    private static async Task<WebApplication> StartAssignAsync(SqliteFileTestFactory factory)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddHttpClient();
        builder.Services.AddDbContextFactory<AppDbContext>(options => options.UseSqlite(factory.ConnectionString + ";Default Timeout=5"));
        builder.Services.AddSingleton(new ClaimTtlSetting(ClaimPolicy.DefaultTtl));
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton(new FleetWorkerOptions { AzureVmDiscoveryEnabled = false, LeaseSweeperEnabled = false });
        builder.Services.AddSingleton<FleetHeartbeatStore>();
        builder.Services.AddSingleton<AzureVmDiscovery>();
        builder.Services.AddSingleton<FleetLiveComposer>();
        builder.Services.AddSingleton<IGitHubReadClient, GitHubHttpReadClient>();
        builder.Services.AddSingleton<IGitHubRepoAllowlist, GitHubRepoAllowlist>();
        builder.Services.AddSingleton<GitHubReadCache>();
        builder.Services.AddScoped<FleetAssignmentStore>();
        builder.Services.AddScoped<FleetLeaseStore>();
        builder.Services.AddScoped<FleetLiveService>();
        builder.Services.AddScoped<ITaskService, TaskService>();
        var attachments = Path.Combine(Path.GetTempPath(), $"kf-fleet-capacity-{Guid.NewGuid():N}");
        Directory.CreateDirectory(attachments);
        builder.Services.AddSingleton(new TaskAttachmentStorage(attachments));
        builder.Services.AddScoped<ITaskResourceService, TaskResourceService>();
        builder.Services.AddScoped<FleetAssignService>();
        builder.Services.AddLogging();
        var app = builder.Build();
        app.MapFleetEndpoints();
        await app.StartAsync();
        return app;
    }

    private static async Task<WebApplication> StartQueueAsync(SqliteFileTestFactory factory)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddHttpClient();
        builder.Services.AddDbContextFactory<AppDbContext>(options => options.UseSqlite(factory.ConnectionString + ";Default Timeout=5"));
        builder.Services.AddSingleton(new ClaimTtlSetting(ClaimPolicy.DefaultTtl));
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton(new FleetWorkerOptions { AzureVmDiscoveryEnabled = false, LeaseSweeperEnabled = false });
        builder.Services.AddSingleton<FleetHeartbeatStore>();
        builder.Services.AddScoped<FleetAssignmentStore>();
        builder.Services.AddScoped<FleetLeaseStore>();
        builder.Services.AddScoped<FleetWorkQueueStore>();
        builder.Services.AddScoped<FleetWorkQueueService>();
        builder.Services.AddScoped<FleetHandoffStore>();
        builder.Services.AddScoped<FleetCardEventStore>();
        builder.Services.AddScoped<FleetHandoffPipelineService>();
        builder.Services.AddScoped<ITaskService, TaskService>();
        var attachments = Path.Combine(Path.GetTempPath(), $"kf-fleet-rollback-{Guid.NewGuid():N}");
        Directory.CreateDirectory(attachments);
        builder.Services.AddSingleton(new TaskAttachmentStorage(attachments));
        builder.Services.AddScoped<ITaskResourceService, TaskResourceService>();
        builder.Services.AddScoped<FleetAssignService>();
        builder.Services.AddLogging();
        var app = builder.Build();
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>();
            await using var context = await db.CreateDbContextAsync();
            SchemaPatcher.EnsureFleetCoordinationTables(context);
            SchemaPatcher.EnsureFleetPhase3Schema(context);
            FleetWorkQueueSchema.EnsureSchema(context);
            FleetHandoffPipelineSchema.EnsureSchema(context);
        }
        app.MapFleetEndpoints();
        app.MapFleetQueueEndpoints();
        app.MapFleetHandoffEndpoints();
        await app.StartAsync();
        return app;
    }
}
