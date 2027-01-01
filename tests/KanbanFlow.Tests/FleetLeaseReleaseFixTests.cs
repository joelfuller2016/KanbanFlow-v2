using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using KanbanFlow.Data;
using KanbanFlow.Models;
using KanbanFlow.Services;
using KanbanFlow.Services.ExternalSync;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace KanbanFlow.Tests;

public sealed class FleetLeaseReleaseFixTests
{
    [Fact]
    public async Task ProductionDeleteLeaseValidationReturnsJson422RatherThan405()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, taskId) = await SeedAsync(factory);
        await SeedMachineAsync(factory, projectId);
        await using var app = await StartAsync(factory, productionErrors: true);
        using var client = Client(app);
        await QueueAndTakeAsync(client, projectId, taskId);

        var missingHolder = await client.DeleteAsync($"/api/tasks/{taskId}/lease");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, missingHolder.StatusCode);
        Assert.NotEqual(HttpStatusCode.MethodNotAllowed, missingHolder.StatusCode);
        using var missingDoc = JsonDocument.Parse(await missingHolder.Content.ReadAsStringAsync());
        Assert.False(string.IsNullOrWhiteSpace(missingDoc.RootElement.GetProperty("message").GetString()));

        var errorDelete = await client.DeleteAsync("/Error");
        Assert.NotEqual(HttpStatusCode.MethodNotAllowed, errorDelete.StatusCode);
    }

    [Fact]
    public async Task ProductionApiExceptionHandlerReturnsJsonForEscapedDeleteFailure()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        app.UseExceptionHandler("/Error", createScopeForErrors: true);
        app.Use(async (context, next) =>
        {
            try { await next(); }
            catch (Exception ex) when (!context.Response.HasStarted && ApiExceptionHandling.IsApiPath(context.Request.Path))
            {
                await ApiExceptionHandling.WriteJsonAsync(context, ex);
            }
        });
        app.MapGet("/Error", () => Results.Text("error"));
        app.MapMethods("/Error", ["DELETE"], () => Results.Text("error"));
        app.MapDelete("/api/tasks/{id:int}/lease", (int id) =>
        {
            throw new ValidationException("Select a Fleet PC or VM.");
        });
        await app.StartAsync();
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            var response = await client.DeleteAsync("/api/tasks/3620/lease?machineId=pc:Dell&laneId=De-codex-1");
            Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal("Select a Fleet PC or VM.", doc.RootElement.GetProperty("message").GetString());
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Fact]
    public async Task ReleaseWithoutCompletedPacketRequeuesAndRestoresTodo()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, taskId) = await SeedAsync(factory);
        await SeedMachineAsync(factory, projectId);
        await using var app = await StartAsync(factory);
        using var client = Client(app);
        await QueueAndTakeAsync(client, projectId, taskId);

        await using (var db = factory.CreateDbContext())
            Assert.Equal(WorkStatus.InProgress, (await db.Tasks.SingleAsync(t => t.Id == taskId)).Status);

        var released = await client.DeleteAsync($"/api/tasks/{taskId}/lease?machineId=pc:Dell&laneId=De-codex-1");
        Assert.Equal(HttpStatusCode.NoContent, released.StatusCode);

        var queue = await client.GetFromJsonAsync<JsonElement>($"/api/projects/{projectId}/fleet-queue");
        var item = Assert.Single(queue.GetProperty("items").EnumerateArray());
        Assert.Equal("queued", item.GetProperty("status").GetString());
        Assert.Equal("build", item.GetProperty("stage").GetString());
        Assert.Equal(1, item.GetProperty("position").GetInt32());

        await using (var db = factory.CreateDbContext())
        {
            var task = await db.Tasks.SingleAsync(t => t.Id == taskId);
            Assert.Equal(WorkStatus.Todo, task.Status);
            Assert.True(string.IsNullOrWhiteSpace(task.ClaimedBy));
            Assert.DoesNotContain(await db.FleetWorkQueueItems.Where(i => i.TaskId == taskId).ToListAsync(),
                i => i.Status == FleetWorkQueueStatuses.Done);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedReleaseOrLaneRetryRequeuesEvenWhenAPacketExists(bool retry)
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, taskId) = await SeedAsync(factory);
        await SeedMachineAsync(factory, projectId);
        await using var app = await StartAsync(factory);
        using var client = Client(app);
        await QueueAndTakeAsync(client, projectId, taskId);
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync($"/api/fleet/cards/{taskId}/handoff", Packet(taskId))).StatusCode);

        if (retry)
        {
            await using var db = factory.CreateDbContext();
            var task = await db.Tasks.SingleAsync(t => t.Id == taskId);
            task.WorkerBlocked = true;
            await db.SaveChangesAsync();
            var lane = await new FleetPhaseEventStore(factory, TimeProvider.System).GetLaneAsync("pc:Dell", "De-codex-1");
            using var scope = app.Services.CreateScope();
            await scope.ServiceProvider.GetRequiredService<FleetLeaseStore>().RollbackAsync(lane);
        }
        else
        {
            var released = await client.DeleteAsync($"/api/tasks/{taskId}/lease?machineId=pc:Dell&laneId=De-codex-1&reason=failed");
            Assert.Equal(HttpStatusCode.NoContent, released.StatusCode);
        }

        var queue = await client.GetFromJsonAsync<JsonElement>($"/api/projects/{projectId}/fleet-queue");
        var item = Assert.Single(queue.GetProperty("items").EnumerateArray());
        Assert.Equal("queued", item.GetProperty("status").GetString());
        Assert.Equal("build", item.GetProperty("stage").GetString());
        var brief = await client.GetFromJsonAsync<JsonElement>($"/api/fleet/cards/{taskId}/brief");
        Assert.Equal("build", brief.GetProperty("pipeline").GetProperty("stage").GetString());

        await using (var db = factory.CreateDbContext())
        {
            var task = await db.Tasks.SingleAsync(t => t.Id == taskId);
            Assert.Equal(WorkStatus.Todo, task.Status);
            Assert.True(string.IsNullOrWhiteSpace(task.ClaimedBy));
        }
    }

    [Fact]
    public async Task FailedReleaseRestoresTheStatusFromBeforeTheClaim()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, taskId) = await SeedAsync(factory);
        await SeedMachineAsync(factory, projectId);
        await using var app = await StartAsync(factory);
        using var client = Client(app);

        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(
            $"/api/projects/{projectId}/fleet-queue", new { taskId })).StatusCode);
        var next = await client.PostAsJsonAsync("/api/fleet/next", new
        {
            machineId = "pc:Dell", laneId = "De-codex-1", engine = "codex", actor = "codex"
        });
        Assert.Equal(HttpStatusCode.OK, next.StatusCode);

        await using (var db = factory.CreateDbContext())
        {
            var claimed = await db.Tasks.SingleAsync(t => t.Id == taskId);
            Assert.Equal(WorkStatus.InProgress, claimed.Status);
            Assert.False(string.IsNullOrWhiteSpace(claimed.ClaimedBy));
        }

        var beats = new FleetHeartbeatStore(factory, TimeProvider.System, new FleetWorkerOptions());
        await beats.RecordAsync(new("Dell", 10, 8, 40, 1, 1, "De-codex-1", taskId, "codex", false, "ok", null), default);

        var released = await client.DeleteAsync($"/api/tasks/{taskId}/lease?machineId=pc:Dell&laneId=De-codex-1&reason=failed");
        Assert.Equal(HttpStatusCode.NoContent, released.StatusCode);

        var queue = await client.GetFromJsonAsync<JsonElement>($"/api/projects/{projectId}/fleet-queue");
        var item = Assert.Single(queue.GetProperty("items").EnumerateArray());
        Assert.Equal("queued", item.GetProperty("status").GetString());

        WorkStatus restored;
        await using (var db = factory.CreateDbContext())
        {
            var task = await db.Tasks.SingleAsync(t => t.Id == taskId);
            restored = task.Status;
            Assert.Equal(WorkStatus.Todo, restored);
            Assert.True(string.IsNullOrWhiteSpace(task.ClaimedBy));
        }

        var chip = FleetCardStatusComposer.Map(
            new TaskItem { Id = taskId, Name = "Card", Status = restored },
            new FleetWorkQueueItemView(item.GetProperty("id").GetInt32(), projectId, taskId,
                item.GetProperty("position").GetInt32(), "owner", DateTime.UtcNow, null, null, null,
                "queued", null, null, null, null, "Card", "build", "dev", null),
            null,
            "De-codex-1");
        Assert.Equal("queued", chip?.Kind);
        Assert.StartsWith("Queued #", chip?.Label);
        Assert.Equal(FleetBoardColumn.Queued, FleetBoardComposer.MapColumn(
            new TaskItem { Id = taskId, Name = "Card", Status = restored },
            null, [], null, DateTime.UtcNow, null,
            new FleetWorkQueueItemView(item.GetProperty("id").GetInt32(), projectId, taskId,
                item.GetProperty("position").GetInt32(), "owner", DateTime.UtcNow, null, null, null,
                "queued", null, null, null, null, "Card", "build", "dev", null)));
    }

    [Fact]
    public async Task FailedReleaseOfACardThatWasAlreadyInProgressShowsQueued()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, taskId) = await SeedAsync(factory);
        await SeedMachineAsync(factory, projectId);
        await using (var db = factory.CreateDbContext())
        {
            var task = await db.Tasks.SingleAsync(t => t.Id == taskId);
            task.Status = WorkStatus.InProgress;
            await db.SaveChangesAsync();
        }
        await using var app = await StartAsync(factory);
        using var client = Client(app);
        await QueueAndTakeAsync(client, projectId, taskId);

        var released = await client.DeleteAsync($"/api/tasks/{taskId}/lease?machineId=pc:Dell&laneId=De-codex-1&reason=failed");
        Assert.Equal(HttpStatusCode.NoContent, released.StatusCode);

        var queue = await client.GetFromJsonAsync<JsonElement>($"/api/projects/{projectId}/fleet-queue");
        var item = Assert.Single(queue.GetProperty("items").EnumerateArray());
        Assert.Equal("queued", item.GetProperty("status").GetString());

        WorkStatus restored;
        await using (var db = factory.CreateDbContext())
        {
            var task = await db.Tasks.SingleAsync(t => t.Id == taskId);
            restored = task.Status;
            Assert.Equal(WorkStatus.Todo, restored);
            Assert.True(string.IsNullOrWhiteSpace(task.ClaimedBy));
        }

        var queued = new FleetWorkQueueItemView(item.GetProperty("id").GetInt32(), projectId, taskId,
            item.GetProperty("position").GetInt32(), "owner", DateTime.UtcNow, null, null, null,
            "queued", null, null, null, null, "Card", "build", "dev", null);
        var chip = FleetCardStatusComposer.Map(
            new TaskItem { Id = taskId, Name = "Card", Status = restored }, queued, null, null);
        Assert.Equal("queued", chip?.Kind);
        Assert.StartsWith("Queued #", chip?.Label);
        Assert.Equal(FleetBoardColumn.Queued, FleetBoardComposer.MapColumn(
            new TaskItem { Id = taskId, Name = "Card", Status = restored },
            null, [], null, DateTime.UtcNow, null, queued));
    }

    [Fact]
    public async Task AssignReleaseWithFailedReasonRestoresTodo()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, taskId) = await SeedAsync(factory);
        await SeedMachineAsync(factory, projectId);
        await using var app = await StartAsync(factory);
        using var client = Client(app);
        await QueueAndTakeAsync(client, projectId, taskId);

        var released = await client.PostAsJsonAsync("/api/fleet/assign", new
        {
            taskId,
            machineId = "pc:Dell",
            laneId = "De-codex-1",
            engine = "codex",
            actor = "codex",
            mode = "release",
            reason = "failed"
        });
        Assert.Equal(HttpStatusCode.OK, released.StatusCode);

        var queue = await client.GetFromJsonAsync<JsonElement>($"/api/projects/{projectId}/fleet-queue");
        var item = Assert.Single(queue.GetProperty("items").EnumerateArray());
        Assert.Equal("queued", item.GetProperty("status").GetString());

        await using var db = factory.CreateDbContext();
        var task = await db.Tasks.SingleAsync(t => t.Id == taskId);
        Assert.Equal(WorkStatus.Todo, task.Status);
        Assert.True(string.IsNullOrWhiteSpace(task.ClaimedBy));
    }

    [Fact]
    public async Task LeaseExpiryRequeuesAndRestoresTodo()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, taskId) = await SeedAsync(factory);
        await SeedMachineAsync(factory, projectId);
        await using var app = await StartAsync(factory);
        using var client = Client(app);
        await QueueAndTakeAsync(client, projectId, taskId);

        await using (var db = factory.CreateDbContext())
        {
            var lease = await db.FleetTaskLeases.SingleAsync(l => l.TaskId == taskId);
            lease.ExpiresAt = DateTime.UtcNow.AddMinutes(-1);
            await db.SaveChangesAsync();
        }

        var queue = await client.GetFromJsonAsync<JsonElement>($"/api/projects/{projectId}/fleet-queue");
        var item = Assert.Single(queue.GetProperty("items").EnumerateArray());
        Assert.Equal("queued", item.GetProperty("status").GetString());

        await using (var db = factory.CreateDbContext())
        {
            var task = await db.Tasks.SingleAsync(t => t.Id == taskId);
            Assert.Equal(WorkStatus.Todo, task.Status);
            Assert.True(string.IsNullOrWhiteSpace(task.ClaimedBy));
        }
    }

    [Fact]
    public async Task ProjectDefaultResolvesFromRepositoryUrlAndSettingsWriteIsAudited()
    {
        using var factory = new SqliteFileTestFactory();
        int projectId;
        await using (var db = factory.CreateDbContext())
        {
            FleetWorkQueueSchema.EnsureSchema(db);
            db.Projects.Add(new Project { Name = "Sample", ReadinessPolicy = ReadinessPolicy.Off });
            var project = new Project
            {
                Name = "KanbanFlow-v2",
                ReadinessPolicy = ReadinessPolicy.Off,
                RepositoryUrl = "https://github.com/joelfuller2016/KanbanFlow-v2"
            };
            db.Projects.Add(project);
            await db.SaveChangesAsync();
            projectId = project.Id;
            Assert.Equal("joelfuller2016/KanbanFlow-v2", FleetRepoResolver.ResolveProjectDefault(project));
            Assert.True(string.IsNullOrWhiteSpace(project.RepositoryName));
        }

        using var unresolved = new SqliteFileTestFactory();
        await using (var db = unresolved.CreateDbContext())
        {
            db.Projects.Add(new Project { Name = "Sample", ReadinessPolicy = ReadinessPolicy.Off });
            db.Projects.Add(new Project { Name = "Other", ReadinessPolicy = ReadinessPolicy.Off });
            await db.SaveChangesAsync();
            var bare = await db.Projects.OrderBy(p => p.Id).LastAsync();
            Assert.Null(FleetRepoResolver.ResolveProjectDefault(bare));
            Assert.True(string.IsNullOrWhiteSpace(bare.RepositoryName));
            Assert.True(string.IsNullOrWhiteSpace(bare.RepositoryUrl));
        }

        await using var app = await StartAsync(factory);
        using var client = Client(app);
        var saved = await client.PutAsJsonAsync($"/api/projects/{projectId}/fleet-queue/settings", new
        {
            repositoryName = "joelfuller2016/KanbanFlow-v2",
            defaultBranch = "master",
            actor = "owner"
        });
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        var queue = await client.GetFromJsonAsync<JsonElement>($"/api/projects/{projectId}/fleet-queue");
        Assert.Equal("joelfuller2016/KanbanFlow-v2", queue.GetProperty("defaultRepository").GetString());
        Assert.Equal("master", queue.GetProperty("defaultBranch").GetString());

        await using (var db = factory.CreateDbContext())
        {
            var project = await db.Projects.SingleAsync(p => p.Id == projectId);
            Assert.Equal("joelfuller2016/KanbanFlow-v2", project.RepositoryName);
            Assert.Contains(await db.ActivityEvents.AsNoTracking().Where(e => e.ProjectId == projectId).ToListAsync(),
                e => e.EntityType == nameof(Project) && e.Actor == "owner");
        }
    }

    [Fact]
    public async Task FailedReleaseLeavesBuildAlreadyInReviewWithPacket()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, taskId) = await SeedAsync(factory);
        await SeedMachineAsync(factory, projectId);
        await using var app = await StartAsync(factory);
        using var client = Client(app);
        await QueueAndTakeAsync(client, projectId, taskId);
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync($"/api/fleet/cards/{taskId}/handoff", Packet(taskId))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PatchAsJsonAsync(
            $"/api/tasks/{taskId}/status", new { status = "Review", actor = "owner" })).StatusCode);

        string beforeStatus;
        string beforeStage;
        await using (var db = factory.CreateDbContext())
        {
            var item = Assert.Single(await db.FleetWorkQueueItems.Where(i => i.TaskId == taskId && i.Status != FleetWorkQueueStatuses.Removed).ToListAsync());
            beforeStatus = item.Status;
            beforeStage = item.Stage;
            Assert.Equal(FleetWorkQueueStatuses.Dispatched, beforeStatus);
            Assert.Equal("build", beforeStage);
        }

        var released = await client.DeleteAsync($"/api/tasks/{taskId}/lease?machineId=pc:Dell&laneId=De-codex-1&reason=failed");
        Assert.Equal(HttpStatusCode.NoContent, released.StatusCode);

        var queue = await client.GetFromJsonAsync<JsonElement>($"/api/projects/{projectId}/fleet-queue");
        var view = Assert.Single(queue.GetProperty("items").EnumerateArray());
        Assert.Equal(beforeStatus, view.GetProperty("status").GetString());
        Assert.Equal(beforeStage, view.GetProperty("stage").GetString());

        await using (var db = factory.CreateDbContext())
        {
            var task = await db.Tasks.SingleAsync(t => t.Id == taskId);
            Assert.Equal(WorkStatus.Review, task.Status);
            var item = Assert.Single(await db.FleetWorkQueueItems.Where(i => i.TaskId == taskId).ToListAsync());
            Assert.Equal(FleetWorkQueueStatuses.Dispatched, item.Status);
            Assert.Equal("build", item.Stage);
            Assert.DoesNotContain(await db.FleetWorkQueueItems.Where(i => i.TaskId == taskId).ToListAsync(),
                i => i.Status == FleetWorkQueueStatuses.Done || i.Status == FleetWorkQueueStatuses.Queued);
            var brief = await client.GetFromJsonAsync<JsonElement>($"/api/fleet/cards/{taskId}/brief");
            Assert.Equal("build", brief.GetProperty("pipeline").GetProperty("stage").GetString());
        }
    }

    [Fact]
    public async Task CardUpdateRequiresLaneAndNoteWhileActorAndChecklistStayOptional()
    {
        using var factory = new SqliteFileTestFactory();
        var (_, taskId) = await SeedAsync(factory);
        await using var app = await StartAsync(factory);
        using var client = Client(app);

        var missingNote = await client.PostAsJsonAsync($"/api/fleet/cards/{taskId}/update", new { laneId = "De-codex-1" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, missingNote.StatusCode);
        using var noteDoc = JsonDocument.Parse(await missingNote.Content.ReadAsStringAsync());
        Assert.Equal("Status note is required.", noteDoc.RootElement.GetProperty("message").GetString());

        var missingLane = await client.PostAsJsonAsync($"/api/fleet/cards/{taskId}/update", new { note = "Working" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, missingLane.StatusCode);
        using var laneDoc = JsonDocument.Parse(await missingLane.Content.ReadAsStringAsync());
        Assert.Equal("Lane id is required.", laneDoc.RootElement.GetProperty("message").GetString());

        var accepted = await client.PostAsJsonAsync($"/api/fleet/cards/{taskId}/update", new
        {
            laneId = "De-codex-1",
            note = "Working the card"
        });
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        using var acceptedDoc = JsonDocument.Parse(await accepted.Content.ReadAsStringAsync());
        Assert.Equal("Working the card", acceptedDoc.RootElement.GetProperty("lastStatus").GetString());
        Assert.Equal("De-codex-1", acceptedDoc.RootElement.GetProperty("lastStatusActor").GetString());
    }

    [Fact]
    public async Task ActorOnlyWorkerCanStartTodoButCannotWriteFleetStatusWithoutALease()
    {
        using var factory = new SqliteFileTestFactory();
        var (_, taskId) = await SeedAsync(factory);
        var tasks = new TaskService(factory);
        await using var app = await StartAsync(factory);
        using var client = Client(app);
        (await client.PostAsJsonAsync($"/api/tasks/{taskId}/lease", new { actor = "codex-1" }))
            .EnsureSuccessStatusCode();

        await using var db = factory.CreateDbContext();
        var task = await db.Tasks.SingleAsync();
        Assert.Equal(WorkStatus.InProgress, task.Status);
        Assert.Equal("codex-1", task.ClaimedBy);
        Assert.NotNull(task.LeaseExpiresAt);
        Assert.False(await db.FleetTaskLeases.AnyAsync());
        await Assert.ThrowsAsync<FleetLeaseRequiredException>(() =>
            tasks.ChangeStatusAsync(taskId, WorkStatus.Todo, "codex-1"));
    }

    [Fact]
    public async Task FleetStatusWriteChecksTheLeaseIncludingExpiryAndLegacyActorLabels()
    {
        using var factory = new SqliteFileTestFactory();
        var (_, taskId) = await SeedAsync(factory);
        var clock = DateTime.UtcNow;
        var service = new TaskService(factory, clock: () => clock);
        var leaseStore = new FleetLeaseStore(factory, TimeProvider.System, new FleetAssignmentStore(factory));
        await leaseStore.AcquireAsync(taskId, new("pc:Dell", "De-codex-1"));

        foreach (var stale in new[] { "pc:Other/De-codex-1", "vm:Dell/De-codex-1", "De-codex-2", "Other · Codex · De-codex-1" })
            await Assert.ThrowsAsync<FleetLeaseConflictException>(() => service.ChangeStatusAsync(taskId, WorkStatus.Backlog, stale));
        const string nonHolder = "pc:Other/De-codex-1";
        await Assert.ThrowsAsync<FleetLeaseConflictException>(() => service.ToggleDoneAsync(taskId, nonHolder));
        await using (var projectDb = factory.CreateDbContext())
        {
            var project = await projectDb.Projects.SingleAsync();
            await Assert.ThrowsAsync<FleetLeaseConflictException>(() =>
                service.MoveOnBoardAsync(taskId, WorkStatus.Backlog, project.Id, 0, nonHolder));
        }
        Assert.Equal(WorkStatus.Backlog, (await service.ChangeStatusAsync(taskId, WorkStatus.Backlog, "pc:dell/DE-CODEX-1")).Status);
        Assert.Equal(WorkStatus.Todo, (await service.ChangeStatusAsync(taskId, WorkStatus.Todo, "De-codex-1")).Status);
        Assert.Equal(WorkStatus.Backlog, (await service.ChangeStatusAsync(taskId, WorkStatus.Backlog, "Joel")).Status);

        clock = clock.AddDays(1);
        await Assert.ThrowsAsync<FleetLeaseRequiredException>(() => service.ChangeStatusAsync(taskId, WorkStatus.Todo, "pc:Dell/De-codex-1"));
        await leaseStore.ReleaseAsync(taskId, new("pc:Dell", "De-codex-1"));
        await Assert.ThrowsAsync<FleetLeaseRequiredException>(() => service.ChangeStatusAsync(taskId, WorkStatus.Todo, "De-codex-1"));
        await using var db = factory.CreateDbContext();
        Assert.Equal(3, await db.TaskComments.CountAsync(c => c.TaskItemId == taskId && c.Type == CommentType.StatusChange));
        Assert.Equal(WorkStatus.Backlog, (await db.Tasks.SingleAsync(t => t.Id == taskId)).Status);
    }

    [Fact]
    public async Task StatusPatchRejectsThePreviousLaneAfterReassignment()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, taskId) = await SeedAsync(factory);
        await SeedMachineAsync(factory, projectId);
        await using var app = await StartAsync(factory);
        using var client = Client(app);
        await QueueAndTakeAsync(client, projectId, taskId);
        var reassigned = await client.PostAsJsonAsync("/api/fleet/assign", new
        {
            taskId, machineId = "pc:Dell", laneId = "De-codex-2", actor = "owner", mode = "reassign"
        });
        Assert.Equal(HttpStatusCode.OK, reassigned.StatusCode);

        var path = $"/api/tasks/{taskId}/status";
        var stale = await client.PatchAsJsonAsync(path, new { status = "Todo", machineId = "pc:Dell", laneId = "De-codex-1", actor = "runner" });
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var body = await stale.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("De-codex-2", body.GetProperty("holder").GetProperty("laneId").GetString());
        var update = await client.PutAsJsonAsync($"/api/tasks/{taskId}", new
        {
            name = "Must roll back", status = "Todo", actor = "pc:Dell/De-codex-1"
        });
        Assert.Equal(HttpStatusCode.Conflict, update.StatusCode);
        await using (var db = factory.CreateDbContext())
            Assert.Equal("Card", (await db.Tasks.SingleAsync(t => t.Id == taskId)).Name);
        var partial = await client.PatchAsJsonAsync(path, new { status = "Todo", machineId = "pc:Dell" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, partial.StatusCode);
        var holder = await client.PatchAsJsonAsync(path, new { status = "Todo", machineId = "pc:Dell", laneId = "De-codex-2", actor = "runner" });
        Assert.Equal(HttpStatusCode.OK, holder.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PatchAsJsonAsync(path, new { status = "Backlog", actor = "admin" })).StatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AssignReleaseWithoutIdsClearsReservationAfterLeaseExpiry(bool newerClaim)
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, taskId) = await SeedAsync(factory);
        await SeedMachineAsync(factory, projectId);
        await using var app = await StartAsync(factory);
        using var client = Client(app);
        var assigned = await client.PostAsJsonAsync("/api/fleet/assign", new
        {
            taskId, machineId = "pc:Dell", engine = "codex", laneId = "De-codex-1", mode = "assign"
        });
        Assert.Equal(HttpStatusCode.OK, assigned.StatusCode);

        await using var db = factory.CreateDbContext();
        var lease = await db.FleetTaskLeases.SingleAsync(l => l.TaskId == taskId);
        lease.ExpiresAt = DateTime.UtcNow.AddMinutes(-1);
        await db.SaveChangesAsync();
        var leases = new FleetLeaseStore(factory, TimeProvider.System, new FleetAssignmentStore(factory));
        Assert.Null(await leases.GetAsync(taskId));
        var before = await db.Tasks.AsNoTracking().SingleAsync(t => t.Id == taskId);
        Assert.NotNull(before.Assignee);
        Assert.Equal(before.Assignee, before.ClaimedBy);
        if (newerClaim)
        {
            var card = await db.Tasks.SingleAsync();
            card.ClaimedBy = "pc:Other/lane-new";
            card.ClaimedAt = DateTime.UtcNow;
            card.LeaseExpiresAt = DateTime.UtcNow.AddMinutes(10);
            await db.SaveChangesAsync();
        }

        var released = await client.PostAsJsonAsync("/api/fleet/assign", new { taskId, mode = "release" });
        Assert.Equal(HttpStatusCode.OK, released.StatusCode);
        var task = await db.Tasks.AsNoTracking().SingleAsync(t => t.Id == taskId);
        Assert.Null(task.Assignee);
        Assert.Equal(newerClaim ? "pc:Other/lane-new" : null, task.ClaimedBy);
        Assert.Equal(newerClaim, task.ClaimedAt.HasValue);
        Assert.Equal(newerClaim, task.LeaseExpiresAt.HasValue);
        Assert.Equal(1, await db.TaskComments.CountAsync(c => c.TaskItemId == taskId && c.Text == "Unassigned"));
    }

    [Fact]
    public async Task FailedUnassignmentRollsBackLeaseClaimHistoryAndAudit()
    {
        using var factory = new SqliteFileTestFactory();
        var (projectId, taskId) = await SeedAsync(factory);
        await SeedMachineAsync(factory, projectId);
        await using var app = await StartAsync(factory);
        using var client = Client(app);
        await QueueAndTakeAsync(client, projectId, taskId);
        var release = new { taskId, machineId = "pc:Dell", laneId = "De-codex-1", mode = "release", reason = "failed" };
        await using var db = factory.CreateDbContext();
        var auditCount = await db.ActivityEvents.CountAsync();
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TRIGGER fail_unassignment BEFORE UPDATE OF Assignee ON Tasks
            WHEN OLD.Assignee IS NOT NULL AND NEW.Assignee IS NULL
            BEGIN SELECT RAISE(ABORT, 'injected unassignment failure'); END;
            """);

        Assert.Equal(HttpStatusCode.InternalServerError, (await client.PostAsJsonAsync("/api/fleet/assign", release)).StatusCode);
        Assert.True(await db.FleetTaskLeases.AnyAsync(l => l.TaskId == taskId));
        Assert.False(await db.FleetTaskLeaseHistories.AnyAsync(h => h.TaskId == taskId));
        Assert.Equal(auditCount, await db.ActivityEvents.CountAsync());
        var task = await db.Tasks.AsNoTracking().SingleAsync(t => t.Id == taskId);
        Assert.NotNull(task.Assignee);
        Assert.Equal(task.Assignee, task.ClaimedBy);
        Assert.Equal(FleetWorkQueueStatuses.Dispatched, (await db.FleetWorkQueueItems.SingleAsync(i => i.TaskId == taskId)).Status);

        await db.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_unassignment");
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/fleet/assign", release)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/fleet/assign", release)).StatusCode);
        Assert.Equal(1, await db.FleetTaskLeaseHistories.CountAsync(h => h.TaskId == taskId));
        Assert.False(await db.FleetTaskLeases.AnyAsync(l => l.TaskId == taskId));
        task = await db.Tasks.AsNoTracking().SingleAsync(t => t.Id == taskId);
        Assert.Null(task.Assignee);
        Assert.Null(task.ClaimedBy);
        Assert.Equal(WorkStatus.Todo, task.Status);
        Assert.Equal(1, await db.TaskComments.CountAsync(c => c.TaskItemId == taskId && c.Text == "Unassigned"));
    }

    private static async Task<(int ProjectId, int TaskId)> SeedAsync(SqliteFileTestFactory factory)
    {
        await using var db = factory.CreateDbContext();
        FleetWorkQueueSchema.EnsureSchema(db);
        FleetHandoffPipelineSchema.EnsureSchema(db);
        var project = new Project { Name = "Release", ReadinessPolicy = ReadinessPolicy.Off, FleetQueueOnly = true };
        var feature = new Feature { Name = "Work", Project = project };
        var task = new TaskItem { Name = "Card", Status = WorkStatus.Todo, Feature = feature };
        db.AddRange(project, feature, task);
        await db.SaveChangesAsync();
        db.FleetCardBriefs.Add(new FleetCardBrief
        {
            TaskId = task.Id, Goal = "Ship the card", FilesToTouch = "src/", TestPlan = "dotnet test",
            DoneWhen = "Tests pass", UpdatedBy = "owner"
        });
        await db.SaveChangesAsync();
        return (project.Id, task.Id);
    }

    private static async Task SeedMachineAsync(SqliteFileTestFactory factory, int projectId)
    {
        var store = new FleetAssignmentStore(factory);
        await store.HeartbeatAsync(new("pc:Dell", "Dell"));
        await store.UpsertAsync(new("pc:Dell", projectId, 2, 1, ["Claude", "Codex"], true));
        var beats = new FleetHeartbeatStore(factory, TimeProvider.System, new FleetWorkerOptions());
        await beats.RecordAsync(new("Dell", 10, 8, 40, 1, 1, null, null, null, false, "ok", null), default);
    }

    private static HttpClient Client(WebApplication app) => new() { BaseAddress = new Uri(app.Urls.Single()) };

    private static async Task QueueAndTakeAsync(HttpClient client, int projectId, int taskId)
    {
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync($"/api/projects/{projectId}/fleet-queue", new { taskId })).StatusCode);
        var next = await client.PostAsJsonAsync("/api/fleet/next", new
        {
            machineId = "pc:Dell", laneId = "De-codex-1", engine = "codex"
        });
        Assert.Equal(HttpStatusCode.OK, next.StatusCode);
    }

    private static object Packet(int taskId) => new
    {
        machineId = "pc:Dell",
        agentName = "De-codex-1",
        summary = $"Built card {taskId}",
        branch = $"cursor/card-{taskId}",
        prUrl = "https://github.com/joelfuller2016/KanbanFlow-v2/pull/718",
        worktreePath = $"/tmp/wt-{taskId}",
        testsRun = "dotnet test: passed",
        whatsLeft = "Review",
        risks = "None known",
        howToVerify = "Open the PR",
        stage = "build",
        packet = true
    };

    private static async Task<WebApplication> StartAsync(SqliteFileTestFactory factory, bool productionErrors = false)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = productionErrors ? "Production" : "Development"
        });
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
        builder.Services.AddScoped<WorkerLeaseService>();
        builder.Services.AddScoped<FleetWorkQueueStore>();
        builder.Services.AddScoped<FleetWorkQueueService>();
        builder.Services.AddScoped<FleetHandoffStore>();
        builder.Services.AddScoped<FleetCardEventStore>();
        builder.Services.AddScoped<FleetHandoffPipelineService>();
        builder.Services.AddScoped<ITaskService, TaskService>();
        var attachments = Path.Combine(Path.GetTempPath(), $"kf-fleet-release-{Guid.NewGuid():N}");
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
        if (productionErrors)
        {
            app.UseExceptionHandler("/Error", createScopeForErrors: true);
            app.Use(async (context, next) =>
            {
                try { await next(); }
                catch (Exception ex) when (!context.Response.HasStarted && ApiExceptionHandling.IsApiPath(context.Request.Path))
                {
                    await ApiExceptionHandling.WriteJsonAsync(context, ex);
                }
            });
            app.MapGet("/Error", () => Results.Text("error"));
            app.MapMethods("/Error", ["POST", "PUT", "PATCH", "DELETE", "HEAD", "OPTIONS"], () => Results.Text("error"));
        }
        app.MapFleetEndpoints();
        app.MapFleetQueueEndpoints();
        app.MapFleetHandoffEndpoints();
        app.MapTaskEndpoints();
        await app.StartAsync();
        return app;
    }
}
