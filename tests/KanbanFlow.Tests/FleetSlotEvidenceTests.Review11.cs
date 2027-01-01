using System.Reflection;
using System.Text.Json;
using KanbanFlow.Data;
using KanbanFlow.Models;
using KanbanFlow.Services;
using KanbanFlow.Services.ExternalSync;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace KanbanFlow.Tests;

/// <summary>
/// The eleventh review: one regression test, with its controls, for every blocking finding (K01 to K27 are its A01 to A27,
/// K28 and K29 its B01 and B02). The tests of its open threads also have the thread's number in their names.
/// </summary>
public partial class FleetSlotEvidenceTests
{
    // ---- Which lane a heartbeat is about

    /// <summary>A heartbeat as the reporter posts it.</summary>
    private static async Task Post(World world, double at, int? card, string? branch, string? lane, int? codex, int? claude)
    {
        world.Clock.Time = At(at);
        using var services = new ServiceCollection().AddLogging().AddSingleton(new FleetHeartbeatStore(world.Factory, world.Clock, new FleetWorkerOptions())).BuildServiceProvider();
        var body = JsonSerializer.SerializeToElement(new
        {
            machineName = "Desk", worktreeBranch = branch, laneId = lane, actor = "reporter", cardId = card, codexProcesses = codex, claudeProcesses = claude
        });
        await (Task)typeof(FleetEndpoints).GetMethod("RecordPcHeartbeatAsync", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, [body, new DefaultHttpContext { RequestServices = services }, CancellationToken.None])!;
    }

    [Theory]
    [InlineData("feature/shared")]
    [InlineData("main")]
    [InlineData("codex-1")]
    [InlineData(null)]
    public async Task K04_Thread5_TheLaneOfAHeartbeatCountsBesideItsBranch(string? branch)
    {
        using var world = Desk(-120, new("codex-1", "working"), new("codex-2", "working"));
        await world.Preview(-90, 311, Header("alpha", 17, 311, 917), "p17 alpha PR #917");
        await world.Preview(-80, 312, Header("beta", 17, 312, 924), "p17 beta PR #924", slot: "codex-2");
        await Post(world, -40, 322, branch, "codex-1", 2, 0);
        await world.Preview(-30, null, "NEW PR #922");
        Assert.Equal((null, "NEW PR #922"), (await OutputOf(world, 311), await OutputOf(world, 322)));
        var view = await world.See();
        Assert.Equal((322, 922), (Assert.Single(view.Rows(29)).TaskId, view.Rows(29)[0].PullNumber));
        Assert.Equal(312, Assert.Single(view.Rows(17)).TaskId);
        Assert.DoesNotContain("NEW", view.Text(17));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task K05_Thread5_ASlotOfAnotherEngineDoesNotHideTheOnlyOne(bool claudeReports)
    {
        using var world = Desk(-130, new("codex-1", "working"), new("claude-1", "working"));
        await world.Preview(-120, 311, Header("alpha", 17, 311, 917));
        if (claudeReports) await world.Preview(-110, 333, Header("bravo", 29, 333, 933, "claude"), slot: "claude-1");
        await Post(world, -100, 322, null, null, 1, 0);
        await Post(world, -90, 333, "claude-1", "claude-1", 1, 1);
        await world.Preview(-85, null, "codex successor");
        Assert.Equal((null, "codex successor"), (await OutputOf(world, 311), await OutputOf(world, 322)));
        Assert.Empty((await world.See()).Rows(17));
    }

    [Theory]
    [InlineData(1, null)]
    [InlineData(0, null)]
    [InlineData(1, "main")]
    [InlineData(1, "topic/x")]
    public async Task K06_Thread5_AZeroOfOneEngineStopsItWhileTheOtherRuns(int claude, string? branch)
    {
        using var world = Desk();
        world.Enabled = [("pc:Desk", 17), ("pc:Desk", 29)];
        await world.Preview(-100, 311, Header("alpha", 17, 311, 917), "p17 alpha PR #917");
        await Post(world, -90, 311, "codex-1", "codex-1", 1, 0);
        await Post(world, -60, null, branch, null, 0, claude);
        await world.Preview(-30, null, "NEW PR #922", "p29 beta PR #922");
        Assert.Null(await OutputOf(world, 311));
        var view = await world.See();
        Assert.Empty(view.Rows(17));
        Assert.DoesNotContain("NEW", view.Text(17));
        Assert.Equal((null, 922), (Assert.Single(view.Rows(29)).TaskId, view.Rows(29)[0].PullNumber));
    }

    [Fact]
    public async Task K07_Thread5_AStopReadsTheFirstLineLikeEveryOtherReader()
    {
        using var world = Desk(-130, new("codex-1", "working"), new("claude-1", "working"));
        await world.Beat(-120, 311);
        // The first line is of another project's Claude work, so nothing else of it counts either.
        await world.Preview(-100, 311, Header("stale", 29, 322, 917, "claude"));
        await Post(world, -90, null, "codex-1", "codex-1", 0, null);
        await Post(world, -80, 333, "claude-1", "claude-1", null, 1);
        await world.Preview(-70, null, "NEW", "p29 beta PR #922");
        Assert.Null(await OutputOf(world, 311));
        Assert.DoesNotContain("NEW", (await world.See()).Text(17));
    }

    [Theory]
    [InlineData("feature/alpha")]
    [InlineData("main")]
    [InlineData("codex-1")]
    public async Task K08_Thread5_AStopIsOfTheSlotThatItsBranchMeantBefore(string branch)
    {
        using var world = Desk(-130);
        await world.Preview(-120, 311, Header("alpha", 17, 311, 917));
        await Post(world, -90, 311, branch, null, 1, 0);
        Assert.Equal(311, Assert.Single((await world.See(-80)).Lanes).Report.TaskId);
        await Post(world, -60, null, branch, null, 0, 0);
        var view = await world.See(-55);
        Assert.Empty(view.Lanes);
        Assert.Empty(view.Rows(17));
        Assert.Empty(view.Boards[17].LiveStrip);
    }

    // ---- Stops, leases and the order of what has one time

    [Theory]
    [InlineData(null, false, true)]
    [InlineData(-90.0, false, true)]
    [InlineData(-10.0, false, false)]
    [InlineData(-90.0, true, false)]
    public void K09_ALeaseFromBeforeAStopDoesNotKeepTheOutput(double? renewed, bool restarted, bool ended)
    {
        var report = Report37("slot-A", "alpha", 311, 917, -60);
        var beat = restarted
            ? new FleetSlotBeat("slot-A", 311, At(-10)) { Stops = [new(At(-20))] }
            : new FleetSlotBeat("slot-A", null, At(-20)) { Stops = [new(At(-20))] };
        var view = See37(Pc37 with { Lanes = [new("slot-A", "working")], InventoryAt = At(-70), SlotBeats = [beat] }, [report],
            renewed is double at ? [Lease37("slot-A", 311, -100) with { HeartbeatAt = At(at) }] : []);
        Assert.Equal(ended ? 0 : 1, view.Rows.Length);
        Assert.Equal(ended ? 0 : 1, view.Lanes.Count);
        Assert.Equal(ended ? 0 : 1, view.Board.LiveStrip.Count);
        Assert.Equal(ended ? 0 : 1, view.Board.WorkingCount);
        // The lease still reserves the card.
        if (ended && renewed is not null)
            Assert.Contains(view.Board.Columns.SelectMany(c => c.Tiles), t => t.TaskId == 311 && t.NeedsYou);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task K09_AStopCountsForAsLongAsTheLeaseLasts(bool restarted)
    {
        using var world = Desk(-2000);
        await world.Beat(-1900, 311);
        await world.Beat(-1500, null, codex: 0, status: "idle");
        if (restarted) await world.Beat(-1400, 311);
        await world.Beat(-20, 312, "codex-2");
        await using (var db = world.Factory.CreateDbContext())
        {
            db.Add(new FleetTaskLease { TaskId = 311, MachineId = "pc:Desk", LaneId = "codex-1", Provider = "Codex", TtlSeconds = 3600, AcquiredAt = At(-1950), HeartbeatAt = At(-1950), ExpiresAt = At(1650) });
            await db.SaveChangesAsync();
        }
        var view = await world.See();
        Assert.Equal(restarted, view.Boards[17].LiveStrip.Any(b => b.TaskId == 311));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task K10_ArrivalDecidesWhichOfOneTimeCameLast(bool sibling)
    {
        using var world = Desk(-120, new("codex-1", "working"), new("codex-2", "working"));
        await world.Preview(-90, 311, Header("alpha", 17, 311, 917) + "\nOLD");
        await world.Beat(-90, 322);
        if (sibling) await world.Beat(-85, 333, "codex-2");
        var view = await world.See();
        Assert.Equal(322, Assert.Single(view.Rows(29), r => r.SlotId == "codex-1").TaskId);
        Assert.Empty(view.Rows(17));
        Assert.DoesNotContain("OLD", view.Text(17));
        Assert.DoesNotContain(view.Lanes, l => l.Report.TaskId == 311);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task K10_AStartAfterAStopOfTheSameTimeRuns(bool startsLast)
    {
        using var world = Desk(-120, new("codex-1", "working"), new("codex-2", "working"));
        await world.Beat(-100, 311);
        if (!startsLast) await world.Beat(-80, 322);
        await world.Beat(-80, null, codex: 0, status: "idle");
        if (startsLast) await world.Beat(-80, 322);
        await world.Beat(-70, 333, "codex-2");
        var beats = await new FleetHeartbeatStore(world.Factory, world.Clock, new FleetWorkerOptions()).SlotBeatsAsync(default);
        Assert.Equal(!startsLast, beats["Desk"].Single(b => b.LaneName == "codex-1").Stopped);
        Assert.Equal(startsLast, (await world.See()).Lanes.Any(l => l.Report.TaskId == 322));
    }

    // ---- What the stored history keeps

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task K11_PruningLosesNoDeliveryOrder(bool delayed)
    {
        using var world = Desk();
        await world.Preview(-2500, 311, "sent");
        if (!delayed) await world.Preview(-2400, 322, "crossing");
        await world.Beat(-2350, 311);
        await world.Beat(-2300, 333, "codex-2");
        await world.Preview(-2200, null, "parked");
        await world.Preview(0, null, "prunes", slot: "codex-3");
        if (delayed) await world.Preview(-2400, 322, "crossing", arrives: 5);
        Assert.Equal(("parked", null), (await OutputOf(world, 311), await OutputOf(world, 322)));
    }

    [Theory]
    [InlineData(-60)]
    [InlineData(-59)]
    public async Task K12_SpellingsOfOneCaptureTimeKeepTheCardOfTheLaterWrite(double second)
    {
        using var world = new World();
        await using var db = world.Factory.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync("DROP TABLE FleetWorkPreviews");
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE FleetWorkPreviews (
                Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT, MachineId TEXT NOT NULL, LaneId TEXT NOT NULL, TaskId INTEGER NULL,
                TaskIdSent INTEGER NOT NULL DEFAULT 0, TaskIdAt TEXT NULL, Kind TEXT NOT NULL, SummaryText TEXT NULL, TerminalTail TEXT NULL,
                DiffSummary TEXT NULL, ContentType TEXT NULL, ImageBytes BLOB NULL, CapturedAt TEXT NOT NULL, UpdatedAt TEXT NOT NULL)
            """);
        foreach (var (lane, card, text, at, arrived) in new[] { ("codex-1", 311, "old", -60.0, -60.0), ("CODEX-1", 322, "new", second, -57.0) })
            await db.Database.ExecuteSqlRawAsync("""
                INSERT INTO FleetWorkPreviews (MachineId, LaneId, TaskId, TaskIdSent, TaskIdAt, Kind, TerminalTail, CapturedAt, UpdatedAt)
                VALUES ('pc:Desk', {0}, {1}, 1, {2}, 'terminal', {3}, {2}, {4})
                """, lane, card, At(at), text, At(arrived));
        db.Add(new FleetSlotEvent { Kind = FleetSlotEventKinds.Preview, MachineId = "pc:Desk", LaneId = "codex-1", TaskId = 311, TaskIdSent = true, At = At(-60), ReportedAt = At(-60), ReceivedAt = At(-60) });
        await db.SaveChangesAsync();
        FleetWorkPreviewSchema.EnsureSchema(db);
        Assert.Equal((null, "new"), (await OutputOf(world, 311), await OutputOf(world, 322)));
        Assert.Equal([311, 322], (await db.FleetSlotEvents.Where(v => v.TaskId != null).Select(v => v.TaskId!.Value).ToListAsync()).Order());
    }

    [Theory]
    [InlineData(-100)]
    [InlineData(-99)]
    public async Task K12_ASiblingWriteLeavesTheImageOfOneTimeAlone(double at)
    {
        using var world = Desk();
        await world.Preview(-100, null, "plain");
        var image = await world.Preview(at, null, Header("alpha", 29, 322, 922), arrives: at + 1, image: Png);
        await world.Preview(-90, null, "other lane", slot: "codex-2");
        Assert.Equal(image.Revision, (await world.Stored()).Revision);
        Assert.NotNull(await world.Store.GetImageAsync("pc:Desk/codex-1", image.Revision));
        await using var db = world.Factory.CreateDbContext();
        Assert.Equal([false, true], await db.FleetSlotEvents.Where(v => v.LaneId == "codex-1").OrderBy(v => v.Id).Select(v => v.HeaderSent).ToListAsync());
    }

    [Fact]
    public async Task K13_AStartRepairsWhatAnEarlierVersionStoredForAQuietMachine()
    {
        using var world = Desk();
        await world.Preview(-55, 311, "old", arrives: -100);
        await world.Beat(-100, 322);
        await world.Preview(-60, null, "marker PR #922");
        await using var db = world.Factory.CreateDbContext();
        // The earlier version gave this output to the card before, and nothing on the machine has been written since.
        await db.FleetWorkPreviews.ExecuteUpdateAsync(u => u.SetProperty(p => p.TaskId, 311).SetProperty(p => p.TaskIdAt, At(-100)).SetProperty(p => p.HolderTaskId, (int?)null).SetProperty(p => p.HolderAt, (DateTime?)null));
        Assert.Equal("marker PR #922", await OutputOf(world, 311));
        for (var start = 0; start < 2; start++)
        {
            FleetWorkPreviewSchema.EnsureSchema(db);
            Assert.Equal((null, "marker PR #922"), (await OutputOf(world, 311), await OutputOf(world, 322)));
            Assert.Equal([(17, 311), (29, 322)], (await db.ActivityEvents.AsNoTracking().Where(e => e.Actor == "fleet-startup").ToListAsync()).Select(e => (e.ProjectId, e.TaskId!.Value)).Order());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task K14_EveryReaderResolvesAnInferredClaimAlike(bool cardless)
    {
        using var world = Desk();
        await world.Preview(-150, cardless ? null : 311, Header("alpha", 17, cardless ? null : 311, 917));
        await world.Claim(-60, 322);
        await world.Preview(-30, null, "marker");
        Assert.Equal(("marker", 322), (await OutputOf(world, 322), Assert.Single((await world.See(-25)).Rows(29)).TaskId));
        var claimed = (await world.Stored()).Revision;

        // With a VM of the same name the claim can mean either, so what the lane itself said counts.
        var machines = new FleetAssignmentStore(world.Factory);
        foreach (var id in new[] { "pc:Desk", "vm:Desk" }) await machines.HeartbeatAsync(new(id, "Desk"));
        await world.Preview(-20, null, "marker");
        var (stored, view) = (await world.Stored(), await world.See());
        Assert.Equal((cardless ? null : "marker", null), (await OutputOf(world, 311), await OutputOf(world, 322)));
        Assert.StartsWith(cardless ? "0-" : "311-", stored.Revision);
        Assert.NotEqual(claimed, stored.Revision);
        Assert.Equal((cardless ? null : 311), Assert.Single(view.Rows(17)).TaskId);
        Assert.Equal(17, Assert.Single(view.Lanes).ProjectId);
        Assert.Empty(view.Rows(29));
    }

    // ---- Which worker is which

    [Theory]
    [InlineData("feature/same", false)]
    [InlineData("feature/same", true)]
    [InlineData("main", false)]
    [InlineData("main", true)]
    [InlineData("topic", false)]
    [InlineData("topic", true)]
    public void K01_Thread1_ABranchThatTwoWorkersShareIsNoLane(string branch, bool inventoried)
    {
        var late = Report37("slot-A", "alpha", 311, 7, -200) with { LaneName = "alpha", LaneNameSince = At(-400) };
        late = late with { TerminalTail = late.TerminalTail!.Replace("codex", "grok").Replace("fix/alpha", branch) };
        var machine = Pc37 with { WorktreeBranch = branch, CurrentCardId = 311, EngineStatus = "Codex beta marker PR #922", CodexRuns = 1 };
        var view = See37(inventoried ? machine with { Lanes = [new("slot-B", "working")], InventoryAt = At(-5) } : machine, [late]);
        var worker = inventoried ? "slot-B" : "codex-1";
        view.Shows(("slot-A", 311, 7), (worker, 311, 922));
        Assert.Equal((worker, 311), (Assert.Single(view.Board.LiveStrip).LaneId, view.Board.LiveStrip[0].TaskId));
    }

    [Theory]
    [InlineData("runner")]
    [InlineData("independent")]
    public void K02_Thread2_AMovedLaneLeavesWithItsOldLease(string third)
    {
        FleetWorkPreviewView Named(string slot, string name, int card, int pull, double at, double since) => Report37(slot, name, card, pull, at) with { LaneName = name, LaneNameSince = At(since) };
        var view = See37(Pc37 with { Lanes = [new("slot-B", "working"), new("slot-C", "working")], InventoryAt = At(-5) },
            [Named("slot-A", "runner", 311, 7, -210, -290), Named("slot-B", "runner", 311, 7, -60, -100), Named("slot-C", third, 322, 8, -10, -400)],
            [Lease37("slot-A", 311, -310) with { HeartbeatAt = At(-200) }]);
        view.Shows(("slot-B", 311, 7), ("slot-C", 322, 8));
        Assert.Equal(["slot-B", "slot-C"], view.Board.LiveStrip.Select(b => b.LaneId).Order());
        Assert.Equal((view.Board.WorkingHere.Count, view.Board.WorkingHere.Count), (view.Board.WorkingCount, view.Board.AgentCount));
        Assert.Equal((2, 2), (view.Board.WorkingCount, view.Board.AgentCount));
        Assert.DoesNotContain(view.Board.Columns.SelectMany(c => c.Tiles), t => t.ChipLabel?.Contains("slot-A") == true);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void K02_Thread2_AnOldSlotThatRunsAgainIsAWorker(bool stopped)
    {
        FleetWorkPreviewView Runner(string slot, double at, double since) => Report37(slot, "runner", 311, 7, at) with { LaneName = "runner", LaneNameSince = At(since) };
        var view = See37(Pc37 with
        {
            Lanes = [new("slot-A", "working", "A on PR #111"), new("slot-B", "idle")], InventoryAt = At(-5),
            SlotBeats = stopped ? [new("slot-B", null, At(-30)) { Stops = [new(At(-30))] }] : []
        }, [Runner("slot-A", -120, -150), Runner("slot-B", -55, -60)]);
        Assert.Contains(view.Rows, r => (r.SlotId, r.TaskId, r.PullNumber) == ("slot-A", null, 111));
        Assert.Contains(view.Lanes, l => (l.Report.SlotId, l.Report.PullNumber) == ("slot-A", 111));
        Assert.Contains(view.Board.LiveStrip, b => b.LaneId == "slot-A");
        Assert.Equal(!stopped, view.Rows.Any(r => r.SlotId == "slot-B"));
    }

    // ---- Links

    [Theory]
    [InlineData(-120, false)]
    [InlineData(-240, false)]
    [InlineData(-120, true)]
    [InlineData(-240, true)]
    public void K03_Thread3_TheLanesOwnRepositoryBeatsAnOlderInventory(double at, bool structured)
    {
        var report = Report37("slot-A", "alpha", 311, 7, at, LaneRepo) with { CardSince = At(-500), TaskIdSent = true, TaskIdAt = At(at) };
        if (!structured) report = report with { SummaryText = "working on PR #7", TerminalTail = "own: " + LaneRepo };
        var view = See37(Pc37 with { Lanes = [new("slot-A", "working", OtherRepo)], InventoryAt = At(-350) }, [report], [Lease37("slot-A", 311, -500)],
            new() { [311] = [new(OtherRepo, "PR #7", "open", null)] });
        Assert.Equal((LaneRepo, LaneRepo), (Assert.Single(view.Rows).PullUrl, Assert.Single(view.Lanes).Report.PullUrl));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void K03_Thread3_ANumberInOneTextAndTheAddressInAnotherAreOnePull(bool inventoried)
    {
        var report = Report37("slot-A", "x", 311, 7, -20) with { TaskIdSent = true, TaskIdAt = At(-20), SummaryText = "working on PR #7", TerminalTail = "actual repository " + LaneRepo };
        var view = See37(inventoried ? Pc37 with { Lanes = [new("slot-A", "working", OtherRepo)], InventoryAt = Now } : Pc37, [report], links: new() { [311] = [new(OtherRepo, "PR #7", "open", null)] });
        Assert.Equal((LaneRepo, LaneRepo), (Assert.Single(view.Rows).PullUrl, Assert.Single(view.Lanes).Report.PullUrl));
    }

    [Theory]
    [InlineData("https://evil.example/acme/lane/pull/7", false)]
    [InlineData("https://github.com.evil.example/acme/lane/pull/7", false)]
    [InlineData("https://github.com@evil.example/acme/lane/pull/7", false)]
    [InlineData("https://evil.example/?x=https://github.com/acme/lane/pull/7", false)]
    [InlineData("http://github.com/acme/lane/pull/7", false)]
    [InlineData("https://github.com/acme/lane/pull/7", true)]
    [InlineData("https://github.com/acme/lane/pull/7/files", true)]
    public void K22_APullLabelOnlyOpensGitHub(string address, bool links)
    {
        foreach (var report in new[]
        {
            Report37("slot-A", "alpha", 311, 7, -20, address),
            Report37("slot-A", "alpha", 311, 7, -20) with { SummaryText = "PR #7", TerminalTail = "see " + address },
            Report37("slot-A", "alpha", 311, 7, -240, address)
        })
        {
            var view = See37(Pc37, [report], [Lease37("slot-A", 311, -500)]);
            foreach (var url in view.Rows.Select(r => r.PullUrl).Concat(view.Lanes.Select(l => l.Report.PullUrl)))
                Assert.True(url is null || url == LaneRepo && (links || address.Contains("?x=")), $"{address} gave {url}");
            if (links) Assert.Equal(LaneRepo, Assert.Single(view.Rows).PullUrl);
        }
    }

    [Theory]
    [InlineData(LaneRepo + "#discussion-1", true)]
    [InlineData(LaneRepo + "/files", true)]
    [InlineData(OtherRepo, false)]
    public void K27_TwoAddressesOfOnePullAreOneLink(string second, bool links)
    {
        var view = See37(Pc37, [Report37("slot-A", "alpha", 311, 7, -30)],
            links: new() { [311] = [new(LaneRepo, "PR #7", "open", null), new(second, "PR #7", "open", null)] });
        Assert.Equal(links ? LaneRepo : null, Assert.Single(view.Rows).PullUrl);
    }

    [Theory]
    [InlineData(-20)]
    [InlineData(-179)]
    [InlineData(-181)]
    [InlineData(-240)]
    [InlineData(-599)]
    public void K30_Thread4_AFirstLineWithoutACardStaysWithoutOne(double at)
    {
        var view = See37(Pc37, [Report37("slot-A", "alpha", null, 917, at)], [Lease37("slot-A", 322, -610) with { HeartbeatAt = At(-1) }]);
        view.Shows(("slot-A", null, 917));
        Assert.False(Assert.Single(view.Rows).CardUnknown);
    }

    // ---- The record of a change, repairs and cost

    [Fact]
    public async Task K23_AMoveBetweenProjectsIsInTheHistoryOfBoth()
    {
        using var world = Desk();
        await world.Preview(-120, 311, "A");
        await world.Preview(-100, null, "secret output");
        await world.Preview(-110, 322, "B", arrives: -90);
        await using var db = world.Factory.CreateDbContext();
        foreach (var (project, card, other) in new[] { (17, 311, 322), (29, 322, 311) })
        {
            var entry = Assert.Single((await ActivityLogReader.ReadAsync(db, project, card)).Items);
            Assert.Contains("#" + other, entry.Message);
            Assert.DoesNotContain("secret", entry.BeforeJson + entry.AfterJson + entry.Message);
            Assert.Empty((await ActivityLogReader.ReadAsync(db, project, other)).Items);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task K24_AClearThatOnlyAFirstLineGaveIsRepairedToo(bool sent)
    {
        using var world = Desk();
        await world.Preview(-120, null, Header("alpha", 17, null, 917), sent: sent);
        await world.Preview(-80, null, "clipped continuation");
        await using var db = world.Factory.CreateDbContext();
        await db.FleetWorkPreviews.ExecuteUpdateAsync(u => u.SetProperty(p => p.TaskIdCleared, false));
        FleetWorkPreviewSchema.EnsureSchema(db);
        Assert.True((await world.Stored()).CardCleared);
    }

    [Fact]
    public async Task K25_AWriteReadsNoImageOfAnotherSlot()
    {
        using var world = new World();
        await using (var db = world.Factory.CreateDbContext())
        {
            for (var n = 0; n < 32; n++)
                db.Add(new FleetWorkPreview { MachineId = "pc:Desk", LaneId = "slot-" + n, CapturedAt = At(-60), UpdatedAt = At(-60), Kind = "terminal", TerminalTail = "x", ContentType = "image/png", ImageBytes = new byte[FleetWorkPreviewStore.MaxImageBytes] });
            await db.SaveChangesAsync();
        }
        await world.Preview(-10, null, "warm", slot: "fresh");
        var (thread, before) = (Environment.CurrentManagedThreadId, GC.GetAllocatedBytesForCurrentThread());
        await world.Preview(0, null, "same", slot: "fresh");
        var used = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(thread, Environment.CurrentManagedThreadId);
        // The images alone are 8 MiB.
        Assert.InRange(used, 1, 4L << 20);
        Assert.Equal(FleetWorkPreviewStore.MaxImageBytes, (await world.Store.GetImageAsync("pc:Desk/slot-1"))!.Value.Bytes.Length);
        // A write without an image takes the slot's own away.
        Assert.False((await world.Preview(1, null, "text", slot: "slot-1")).HasImage);
        Assert.Null(await world.Store.GetImageAsync("pc:Desk/slot-1"));
    }

    [Fact]
    public async Task K26_PruningAfterAPauseStaysCheap()
    {
        using var world = new World();
        await using (var db = world.Factory.CreateDbContext())
        {
            for (var n = 0; n < 24; n++)
            {
                for (var j = 0; j < 20; j++)
                {
                    var at = At(-2600 + j * 28);
                    db.Add(new FleetSlotEvent { Kind = FleetSlotEventKinds.Preview, MachineId = "pc:Desk", LaneId = "slot-" + n, At = at, ReportedAt = at, ReceivedAt = at, LaneName = "runner", HeaderSent = true, HeaderTaskId = 311 });
                    db.Add(new FleetSlotEvent { Kind = FleetSlotEventKinds.Heartbeat, MachineId = "pc:Desk", LaneId = "runner", At = at.AddSeconds(2), ReportedAt = at.AddSeconds(2), ReceivedAt = at.AddSeconds(2), TaskId = 311 });
                }
                db.Add(new FleetWorkPreview { MachineId = "pc:Desk", LaneId = "slot-" + n, CapturedAt = At(-2068), UpdatedAt = At(-2068), Kind = "terminal", TerminalTail = "sample" });
            }
            await db.SaveChangesAsync();
        }
        var (thread, before) = (Environment.CurrentManagedThreadId, GC.GetAllocatedBytesForCurrentThread());
        await world.Preview(0, null, "next", slot: "slot-0");
        var used = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(thread, Environment.CurrentManagedThreadId);
        Assert.InRange(used, 1, 45L << 20);
        await using var after = world.Factory.CreateDbContext();
        Assert.InRange(await after.FleetSlotEvents.CountAsync(), 1, 100);
    }

    // ---- What a failed assignment takes back

    /// <summary>The assignment service as the server wires it. A link that cannot be saved fails it after the claim.</summary>
    private sealed class Assigning : IDisposable
    {
        public const string Lane = "Desk · Codex · ";
        public SqliteFileTestFactory Factory { get; }
        public TestClock Clock { get; } = new() { Time = At(0) };
        public Wiring Services { get; } = new();
        public FleetLeaseStore Leases { get; }
        public TaskService Tasks { get; }
        public FleetAssignService Service { get; }
        public FleetAssignmentStore Machines { get; }
        private readonly LinkThatFails links;

        public Assigning(SqliteFileTestFactory? factory = null)
        {
            Factory = factory ?? new();
            using (var db = Factory.CreateDbContext())
            {
                db.Add(new Feature
                {
                    Name = "B", Project = new Project { Id = 29, Name = "TwentyNine", ReadinessPolicy = ReadinessPolicy.Off, FleetQueueOnly = false },
                    Tasks = [new TaskItem { Id = 322, Name = "Card 322", Status = WorkStatus.Todo, CreatedAt = At(-9000), UpdatedAt = At(-9000) }]
                });
                db.SaveChanges();
            }
            Machines = new(Factory);
            var beats = new FleetHeartbeatStore(Factory, Clock, new FleetWorkerOptions());
            Tasks = new(Factory, clock: () => Clock.Time);
            Services.Queue = new(Factory, Clock, Machines, beats, Services);
            Services.Events = new(Factory, Clock, Tasks);
            Leases = new(Factory, Clock, Machines, Services);
            var proxy = DispatchProxy.Create<ITaskResourceService, LinkThatFails>();
            links = (LinkThatFails)(object)proxy;
            Service = new(Factory, Tasks, proxy, Leases, Machines, beats, Clock, Services);
        }

        public FleetAssignService With(ITaskService tasks, ITaskResourceService links) =>
            new(Factory, tasks, links, Leases, Machines, new(Factory, Clock, new()), Clock, Services);

        public async Task<Assigning> On(string machine = "pc:Desk")
        {
            await Machines.HeartbeatAsync(new(machine, "Desk"));
            await Machines.UpsertAsync(new(machine, 29, 3, 1, ["Codex"], true));
            return this;
        }

        public Task<FleetAssignResult> Assign(double at, string slot = "slot-A", string mode = "assign", string machine = "pc:Desk", string? link = null)
        {
            Clock.Time = At(at);
            return Service.ExecuteAsync(new(322, machine, "codex", slot, "test", mode, link, null));
        }

        /// <summary>An assignment that fails when it saves its link, after <paramref name="meanwhile"/> has happened.</summary>
        public async Task Fails(double at, string slot = "slot-A", string mode = "assign", Func<Task>? meanwhile = null)
        {
            links.Meanwhile = meanwhile;
            await Assert.ThrowsAsync<IOException>(() => Assign(at, slot, mode, link: LaneRepo));
        }

        public async Task Dispatched(int? lease, double at)
        {
            await using var db = Factory.CreateDbContext();
            db.Add(new FleetWorkQueueItem
            {
                TaskId = 322, ProjectId = 29, Position = 4, QueuedBy = "owner", Status = FleetWorkQueueStatuses.Dispatched, PreviousStatus = (int)WorkStatus.Todo,
                DispatchedMachineId = "pc:Desk", DispatchedLaneId = "slot-A", DispatchedLeaseId = lease, DispatchedAt = At(at)
            });
            await db.SaveChangesAsync();
        }

        public async Task<TaskItem> Card()
        {
            await using var db = Factory.CreateDbContext();
            return await db.Tasks.AsNoTracking().SingleAsync();
        }

        public async Task<FleetTaskLease?> Lease()
        {
            await using var db = Factory.CreateDbContext();
            return await db.FleetTaskLeases.AsNoTracking().SingleOrDefaultAsync();
        }

        public async Task<FleetWorkQueueItem> Item()
        {
            await using var db = Factory.CreateDbContext();
            return await db.FleetWorkQueueItems.AsNoTracking().SingleAsync();
        }

        public async Task<string[]> Ended()
        {
            await using var db = Factory.CreateDbContext();
            return await db.FleetTaskLeaseHistories.OrderBy(h => h.Id).Select(h => h.LaneId + " " + h.EndReason).ToArrayAsync();
        }

        public async Task Execute(string sql)
        {
            await using var db = Factory.CreateDbContext();
            await db.Database.ExecuteSqlRawAsync(sql);
        }

        public void Dispose() => Factory.Dispose();

        public sealed class Wiring : IServiceProvider
        {
            public FleetWorkQueueStore? Queue { get; set; }
            public FleetCardEventStore? Events { get; set; }
            public object? GetService(Type type) => type == typeof(FleetWorkQueueStore) ? Queue : type == typeof(FleetCardEventStore) ? Events : null;
        }
    }

    public class LinkThatFails : DispatchProxy
    {
        public Func<Task>? Meanwhile { get; set; }

        protected override object? Invoke(MethodInfo? method, object?[]? args) =>
            method?.Name == nameof(ITaskResourceService.AddLinkAsync) ? Fail() : throw new NotSupportedException();

        private async Task<TaskAttachment> Fail()
        {
            if (Meanwhile is { } then) await then();
            throw new IOException("no links");
        }
    }

    [Theory]
    [InlineData("vm:Desk", "Desk · Codex · slot-A", "vm:Desk", true)]
    [InlineData("vm:Desk", "vm:Desk · Codex · slot-A", "vm:Desk", true)]
    [InlineData("pc:Desk", "Desk · Codex · slot-A", "pc:Desk", true)]
    [InlineData("pc:Desk", "Desk · Codex · slot-A", "vm:Desk", false)]
    public async Task K15_AVmKeepsTheClaimThatItMadeUnderItsEarlierName(string holder, string claimedBy, string assigned, bool kept)
    {
        using var world = await (await new Assigning().On("pc:Desk")).On("vm:Desk");
        var lease = await world.Leases.AcquireAsync(322, new(holder, "slot-A", "Codex", 900));
        await world.Tasks.AssignAsync(322, claimedBy, "owner", claim: true);
        // The first time its lease is still in force. The second time that has expired and the claim has not.
        foreach (var (at, inForce) in new[] { (15.0, true), (700.0, false) })
        {
            if (kept) await world.Assign(at, machine: assigned);
            else await Assert.ThrowsAnyAsync<Exception>(() => world.Assign(at, machine: assigned));
            Assert.Equal((claimedBy, holder), ((await world.Card()).ClaimedBy, (await world.Lease())!.MachineId));
            Assert.Equal(inForce || !kept, (await world.Lease())!.Id == lease.Id);
        }
    }

    [Fact]
    public async Task K16_AFailedMovePutsBackTheLeaseWithItsLastRenewal()
    {
        var hook = new BeforeTheLease();
        using var factory = new SqliteFileTestFactory(hook);
        var (assign, leases, clock) = await AssignerThatFails(factory);
        var first = await assign.ExecuteAsync(Assign322("codex-1"));
        clock.Time = At(-40);
        // The lane renews its lease after the assignment has read it.
        hook.Then = async () => await leases.HeartbeatAsync(322, new("pc:Desk", "codex-1", TtlSeconds: 450));
        await Assert.ThrowsAnyAsync<Exception>(() => assign.ExecuteAsync(Assign322("codex-2", "reassign", fails: true)));
        Assert.Null(hook.Then);
        await using var db = factory.CreateDbContext();
        var lease = await db.FleetTaskLeases.AsNoTracking().SingleAsync();
        Assert.Equal((first.LeaseId, "codex-1", At(-80), At(-40), At(410), 450), (lease.Id, lease.LaneId, lease.AcquiredAt, lease.HeartbeatAt, lease.ExpiresAt, lease.TtlSeconds));
        Assert.Equal(["codex-2 rolledBack"], await db.FleetTaskLeaseHistories.Select(h => h.LaneId + " " + h.EndReason).ToListAsync());
    }

    [Theory]
    [InlineData("assign", false)]
    [InlineData("reassign", false)]
    [InlineData("reassign", true)]
    public async Task K17_AFailureAfterAnyWriteLeavesNoHalfAssignment(string mode, bool claimStays)
    {
        using var world = await new Assigning().On();
        var move = mode == "reassign";
        if (move) await world.Dispatched((await world.Assign(0)).LeaseId, 0);
        // The milestone of the claim cannot be written, or the outgoing claim cannot be cleared.
        await world.Execute(claimStays
            ? "CREATE TRIGGER no_clear BEFORE UPDATE OF ClaimedBy ON Tasks WHEN OLD.ClaimedBy IS NOT NULL AND NEW.ClaimedBy IS NULL BEGIN SELECT RAISE(ABORT, 'no'); END"
            : "CREATE TRIGGER no_events BEFORE INSERT ON FleetCardEvents BEGIN SELECT RAISE(ABORT, 'no'); END");
        if (claimStays) await Assert.ThrowsAnyAsync<Exception>(() => world.Assign(15, "slot-B", mode));
        else await world.Fails(15, move ? "slot-B" : "slot-A", mode);
        var (card, lease) = (await world.Card(), await world.Lease());
        Assert.Equal(move ? "slot-A" : null, lease?.LaneId);
        Assert.Equal(move ? Assigning.Lane + "slot-A" : null, card.ClaimedBy);
        if (move) Assert.Equal(("dispatched", "slot-A", lease!.Id, 4), ((await world.Item()).Status, (await world.Item()).DispatchedLaneId, (await world.Item()).DispatchedLeaseId!.Value, (await world.Item()).Position));
        Assert.DoesNotContain(await world.Ended(), e => e.EndsWith("transferred"));

        // A milestone that cannot be written fails no assignment.
        if (!claimStays) Assert.Equal("slot-C", (await world.Assign(30, "slot-C", mode)).LaneId);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task K18_ARenewalOfTheSameTimeIsStillAnothersWrite(double later)
    {
        using var world = await new Assigning().On();
        await world.Fails(15, meanwhile: async () =>
        {
            world.Clock.Time = At(15).AddMilliseconds(later);
            await world.Leases.HeartbeatAsync(322, new("pc:Desk", "slot-A", "Claude"));
        });
        Assert.Equal(("slot-A", "Claude"), ((await world.Lease())!.LaneId, (await world.Lease())!.Provider));
        // The lane is at work under that lease, so the card stays its own.
        Assert.Equal(Assigning.Lane + "slot-A", (await world.Card()).ClaimedBy);
        Assert.Empty(await world.Ended());
    }

    [Fact]
    public async Task K18_ALeaseTakenAgainInTheSameInstantIsNotUndone()
    {
        using var world = await new Assigning().On();
        await world.Fails(15, meanwhile: async () =>
        {
            await world.Leases.ReleaseAsync(322, new("pc:Desk", "slot-A"));
            await world.Leases.AcquireAsync(322, new("pc:Desk", "slot-A", "Codex"));
        });
        Assert.Equal("slot-A", (await world.Lease())?.LaneId);
        Assert.Equal(["slot-A released"], await world.Ended());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task K19_ADispatchIsOnlyPutBackWithItsLease(bool taken)
    {
        using var world = await new Assigning().On();
        await world.Dispatched((await world.Assign(0)).LeaseId, 0);
        await world.Fails(15, meanwhile: async () =>
        {
            world.Clock.Time = At(39);
            await world.Leases.ReleaseAsync(322, new("pc:Desk", "slot-A", Reason: "aborted"));
            if (!taken) return;
            var next = await world.Leases.AcquireAsync(322, new("pc:Desk", "slot-C", "Codex"));
            await world.Services.Queue!.MarkDispatchedAsync(322, "pc:Desk", "slot-C", next.Id);
        });
        var item = await world.Item();
        Assert.Equal(taken ? ("dispatched", "slot-C") : ("queued", null), (item.Status, item.DispatchedLaneId));
        Assert.Equal(taken ? "slot-C" : null, (await world.Lease())?.LaneId);
        Assert.Null((await world.Card()).ClaimedBy);
        Assert.Equal(["slot-A released"], await world.Ended());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task K20_AFailedMoveLeavesACardAloneThatWentOn(bool finished)
    {
        using var world = await new Assigning().On();
        await world.Dispatched((await world.Assign(0)).LeaseId, 0);
        await world.Fails(15, "slot-B", "reassign", async () =>
        {
            world.Clock.Time = At(30);
            await world.Leases.ReleaseAsync(322, new("pc:Desk", "slot-B", Reason: "aborted"));
            world.Clock.Time = At(45);
            var next = await world.Leases.AcquireAsync(322, new("pc:Desk", "slot-C", "Codex"));
            await world.Tasks.AssignAsync(322, Assigning.Lane + "slot-C", "independent", claim: true, startWork: true);
            await world.Services.Queue!.MarkDispatchedAsync(322, "pc:Desk", "slot-C", next.Id);
            if (!finished) return;
            world.Clock.Time = At(60);
            await world.Tasks.ChangeStatusAsync(322, WorkStatus.Done, "independent");
            await world.Leases.ReleaseAsync(322, new("pc:Desk", "slot-C", Advance: true));
        });
        var (card, item, lease) = (await world.Card(), await world.Item(), await world.Lease());
        Assert.Equal(finished ? (WorkStatus.Done, "done", null) : (WorkStatus.InProgress, "dispatched", "slot-C"), (card.Status, item.Status, lease?.LaneId));
        if (!finished) Assert.Equal((Assigning.Lane + "slot-C", "slot-C"), (card.ClaimedBy, item.DispatchedLaneId));
        Assert.Equal(finished ? ["slot-A transferred", "slot-B released", "slot-C released"] : ["slot-A transferred", "slot-B released"], await world.Ended());
    }

    [Theory]
    [InlineData(65, 65)]
    [InlineData(15, 15)]
    [InlineData(null, 0)]
    public async Task K21_AClaimThatWasRenewedMeanwhileKeepsItsTime(int? renewed, double claimed)
    {
        using var world = await new Assigning().On();
        await world.Assign(0);
        await world.Fails(15, meanwhile: async () =>
        {
            if (renewed is not int at) return;
            world.Clock.Time = At(at);
            await world.Leases.HeartbeatAsync(322, new("pc:Desk", "slot-A", "Codex"));
            await world.Tasks.AssignAsync(322, Assigning.Lane + "slot-A", "independent", claim: true);
        });
        var card = await world.Card();
        Assert.Equal((Assigning.Lane + "slot-A", At(claimed)), (card.ClaimedBy, card.ClaimedAt));
        Assert.Equal(At(claimed), (await world.Lease())!.HeartbeatAt);
    }

    [Theory]
    [InlineData("assign")]
    [InlineData("claim")]
    public async Task K28_AClaimOfAnotherActorAndItsStatusStay(string mode)
    {
        using var world = await new Assigning().On();
        await world.Fails(15, mode: mode, meanwhile: async () =>
        {
            await world.Tasks.ReleaseAsync(322, Assigning.Lane + "slot-A");
            await world.Tasks.AssignAsync(322, "independent", "independent", claim: true, startWork: true);
        });
        var card = await world.Card();
        Assert.Equal(("independent", "independent", At(15), WorkStatus.InProgress), (card.ClaimedBy, card.Assignee, card.ClaimedAt, card.Status));
        Assert.Null(await world.Lease());
    }

    [Theory]
    [InlineData("assign")]
    [InlineData("claim")]
    public async Task K28_WithoutAnotherActorTheCardIsAsBefore(string mode)
    {
        using var world = await new Assigning().On();
        await world.Fails(15, mode: mode);
        var card = await world.Card();
        Assert.Equal((null, null, null, WorkStatus.Todo), (card.ClaimedBy, card.Assignee, card.ClaimedAt, card.Status));
        await using var db = world.Factory.CreateDbContext();
        var last = await db.ActivityEvents.Where(e => e.EntityType == "Task").OrderBy(e => e.Id).LastAsync();
        Assert.Equal((mode == "claim" ? "TaskStatusChanged" : "TaskUpdated", "test"), (last.EventType, last.Actor));
    }

    [Theory]
    [InlineData("slot-A", "assign")]
    [InlineData("slot-B", "reassign")]
    public async Task K29_AFailedAssignmentLeavesTheWorkersOwnLease(string slot, string mode)
    {
        using var world = await new Assigning().On();
        await world.Assign(0);
        var worker = new WorkerLeaseService(world.Factory, world.Tasks, new FleetWorkerOptions(), world.Clock);
        var lease = await worker.AcquireAsync(322, Assigning.Lane + "slot-A", null, default);
        await world.Fails(15, slot, mode);
        Assert.Equal((lease.LeaseExpiresAt, At(0)), ((await world.Card()).LeaseExpiresAt, (await world.Card()).ClaimedAt));
        Assert.NotNull((await worker.HeartbeatAsync(322, Assigning.Lane + "slot-A", null, default)).LeaseExpiresAt);
    }
}
