using KanbanFlow.Models;
using KanbanFlow.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Time.Testing;

namespace KanbanFlow.Tests;

public sealed class FleetLiveServiceTests
{
    [Theory]
    [InlineData(null, null, null, 90)]
    [InlineData("10", "2", null, 20)]
    [InlineData("10", "2", "45", 45)]
    public void HeartbeatExpiresAtTheConfiguredMissedInterval(
        string? interval, string? missed, string? legacy, int expectedSeconds)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Fleet:HeartbeatIntervalSeconds"] = interval,
            ["Fleet:MissedHeartbeatLimit"] = missed,
            ["Fleet:HeartbeatOfflineSeconds"] = legacy
        }).Build();
        var options = FleetWorkerOptions.FromConfiguration(config, _ => null);
        using var db = new SqliteTestFactory();
        var clock = new FakeTimeProvider();
        var store = new FleetHeartbeatStore(db, clock, options);
        var beat = new FleetPcHeartbeat { MachineName = "Birch", ReceivedAt = clock.GetUtcNow().UtcDateTime };
        clock.Advance(TimeSpan.FromSeconds(expectedSeconds) - TimeSpan.FromTicks(1));
        Assert.True(store.IsFresh(beat, clock.GetUtcNow()));
        clock.Advance(TimeSpan.FromTicks(1));
        Assert.False(store.IsFresh(beat, clock.GetUtcNow()));
    }

    [Fact]
    public async Task ReachableHostCanHaveAnOfflineWorker()
    {
        using var db = new SqliteTestFactory();
        var clock = new FakeTimeProvider();
        var store = new FleetAssignmentStore(db);
        var heartbeats = new FleetHeartbeatStore(db, clock, new FleetWorkerOptions());
        var live = new FleetLiveService(db, store, new FleetLeaseStore(db, clock, store), heartbeats, clock);
        var lastHeartbeat = clock.GetUtcNow();
        await heartbeats.RecordAsync(new("Birch", null, null, null, null, null, null, null, null, null, null, null), default);
        clock.Advance(TimeSpan.FromSeconds(90));
        var inventory = new FleetInventory(clock.GetUtcNow(), true, [new TeamMachine("birch", true)]);
        var machine = Assert.Single((await live.GetAsync(inventory)).Machines);
        Assert.Equal("online", machine.Status);
        Assert.Equal("offline", machine.WorkerStatus);
        Assert.Equal(lastHeartbeat, machine.WorkerHeartbeatAt);
    }

    [Fact]
    public void ParseInventoryReadsPcReachabilityAndLanes()
    {
        const string json = """
            {"generated":"2026-12-25T12:00:00Z","pcs":[
              {"name":"Birch","reachable":true,"claudeRuns":1,"codexRuns":0,
               "lanes":[{"name":"claude-1","state":"working","pr":12}]},
              {"name":"Cedar","reachable":false}
            ],"vms":[]}
            """;
        var inventory = TeamMapFeed.ParseInventory(json, DateTimeOffset.Parse("2026-12-25T12:00:10Z"));
        Assert.True(inventory.Ok);
        Assert.Equal(2, inventory.Machines.Count);
        var birch = Assert.Single(inventory.Machines, m => m.Name == "Birch");
        Assert.True(birch.Reachable);
        Assert.Equal(1, birch.ClaudeRuns);
        Assert.Contains(birch.Lanes, lane => lane.Name == "claude-1" && lane.State == "working");
        Assert.False(Assert.Single(inventory.Machines, m => m.Name == "Cedar").Reachable);
    }

    [Fact]
    public void LiveSnapshotJoinsInventoryAssignmentsAndClaims()
    {
        var now = DateTimeOffset.Parse("2026-12-25T12:00:00Z");
        var inventory = new FleetInventory(now, true,
        [
            new TeamMachine("Birch", true) { SampleAt = now, ClaudeRuns = 1, Lanes = [new("claude-1", "working")] }
        ]);
        var registered = new[]
        {
            new FleetMachineRecord("pc:Birch", "Birch", now, now, now),
            new FleetMachineRecord("pc:Cedar", "Cedar", now, now, null)
        };
        var assigned = new[]
        {
            new FleetAssignment(1, "pc:Birch", 51, "Roadmap", 2, 5, ["Claude", "Codex"], true, now, now),
            new FleetAssignment(2, "pc:Birch", 73, "Portal", 1, 1, ["Codex"], true, now, now)
        };
        var claims = new[]
        {
            ("pc:Birch", new FleetClaimStatus(42, 51, "GSD/pc:Birch/" + new string('a', 64), now, "InProgress"))
        };

        var live = FleetLiveService.Build(inventory, registered, assigned, claims);
        Assert.True(live.InventoryOk);
        Assert.Equal(2, live.Machines.Count);
        var birch = Assert.Single(live.Machines, m => m.MachineId == "pc:Birch");
        Assert.Equal("online", birch.Status);
        Assert.Equal(2, birch.Assignments.Count);
        Assert.Single(birch.ActiveClaims);
        Assert.Empty(birch.Capabilities);
        Assert.Contains(birch.Providers, p => p.Name == "Claude" && p.Available == null && p.Runs == 1);
        Assert.Contains(birch.Providers, p => p.Name == "Codex" && p.Available == null);
        var cedar = Assert.Single(live.Machines, m => m.MachineId == "pc:Cedar");
        Assert.Equal("unknown", cedar.Status);
        Assert.Empty(cedar.Assignments);
        Assert.Empty(cedar.Capabilities);
    }

    [Fact]
    public void ReportedCapabilitiesStayIndependentOfReachability()
    {
        var now = DateTimeOffset.Parse("2026-12-25T12:00:00Z");
        var inventory = new FleetInventory(now, true, [new TeamMachine("Birch", true) { SampleAt = now }]);
        var registered = new[]
        {
            new FleetMachineRecord("pc:Birch", "Birch", now, now, now,
                [new("codex", "Codex", "0.9", "ok", true)], ["backend"], "codex")
        };
        var live = FleetLiveService.Build(inventory, registered, [], []);
        var birch = Assert.Single(live.Machines);
        Assert.Contains(birch.Capabilities, c => c.Name == "codex" && c.Available);
        Assert.Contains(birch.Providers, p => p.Name == "Codex" && p.Available == true);
        Assert.Contains(birch.Providers, p => p.Name == "Claude" && p.Available == null);
    }

    [Fact]
    public void ClaimParserReadsStationKeys()
    {
        Assert.True(FleetLiveService.TryMachineFromClaim("GSD/pc:Birch/" + new string('b', 64), out var key));
        Assert.Equal("pc:Birch", key);
        Assert.False(FleetLiveService.TryMachineFromClaim("human-reviewer", out _));
    }

    [Fact]
    public async Task GetAsyncRegistersInventoryAndReturnsPersistedAssignments()
    {
        using var db = new SqliteTestFactory();
        using (var context = db.CreateDbContext())
        {
            var feature = new Feature { Name = "Work", Project = new Project { Id = 51, Name = "Roadmap" } };
            context.Tasks.Add(new TaskItem
            {
                Name = "Claimed", Feature = feature, Status = WorkStatus.InProgress,
                ClaimedBy = "GSD/pc:Birch/" + new string('c', 64), ClaimedAt = DateTime.UtcNow
            });
            context.Projects.Add(new Project { Id = 73, Name = "Portal" });
            context.SaveChanges();
        }
        var store = new FleetAssignmentStore(db);
        await store.UpsertAsync(new("pc:Birch", 51, 2, 3));
        await store.UpsertAsync(new("pc:Birch", 73, 1, 1, ["Codex"]));
        var live = new FleetLiveService(db, store, new FleetLeaseStore(db, TimeProvider.System, store));
        var snapshot = await live.GetAsync(new FleetInventory(DateTimeOffset.UtcNow, true,
            [new TeamMachine("Birch", true) { Lanes = [new("codex-1", "idle")] }]));
        var birch = Assert.Single(snapshot.Machines);
        Assert.Equal("online", birch.Status);
        Assert.Equal(2, birch.Assignments.Count);
        Assert.Single(birch.ActiveClaims);
        Assert.Equal(51, birch.ActiveClaims[0].ProjectId);
    }

    [Fact]
    public async Task StaleInventoryKeepsTheLastRealObservationAsHeartbeat()
    {
        using var db = new SqliteTestFactory();
        using (var context = db.CreateDbContext())
        {
            context.Projects.Add(new Project { Id = 51, Name = "Roadmap" });
            context.SaveChanges();
        }
        var store = new FleetAssignmentStore(db);
        var observed = DateTimeOffset.Parse("2026-12-25T12:00:00Z");
        await store.RegisterMachinesAsync([("pc:Birch", "Birch", observed)]);
        await store.UpsertAsync(new("pc:Birch", 51, 1));

        var live = new FleetLiveService(db, store, new FleetLeaseStore(db, TimeProvider.System, store));
        var snapshot = await live.GetAsync(new FleetInventory(DateTimeOffset.UtcNow, true,
            [new TeamMachine("Birch", null)]));
        var birch = Assert.Single(snapshot.Machines);
        Assert.Equal(observed, birch.HeartbeatAt);
        Assert.Equal(observed, Assert.Single(await store.ListMachinesAsync()).LastSeenAt);
    }
}
