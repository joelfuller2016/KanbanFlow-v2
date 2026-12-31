using KanbanFlow.Data;
using KanbanFlow.Models;
using KanbanFlow.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace KanbanFlow.Tests;

/// <summary>
/// Cases where a card, its slot, its lane name and the inventory change at different times. Every test goes through the
/// stored evidence and then compares what the boards and the fleet-wide list say. Times are seconds from <see cref="Now"/>.
/// </summary>
public partial class FleetSlotEvidenceTests
{
    private static readonly DateTime Now = new(2026, 12, 30, 13, 22, 0, DateTimeKind.Utc);
    private static readonly int[] Projects = [17, 29];

    private static DateTime At(double seconds) => Now.AddSeconds(seconds);

    private sealed class TestClock : TimeProvider
    {
        public DateTime Time { get; set; } = Now;
        public override DateTimeOffset GetUtcNow() => new(Time);
    }

    /// <summary>One view of the fleet: both boards and the fleet-wide list, built from the same stored evidence.</summary>
    private sealed record View(IReadOnlyDictionary<int, FleetBoardInput> Scoped, IReadOnlyDictionary<int, FleetBoardModel> Boards, IReadOnlyList<FleetPlacedLane> Lanes)
    {
        public FleetLaneRow[] Rows(int project) => [.. Boards[project].LanePcs.SelectMany(pc => pc.Rows)];
        public FleetLaneReport[] Listed(int project) => [.. Lanes.Where(l => l.ProjectId == project).Select(l => l.Report)];
        public string Text(int project) => string.Join("\n", Boards[project].LiveStrip.Select(b => b.Preview)
            .Concat(Boards[project].Columns.SelectMany(c => c.Tiles).SelectMany(t => (t.Previews ?? []).Append(t.Preview)))
            .Select(p => p.TerminalTail + p.SummaryText + p.DiffSummary));

        /// <summary>The one worker is this project's, with this card and pull request, in every view. The other project has none.</summary>
        public void HasOneWorker(int project, int? card, int? pull, string? marker = null)
        {
            var row = Assert.Single(Rows(project));
            Assert.Equal((card, pull), (row.TaskId, row.PullNumber));
            Assert.Equal(card, Assert.Single(Boards[project].LiveStrip).TaskId);
            Assert.Equal(1, Boards[project].RunningLanes());
            var lane = Assert.Single(Lanes);
            Assert.Equal((project, card, pull), (lane.ProjectId, lane.Report.TaskId, lane.Report.PullNumber));
            if (marker is not null) Assert.Contains(marker, Text(project));
            foreach (var other in Projects.Where(p => p != project))
            {
                Assert.Empty(Rows(other));
                Assert.Empty(Boards[other].LiveStrip);
                if (marker is not null) Assert.DoesNotContain(marker, Text(other));
            }
        }
    }

    private sealed class World : IDisposable
    {
        private readonly SqliteFileTestFactory factory = new();
        private readonly FleetHeartbeatStore beats;
        private readonly FleetLiveComposer live;
        public TestClock Clock { get; } = new();
        public FleetWorkPreviewStore Store { get; }
        public SqliteFileTestFactory Factory => factory;

        /// <summary>The computers as the last inventory listed them.</summary>
        public List<TeamMachine> Machines { get; } = [];
        public (string MachineId, int ProjectId)[] Enabled { get; set; } = [];

        public World()
        {
            using var db = factory.CreateDbContext();
            TaskItem Card(int id) => new() { Id = id, Name = "Card " + id, Status = WorkStatus.InProgress, CreatedAt = At(-9000), UpdatedAt = At(-9000) };
            db.Add(new Feature { Name = "A", Project = new Project { Id = 17, Name = "Seventeen" }, Tasks = [Card(311), Card(312)] });
            db.Add(new Feature { Name = "B", Project = new Project { Id = 29, Name = "TwentyNine" }, Tasks = [Card(322), Card(333)] });
            db.SaveChanges();
            var options = new FleetWorkerOptions { AzureVmDiscoveryEnabled = false };
            beats = new(factory, Clock, options);
            Store = new(factory, Clock, new Discovered(Machines));
            live = new(beats, new AzureVmDiscovery(options, NullLogger<AzureVmDiscovery>.Instance), Clock);
        }

        /// <summary>The hub knows the VMs of the inventory from its discovery.</summary>
        private sealed class Discovered(List<TeamMachine> machines) : IDiscoveredVms
        {
            public IReadOnlyCollection<string> Names => [.. machines.Where(m => m.IsVm).Select(m => m.Name)];
        }

        public static TeamMachine Pc(string name, double sampled, params FleetLane[] lanes) =>
            new(name, true) { SampleAt = new(At(sampled)), Lanes = lanes, CodexRuns = 0, ClaudeRuns = 0 };

        public World Has(params TeamMachine[] machines) { Machines.AddRange(machines); return this; }

        /// <param name="sent">True to send taskId, which a card always does. With no card this is the explicit null.</param>
        /// <param name="arrives">When the preview reaches the server, when that is not at its capture.</param>
        public Task<FleetWorkPreviewView> Preview(
            double at, int? card = null, string text = "output", string? summary = null, bool sent = false,
            string slot = "codex-1", string machine = "pc:Desk", double? arrives = null, byte[]? image = null)
        {
            Clock.Time = At(arrives ?? at);
            return Store.UpsertAsync(new(machine, slot, card, image is null ? "terminal" : "screenshot", summary, text, null,
                image is null ? null : "image/png", image, new(At(at)), sent));
        }

        public Task Beat(double at, int? card, string lane = "codex-1", string pc = "Desk", int codex = 1, string? status = null)
        {
            Clock.Time = At(at);
            return beats.RecordAsync(new(pc, null, null, null, 0, codex, lane, card, "test", false, status, null), default);
        }

        public async Task Lease(double at, int card, string slot = "codex-1", string machine = "pc:Desk", double? ended = null)
        {
            await using var db = factory.CreateDbContext();
            if (ended is double end)
                db.Add(new FleetTaskLeaseHistory
                {
                    TaskId = card, MachineId = machine, LaneId = slot, Provider = "Codex", TtlSeconds = 600, AcquiredAt = At(at),
                    HeartbeatAt = At(at), ExpiresAt = At(at + 600), EndedAt = At(end), EndReason = "released"
                });
            else
                db.Add(new FleetTaskLease
                {
                    TaskId = card, MachineId = machine, LaneId = slot, Provider = "Codex", TtlSeconds = 600,
                    AcquiredAt = At(at), HeartbeatAt = Now, ExpiresAt = At(480)
                });
            await db.SaveChangesAsync();
        }

        public async Task Release(double at, int card)
        {
            await using var db = factory.CreateDbContext();
            var lease = await db.FleetTaskLeases.AsNoTracking().SingleAsync(l => l.TaskId == card);
            await db.FleetTaskLeases.Where(l => l.TaskId == card).ExecuteDeleteAsync();
            await Lease((lease.AcquiredAt - Now).TotalSeconds, card, lease.LaneId, lease.MachineId, at);
        }

        public async Task AddCards()
        {
            await using var db = factory.CreateDbContext();
            foreach (var (id, project) in new[] { (313, 17), (334, 29) })
                db.Add(new TaskItem
                {
                    Id = id, Name = "Card " + id, Status = WorkStatus.InProgress, CreatedAt = At(-9000), UpdatedAt = At(-9000),
                    Feature = await db.Features.FirstAsync(f => f.ProjectId == project)
                });
            await db.SaveChangesAsync();
        }

        public async Task Claim(double at, int card, string assignee = "Desk · Codex · codex-1", string? claimedBy = null, double? edited = null)
        {
            await using var db = factory.CreateDbContext();
            await db.Tasks.Where(t => t.Id == card).ExecuteUpdateAsync(s => s.SetProperty(t => t.Assignee, assignee)
                .SetProperty(t => t.ClaimedBy, claimedBy).SetProperty(t => t.ClaimedAt, At(at)).SetProperty(t => t.UpdatedAt, At(edited ?? at)));
        }

        public async Task<FleetWorkPreviewView> Stored(string slot = "codex-1") =>
            Assert.Single(await Store.ListAsync(), p => StationLogic.Same(p.LaneId, slot));

        public async Task<View> See(double at = 0)
        {
            Clock.Time = At(at);
            // Overlaying twice, as the pages can do, must not change the time of the inventory.
            var snapshot = await live.OverlayAsync(await live.OverlayAsync(TeamSnapshot.Empty(17) with { Machines = Machines }, default), default);
            await using var db = factory.CreateDbContext();
            var cards = await db.Tasks.AsNoTracking().Include(t => t.Feature).ToListAsync();
            var leases = (await db.FleetTaskLeases.AsNoTracking().ToListAsync()).Where(l => l.ExpiresAt > Clock.Time)
                .Select(l => FleetLeaseStore.ToView(l, cards.Single(c => c.Id == l.TaskId).Feature.ProjectId)).ToArray();
            var assignments = Enabled.Select((a, i) => new FleetAssignment(i, a.MachineId, a.ProjectId, null, 1, 0, [], true, default, default)).ToArray();
            var scoped = new Dictionary<int, FleetBoardInput>();
            var boards = new Dictionary<int, FleetBoardModel>();
            foreach (var project in Projects)
            {
                var input = await Store.BoardInputAsync(new Project { Id = project, Name = "Project " + project },
                    [.. cards.Where(c => c.Feature.ProjectId == project)], snapshot.Machines, leases, await Store.ListAsync(), assignments);
                boards[project] = FleetBoardComposer.Build(input);
                scoped[project] = FleetLaneReportSet.Apply(input);
            }
            return new(scoped, boards, await Store.PlacedLanesAsync(snapshot.Machines, leases, Enabled));
        }

        public void Dispose() => factory.Dispose();
    }

    private static World Desk(double sampled = -120, params FleetLane[] lanes) =>
        new World().Has(World.Pc("Desk", sampled, lanes.Length > 0 ? lanes : [new("codex-1", "working")]));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task H1_ADelayedCardCountsFromItsCaptureInEitherDeliveryOrder(bool delayed)
    {
        using var world = Desk();
        await world.Preview(-90, 311, "old");
        Func<Task>[] writes = [() => world.Preview(-60, 322, "middle", arrives: -1), () => world.Preview(-15, null, "marker PR #922", arrives: -1)];
        foreach (var write in delayed ? writes.Reverse() : writes) await write();
        var stored = await world.Stored();
        Assert.Equal((322, false, "marker PR #922"), (stored.TaskId, stored.TaskIdSent, stored.TerminalTail));
        Assert.Equal(At(-60), stored.TaskIdAt);
        (await world.See()).HasOneWorker(29, 322, 922, "marker");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task H1_ADelayedClearCountsFromItsCaptureInEitherDeliveryOrder(bool delayed)
    {
        using var world = Desk();
        await world.Preview(-90, 311, "old");
        Func<Task>[] writes = [() => world.Preview(-60, null, "middle", sent: true, arrives: -1), () => world.Preview(-15, null, "marker", arrives: -1)];
        foreach (var write in delayed ? writes.Reverse() : writes) await write();
        var stored = await world.Stored();
        Assert.Equal((null, true, "marker"), (stored.TaskId, stored.CardCleared, stored.TerminalTail));
        var view = await world.See();
        Assert.DoesNotContain("marker", view.Text(17));
        Assert.Null(Assert.Single(view.Lanes).Report.TaskId);
        // Evidence from after the capture does not reach back to it.
        await world.Preview(-10, 322, "late", arrives: 0);
        Assert.Equal("late", (await world.Stored()).TerminalTail);
        await world.Preview(-12, 311, "between", arrives: 0);
        Assert.Equal((322, "late"), ((await world.Stored()).TaskId, (await world.Stored()).TerminalTail));
    }

    [Theory]
    [InlineData("pc:DESK", "CODEX-1")]
    [InlineData("PC:desk", "Codex-1")]
    public async Task H2_ASlotIsTheSameInAnyCase(string machine, string slot)
    {
        using var world = Desk();
        await world.Preview(-20, 311, "marker PR #917");
        await world.Preview(-60, 322, "older", machine: machine, slot: slot, arrives: -1);
        Assert.Equal((311, "marker PR #917"), ((await world.Stored()).TaskId, (await world.Stored()).TerminalTail));
        (await world.See()).HasOneWorker(17, 311, 917, "marker");
        Assert.NotNull(await world.Store.FindForLaneAsync(machine, slot));
        Assert.NotNull(await world.Store.GetAsync(machine + "/" + slot));

        // A lease in another case hands the slot over like any other.
        await world.Lease(-10, 322, slot, machine);
        await world.Preview(-5, null, "next PR #922");
        var stored = await world.Stored();
        Assert.Equal((null, 322), (stored.TaskId, stored.HolderId));
        (await world.See()).HasOneWorker(29, 322, 922, "next");
        // A VM of that name stays a machine of its own.
        await world.Preview(-1, 311, "vm", machine: "vm:" + machine[3..]);
        Assert.Equal(2, (await world.Store.ListAsync()).Count);
    }

    [Fact]
    public async Task H2_CaseVariantsOfAnOlderDatabaseBecomeOneSlot()
    {
        using var world = Desk();
        await using var db = world.Factory.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync("DROP TABLE FleetSlotEvents");
        await db.Database.ExecuteSqlRawAsync("DROP TABLE FleetWorkPreviews");
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE FleetWorkPreviews (
                Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT, MachineId TEXT NOT NULL, LaneId TEXT NOT NULL, TaskId INTEGER NULL,
                TaskIdSent INTEGER NOT NULL DEFAULT 0, TaskIdAt TEXT NULL, Kind TEXT NOT NULL, SummaryText TEXT NULL, TerminalTail TEXT NULL,
                DiffSummary TEXT NULL, ContentType TEXT NULL, ImageBytes BLOB NULL, CapturedAt TEXT NOT NULL, UpdatedAt TEXT NOT NULL)
            """);
        async Task Row(string machine, string slot, int? card, bool sent, double? sentAt, double captured, string text, double? updated = null) =>
            await db.Database.ExecuteSqlRawAsync("""
                INSERT INTO FleetWorkPreviews (MachineId, LaneId, TaskId, TaskIdSent, TaskIdAt, Kind, TerminalTail, CapturedAt, UpdatedAt)
                VALUES ({0}, {1}, {2}, {3}, {4}, 'terminal', {5}, {6}, {7})
                """, machine, slot, card!, sent, sentAt is double at ? At(at) : null!, text, At(captured), At(updated ?? captured));
        await Row("pc:Desk", "codex-1", 311, false, -90, -15, "newest");
        await Row("pc:DESK", "CODEX-1", 322, true, -40, -40, "older");
        await Row("pc:Desk", "codex-2", 333, true, -5, -5, "single");
        // A clock that ran ahead does not make this the newest.
        await Row("vm:Desk", "codex-1", 311, true, 240, 240, "ahead", updated: -80);
        await Row("vm:desk", "codex-1", null, true, -30, -30, "vm");

        FleetWorkPreviewSchema.EnsureSchema(db);
        FleetWorkPreviewSchema.EnsureSchema(db);
        var rows = await world.Store.ListAsync();
        Assert.Equal([("newest", 322), ("single", 333), ("vm", null)], rows.Select(r => (r.TerminalTail, r.TaskId)).Order());
        // From here on the database itself refuses a second spelling.
        await Assert.ThrowsAsync<SqliteException>(() => Row("PC:DESK", "codex-1", null, false, null, 0, "twin"));
        await world.Preview(-10, null, "next", machine: "PC:DESK", slot: "Codex-1");
        Assert.Equal((322, "next"), ((await world.Stored("codex-2")) is not null ? rows.Single(r => r.TerminalTail == "newest").TaskId : null,
            (await world.Store.GetAsync("pc:desk/codex-1"))!.TerminalTail));
        Assert.Equal(322, (await world.Store.GetAsync("pc:desk/codex-1"))!.TaskId);
    }

    [Fact]
    public async Task H3_ASiblingHeartbeatDoesNotHideAHandoff()
    {
        using var world = Desk(-120, new("codex-1", "working"), new("codex-2", "idle"));
        await world.Preview(-90, 311, "old");
        await world.Beat(-60, 322);
        // Even before the next preview, the sibling's heartbeat does not give the slot back to its former card.
        await world.Beat(-40, 312, "codex-2");
        var before = await world.See(-30);
        Assert.DoesNotContain("old", before.Text(17));
        Assert.Equal(322, Assert.Single(before.Rows(29)).TaskId);
        await world.Preview(-15, null, "marker PR #922");
        Assert.Equal((null, 322), ((await world.Stored()).TaskId, (await world.Stored()).HolderId));
        var view = await world.See();
        var row = Assert.Single(view.Rows(29));
        Assert.Equal((322, 922), (row.TaskId, row.PullNumber));
        Assert.Contains("marker", view.Text(29));
        Assert.DoesNotContain("marker", view.Text(17));
        Assert.Equal(312, Assert.Single(view.Rows(17)).TaskId);
        Assert.Equal((322, 922), (Assert.Single(view.Listed(29)).TaskId, view.Listed(29)[0].PullNumber));
    }

    [Fact]
    public async Task H3_AnEndedLeaseStillCountsForItsTime()
    {
        using var world = Desk();
        await world.Preview(-90, 311, "old");
        await world.Lease(-60, 322, ended: -20);
        await world.Preview(-30, null, "marker PR #922", arrives: -5);
        (await world.See()).HasOneWorker(29, 322, 922, "marker");
    }

    [Fact]
    public async Task H3_TheNewestOfOverlappingLeasesHoldsTheSlot()
    {
        using var world = Desk();
        await world.Lease(-100, 311);
        await world.Preview(-90, 311, "old");
        await world.Lease(-60, 322);
        await world.Preview(-15, null, "marker PR #922");
        Assert.Equal((null, 322), ((await world.Stored()).TaskId, (await world.Stored()).HolderId));
        (await world.See()).HasOneWorker(29, 322, 922, "marker");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task H4_ALaneKeepsItsNameWhileItsOutputLeavesItOut(bool plainBetween)
    {
        using var world = Desk(-120, new FleetLane("runner", "working"));
        await world.Preview(-90, 311, "runner | codex | PR #911 | feat/a | card #311", "runner PR #911");
        if (plainBetween) await world.Preview(-75, null, "plain output");
        await world.Beat(-60, 322, "runner");
        await world.Preview(-15, null, "marker PR #922");
        var stored = await world.Stored();
        Assert.Equal((null, 322, "runner"), (stored.TaskId, stored.HolderId, stored.LaneName));
        (await world.See()).HasOneWorker(29, 322, 922, "marker");
    }

    [Fact]
    public async Task H4_ANameFollowsTheLaneToItsNextSlot()
    {
        using var world = Desk(-300, new FleetLane("codex-1", "idle"), new("codex-2", "working"));
        await world.Preview(-200, 311, "output", "runner PR #911");
        await world.Preview(-100, 322, "output", "runner PR #922", slot: "codex-2");
        await world.Beat(-60, 333, "runner");
        await world.Preview(-15, null, "marker", slot: "codex-2");
        await world.Preview(-10, null, "left", slot: "codex-1");
        Assert.Equal(333, (await world.Stored("codex-2")).HolderId);
        Assert.Equal((311, null), ((await world.Stored("codex-1")).TaskId, (await world.Stored("codex-1")).HolderId));
    }

    [Fact]
    public async Task H5_CorrectingAClockThatRanAheadLeavesNoTimeInTheFuture()
    {
        using var world = Desk();
        await world.Preview(240, 311, "ahead", arrives: 0);
        Assert.Equal((At(0), At(0)), ((await world.Stored()).CapturedAt, (await world.Stored()).TaskIdAt));
        // While the clock runs ahead its samples keep their own order.
        await world.Preview(200, 312, "ahead but older", arrives: 1);
        Assert.Equal("ahead", (await world.Stored()).TerminalTail);
        await world.Beat(5, 322);
        await world.Preview(10, null, "marker PR #922");
        (await world.See(12)).HasOneWorker(29, 322, 922, "marker");
    }

    [Fact]
    public async Task H6_AClaimGivesTheSlotsLaterOutputToItsCard()
    {
        using var world = Desk();
        await world.Preview(-90, 311, "old PR #911");
        await world.Claim(-60, 322);
        // Output from before the claim is the previous run's.
        var before = await world.See(-50);
        Assert.DoesNotContain("old", before.Text(17) + before.Text(29));
        Assert.Equal(322, Assert.Single(before.Lanes).Report.TaskId);
        await world.Preview(-15, null, "marker PR #922");
        (await world.See()).HasOneWorker(29, 322, 922, "marker");
        // The claim was seen, so it still counts for that capture after the card moved on.
        await world.Claim(-60, 322, "someone");
        await world.Preview(-10, null, "marker PR #922");
        Assert.Equal(322, (await world.Stored()).HolderId);
    }

    [Fact]
    public async Task H6_AClaimDropsTheOutputOfAnotherCardOfItsProject()
    {
        using var world = Desk();
        await world.Preview(-90, 333, "old PR #911");
        await world.Claim(-60, 322);
        var view = await world.See();
        view.HasOneWorker(29, 322, null);
        Assert.DoesNotContain("old", view.Text(29));
    }

    [Theory]
    [InlineData(322)]
    [InlineData(null)]
    public async Task H7_AStaleFirstLineNeverUndoesTheSentCard(int? card)
    {
        using var world = Desk(-120, new FleetLane("runner", "working"));
        await world.Preview(-5, card, "runner | project 17 | codex | PR #911 | feat/a | card #311", "p29 runner PR #991", sent: true);
        (await world.See()).HasOneWorker(29, card, 991);
    }

    [Theory]
    [InlineData("output", null, true)]
    [InlineData("output about card #311", null, false)]
    [InlineData("output", "runner PR #991", true)]
    public async Task H7_NothingOlderGivesAClearedLaneACard(string text, string? summary, bool leased)
    {
        using var world = Desk();
        world.Enabled = [("pc:Desk", 29)];
        if (leased) await world.Lease(-60, 322);
        else await world.Claim(-60, 322);
        await world.Preview(-5, null, text, summary, sent: true);
        var view = await world.See();
        view.HasOneWorker(29, null, summary is null ? null : 991);
        Assert.False(Assert.Single(view.Rows(29)).CardUnknown);
        Assert.True(Assert.Single(view.Lanes).Report.CardKnown);
        // Omitting the id afterwards keeps the clear, and a claim or lease from after it counts.
        await world.Preview(-3, null, text, summary);
        Assert.Null(Assert.Single((await world.See()).Rows(29)).TaskId);
        if (leased) await world.Lease(-2, 333);
        else await world.Claim(-2, 333);
        await world.Preview(-1, null, "next");
        Assert.Equal(333, Assert.Single((await world.See()).Rows(29)).TaskId);
    }

    [Theory]
    [InlineData("claim")]
    [InlineData("lease")]
    [InlineData("card")]
    [InlineData("heartbeat")]
    public async Task H8_AnInventoryFromBeforeTheHandoffGivesNoPullRequest(string source)
    {
        using var world = Desk(-90, new("codex-1", "working", "PR #917"), new("codex-2", "idle"));
        await world.Preview(-100, 311, "old");
        if (source == "claim") await world.Claim(-50, 322);
        else if (source == "lease") await world.Lease(-50, 322);
        else if (source == "card") await world.Preview(-50, 322, "output");
        else await world.Beat(-50, 322);
        await world.Beat(-15, 312, "codex-2");
        var view = await world.See();
        var row = Assert.Single(view.Rows(29));
        Assert.Equal((322, null), (row.TaskId, row.PullNumber));
        var lane = Assert.Single(view.Listed(29));
        Assert.Equal((322, null), (lane.TaskId, lane.PullNumber));
        Assert.DoesNotContain(view.Lanes, l => l.Report.PullNumber == 917);

        // An inventory from after the handoff counts, although the newest heartbeat is a sibling's.
        world.Machines[0] = World.Pc("Desk", -30, new("codex-1", "working", "PR #922"), new("codex-2", "idle"));
        view = await world.See();
        Assert.Equal(922, Assert.Single(view.Rows(29)).PullNumber);
        Assert.Equal(922, Assert.Single(view.Listed(29)).PullNumber);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task H9_AVmAndAPcOfOneNameStayApart(bool leased)
    {
        using var world = Desk(-20, new FleetLane("codex-1", "working", "PR #917"));
        world.Has(new TeamMachine("Desk", null) { IsVm = true, Power = "running" });
        world.Enabled = [("pc:Desk", 17)];
        Assert.Equal("vm:Desk · Codex · codex-1", FleetAssignService.FormatAssignee("vm:Desk", "codex", "codex-1"));
        await world.Claim(-60, 322, FleetAssignService.FormatAssignee("vm:Desk", "codex", "codex-1"));
        if (leased) await world.Lease(-60, 322, machine: "vm:Desk");
        var view = await world.See();
        Assert.Empty(view.Rows(29));
        Assert.DoesNotContain(view.Boards[29].Org.Computers.SelectMany(pc => pc.Bots), b => b.TaskId == 322);
        Assert.Equal(917, Assert.Single(view.Rows(17)).PullNumber);
        Assert.DoesNotContain(view.Lanes, l => l.Report.MachineId == "pc:Desk" && l.ProjectId == 29);
        Assert.Equal(leased, view.Lanes.Any(l => l.Report.MachineId == "vm:Desk" && l.Report.TaskId == 322));

        // The older text form names no kind. With both machines there it gives the card to neither.
        await world.Claim(-60, 322);
        view = await world.See();
        Assert.Empty(view.Rows(29));
        Assert.Equal(917, Assert.Single(view.Rows(17)).PullNumber);
        // A claim recorded with its machine says which is meant, whatever the text.
        await using var db = world.Factory.CreateDbContext();
        await db.FleetTaskLeases.ExecuteDeleteAsync();
        await FleetSlotLedger.RememberClaimAsync(db, "pc:Desk", "codex-1", 322, At(-60), At(-60), default);
        Assert.Equal(322, Assert.Single((await world.See()).Rows(29)).TaskId);
    }

    [Fact]
    public async Task H10_TheMachineAndTheSlotComeFromOneValue()
    {
        using var world = Desk(-20, new FleetLane("codex-1", "working", "PR #917"));
        world.Has(World.Pc("Taylor", -20, new FleetLane("codex-1", "working", "PR #819")));
        await world.Claim(-60, 322, "Taylor", "Desk · Codex · codex-1");
        var view = await world.See();
        Assert.Equal("pc:Desk/codex-1", Assert.Single(view.Rows(29)).Key);
        Assert.Equal((322, 917), (view.Rows(29)[0].TaskId, view.Rows(29)[0].PullNumber));
        var lane = Assert.Single(view.Listed(29));
        Assert.Equal(("pc:Desk", 322, 917), (lane.MachineId, lane.TaskId, lane.PullNumber));
        Assert.Null(FleetSlotAssignment.From(new TaskItem { Id = 1, Name = "x", Assignee = "Taylor", ClaimedBy = "codex", ClaimedAt = Now }, 17, Now));
    }

    [Fact]
    public async Task H11_AnImageAddressServesOnlyTheImageItWasDrawnFor()
    {
        using var world = Desk();
        byte[] Png(byte marker) => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, marker];
        async Task<byte[]?> Get(string src)
        {
            var parts = src["/api/fleet/work-preview/".Length..].Split("?v=");
            return (await world.Store.GetImageAsync(Uri.UnescapeDataString(parts[0]), parts[1]))?.Bytes;
        }
        await world.Preview(-60, 311, "old", image: Png(1));
        var first = Assert.Single((await world.See(-50)).Boards[17].LiveStrip).Preview.ImageSrc!;
        Assert.Equal(Png(1), await Get(first));
        await world.Preview(-30, 322, "next", image: Png(2));
        var second = Assert.Single((await world.See(-20)).Boards[29].LiveStrip).Preview.ImageSrc!;
        Assert.Null(await Get(first));
        Assert.Equal(Png(2), await Get(second));
        // The same capture under another card is another address too.
        await world.Preview(-10, null, "last", image: Png(3));
        var third = (await world.Stored()).ImageSrc;
        await world.Preview(-15, 311, "late", arrives: -5);
        Assert.Equal(311, (await world.Stored()).TaskId);
        Assert.Null(await Get(third));
        Assert.Equal(Png(3), await Get((await world.Stored()).ImageSrc));
    }

    [Theory]
    [InlineData(322, 333, 891, 891)]
    [InlineData(322, 322, 891, 892)]
    [InlineData(322, 322, 891, 891)]
    public async Task M1_TwoSlotsThatRanTogetherAreTwoLanes(int first, int second, int firstPull, int secondPull)
    {
        using var world = Desk(-10, new("codex-1", "working"), new("codex-2", "working"));
        await world.Preview(-30, first, $"runner | codex | PR #{firstPull} | feat/a | card #{first}", $"runner PR #{firstPull}");
        await world.Preview(-20, second, $"runner | codex | PR #{secondPull} | feat/b | card #{second}", $"runner PR #{secondPull}", slot: "codex-2");
        var view = await world.See();
        Assert.Equal((2, 2, 2), (view.Rows(29).Length, view.Boards[29].RunningLanes(), view.Listed(29).Length));
        // An inventory from before the second one started shows a move.
        world.Machines[0] = World.Pc("Desk", -40, new("codex-1", "working"), new("codex-2", "idle"));
        view = await world.See();
        Assert.Equal("codex-2", Assert.Single(view.Rows(29)).SlotId);
        Assert.Single(view.Listed(29));
    }

    [Theory]
    [InlineData("runner | codex | PR #891 | feat/a | card #333", "runner PR #891")]
    [InlineData("old", "runner PR #891")]
    [InlineData("old PR #891", null)]
    public async Task M2_ALaterHeartbeatTakesTheSlotFromEveryFormat(string text, string? summary)
    {
        using var world = Desk();
        await world.Preview(-60, 333, text, summary);
        await world.Beat(-10, 322);
        var view = await world.See();
        view.HasOneWorker(29, 322, null);
        Assert.DoesNotContain("old", view.Text(29));
        Assert.DoesNotContain("891", view.Text(29));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task M3_AClippedReportKeepsTheCardAndItsTime(bool beat)
    {
        using var world = Desk();
        if (beat) await world.Beat(-50, 322);
        await world.Preview(-30, 333, "runner | codex | PR #891 | feat/a | card #333", "runner PR #891");
        await world.Preview(-5, null, "clipped", "runner PR #891");
        (await world.See()).HasOneWorker(29, 333, 891, "clipped");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task M4_OnlyTheNewestLeaseShowsTheSlotsOutput(bool olderFirst)
    {
        using var world = Desk();
        if (olderFirst) await world.Lease(-100, 333);
        await world.Lease(-60, 322);
        if (!olderFirst) await world.Lease(-100, 333);
        await world.Preview(-10, 322, "marker PR #922");
        var view = await world.See();
        Assert.Equal(1, view.Boards[29].RunningLanes());
        Assert.Equal((322, 922), (Assert.Single(view.Rows(29)).TaskId, view.Rows(29)[0].PullNumber));
        Assert.Equal((322, 922), (Assert.Single(view.Lanes).Report.TaskId, view.Lanes[0].Report.PullNumber));
        Assert.Equal([322], view.Boards[29].LiveStrip.Where(b => b.Preview.TerminalTail?.Contains("marker") == true).Select(b => b.TaskId!.Value));
    }

    [Fact]
    public async Task M5_EditingAnOldCardDoesNotClaimTheSlotAgain()
    {
        using var world = Desk();
        await world.Claim(-120, 333, edited: -5);
        await world.Claim(-60, 322);
        (await world.See()).HasOneWorker(29, 322, null);
    }

    private static FleetBoardModel WithQueued(FleetBoardInput input, params int[] cards) => FleetBoardComposer.Build(input with
    {
        Dispatches = [.. cards.Select(card => new FleetWorkQueueItemView(card, input.Project.Id, card, 1, "owner", Now, null, null, null, FleetWorkQueueStatuses.Queued,
            null, null, null, null, "Card " + card, FleetWorkQueueStages.Build, "dev", null))]
    });

    [Fact]
    public async Task M6_ACardWhoseSlotMovedOnShowsNoneOfItsSuccessorsOutput()
    {
        using var world = Desk();
        await world.Claim(-120, 333);
        await world.Claim(-60, 322);
        await world.Preview(-10, 322, "runner | codex | PR #922 | feat/a | card #322\nmarker", "runner PR #922");
        var view = await world.See();
        // The claim alone keeps a card off the pipeline board, so it is queued too.
        Assert.DoesNotContain(view.Boards[29].Columns.SelectMany(c => c.Tiles), t => t.TaskId == 333);
        var old = Assert.Single(WithQueued(view.Scoped[29], 333).Columns.SelectMany(c => c.Tiles), t => t.TaskId == 333);
        Assert.DoesNotContain("marker", old.Preview.TerminalTail ?? "");
        Assert.Null(FleetBoardComposer.FindPreview(view.Scoped[29], "pc:Desk", "codex-1", 333));
        Assert.Contains("marker", FleetBoardComposer.FindPreview(view.Scoped[29], "pc:Desk", "codex-1", 322)!.TerminalTail);
    }

    [Theory]
    [InlineData("vm:Cloud", true)]
    [InlineData("pc:Missing", false)]
    public async Task M7_ALeaseIsListedWithoutAnyObservation(string machine, bool observed)
    {
        using var world = new World();
        if (observed) world.Has(new TeamMachine("Cloud", null) { IsVm = true, Power = "running" });
        await world.Lease(-60, 322, machine: machine);
        var lane = Assert.Single((await world.See()).Lanes);
        Assert.Equal((29, machine, "codex-1", 322, "Codex"), (lane.ProjectId, lane.Report.MachineId, lane.Report.SlotId, lane.Report.TaskId, lane.Report.Engine));
        // Its preview belongs to the same lane.
        await world.Preview(-10, null, "output PR #922", machine: machine);
        lane = Assert.Single((await world.See()).Lanes);
        Assert.Equal((322, 922), (lane.Report.TaskId, lane.Report.PullNumber));
    }

    [Fact]
    public async Task M8_ACardNamedOnlyInTextIsTheSameInEveryView()
    {
        using var world = Desk();
        await world.Preview(-5, null, "marker card #322 PR #891");
        (await world.See()).HasOneWorker(29, 322, 891, "marker");
    }

    [Fact]
    public async Task M9_ALeaseOnAnotherPcLeavesThisPcsPullRequest()
    {
        using var world = Desk(-60, new FleetLane("codex-1", "working", "PR #979"));
        world.Has(World.Pc("Demo", -60, new FleetLane("codex-1", "working")));
        await world.Beat(-60, 322);
        await world.Lease(-20, 322, machine: "pc:Demo");
        var view = await world.See();
        Assert.Equal(979, Assert.Single(view.Rows(29), r => r.Key.StartsWith("pc:Desk")).PullNumber);
        Assert.Null(Assert.Single(view.Rows(29), r => r.Key.StartsWith("pc:Demo")).PullNumber);
        Assert.Equal([("pc:Demo", null), ("pc:Desk", 979)], view.Listed(29).Select(l => (l.MachineId, l.PullNumber)).Order());
    }

    [Fact]
    public async Task M10_ASharedCardShowsEveryWorkerOfEveryPc()
    {
        using var world = new World().Has(
            World.Pc("Demo", -10, new("a", "working"), new("b", "working")), World.Pc("Desk", -10, new("c", "working"), new("b", "working")));
        foreach (var (machine, slot) in new[] { ("Demo", "a"), ("Demo", "b"), ("Desk", "c"), ("Desk", "b") })
            await world.Preview(-5, 311, $"marker-{machine}-{slot}", machine: "pc:" + machine, slot: slot);
        var view = await world.See();
        Assert.Equal((4, 4), (view.Rows(17).Length, view.Boards[17].RunningLanes()));
        var tile = Assert.Single(view.Boards[17].Columns.SelectMany(c => c.Tiles), t => t.TaskId == 311);
        Assert.Equal(["Demo · b", "Desk · b", "a", "c"], tile.Chips!.Select(c => c.Label).Order(StringComparer.Ordinal));
        // Every chip stands beside its own preview.
        Assert.Equal(tile.Chips!.Select(c => $"marker-{c.MachineName}-{c.LaneId}"), tile.Previews!.Select(p => p.TerminalTail));
    }

    [Fact]
    public async Task L1_ALaneWithNoCardEvidenceHasAnUnknownCard()
    {
        using var world = Desk();
        world.Enabled = [("pc:Desk", 17)];
        var view = await world.See();
        Assert.True(Assert.Single(view.Rows(17)).CardUnknown);
        Assert.False(Assert.Single(view.Lanes).Report.CardKnown);
        await world.Preview(-5, null, "output", sent: true);
        view = await world.See();
        Assert.False(Assert.Single(view.Rows(17)).CardUnknown);
        Assert.True(Assert.Single(view.Lanes).Report.CardKnown);
    }

    private sealed record Run(int Number, string Machine, string Slot, int? Card, double Start)
    {
        public int? Project => Card is null ? null : Card < 320 ? 17 : 29;
        public string Marker => $"<run {Number}>";
    }

    /// <summary>
    /// Lanes change cards at random. Previews arrive late and out of order, often without their card, and heartbeats,
    /// leases, claims and inventories each tell a part. Whatever is known, no view may give one run's output or pull
    /// request to another run's card, and all views must agree.
    /// </summary>
    [Theory]
    [MemberData(nameof(Seeds))]
    // These found a lane that only some of the views showed.
    [InlineData(204)]
    [InlineData(3509)]
    public async Task EveryViewAgreesAndNoneMixesTwoRuns(int seed)
    {
        var random = new Random(seed);
        bool Chance(double share) => random.NextDouble() < share;
        using var world = new World();
        (string Machine, string Slot)[] slots = [("Desk", "codex-1"), ("Desk", "codex-2"), ("Demo", "codex-1")];
        var oneName = Chance(0.3);
        string Name((string Machine, string Slot) s) => oneName ? "runner" : $"runner{Array.IndexOf(slots, s)}";
        var runs = new List<Run>();
        var steps = new List<(double At, Func<Task> Do)>();
        var named = slots.ToDictionary(s => s, _ => double.MaxValue);
        if (Chance(0.5)) world.Enabled = [("pc:Desk", 17), ("pc:Demo", Chance(0.5) ? 17 : 29)];

        foreach (var s in slots)
        {
            // The cards of a slot are its own, but they are of both projects.
            int[] cards = s.Slot == "codex-2" ? [312, 333] : s.Machine == "Desk" ? [311, 322] : [313, 334];
            Run? run = null;
            var leased = false;
            for (double at = -170 + random.Next(20); at < -4; at += 6 + random.Next(20))
            {
                if (run is null || Chance(0.25))
                {
                    var (old, start) = (run, at - 2);
                    run = new(900 + runs.Count, s.Machine, s.Slot, Chance(0.15) && old?.Card is not null ? null : cards.First(c => c != old?.Card), start);
                    runs.Add(run);
                    var (next, wasLeased) = (run, leased);
                    if (wasLeased) steps.Add((start - 0.5, () => world.Release(start - 0.5, old!.Card!.Value)));
                    // Something always tells the hub of the change before the new run's first output.
                    var how = run.Card is null ? 3 : random.Next(4);
                    leased = how == 0;
                    steps.Add((start, how switch
                    {
                        0 => () => world.Lease(start, next.Card!.Value, s.Slot, "pc:" + s.Machine),
                        1 => () => world.Claim(start, next.Card!.Value, $"{s.Machine} · Codex · {s.Slot}"),
                        2 => () => world.Beat(start, next.Card, s.Slot, s.Machine),
                        _ => () => world.Preview(start, next.Card, next.Marker, sent: true, slot: s.Slot, machine: "pc:" + s.Machine)
                    }));
                }
                var (shown, taken) = (run, at + random.NextDouble());
                var arrives = taken + (Chance(0.4) ? random.Next(25) : 0.2);
                var form = random.Next(4);
                var line = form is 0 or 1 ? $"{Name(s)} PR #{shown.Number}" : null;
                var text = form == 0 ? $"{Name(s)} | codex | PR #{shown.Number} | feat/{shown.Number} | {(shown.Card is int id ? $"card #{id}" : "no linked card")}\n{shown.Marker}"
                    : form == 2 ? $"{shown.Marker} PR #{shown.Number}" : shown.Marker;
                var sent = Chance(0.35);
                if (line is not null) named[s] = Math.Min(named[s], arrives);
                steps.Add((arrives, () => world.Preview(taken, sent ? shown.Card : null, text, line, sent, slot: s.Slot, machine: "pc:" + s.Machine, arrives: arrives)));
                if (shown.Card is not null && Chance(0.5))
                {
                    var beat = at + 2;
                    steps.Add((beat, () => world.Beat(beat, shown.Card, named[s] < beat && Chance(0.5) ? Name(s) : s.Slot, s.Machine)));
                }
            }
        }
        Run Now(string machine, string slot, double at) => runs.Last(r => r.Machine == machine && r.Slot == slot && r.Start <= at);
        foreach (var machine in new[] { "Desk", "Demo" })
            for (double at = -140 + random.Next(40); at < 0; at += 40)
            {
                var (taken, name) = (at, machine);
                steps.Add((at, () =>
                {
                    world.Machines.RemoveAll(m => m.Name == name);
                    world.Machines.Add(World.Pc(name, taken, [.. slots.Where(s => s.Machine == name).Select(s =>
                        new FleetLane(s.Slot, "working", taken % 3 == 0 ? null : $"PR #{Now(name, s.Slot, taken).Number}"))]));
                    return Task.CompletedTask;
                }));
            }
        await world.AddCards();
        var ordered = steps.OrderBy(s => s.At).ToArray();
        var early = random.Next(ordered.Length);
        for (var i = 0; i < ordered.Length; i++)
        {
            await ordered[i].Do();
            // While previews are still on their way a card can be out of date, but it is so in every view.
            if (i == early) Agree(await world.See(ordered[i].At));
        }

        var end = steps.Max(s => s.At) + 1;
        var view = await world.See(end);
        Agree(view);
        foreach (var preview in await world.Store.ListAsync())
        {
            var run = Now(preview.MachineId[3..], preview.LaneId, (preview.CapturedAt - FleetSlotEvidenceTests.Now).TotalSeconds);
            Assert.Contains(run.Marker, preview.TerminalTail);
            Assert.Equal(run.Card, preview.TaskId ?? preview.HolderId);
        }
        foreach (var project in Projects)
        {
            var text = view.Text(project);
            Assert.All(runs.Where(r => r.Project is not null && r.Project != project), r => Assert.DoesNotContain(r.Marker, text));
            Assert.All(view.Rows(project), row =>
            {
                if (row.TaskId is not null) Assert.Contains(runs, r => r.Card == row.TaskId && r.Project == project);
                if (row.PullNumber is int pull) Assert.Equal(row.TaskId, runs.Single(r => r.Number == pull).Card);
            });
        }
        // Every slot runs, so the fleet-wide list has each of them once, with the card it has now.
        Assert.Equal(slots.Select(s => ($"pc:{s.Machine}/{s.Slot}".ToLowerInvariant(), Now(s.Machine, s.Slot, end).Card)).Order(),
            view.Lanes.Select(l => ((l.Report.MachineId + "/" + l.Report.SlotId).ToLowerInvariant(), l.Report.TaskId)).Order());
    }

    /// <summary>The rows, the live strip and the fleet-wide list show the same workers with the same work, each on one board.</summary>
    private static void Agree(View view)
    {
        Assert.Equal(view.Lanes.Count, view.Lanes.Select(l => FleetSlotId.Of(l.Report.MachineId, l.Report.SlotId)).Distinct().Count());
        foreach (var project in Projects)
        {
            // A PC that no inventory or heartbeat has shown yet has no tile on a board.
            Assert.Equal(view.Rows(project).Select(r => (r.Key.ToLowerInvariant(), r.TaskId, r.PullNumber)).Order(),
                view.Listed(project).Where(l => FleetBoardComposer.MachineOf(view.Scoped[project].Machines, l.MachineId) is not null).Select(l => ((l.MachineId + "/" + l.SlotId).ToLowerInvariant(), l.TaskId, l.PullNumber)).Order());
            Assert.Equal(view.Rows(project).Select(r => (r.Key.ToLowerInvariant(), r.TaskId)).Order(),
                view.Boards[project].LiveStrip.Select(b => (b.Key.ToLowerInvariant(), b.TaskId)).Order());
        }
    }

    public static TheoryData<int> Seeds => [.. Enumerable.Range(
        int.TryParse(Environment.GetEnvironmentVariable("FLEET_SEED"), out var first) ? first : 1,
        int.TryParse(Environment.GetEnvironmentVariable("FLEET_SEEDS"), out var count) ? count : 12)];

    [Fact]
    public async Task ADeletedCardIsUnknownAndNotCleared()
    {
        using var world = Desk();
        await world.Preview(-60, 322, "output");
        await using (var db = world.Factory.CreateDbContext())
            db.Tasks.Remove(await db.Tasks.SingleAsync(t => t.Id == 322)).Context.SaveChanges();
        var stored = await world.Stored();
        Assert.Equal((null, false), (stored.TaskId, stored.CardCleared));
        await world.Preview(-5, null, "next");
        Assert.Equal((null, false), ((await world.Stored()).TaskId, (await world.Stored()).CardCleared));
    }

    [Fact]
    public async Task OldEvidenceIsRemovedExceptTheNewestOfEachKind()
    {
        using var world = Desk();
        await world.Preview(-7200, 311, "output", "runner PR #911");
        for (var at = -7100; at <= -10; at += 300)
        {
            await world.Preview(at, null, "output");
            await world.Beat(at + 5, 311);
        }
        await using var db = world.Factory.CreateDbContext();
        Assert.InRange(await db.FleetSlotEvents.CountAsync(), 3, 20);
        var stored = await world.Stored();
        Assert.Equal((311, "runner"), (stored.TaskId, stored.LaneName));
    }
}
