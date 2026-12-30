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

public sealed class FleetWorkQueueTests
{
    [Fact]
    public async Task NextIsAtomicWhenTwoLanesRace()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, firstId, _) = await SeedProjectAsync(factory, "Race", 2);
        await SeedMachineAsync(factory, projectId, "pc:Dell", 2);
        await using var app = await StartAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        var queued = await client.PostAsJsonAsync($"/api/projects/{projectId}/fleet-queue", new { taskIds = new[] { firstId } });
        Assert.Equal(HttpStatusCode.OK, queued.StatusCode);

        var first = client.PostAsJsonAsync("/api/fleet/next", new { machineId = "pc:Dell", laneId = "De-codex-1", engine = "codex" });
        var second = client.PostAsJsonAsync("/api/fleet/next", new { machineId = "pc:Dell", laneId = "De-codex-2", engine = "codex" });
        var responses = await Task.WhenAll(first, second);

        var bodies = await Task.WhenAll(responses.Select(async r => $"{(int)r.StatusCode}:{await r.Content.ReadAsStringAsync()}"));
        var summary = string.Join(" | ", bodies);
        Assert.True(responses.Count(r => r.StatusCode == HttpStatusCode.OK) == 1, summary);
        Assert.True(responses.Count(r => r.StatusCode == HttpStatusCode.NoContent) == 1, summary);

        var winner = responses.Single(r => r.StatusCode == HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await winner.Content.ReadAsStringAsync());
        Assert.Equal(firstId, doc.RootElement.GetProperty("taskId").GetInt32());

        await using var db = factory.CreateDbContext();
        Assert.Equal(1, await db.FleetTaskLeases.CountAsync());
        var item = Assert.Single(await db.FleetWorkQueueItems.Where(i => i.TaskId == firstId).ToListAsync());
        Assert.Equal(FleetWorkQueueStatuses.Dispatched, item.Status);
    }

    [Fact]
    public async Task NextHonorsTargetAndRoleFilters()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, claudeId, qaId) = await SeedProjectAsync(factory, "Targets", 2);
        await SeedMachineAsync(factory, projectId, "pc:Dell", 2);
        await SeedMachineAsync(factory, projectId, "pc:Other", 1);
        await using var app = await StartAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync($"/api/projects/{projectId}/fleet-queue", new
        {
            taskId = claudeId,
            target = new { engine = "claude", machineId = "pc:Dell" }
        })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync($"/api/projects/{projectId}/fleet-queue", new
        {
            taskId = qaId,
            role = "qa",
            stage = "qa"
        })).StatusCode);

        var wrongEngine = await client.PostAsJsonAsync("/api/fleet/next", new
        {
            machineId = "pc:Dell", laneId = "De-codex-1", engine = "codex"
        });
        Assert.Equal(HttpStatusCode.NoContent, wrongEngine.StatusCode);

        var qaMiss = await client.PostAsJsonAsync("/api/fleet/next", new
        {
            machineId = "pc:Dell", laneId = "De-claude-1", engine = "claude"
        });
        Assert.Equal(HttpStatusCode.OK, qaMiss.StatusCode);
        using var claudeDoc = JsonDocument.Parse(await qaMiss.Content.ReadAsStringAsync());
        Assert.Equal(claudeId, claudeDoc.RootElement.GetProperty("taskId").GetInt32());

        var qaHit = await client.PostAsJsonAsync("/api/fleet/next", new
        {
            machineId = "pc:Dell", laneId = "De-codex-1", engine = "codex", role = "qa"
        });
        Assert.Equal(HttpStatusCode.OK, qaHit.StatusCode);
        using var qaDoc = JsonDocument.Parse(await qaHit.Content.ReadAsStringAsync());
        Assert.Equal(qaId, qaDoc.RootElement.GetProperty("taskId").GetInt32());
    }

    [Fact]
    public async Task NextReturns204WhenQueueIsEmpty()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, _, _) = await SeedProjectAsync(factory, "Empty", 1);
        await SeedMachineAsync(factory, projectId, "pc:Dell", 1);
        await using var app = await StartAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        var response = await client.PostAsJsonAsync("/api/fleet/next", new
        {
            machineId = "pc:Dell", laneId = "De-codex-1", engine = "codex"
        });
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    [Fact]
    public async Task ExpiredLeasePutsTheCardBackAtTheTop()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, firstId, secondId) = await SeedProjectAsync(factory, "Expiry", 2);
        await SeedMachineAsync(factory, projectId, "pc:Dell", 2);
        await using var app = await StartAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync($"/api/projects/{projectId}/fleet-queue", new
        {
            taskIds = new[] { firstId, secondId }
        })).StatusCode);

        var taken = await client.PostAsJsonAsync("/api/fleet/next", new
        {
            machineId = "pc:Dell", laneId = "De-codex-1", engine = "codex"
        });
        Assert.Equal(HttpStatusCode.OK, taken.StatusCode);

        await using (var db = factory.CreateDbContext())
        {
            var lease = await db.FleetTaskLeases.SingleAsync(l => l.TaskId == firstId);
            lease.ExpiresAt = DateTime.UtcNow.AddMinutes(-1);
            await db.SaveChangesAsync();
        }

        var view = await client.GetFromJsonAsync<JsonElement>($"/api/projects/{projectId}/fleet-queue");
        var items = view.GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(firstId, items[0].GetProperty("taskId").GetInt32());
        Assert.Equal("queued", items[0].GetProperty("status").GetString());
        Assert.Equal(1, items[0].GetProperty("position").GetInt32());
        Assert.Equal(secondId, items[1].GetProperty("taskId").GetInt32());
    }

    [Fact]
    public async Task QueueOnlyRejectsUnqueuedBotClaims()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, taskId, _) = await SeedProjectAsync(factory, "Queue only", 1);
        await SeedMachineAsync(factory, projectId, "pc:Dell", 1);
        await using var app = await StartAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        var rejected = await client.PostAsJsonAsync("/api/fleet/assign", new
        {
            taskId,
            machineId = "pc:Dell",
            engine = "codex",
            laneId = "De-codex-1",
            actor = "runner",
            mode = "claim"
        });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        using var doc = JsonDocument.Parse(await rejected.Content.ReadAsStringAsync());
        Assert.Contains("queue-only", doc.RootElement.GetProperty("message").GetString(), StringComparison.OrdinalIgnoreCase);

        var owner = await client.PostAsJsonAsync("/api/fleet/assign", new
        {
            taskId,
            machineId = "pc:Dell",
            engine = "codex",
            laneId = "De-codex-1",
            actor = "Fleet UI",
            mode = "claim",
            ownerAssigned = true
        });
        Assert.Equal(HttpStatusCode.OK, owner.StatusCode);
    }

    [Fact]
    public async Task MultiAddDedupesCardsAlreadyInTheQueue()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, firstId, secondId) = await SeedProjectAsync(factory, "Dedupe", 2);
        await using var app = await StartAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        var first = await client.PostAsJsonAsync($"/api/projects/{projectId}/fleet-queue", new
        {
            taskIds = new[] { firstId, secondId, firstId }
        });
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        using var firstDoc = JsonDocument.Parse(await first.Content.ReadAsStringAsync());
        Assert.Equal(2, firstDoc.RootElement.GetProperty("queuedCount").GetInt32());

        var second = await client.PostAsJsonAsync($"/api/projects/{projectId}/fleet-queue", new
        {
            taskIds = new[] { firstId, secondId }
        });
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        using var secondDoc = JsonDocument.Parse(await second.Content.ReadAsStringAsync());
        Assert.Equal(2, secondDoc.RootElement.GetProperty("items").GetArrayLength());
        Assert.Equal("build", secondDoc.RootElement.GetProperty("items")[0].GetProperty("stage").GetString());
        Assert.Equal("dev", secondDoc.RootElement.GetProperty("items")[0].GetProperty("role").GetString());
        Assert.True(secondDoc.RootElement.GetProperty("queueOnly").GetBoolean());
        Assert.Equal(20, secondDoc.RootElement.GetProperty("maxInReview").GetInt32());
        Assert.False(secondDoc.RootElement.GetProperty("buildCapped").GetBoolean());
    }

    [Fact]
    public async Task NextWithholdsBuildItemsWhenReviewBacklogIsCapped()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, buildId, reviewId) = await SeedProjectAsync(factory, "Capped", 2);
        await SeedMachineAsync(factory, projectId, "pc:Dell", 2);
        await using (var db = factory.CreateDbContext())
        {
            var review = await db.Tasks.SingleAsync(t => t.Id == reviewId);
            review.Status = WorkStatus.Review;
            await db.SaveChangesAsync();
        }
        await using var app = await StartAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync(
            $"/api/projects/{projectId}/fleet-queue/settings", new { maxInReview = 1 })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(
            $"/api/projects/{projectId}/fleet-queue", new { taskId = buildId })).StatusCode);

        var capped = await client.PostAsJsonAsync("/api/fleet/next", new
        {
            machineId = "pc:Dell", laneId = "De-codex-1", engine = "codex"
        });
        Assert.Equal(HttpStatusCode.NoContent, capped.StatusCode);
        Assert.Equal("build-capped", capped.Headers.GetValues("X-Fleet-Queue-Reason").Single());

        var view = await client.GetFromJsonAsync<JsonElement>($"/api/projects/{projectId}/fleet-queue");
        Assert.True(view.GetProperty("buildCapped").GetBoolean());
        Assert.Equal(1, view.GetProperty("inReviewCount").GetInt32());
        Assert.Equal("queued", view.GetProperty("items")[0].GetProperty("status").GetString());
    }

    [Fact]
    public async Task NextHandsOutBuildItemsWhenReviewBacklogIsUnderTheCap()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, buildId, _) = await SeedProjectAsync(factory, "Uncapped", 1);
        await SeedMachineAsync(factory, projectId, "pc:Dell", 1);
        await using var app = await StartAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(
            $"/api/projects/{projectId}/fleet-queue", new { taskId = buildId })).StatusCode);

        var next = await client.PostAsJsonAsync("/api/fleet/next", new
        {
            machineId = "pc:Dell", laneId = "De-codex-1", engine = "codex"
        });
        Assert.Equal(HttpStatusCode.OK, next.StatusCode);
        Assert.False(next.Headers.Contains("X-Fleet-Queue-Reason"));
        using var doc = JsonDocument.Parse(await next.Content.ReadAsStringAsync());
        Assert.Equal(buildId, doc.RootElement.GetProperty("taskId").GetInt32());
    }

    [Fact]
    public async Task NextStillHandsOutQaItemsWhenBuildIsCapped()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, buildId, qaId) = await SeedProjectAsync(factory, "Capped QA", 2);
        await SeedMachineAsync(factory, projectId, "pc:Dell", 2);
        int reviewId;
        await using (var db = factory.CreateDbContext())
        {
            var featureId = await db.Tasks.Where(t => t.Id == buildId).Select(t => t.FeatureId).SingleAsync();
            var review = new TaskItem { Name = "Already reviewing", Status = WorkStatus.Review, FeatureId = featureId };
            db.Tasks.Add(review);
            await db.SaveChangesAsync();
            reviewId = review.Id;
        }
        Assert.True(reviewId > 0);

        await using var app = await StartAsync(factory);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync(
            $"/api/projects/{projectId}/fleet-queue/settings", new { maxInReview = 1 })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(
            $"/api/projects/{projectId}/fleet-queue", new { taskId = buildId })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(
            $"/api/projects/{projectId}/fleet-queue", new { taskId = qaId, role = "qa", stage = "qa" })).StatusCode);

        var qa = await client.PostAsJsonAsync("/api/fleet/next", new
        {
            machineId = "pc:Dell", laneId = "De-codex-1", engine = "codex", role = "qa"
        });
        Assert.Equal(HttpStatusCode.OK, qa.StatusCode);
        using var qaDoc = JsonDocument.Parse(await qa.Content.ReadAsStringAsync());
        Assert.Equal(qaId, qaDoc.RootElement.GetProperty("taskId").GetInt32());

        var build = await client.PostAsJsonAsync("/api/fleet/next", new
        {
            machineId = "pc:Dell", laneId = "De-codex-2", engine = "codex"
        });
        Assert.Equal(HttpStatusCode.NoContent, build.StatusCode);
        Assert.Equal("build-capped", build.Headers.GetValues("X-Fleet-Queue-Reason").Single());
    }

    private static async Task<(int ProjectId, int FirstId, int SecondId)> SeedProjectAsync(
        SqliteFileTestFactory factory, string name, int cards)
    {
        await using var db = factory.CreateDbContext();
        FleetWorkQueueSchema.EnsureSchema(db);
        var project = new Project { Name = name, ReadinessPolicy = ReadinessPolicy.Off, FleetQueueOnly = true };
        var feature = new Feature { Name = "Work", Project = project };
        var first = new TaskItem { Name = "First", Status = WorkStatus.Todo, Feature = feature };
        db.AddRange(project, feature, first);
        TaskItem? second = null;
        if (cards > 1)
        {
            second = new TaskItem { Name = "Second", Status = WorkStatus.Todo, Feature = feature };
            db.Tasks.Add(second);
        }
        await db.SaveChangesAsync();
        return (project.Id, first.Id, second?.Id ?? first.Id);
    }

    private static async Task SeedMachineAsync(SqliteFileTestFactory factory, int projectId, string machineId, int lanes)
    {
        var store = new FleetAssignmentStore(factory);
        await store.HeartbeatAsync(new(machineId, machineId[3..]));
        await store.UpsertAsync(new(machineId, projectId, lanes, 1, ["Claude", "Codex"], true));
        var beats = new FleetHeartbeatStore(factory, TimeProvider.System, new FleetWorkerOptions());
        await beats.RecordAsync(new(machineId[3..], 10, 8, 40, 1, 1, null, null, null, false, "ok", null), default);
    }

    private static async Task<WebApplication> StartAsync(SqliteFileTestFactory factory)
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
        builder.Services.AddScoped<ITaskService, TaskService>();
        var attachments = Path.Combine(Path.GetTempPath(), $"kf-fleet-queue-{Guid.NewGuid():N}");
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
            FleetWorkQueueSchema.EnsureSchema(context);
        }
        app.MapFleetEndpoints();
        app.MapFleetQueueEndpoints();
        await app.StartAsync();
        return app;
    }
}
