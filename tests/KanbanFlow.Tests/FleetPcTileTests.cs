using System.Text.Json;
using KanbanFlow.Components.Shared;
using KanbanFlow.Models;
using KanbanFlow.Services;
using Microsoft.Extensions.Time.Testing;

namespace KanbanFlow.Tests;

public sealed class FleetPcTileTests : IDisposable
{
    private readonly SqliteTestFactory db = new();
    private readonly FakeTimeProvider clock = new();
    private FleetHeartbeatStore Store => new(db, clock, new());
    public void Dispose() => db.Dispose();

    private PcSnapshot Sample => new(clock.GetUtcNow(), 80, 70, 100,
        [new("C", 40_000_000_000, 450_000_000_000)], [new("A", 1), new("B", 0)]);

    private Task<FleetPcHeartbeat> Send(object? sample, string name = "Desk") =>
        Store.RecordAsync(new(name, null, null, null, null, null, null, null, null, null, null, null,
            Snapshot: JsonSerializer.SerializeToElement(sample)), default);

    [Fact]
    public async Task SilentPcExpiresAtTwoPollsDespiteUnrelatedTrafficAndRefreshedRow()
    {
        await Send(Sample with { PollIntervalMs = 15000 });
        clock.Advance(TimeSpan.FromSeconds(29));
        await Send(Sample, "Other");
        Assert.True((await Store.ListPresenceAsync(clock.GetUtcNow(), default))["pc:Desk"].Online);
        clock.Advance(TimeSpan.FromSeconds(1));
        var row = await Send(null);
        Assert.Equal(clock.GetUtcNow().UtcDateTime, row.ReceivedAt);
        var status = Store.Presence(row, clock.GetUtcNow());
        Assert.True(status.NotReporting);
        Assert.False(status.Online);
        clock.Advance(TimeSpan.FromMinutes(5));
        status = Store.Presence(await Send(null), clock.GetUtcNow());
        Assert.False(status.Online);
        Assert.False(status.NotReporting);
    }

    [Fact]
    public async Task OldSampleReceivedNowUsesDefaultPollAndFutureReplayCannotExtendPresence()
    {
        var row = await Send(new { sampledAt = clock.GetUtcNow().AddSeconds(-80), Sample.CpuPercent,
            Sample.RamUsedBytes, Sample.RamTotalBytes, Sample.Disks, Sample.Lanes });
        Assert.True(Store.Presence(row, clock.GetUtcNow()).NotReporting);
        var ahead = Sample with { SampledAt = clock.GetUtcNow().AddHours(1) };
        await Send(ahead);
        clock.Advance(TimeSpan.FromSeconds(80));
        Assert.True(Store.Presence(await Send(ahead), clock.GetUtcNow()).NotReporting);
    }

    [Fact]
    public async Task AlternatingFutureReplaysCannotRenewPresenceOrReplaceLaterReadings()
    {
        var a = Sample with { SampledAt = clock.GetUtcNow().AddHours(1) };
        var b = a with { SampledAt = a.SampledAt.AddSeconds(10), CpuPercent = 25 };
        await Send(a);
        clock.Advance(TimeSpan.FromSeconds(10));
        var accepted = await Send(b);
        var stored = Assert.IsType<StoredPcSnapshot>(Store.Presence(accepted, clock.GetUtcNow()).Sample);
        Assert.Equal(b.SampledAt, stored.Snapshot.SampledAt);
        Assert.Equal(clock.GetUtcNow(), stored.EffectiveAt);
        clock.Advance(TimeSpan.FromSeconds(80));
        foreach (var replay in new[] { a, b, a, b })
        {
            var row = await Send(replay);
            Assert.Equal(accepted.SnapshotJson, row.SnapshotJson);
            Assert.True(Store.Presence(row, clock.GetUtcNow()).NotReporting);
            clock.Advance(TimeSpan.FromSeconds(10));
        }
        Assert.Equal(2, (await Store.HistoryAsync(clock.GetUtcNow(), default)).Length);
    }

    private async Task<FleetMapRoom> DeskRoom(FleetHeartbeatStore store)
    {
        var assignments = new FleetAssignmentStore(db);
        var live = new FleetLiveService(db, assignments, new(db, clock, assignments), store, clock);
        var now = clock.GetUtcNow();
        var snapshot = await live.GetAsync(new FleetInventory(now, true, []));
        var map = FleetMapModel.Build(snapshot, TeamSnapshot.Empty(0), new(0, false, [], 0, 0, 0, 0, false),
            [], [], now, history: await store.HistoryAsync(now, default));
        return Assert.Single(map.Rooms);
    }

    [Fact]
    public async Task FreshSnapshotCountsReplaceOnlyStaleDetailedLane()
    {
        var store = Store;
        await store.RecordAsync(new("Desk", null, null, null, null, null, null, null, null, null, null, null,
            Lanes: JsonSerializer.SerializeToElement(new[] { new { laneId = "A", state = "idle" } }),
            Snapshot: JsonSerializer.SerializeToElement(Sample)), default);
        Assert.False((await DeskRoom(store)).Lanes.Single(l => l.Name == "A").Busy);
        clock.Advance(TimeSpan.FromSeconds(121));
        await Send(Sample);
        Assert.True(Assert.Single(store.WorkerLanes("pc:Desk", clock.GetUtcNow())).Stale);
        var lane = (await DeskRoom(store)).Lanes.Single(l => l.Name == "A");
        Assert.True(lane.Busy);
        Assert.Equal("Working", lane.State);
    }

    [Fact]
    public async Task NullCpuKeepsTileUpAndDoesNotCountAsZero()
    {
        await Send(Sample with { CpuPercent = null });
        var room = await DeskRoom(Store);
        Assert.Equal("Up", room.Condition);
        Assert.Null(Assert.IsType<StoredPcSnapshot>(room.Machine.Sample).Snapshot.CpuPercent);
        Assert.Equal("CPU not measured yet", room.Meters[0].Label);
        Assert.Null(room.Meters[0].Percent);
        Assert.False(room.Meters[0].High);
        Assert.Empty(PcMeter.Path(room.History, clock.GetUtcNow().UtcDateTime, true));
        Assert.NotEmpty(PcMeter.Path(room.History, clock.GetUtcNow().UtcDateTime, false));
        clock.Advance(TimeSpan.FromSeconds(40));
        await Send(Sample);
        Assert.Equal(80d, (await DeskRoom(Store)).Meters[0].Percent);
    }

    [Fact]
    public async Task InvalidSamplesLeaveLegacyHeartbeatUsableAndDoNotReplaceValidSample()
    {
        foreach (object bad in new object[] { "oops", new { sampledAt = clock.GetUtcNow() },
            Sample with { PollIntervalMs = 0 }, Sample with { CpuPercent = -1 }, Sample with { CpuPercent = 101 },
            Sample with { RamUsedBytes = 101 }, Sample with { Disks = [new("D", -1, 100)] },
            Sample with { Lanes = [new("lane", -1)] } })
        {
            var row = await Send(bad);
            Assert.Null(row.SnapshotJson);
            Assert.True(Store.IsFresh(row, clock.GetUtcNow()));
        }
        var saved = await Send(Sample);
        Assert.Equal(saved.SnapshotJson, (await Send(new { cpuPercent = "bad" })).SnapshotJson);
    }

    [Fact]
    public async Task HistoryExpiresAndOutOfOrderReportsCannotRollBackTheTile()
    {
        var first = Sample;
        await Send(first);
        clock.Advance(TimeSpan.FromMinutes(59));
        await Send(Sample);
        Assert.Equal(2, (await Store.HistoryAsync(clock.GetUtcNow(), default)).Length);
        clock.Advance(TimeSpan.FromMinutes(2));
        var latest = await Send(Sample);
        Assert.Equal(latest.SnapshotJson, (await Send(first)).SnapshotJson);
        using var context = db.CreateDbContext();
        Assert.Equal(2, context.FleetPcSamples.Count());
    }

    [Fact]
    public void WarningThresholdsUseOneMinuteMeanAndSparklineBreaksAtMissedPolls()
    {
        var now = clock.GetUtcNow();
        FleetPcSample Point(int seconds, double cpu) => new()
        {
            At = now.UtcDateTime.AddSeconds(-seconds), MachineName = "Desk", PollIntervalMs = 20000, Cpu = cpu
        };
        FleetPcSample[] points = [Point(100, 0), Point(20, 100), Point(0, 80)];
        var sample = new StoredPcSnapshot(Sample with { RamUsedBytes = 91 }, now);
        var meters = PcMeter.Build(sample, points, new());
        Assert.False(meters[0].High);
        Assert.Equal("RAM 91% · high", meters[1].Label);
        Assert.Equal("Disk 91% · 40 GB left", meters[2].Label);
        Assert.True(PcMeter.Build(sample, points, new() { CpuWarningPercent = 89 })[0].High);
        Assert.Equal(2, PcMeter.Path(points, now.UtcDateTime, true).Count(c => c == 'M'));
    }

    [Fact]
    public async Task ClassicAndMapAgreeEvenForReachableSilentHostAndRetiredWorker()
    {
        await Send(Sample);
        await Send(Sample with { SampledAt = clock.GetUtcNow().AddMinutes(-2) }, "TDesk");
        var assignments = new FleetAssignmentStore(db);
        var live = new FleetLiveService(db, assignments, new(db, clock, assignments), Store, clock);
        foreach (var retired in new[] { false, true, false })
        {
            await Store.SetRetiredAsync("pc:Desk", retired, default);
            var snapshot = await live.GetAsync(new FleetInventory(clock.GetUtcNow(), true, [new TeamMachine("TDesk", true)]));
            var overview = FleetOverviewComposer.Compose(snapshot, []);
            var map = FleetMapModel.Build(snapshot, TeamSnapshot.Empty(0), new(0, false, [], 0, 0, 0, 0, false),
                [], [], clock.GetUtcNow());
            Assert.Equal(retired ? 0 : 1, overview.OnlineCount);
            Assert.Equal(overview.OnlineCount, map.Rooms.Count(r => r.Online));
            var aged = map.At(clock.GetUtcNow().AddSeconds(80), TimeSpan.FromMinutes(5));
            Assert.All(aged.Rooms, room =>
            {
                Assert.False(room.Online);
                Assert.True(room.Silent);
            });
            Assert.Equal(overview.MachineCount, map.Rooms.Count);
            Assert.Equal(retired ? 0 : 1, map.Working);
            Assert.All(map.Rooms, room =>
            {
                Assert.Equal(2, room.Lanes.Count);
                Assert.Equal(room.Lanes.Count, room.Counts.Sum(g => g.Count()));
            });
        }
        using var context = db.CreateDbContext();
        Assert.Equal(2, context.ActivityEvents.Count(a => a.EntityKey == "pc:Desk"));
    }
}
