using KanbanFlow.Models;
using KanbanFlow.Services;

namespace KanbanFlow.Tests;

public sealed class StationStoreTests
{
    private static int[] Seed(SqliteTestFactory factory, int projectId = 51)
    {
        using var db = factory.CreateDbContext();
        var feature = new Feature
        {
            Name = "Station planning",
            Project = new Project { Id = projectId, Name = $"Project {projectId}" }
        };
        var tasks = Enumerable.Range(1, 3)
            .Select(n => new TaskItem { Name = $"Task {n}", Feature = feature, Status = WorkStatus.Todo })
            .ToArray();
        db.Tasks.AddRange(tasks);
        db.SaveChanges();
        return tasks.Select(t => t.Id).ToArray();
    }

    [Fact]
    public async Task ManualOverrideCanBeClearedWithoutLosingTheLastMeasurement()
    {
        using var db = new SqliteTestFactory();
        Seed(db);
        var store = new StationStore(db);
        Assert.Empty((await store.ReadAsync()).Configs);
        var stamp = DateTimeOffset.UtcNow;
        var saved = await store.SaveAsync(new StationConfig("pc:Dell", 1, 3, stamp, "Joels-Dell7720"));
        var config = saved.Configs["PC:dell"];
        Assert.Equal(1, config.Limit);
        Assert.Equal(1, config.Version);
        await store.SaveAsync(config with { ManualSlots = null });
        var restored = (await new StationStore(db).ReadAsync()).Configs["pc:Dell"];
        Assert.Equal(config with { ManualSlots = null, Version = 2 }, restored);
        Assert.Equal(3, restored.Limit);
    }

    [Fact]
    public async Task StaleEditorsAndDuplicateAliasesCannotOverwriteSettings()
    {
        using var db = new SqliteTestFactory();
        Seed(db);
        var first = new StationStore(db);
        var second = new StationStore(db);
        var input = new StationConfig("pc:Dell", 1, Alias: "Joels-Dell7720");
        var current = (await first.SaveAsync(input)).Configs[input.Key];
        await Assert.ThrowsAsync<InvalidOperationException>(() => second.SaveAsync(input with { Key = "pc:DELL" }));
        await first.SaveAsync(current with { ManualSlots = 4 });
        await Assert.ThrowsAsync<InvalidOperationException>(() => second.SaveAsync(current with { ManualSlots = 2 }));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            second.SaveAsync(new StationConfig("vm:lab", 1, Alias: "joels-dell7720")));
        Assert.Equal(4, Assert.Single((await second.ReadAsync()).Configs).Value.Limit);
    }

    [Fact]
    public async Task ReservationUsesCurrentLimitAndRejectsStaleMovesAndReleases()
    {
        using var db = new SqliteTestFactory();
        var ids = Seed(db);
        var store = new StationStore(db);
        var other = new StationStore(db);
        await store.SaveAsync(new StationConfig("pc:GamingPC", 1));
        await store.SaveAsync(new StationConfig("vm:lab", Recommendation: 1, CheckedAt: DateTimeOffset.UtcNow));
        await store.PlaceAsync(ids[0], "pc:gamingpc", null);
        await other.PlaceAsync(ids[1], "vm:lab", null);
        await Assert.ThrowsAsync<InvalidOperationException>(() => other.PlaceAsync(ids[2], "pc:GamingPC", null));
        await Assert.ThrowsAsync<InvalidOperationException>(() => other.PlaceAsync(ids[0], "vm:lab", "pc:GamingPC"));
        Assert.Equal("pc:GamingPC", (await store.ReadAsync()).Placements[ids[0]]);
        await store.PlaceAsync(ids[1], null, "vm:lab");
        await Assert.ThrowsAsync<InvalidOperationException>(() => other.PlaceAsync(ids[0], "vm:lab", null));
        await store.PlaceAsync(ids[0], "vm:lab", "pc:GamingPC");
        await Assert.ThrowsAsync<InvalidOperationException>(() => other.PlaceAsync(ids[0], null, "pc:GamingPC"));
        Assert.Equal("vm:lab", Assert.Single((await other.ReadAsync()).Placements).Value);
        using var context = db.CreateDbContext();
        var task = await context.Tasks.FindAsync(ids[0]);
        Assert.NotNull(task);
        Assert.Equal(WorkStatus.Todo, task.Status);
        Assert.Null(task.Assignee);
        Assert.Null(task.ClaimedBy);
    }

    [Fact]
    public async Task MovingAwayAndBackInvalidatesTheOriginalPlacementSelection()
    {
        using var db = new SqliteTestFactory();
        var id = Seed(db)[0];
        var store = new StationStore(db);
        var other = new StationStore(db);
        await store.SaveAsync(new StationConfig("pc:Desk", 1));
        await store.SaveAsync(new StationConfig("vm:lab", 1));
        var first = await store.PlaceAsync(id, "pc:Desk", null, 0);
        Assert.Equal(1L, first.Revision(id));
        var moved = await other.PlaceAsync(id, "vm:lab", "pc:Desk", first.Revision(id));
        var back = await other.PlaceAsync(id, "pc:Desk", "vm:lab", moved.Revision(id));
        Assert.Equal(3L, back.Revision(id));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.PlaceAsync(id, null, "pc:Desk", first.Revision(id)));
        Assert.Equal(3L, (await store.PlaceAsync(id, "pc:Desk", "pc:Desk", 3)).Revision(id));
    }

    [Fact]
    public async Task ReleaseKeepsRevisionEvenWhenTheTicketLooksUnplacedAgain()
    {
        using var db = new SqliteTestFactory();
        var id = Seed(db)[0];
        var store = new StationStore(db);
        var session = new StationSession(store, () => Task.CompletedTask);
        await session.RefreshAsync();
        var observed = session.Plan.Revision(id);
        await store.SaveAsync(new StationConfig("pc:Dell", 1));
        await store.PlaceAsync(id, "pc:Dell", null, observed);
        await store.PlaceAsync(id, null, "pc:Dell", 1);
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.PlaceAsync(id, "pc:Dell", null));
        await session.RefreshAsync();
        Assert.Equal(2L, session.Plan.Revision(id));
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.PlaceAsync(id, "pc:Dell", null, observed));
        await session.PlaceAsync(id, "pc:Dell", null, session.Plan.Revision(id));
        Assert.Equal(3L, session.Plan.Revision(id));
    }

    [Fact]
    public async Task LoweringCapacityDoesNotEvictExistingPlacements()
    {
        using var db = new SqliteTestFactory();
        var ids = Seed(db);
        var store = new StationStore(db);
        const string key = "pc:Dell";
        var config = (await store.SaveAsync(new StationConfig(key, 32))).Configs[key];
        await store.PlaceAsync(ids[0], key, null);
        await store.PlaceAsync(ids[1], key, null);
        await store.SaveAsync(config with { ManualSlots = 0 });
        Assert.Equal(2, (await store.PlaceAsync(ids[1], key, key)).Placements.Count);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.PlaceAsync(ids[2], key, null));
        Assert.Single((await store.PlaceAsync(ids[0], null, key)).Placements);
    }

    [Fact]
    public async Task FinishingAProjectTicketFreesItsSlotEvenIfReopenedBetweenReads()
    {
        using var db = new SqliteTestFactory();
        var ids = Seed(db);
        var other = Seed(db, 52);
        var store = new StationStore(db);
        const string key = "pc:Dell";
        await store.SaveAsync(new StationConfig(key, 1));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.PlaceAsync(other[0], key, null));
        await store.PlaceAsync(ids[0], key, null);
        using var context = db.CreateDbContext();
        var task = await context.Tasks.FindAsync(ids[0]);
        Assert.NotNull(task);
        task.Status = WorkStatus.Done;
        await context.SaveChangesAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.PlaceAsync(ids[0], key, null));
        task.Status = WorkStatus.Todo;
        await context.SaveChangesAsync();
        Assert.Equal(2L, (await store.ReadAsync()).Revision(ids[0]));
        Assert.Equal(ids[1], Assert.Single((await store.PlaceAsync(ids[1], key, null)).Placements).Key);
    }

    [Fact]
    public async Task MissingOrUnmeasuredConfigurationCannotReserveSlots()
    {
        using var db = new SqliteTestFactory();
        var ids = Seed(db);
        var store = new StationStore(db);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.PlaceAsync(ids[0], "pc:Dell", null));
        await store.SaveAsync(new StationConfig("pc:Dell"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.PlaceAsync(ids[0], "pc:Dell", null));
        Assert.Empty((await store.ReadAsync()).Placements);
    }

    [Theory]
    [InlineData("pc:Dell", -1, null, null)]
    [InlineData("pc:Dell", 33, null, null)]
    [InlineData("pc:Dell", null, -1, null)]
    [InlineData("pc:Dell", null, 33, null)]
    [InlineData("pc:Dell", null, null, "bad name")]
    [InlineData("vm:", 1, null, null)]
    [InlineData("pc:bad/name", 1, null, null)]
    [InlineData("node:Dell", 1, null, null)]
    public async Task RejectsInvalidSettings(string key, int? manual, int? recommendation, string? alias)
    {
        using var db = new SqliteTestFactory();
        Seed(db);
        var store = new StationStore(db);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.SaveAsync(new StationConfig(key, manual, recommendation, Alias: alias)));
        Assert.Empty((await store.ReadAsync()).Configs);
    }
}
