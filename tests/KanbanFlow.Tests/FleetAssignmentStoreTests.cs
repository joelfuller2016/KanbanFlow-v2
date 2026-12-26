using KanbanFlow.Models;
using KanbanFlow.Services;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Tests;

public sealed class FleetAssignmentStoreTests
{
    private static void SeedProjects(SqliteTestFactory factory, params int[] ids)
    {
        using var db = factory.CreateDbContext();
        foreach (var id in ids)
            db.Projects.Add(new Project { Id = id, Name = $"Project {id}" });
        db.SaveChanges();
    }

    [Fact]
    public async Task AMachineCanServeMultipleProjectsAtOnce()
    {
        using var db = new SqliteTestFactory();
        SeedProjects(db, 51, 73);
        var store = new FleetAssignmentStore(db);

        var first = await store.UpsertAsync(new("pc:Birch", 51, 2, 5, ["Claude", "Codex"], true));
        var second = await store.UpsertAsync(new("pc:Birch", 73, 1, 1, ["Codex"], true));

        var all = await store.ListAsync();
        Assert.Equal(2, all.Count);
        Assert.Equal(2, first.MaxLanes);
        Assert.Equal(["Codex"], second.Providers);
        Assert.Equal(2, (await store.ListAsync(machineId: "pc:Birch")).Count);
        Assert.Single(await store.ListAsync(projectId: 73));
    }

    [Fact]
    public async Task ReplaceMachineKeepsOtherMachinesAndCanClearOnePc()
    {
        using var db = new SqliteTestFactory();
        SeedProjects(db, 51, 10);
        var store = new FleetAssignmentStore(db);
        await store.UpsertAsync(new("pc:Birch", 51, 2));
        await store.UpsertAsync(new("pc:Cedar", 51, 1));

        var replaced = await store.ReplaceMachineAsync("pc:Birch",
            [new("pc:Birch", 10, 3, 9, ["Claude"], false)]);
        var only = Assert.Single(replaced);
        Assert.Equal(10, only.ProjectId);
        Assert.Equal(3, only.MaxLanes);
        Assert.False(only.Enabled);
        Assert.Equal(2, (await store.ListAsync()).Count);

        await store.ReplaceMachineAsync("pc:Birch", []);
        Assert.Single(await store.ListAsync());
        Assert.Equal("pc:Cedar", (await store.ListAsync())[0].MachineId);
    }

    [Fact]
    public async Task InvalidProjectsLaneCapsAndProvidersAreRejected()
    {
        using var db = new SqliteTestFactory();
        SeedProjects(db, 51);
        var store = new FleetAssignmentStore(db);

        await Assert.ThrowsAsync<ValidationException>(() => store.UpsertAsync(new("pc:Birch", 99, 1)));
        await Assert.ThrowsAsync<ValidationException>(() => store.UpsertAsync(new("pc:Birch", 51, -1)));
        await Assert.ThrowsAsync<ValidationException>(() => store.UpsertAsync(new("pc:Birch", 51, 33)));
        await Assert.ThrowsAsync<ValidationException>(() => store.UpsertAsync(new("laptop:Birch", 51, 1)));
        await Assert.ThrowsAsync<ValidationException>(() => store.UpsertAsync(new("pc:Birch", 51, 1, 0, ["Grok"])));
        await Assert.ThrowsAsync<ValidationException>(() => store.ReplaceAllAsync(
            [new("pc:Birch", 51, 1), new("pc:Birch", 51, 2)]));
    }

    [Fact]
    public async Task Project51StationConfigsBackfillIntoTheAssignmentRegistry()
    {
        using var db = new SqliteTestFactory();
        SeedProjects(db, 51, 10);
        using (var context = db.CreateDbContext())
        {
            await context.Database.ExecuteSqlRawAsync("""
                CREATE TABLE TeamStationConfigV1 (
                    ProjectId INTEGER NOT NULL DEFAULT 51 CHECK (ProjectId = 51),
                    StationKey TEXT NOT NULL COLLATE NOCASE PRIMARY KEY,
                    ManualSlots INTEGER, Recommendation INTEGER, CheckedAt TEXT,
                    Alias TEXT, Version INTEGER NOT NULL
                );
                INSERT INTO TeamStationConfigV1 (StationKey, ManualSlots, Recommendation, Version)
                    VALUES ('pc:Birch', 4, 2, 1);
                """);
        }

        var store = new FleetAssignmentStore(db);
        var assignment = Assert.Single(await store.ListAsync());
        Assert.Equal("pc:Birch", assignment.MachineId);
        Assert.Equal(51, assignment.ProjectId);
        Assert.Equal(4, assignment.MaxLanes);
        Assert.True(assignment.Enabled);
        Assert.Equal(["Claude", "Codex"], assignment.Providers);

        await store.ReplaceMachineAsync("pc:Birch", [new("pc:Birch", 10, 1)]);
        var reopened = await new FleetAssignmentStore(db).ListAsync();
        var kept = Assert.Single(reopened);
        Assert.Equal(10, kept.ProjectId);
        Assert.DoesNotContain(reopened, a => a.ProjectId == 51);
    }

    [Fact]
    public async Task StationPlanningStillWorksForProject51AfterAssignmentBackfill()
    {
        using var db = new SqliteTestFactory();
        using (var context = db.CreateDbContext())
        {
            var feature = new Feature { Name = "Roadmap", Project = new Project { Id = 51, Name = "Roadmap" } };
            context.Tasks.Add(new TaskItem { Name = "Keep planning", Feature = feature, Status = WorkStatus.Todo });
            context.SaveChanges();
        }
        var stations = new StationStore(db);
        await stations.SaveAsync(new StationConfig("pc:Birch", 2));
        var assignments = new FleetAssignmentStore(db);
        var backfilled = Assert.Single(await assignments.ListAsync());
        Assert.Equal(51, backfilled.ProjectId);
        Assert.Equal(2, backfilled.MaxLanes);

        var plan = await stations.ReadAsync(51);
        Assert.Equal(2, plan.Configs["pc:Birch"].ManualSlots);
    }

    [Fact]
    public async Task EmptyProviderListIsRejectedAndOmittedProvidersDefaultToBoth()
    {
        using var db = new SqliteTestFactory();
        SeedProjects(db, 51);
        var store = new FleetAssignmentStore(db);

        var omitted = await store.UpsertAsync(new("pc:Birch", 51, 1));
        Assert.Equal(["Claude", "Codex"], omitted.Providers);
        await Assert.ThrowsAsync<ValidationException>(() =>
            store.UpsertAsync(new("pc:Birch", 51, 1, 0, [])));
        Assert.Equal(["Claude", "Codex"], (await store.GetAsync(omitted.Id))!.Providers);
    }

    [Fact]
    public async Task BulkUpsertRollsBackWhenALaterRowIsInvalid()
    {
        using var db = new SqliteTestFactory();
        SeedProjects(db, 51, 73);
        var store = new FleetAssignmentStore(db);

        await Assert.ThrowsAsync<ValidationException>(() => store.UpsertManyAsync(
        [
            new("pc:Birch", 51, 2),
            new("pc:Birch", 99, 1)
        ]));
        Assert.Empty(await store.ListAsync());
    }

    [Fact]
    public async Task AssignmentMutationsWriteActivityEventsInTheSameStore()
    {
        using var db = new SqliteTestFactory();
        SeedProjects(db, 51);
        var store = new FleetAssignmentStore(db);

        var created = await store.UpsertAsync(new("pc:Birch", 51, 2, 4, ["Claude"], true));
        await store.UpdateAsync(created.Id, new("pc:Birch", 51, 3, 4, ["Claude"], true));
        await store.DeleteAsync(created.Id);

        using var context = db.CreateDbContext();
        var events = context.ActivityEvents.OrderBy(e => e.Id).Select(e => e.EventType).ToArray();
        Assert.Equal(["FleetAssignmentCreated", "FleetAssignmentUpdated", "FleetAssignmentDeleted"], events);
        Assert.All(context.ActivityEvents, e => Assert.Equal(51, e.ProjectId));
    }

    [Fact]
    public async Task AssignmentWritesAndStaleInventoryDoNotInventHeartbeats()
    {
        using var db = new SqliteTestFactory();
        SeedProjects(db, 51);
        var store = new FleetAssignmentStore(db);
        var observed = DateTimeOffset.Parse("2026-12-25T12:00:00Z");

        await store.UpsertAsync(new("pc:Cedar", 51, 1));
        Assert.Null(Assert.Single(await store.ListMachinesAsync()).LastSeenAt);

        await store.RegisterMachinesAsync([("pc:Birch", "Birch", observed)]);
        await store.UpsertAsync(new("pc:Birch", 51, 2));
        await store.RegisterMachinesAsync([("pc:Birch", "Birch", (DateTimeOffset?)null)]);

        var birch = Assert.Single(await store.ListMachinesAsync(), m => m.MachineId == "pc:Birch");
        Assert.Equal(observed, birch.LastSeenAt);
        Assert.Null(Assert.Single(await store.ListMachinesAsync(), m => m.MachineId == "pc:Cedar").LastSeenAt);
    }
}
