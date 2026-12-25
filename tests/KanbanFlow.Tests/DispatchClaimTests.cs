using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using KanbanFlow.Data;
using KanbanFlow.Models;
using KanbanFlow.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace KanbanFlow.Tests;

public sealed class DispatchClaimTests
{
    private static readonly DateTime Original = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc).AddTicks(1234567);
    private static DispatchRequest Request(string attempt = "attempt-1", string station = "Dell") =>
        new("run-1", attempt, "worker-1", station, Original, "GSD · sonnet", []);

    private static int[] Seed(IDbContextFactory<AppDbContext> factory)
    {
        using var db = factory.CreateDbContext();
        var feature = new Feature { Name = "Work", Project = new Project { Id = 51, Name = "Dispatch" } };
        var tasks = Enumerable.Range(1, 3).Select(n => new TaskItem
        {
            Name = $"Work {n}", Feature = feature, Assignee = "GSD · sonnet", UpdatedAt = Original,
            Status = WorkStatus.Todo, StoryPoints = 3, Plan = "Verify AC-1", Impact = "Prevent duplicate starts",
            AcceptanceCriteria = [new AcceptanceCriterion { Text = "One worker" }]
        }).ToArray();
        db.Tasks.AddRange(tasks);
        db.SaveChanges();
        return tasks.Select(t => t.Id).ToArray();
    }

    // Contenders must use separate physical connections. The normal in-memory
    // test factory intentionally shares one connection, unsuitable for a race.
    private sealed class FileFactory : IDbContextFactory<AppDbContext>, IDisposable
    {
        private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("dispatch-");
        public AppDbContext CreateDbContext()
        {
            var connection = new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(folder.FullName, "dispatch.db"), Pooling = false
            };
            return new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
                .UseSqlite(connection.ToString()).Options);
        }
        public void Dispose() => folder.Delete(true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IndependentWritersRaceForOneCardOrOneSlot(bool raceForSlot)
    {
        using var factory = new FileFactory();
        using (var db = factory.CreateDbContext()) db.Database.EnsureCreated();
        var ids = Seed(factory);
        if (raceForSlot) await new StationStore(factory).SaveAsync(new StationConfig("pc:Dell", 1));
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<bool> Compete(int id, DispatchRequest request)
        {
            await start.Task;
            try { return (await new TaskService(factory).DispatchAsync(51, id, "claim", request)).CanStart; }
            catch (DispatchConflictException) { return false; }
        }
        var first = Compete(ids[0], Request());
        var second = Compete(ids[raceForSlot ? 1 : 0], Request("attempt-2", raceForSlot ? "Dell" : "Desk"));
        start.SetResult();
        var results = await Task.WhenAll(first, second);
        Assert.Single(results, won => won);
        using var verify = factory.CreateDbContext();
        var claimed = Assert.Single(verify.Tasks.ToList(), t => t.ClaimedBy != null);
        Assert.Equal("GSD · sonnet", claimed.Assignee);
        Assert.Equal(WorkStatus.InProgress, claimed.Status);
        Assert.Single(verify.ActivityEvents.ToList(), e => e.EventType == "DispatchHeld");
    }

    [Theory]
    [InlineData("version")]
    [InlineData("owner")]
    [InlineData("outside")]
    [InlineData("status")]
    [InlineData("readiness")]
    [InlineData("claim")]
    [InlineData("dependency")]
    [InlineData("newDoneDependency")]
    public async Task StaleOrIneligibleClaimsNeverMutateTheCard(string reason)
    {
        using var factory = new SqliteTestFactory();
        var ids = Seed(factory);
        var request = Request();
        using var db = factory.CreateDbContext();
        var task = db.Tasks.Single(t => t.Id == ids[0]);
        switch (reason)
        {
            case "version": request = request with { ExpectedUpdatedAt = Original.AddTicks(1) }; break;
            case "owner": task.Assignee = "GSD · opus"; break;
            case "outside": request = request with { ExpectedAssignee = "Amy" }; task.Assignee = "Amy"; break;
            case "status": task.Status = WorkStatus.Review; break;
            case "readiness": task.Plan = null; break;
            case "claim": task.ClaimedBy = "Another worker"; break;
            default:
                db.TaskDependencies.Add(new TaskDependency
                {
                    ProjectId = 51, TaskItemId = ids[0], DependsOnTaskItemId = ids[1]
                });
                if (reason == "dependency") request = request with { DependencyIds = [ids[1]] };
                else db.Tasks.Single(t => t.Id == ids[1]).Status = WorkStatus.Done;
                break;
        }
        db.SaveChanges();
        var service = new TaskService(factory);
        await Assert.ThrowsAsync<DispatchConflictException>(() => service.DispatchAsync(51, task.Id, "claim", request));
        using var check = factory.CreateDbContext();
        var unchanged = check.Tasks.Single(t => t.Id == task.Id);
        Assert.Equal(task.ClaimedBy, unchanged.ClaimedBy);
        Assert.Equal(task.Status, unchanged.Status);
        Assert.Equal(task.Assignee, unchanged.Assignee);
        Assert.Equal(Original, unchanged.UpdatedAt);
        Assert.Empty(check.ActivityEvents);
    }

    [Fact]
    public async Task HeldClaimIsSingleUseAndCannotBeStolenAfterExpiry()
    {
        using var factory = new SqliteTestFactory();
        var id = Seed(factory)[0];
        var now = DateTime.UtcNow;
        TaskService Service() => new(factory, TimeSpan.FromMinutes(5), () => now);
        var request = Request();
        var claim = await Service().DispatchAsync(51, id, "claim", request);
        Assert.True(claim.CanStart);
        Assert.False(claim.Replay);
        var retry = await Service().DispatchAsync(51, id, "claim", request);
        Assert.True(retry.Replay);
        Assert.False(retry.CanStart);
        Assert.Equal(claim.ClaimedBy, retry.ClaimedBy);
        foreach (var other in new[]
        {
            request with { WorkerId = "worker-2" }, request with { Machine = "Desk" },
            request with { RunId = "run-2" }, request with { AttemptId = "attempt-2" },
            request with { ExpectedUpdatedAt = Original.AddTicks(1) }
        })
        {
            await Assert.ThrowsAsync<DispatchConflictException>(() => Service().DispatchAsync(51, id, "verify", other));
            await Assert.ThrowsAsync<DispatchConflictException>(() => Service().DispatchAsync(51, id, "release", other));
        }
        for (var n = 0; n < 2; n++)
        {
            now = now.AddMinutes(4);
            var renewed = await Service().DispatchAsync(51, id, "verify", request);
            Assert.Equal(claim.UpdatedAt, renewed.UpdatedAt);
            Assert.False(renewed.CanStart);
        }
        now = now.AddMinutes(6);
        await Assert.ThrowsAsync<DispatchConflictException>(() => Service().DispatchAsync(51, id, "verify", request));
        await Assert.ThrowsAsync<DispatchConflictException>(() => Service().DispatchAsync(51, id, "claim", request));
        await Assert.ThrowsAsync<TaskClaimConflictException>(() => Service().ClaimAsync(id, "other"));
        await Assert.ThrowsAsync<TaskClaimConflictException>(() => Service().ReleaseAsync(id, claim.ClaimedBy!));
        await Assert.ThrowsAsync<TaskClaimConflictException>(() => Service().AssignAsync(id, "other", "other", true, true));
        var released = await Service().DispatchAsync(51, id, "release", request);
        Assert.Equal("Todo", released.Status);
        Assert.Null(released.ClaimedBy);
        Assert.True((await Service().DispatchAsync(51, id, "release", request)).Replay);
        await Assert.ThrowsAsync<DispatchConflictException>(() => Service().DispatchAsync(51, id, "claim", request));
        var fresh = Request("attempt-2") with { ExpectedUpdatedAt = released.UpdatedAt };
        var next = await Service().DispatchAsync(51, id, "claim", fresh);
        Assert.True(next.CanStart);
        using var db = factory.CreateDbContext();
        var count = db.ActivityEvents.Count();
        var replay = await Service().DispatchAsync(51, id, "release", request);
        Assert.Equal(released with { Replay = true }, replay);
        Assert.Equal(count, db.ActivityEvents.Count());
        Assert.Equal(next.ClaimedBy, db.Tasks.Single(t => t.Id == id).ClaimedBy);
        await Assert.ThrowsAsync<DispatchConflictException>(() => Service().DispatchAsync(51, id, "release",
            request with { Outcome = "Review" }));
    }

    [Fact]
    public async Task PlacementHonorsAliasAndCountsHeldAndPlannedSlotsOnce()
    {
        using var factory = new SqliteTestFactory();
        var ids = Seed(factory);
        var station = new StationStore(factory);
        var config = (await station.SaveAsync(new StationConfig("pc:Dell", 2, Alias: "PC1"))).Configs["pc:Dell"];
        await station.PlaceAsync(ids[0], "pc:Dell", null);
        var service = new TaskService(factory);
        await Assert.ThrowsAsync<DispatchConflictException>(() => service.DispatchAsync(51, ids[0], "claim", Request("other", "Desk")));
        Assert.True((await service.DispatchAsync(51, ids[1], "claim", Request("unplaced", "PC1"))).CanStart);
        await Assert.ThrowsAsync<DispatchConflictException>(() => service.DispatchAsync(51, ids[2], "claim", Request("extra")));
        await Assert.ThrowsAsync<DispatchConflictException>(() => service.DispatchAsync(51, ids[2], "claim", Request("extra", "pc:PC1")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => station.PlaceAsync(ids[2], "pc:Dell", null));
        Assert.Equal("held", (await service.DispatchAsync(51, ids[1], "verify", Request("unplaced", "PC1"))).State);
        Assert.True((await service.DispatchAsync(51, ids[0], "claim", Request())).CanStart);
        await station.SaveAsync(config with { ManualSlots = 0 });
        await Assert.ThrowsAsync<DispatchConflictException>(() => service.DispatchAsync(51, ids[0], "verify", Request()));
        Assert.Equal("released", (await service.DispatchAsync(51, ids[0], "release", Request())).State);
    }

    [Fact]
    public async Task PlainHostnamesHonorVmCapacityAndRefuseAmbiguousMachines()
    {
        using var factory = new SqliteTestFactory();
        var ids = Seed(factory);
        var station = new StationStore(factory);
        var service = new TaskService(factory);
        var config = (await station.SaveAsync(new StationConfig("vm:Builder", 0))).Configs["vm:Builder"];
        await Assert.ThrowsAsync<DispatchConflictException>(() => service.DispatchAsync(51, ids[0], "claim", Request("zero", "Builder")));
        await station.SaveAsync(config with { ManualSlots = 1 });
        await station.PlaceAsync(ids[0], config.Key, null);
        var vm = await service.DispatchAsync(51, ids[0], "claim", Request("vm", "builder"));
        Assert.StartsWith("GSD/vm:Builder/", vm.ClaimedBy);
        await station.SaveAsync(new StationConfig("pc:Builder", 1));
        await Assert.ThrowsAsync<DispatchConflictException>(() => service.DispatchAsync(51, ids[1], "claim", Request("ambiguous", "Builder")));
        var pc = await service.DispatchAsync(51, ids[1], "claim", Request("pc", "pc:Builder"));
        Assert.StartsWith("GSD/pc:Builder/", pc.ClaimedBy);
    }

    [Fact]
    public async Task AnyNewTaskActivityBlocksRenewalEvenWithoutVersionBump()
    {
        using var factory = new SqliteTestFactory();
        var id = Seed(factory)[0];
        var service = new TaskService(factory);
        var held = await service.DispatchAsync(51, id, "claim", Request());
        using var db = factory.CreateDbContext();
        var criterion = db.AcceptanceCriteria.Single(c => c.TaskItemId == id);
        criterion.Text = "Changed scope";
        await db.SaveChangesWithAuditAsync("Editor");
        Assert.Equal(held.UpdatedAt, db.Tasks.Single(t => t.Id == id).UpdatedAt);
        await Assert.ThrowsAsync<DispatchConflictException>(() => service.DispatchAsync(51, id, "verify", Request()));
        await Assert.ThrowsAsync<DispatchConflictException>(() => service.DispatchAsync(51, id, "release",
            Request() with { Outcome = "Review" }));
        Assert.Equal("released", (await service.DispatchAsync(51, id, "release", Request())).State);
    }

    [Fact]
    public async Task CancellingBeforeAnUnconfirmedClaimFencesLateDeliveryWithoutChangingTheTicket()
    {
        using var factory = new SqliteTestFactory();
        var id = Seed(factory)[0];
        var service = new TaskService(factory);
        var cancel = Request() with { CancelUnconfirmed = true };
        await Assert.ThrowsAsync<DispatchConflictException>(() => service.DispatchAsync(51, id, "release", Request()));
        await Assert.ThrowsAsync<ValidationException>(() => service.DispatchAsync(51, id, "claim", cancel));
        await Assert.ThrowsAsync<ValidationException>(() => service.DispatchAsync(51, id, "release",
            cancel with { Outcome = "Review" }));
        var result = await service.DispatchAsync(51, id, "release", cancel);
        Assert.Equal("released", result.State);
        Assert.False(result.CanStart);
        Assert.False(result.Replay);
        var restarted = new TaskService(factory);
        Assert.True((await restarted.DispatchAsync(51, id, "release", cancel)).Replay);
        await Assert.ThrowsAsync<DispatchConflictException>(() => restarted.DispatchAsync(51, id, "claim", Request()));
        await Assert.ThrowsAsync<DispatchConflictException>(() => restarted.DispatchAsync(51, id, "release",
            cancel with { Machine = "Desk" }));
        using var db = factory.CreateDbContext();
        var task = db.Tasks.Single(t => t.Id == id);
        Assert.Equal(Original, task.UpdatedAt);
        Assert.Equal(WorkStatus.Todo, task.Status);
        Assert.Null(task.ClaimedBy);
        Assert.Empty(db.TaskComments);
        Assert.Equal("DispatchCancelled", Assert.Single(db.ActivityEvents).EventType);
        Assert.True((await restarted.DispatchAsync(51, id, "claim", Request("next"))).CanStart);
    }

    [Fact]
    public async Task CancellingARejectedAttemptDoesNotDisturbTheWinningWorker()
    {
        using var factory = new SqliteTestFactory();
        var id = Seed(factory)[0];
        var service = new TaskService(factory);
        var winner = await service.DispatchAsync(51, id, "claim", Request());
        var lost = Request("other", "Desk");
        await Assert.ThrowsAsync<DispatchConflictException>(() => service.DispatchAsync(51, id, "claim", lost));
        var cancel = lost with { CancelUnconfirmed = true };
        Assert.Equal("released", (await service.DispatchAsync(51, id, "release", cancel)).State);
        Assert.True((await service.DispatchAsync(51, id, "release", cancel)).Replay);
        var renewed = await service.DispatchAsync(51, id, "verify", Request());
        Assert.Equal(winner.UpdatedAt, renewed.UpdatedAt);
        Assert.Equal(winner.ClaimedBy, renewed.ClaimedBy);
        var released = await service.DispatchAsync(51, id, "release", Request() with { CancelUnconfirmed = true });
        Assert.Null(released.ClaimedBy);
        Assert.Equal("Todo", released.Status);
    }

    [Theory]
    [InlineData("move")]
    [InlineData("moveBack")]
    [InlineData("capacity")]
    [InlineData("alias")]
    public async Task StationChangeAfterVerificationBlocksReviewButAllowsCancellation(string change)
    {
        using var factory = new SqliteTestFactory();
        var id = Seed(factory)[0];
        var stations = new StationStore(factory);
        var dell = (await stations.SaveAsync(new StationConfig("pc:Dell", 1, Alias: "Worker"))).Configs["pc:Dell"];
        await stations.SaveAsync(new StationConfig("pc:Desk", 1));
        await stations.PlaceAsync(id, dell.Key, null);
        var service = new TaskService(factory);
        var request = Request(station: "Worker");
        var held = await service.DispatchAsync(51, id, "claim", request);
        await service.DispatchAsync(51, id, "verify", request);

        if (change == "capacity") await stations.SaveAsync(dell with { ManualSlots = 0 });
        else if (change == "alias") await stations.SaveAsync(dell with { Alias = "Replacement" });
        else
        {
            await stations.PlaceAsync(id, "pc:Desk", dell.Key);
            if (change == "moveBack") await stations.PlaceAsync(id, dell.Key, "pc:Desk");
        }

        await Assert.ThrowsAsync<DispatchConflictException>(() => service.DispatchAsync(51, id, "release",
            request with { Outcome = "Review" }));
        using var db = factory.CreateDbContext();
        var actual = db.Tasks.AsNoTracking().Single(t => t.Id == id);
        Assert.Equal(WorkStatus.InProgress, actual.Status);
        Assert.Equal(held.ClaimedBy, actual.ClaimedBy);
        Assert.DoesNotContain(db.ActivityEvents.ToList(), e => e.EventType == "DispatchReleased");
        var cancelled = await service.DispatchAsync(51, id, "release", request);
        Assert.Equal("Todo", cancelled.Status);
        Assert.Null(cancelled.ClaimedBy);
    }

    [Fact]
    public async Task EditBetweenVerificationAndReviewRequiresReconciliation()
    {
        using var factory = new SqliteTestFactory();
        var id = Seed(factory)[0];
        var service = new TaskService(factory);
        var held = await service.DispatchAsync(51, id, "claim", Request());
        await service.DispatchAsync(51, id, "verify", Request());
        using var db = factory.CreateDbContext();
        var task = db.Tasks.Single(t => t.Id == id);
        task.UpdatedAt = held.UpdatedAt.AddTicks(1);
        task.Description = "Changed after verification.";
        db.SaveChanges();
        await Assert.ThrowsAsync<DispatchConflictException>(() => service.DispatchAsync(51, id, "release",
            Request() with { Outcome = "Review" }));
        var actual = db.Tasks.AsNoTracking().Single(t => t.Id == id);
        Assert.Equal(WorkStatus.InProgress, actual.Status);
        Assert.Equal(held.ClaimedBy, actual.ClaimedBy);
        Assert.Equal("Todo", (await service.DispatchAsync(51, id, "release", Request())).Status);
    }

    [Fact]
    public async Task ReceiptFailureRollsBackClaimStatusAndAudit()
    {
        using var factory = new SqliteTestFactory();
        var id = Seed(factory)[0];
        using var db = factory.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TRIGGER RejectHold BEFORE INSERT ON ActivityEvents WHEN NEW.EventType = 'DispatchHeld'
            BEGIN SELECT RAISE(ABORT, 'receipt write failed'); END;
            """);
        await Assert.ThrowsAsync<DbUpdateException>(() => new TaskService(factory).DispatchAsync(51, id, "claim", Request()));
        var task = db.Tasks.Single(t => t.Id == id);
        Assert.Null(task.ClaimedBy);
        Assert.Equal(WorkStatus.Todo, task.Status);
        Assert.Empty(db.TaskComments);
        Assert.Empty(db.ActivityEvents);
    }

    [Fact]
    public async Task HttpContractReturnsExactTaskVersionAndRequiresMatchingProject()
    {
        using var factory = new SqliteTestFactory();
        var id = Seed(factory)[0];
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton<IDbContextFactory<AppDbContext>>(factory);
        await using var app = builder.Build();
        app.MapDispatchEndpoints();
        await app.StartAsync();
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            var path = $"/api/projects/51/tasks/{id}/dispatch/";
            using var other = await client.PostAsJsonAsync(path.Replace("/51/", "/52/") + "claim", Request());
            Assert.Equal(HttpStatusCode.NotFound, other.StatusCode);
            using var bad = await client.PostAsJsonAsync(path + "claim", Request() with { WorkerId = "" });
            Assert.Equal(HttpStatusCode.UnprocessableEntity, bad.StatusCode);
            var body = Request() with { ExpectedUpdatedAt = DateTime.SpecifyKind(Original, DateTimeKind.Unspecified) };
            using var response = await client.PostAsJsonAsync(path + "claim", body);
            response.EnsureSuccessStatusCode();
            var result = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.True(result.GetProperty("canStart").GetBoolean());
            using var db = factory.CreateDbContext();
            var current = db.Tasks.AsNoTracking().Single(t => t.Id == id);
            Assert.Equal(JsonSerializer.Serialize(current.UpdatedAt), result.GetProperty("updatedAt").GetRawText());
            using var denied = await client.PostAsJsonAsync(path + "verify", body with { WorkerId = "other" });
            Assert.Equal(HttpStatusCode.Conflict, denied.StatusCode);
            using var verify = await client.PostAsJsonAsync(path + "verify", body);
            verify.EnsureSuccessStatusCode();
            using var release = await client.PostAsJsonAsync(path + "release", body with { Outcome = "Review" });
            release.EnsureSuccessStatusCode();
            Assert.Equal("Review", (await release.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString());
        }
        finally { await app.StopAsync(); }
    }
}
