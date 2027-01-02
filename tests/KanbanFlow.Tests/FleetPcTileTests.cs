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
    public async Task InvalidSamplesLeaveLegacyHeartbeatUsableAndDoNotReplaceValidSample()
    {
        foreach (object bad in new object[] { "oops", new { sampledAt = clock.GetUtcNow() },
            Sample with { PollIntervalMs = 0 }, Sample with { CpuPercent = 101 },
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
