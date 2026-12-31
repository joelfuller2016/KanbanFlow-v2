using System.Data.Common;
using KanbanFlow.Data;
using KanbanFlow.Models;
using KanbanFlow.Services;
using KanbanFlow.Services.ExternalSync;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace KanbanFlow.Tests;

/// <summary>
/// The tenth review: one regression test, with its controls, for every finding (G01 to G27, named G so that they differ
/// from the F numbers of the eighth review) and for each of its open threads (S1, S2, S3 and S5). What concerns the rack and
/// its GitHub reads is in <see cref="FleetDashboardTests"/>.
/// </summary>
public partial class FleetSlotEvidenceTests
{
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private const string LaneRepo = "https://github.com/acme/lane/pull/7";
    private const string OtherRepo = "https://github.com/acme/other/pull/7";

    private static string Header(string name, int project, int? card, int pull, string engine = "codex") =>
        $"{name} | project {project} | {engine} | PR #{pull} | topic | {(card is int id ? $"card #{id}" : "no linked card")}";

    private static async Task<string?> OutputOf(World world, int card) => (await world.Store.GetAsync("task:" + card))?.TerminalTail;

    // ---- One order of events

    [Theory]
    [InlineData(-55)]
    [InlineData(-100)]
    public async Task G01_S5_AFastClockPredecessorDoesNotKeepTheSlot(double claimed)
    {
        using var world = Desk();
        // The preview arrives first and then the heartbeat, at one time. Only the preview's clock differs.
        await world.Preview(claimed, 311, "old", arrives: -100);
        await world.Beat(-100, 322);
        await world.Preview(-60, null, "marker PR #922");
        Assert.Null(await OutputOf(world, 311));
        Assert.Equal("marker PR #922", await OutputOf(world, 322));
        (await world.See()).HasOneWorker(29, 322, 922, "marker");
    }

    // ---- Stops

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task G02_S5_AConfirmedStopEndsOwnershipAndOutput(bool beatBefore, bool namesProject)
    {
        using var world = Desk(-120, new("codex-1", "idle"), new("codex-2", "working"));
        world.Enabled = [("pc:Desk", 17), ("pc:Desk", 29)];
        if (beatBefore) await world.Beat(-90, 311);
        await world.Preview(-80, 311, Header("alpha", 17, 311, 917) + "\nOLD", "p17 alpha PR #917");
        await world.Beat(-60, null, codex: 0, status: "idle");
        await world.Beat(-50, 312, "codex-2");
        var stopped = await world.See(-45);
        Assert.Equal(["codex-2"], stopped.Rows(17).Select(r => r.SlotId));
        Assert.Equal(["codex-2"], stopped.Lanes.Select(l => l.Report.SlotId));
        Assert.DoesNotContain("OLD", stopped.Text(17));

        // What the slot shows after that is not the finished card's.
        await world.Preview(-40, null, "NEXT PR #777", namesProject ? "p29 beta PR #777" : null);
        Assert.Null(await OutputOf(world, 311));
        Assert.Null(CardOf(await world.Stored()));
        var view = await world.See();
        Assert.DoesNotContain("NEXT", view.Text(17));
        Assert.Equal(["codex-2"], view.Rows(17).Select(r => r.SlotId));
        if (namesProject)
        {
            Assert.Equal((null, 777), (Assert.Single(view.Rows(29)).TaskId, view.Rows(29)[0].PullNumber));
            Assert.Equal((null, 777), (Assert.Single(view.Listed(29)).TaskId, view.Listed(29)[0].PullNumber));
        }
    }

    [Fact]
    public async Task G02_TheSameCardAfterAStopIsANewRun()
    {
        using var world = Desk();
        await world.Beat(-110, 311);
        await world.Preview(-95, 311, Header("alpha", 17, 311, 917) + "\nOLD", "p17 alpha PR #917", image: Png);
        var first = FleetWorkPreviewStore.RunOf((await world.Stored()).ImageSrc);
        await world.Beat(-55, null, codex: 0, status: "idle");
        await world.Beat(-15, 311);
        var view = await world.See();
        Assert.Equal((311, (int?)null), (Assert.Single(view.Rows(17)).TaskId, view.Rows(17)[0].PullNumber));
        Assert.Equal((311, (int?)null), (Assert.Single(view.Lanes).Report.TaskId, view.Lanes[0].Report.PullNumber));
        Assert.DoesNotContain("OLD", view.Text(17));
        await world.Preview(-5, null, "second run", image: Png);
        Assert.Equal(At(-15), (await world.Stored()).CardSince);
        Assert.NotEqual(first, FleetWorkPreviewStore.RunOf((await world.Stored()).ImageSrc));
    }

    [Theory]
    [InlineData(0, null, false)]
    [InlineData(null, 0, true)]
    [InlineData(0, 0, true)]
    public async Task G19_AZeroStopsOnlyTheEngineThatWasCounted(int? claude, int? codex, bool stops)
    {
        using var world = Desk();
        var beats = new FleetHeartbeatStore(world.Factory, world.Clock, new FleetWorkerOptions());
        await world.Beat(-90, 322);
        world.Clock.Time = At(-60);
        await beats.RecordAsync(new("Desk", null, null, null, claude, codex, null, null, "test", false, null, null), default);
        Assert.Equal(stops, Assert.Single((await beats.SlotBeatsAsync(default))["Desk"]).Stopped);
    }

    // ---- Heartbeats that name no lane

    [Theory]
    [InlineData(null, false)]
    [InlineData(null, true)]
    [InlineData("codex-1", false)]
    [InlineData("codex-1", true)]
    public async Task G03_ATakeoverWithoutALaneNameOutlivesThePcsHeartbeat(string? named, bool expires)
    {
        using var world = Desk();
        await world.Preview(-40, 311, Header("alpha", 17, 311, 917) + "\nOLD", "p17 alpha PR #917");
        await world.Beat(-20, 322, named!);
        if (!expires) await world.Beat(-10, 312, "codex-2");
        var view = await world.See(expires ? 90 : 0);
        Assert.DoesNotContain("OLD", view.Text(17));
        Assert.DoesNotContain(view.Rows(17), r => r.TaskId == 311 || r.PullNumber == 917);
        Assert.DoesNotContain(view.Lanes, l => l.Report.TaskId == 311);
        await world.Preview(95, null, "next");
        Assert.Equal(("next", null), (await OutputOf(world, 322), await OutputOf(world, 311)));
    }

    // ---- Which worker a heartbeat is

    [Theory]
    [InlineData("grok", "feature/same", true)]
    [InlineData("codex", "feature/same", false)]
    [InlineData("grok", "codex-1", true)]
    public void G04_S1_ThePcsOnlyProcessOfAnotherEngineIsAWorkerOfItsOwn(string engine, string branch, bool own)
    {
        // Nothing lists the slots. The late report and the process share the card and the branch.
        var late = Report37("slot-A", "alpha", 311, 7, -200) with { LaneName = "alpha", LaneNameSince = At(-400) };
        late = late with { TerminalTail = late.TerminalTail!.Replace("codex", engine).Replace("fix/alpha", "feature/same") };
        var view = See37(Pc37 with { WorktreeBranch = branch, CurrentCardId = 311, EngineStatus = "beta marker PR #922", CodexRuns = 1 }, [late]);
        if (!own)
        {
            view.Shows(("slot-A", 311, 7));
            Assert.Empty(view.Board.LiveStrip);
            return;
        }
        view.Shows(("slot-A", 311, 7), ("codex-1", 311, 922));
        view.Runs(("codex-1", 311));
        Assert.Contains("PR #922", view.Board.LiveStrip[0].Preview.FallbackText);
    }

    // ---- Moves

    [Theory]
    [InlineData("runner", 311)]
    [InlineData("runner", 322)]
    [InlineData("independent", 311)]
    public void G05_S2_AThirdSlotOfThatNameDoesNotKeepADepartedOne(string third, int moved)
    {
        FleetWorkPreviewView Named(string slot, int card, int pull, double at, double since, string name = "runner") =>
            Report37(slot, name, card, pull, at) with { LaneName = name, LaneNameSince = At(since) };
        var machine = Pc37 with { Lanes = [new("slot-B", "working"), new("slot-C", "working")], InventoryAt = At(-5) };
        var view = See37(machine,
            [Named("slot-A", 311, 7, -120, -160), Named("slot-B", moved, 7, -60, -100), Named("slot-C", 333, 8, -10, -200, third)],
            [Lease37("slot-A", 311, -210) with { HeartbeatAt = At(-141) }], cards: [Card37(311), Card37(322), Card37(333)]);
        view.Shows(("slot-B", moved, 7), ("slot-C", 333, 8));
        view.Runs(("slot-B", moved), ("slot-C", 333));
        Assert.DoesNotContain(view.Board.Columns.SelectMany(c => c.Tiles), t => t.StatusLine.Contains("slot-A"));
    }

    [Theory]
    [InlineData(-50)]
    [InlineData(-5)]
    public void G05_TwoSlotsThatStayOccupiedAfterTheMoveAreTwoWorkers(double renewed)
    {
        // B posts another terminal after both renewals. That says nothing about A.
        var a = Report37("slot-A", "runner", 311, 7, -120) with { LaneName = "runner", LaneNameSince = At(-220) };
        var b = Report37("slot-B", "runner", 322, 8, -10) with { LaneName = "runner", LaneNameSince = At(-100) };
        var view = See37(Pc37, [a, b],
            [Lease37("slot-A", 311, -210) with { HeartbeatAt = At(renewed) }, Lease37("slot-B", 322, -230) with { HeartbeatAt = At(renewed) }]);
        view.Shows(("slot-A", 311, 7), ("slot-B", 322, 8));
        view.Runs(("slot-A", 311), ("slot-B", 322));
    }

    // ---- The project of a run

    [Theory]
    [InlineData("alpha | codex | PR #917 | topic | no linked card", "alpha PR #917")]
    [InlineData("clipped continuation", "alpha PR #917")]
    [InlineData("plain continuation PR #917", null)]
    [InlineData("alpha | project 17 | codex | PR #917 | topic | no linked card", "p17 alpha PR #917")]
    public async Task G06_ACardlessRunKeepsItsProject(string text, string? summary)
    {
        using var world = Desk();
        await world.Lease(-500, 322);
        await world.Preview(-240, null, Header("alpha", 17, null, 917), "p17 alpha PR #917");
        await world.Preview(-60, null, text + "\nmarker", summary);
        (await world.See()).HasOneWorker(17, null, 917, "marker");
    }

    // ---- Names and their time

    [Theory]
    [InlineData("runner")]
    [InlineData("different")]
    public async Task G07_AnAliasFromAnEarlierLifeOfTheSlotIsNotRevived(string former)
    {
        using var world = Desk();
        await world.Preview(-16000, 311, "old", former + " PR #912");
        await world.Preview(-100, 312, "new without a name");
        await world.Beat(-80, 322, "runner");
        await world.Preview(-20, null, "marker");
        Assert.Equal(("marker", null), (await OutputOf(world, 312), await OutputOf(world, 322)));
        var view = await world.See();
        Assert.Equal(312, Assert.Single(view.Rows(17)).TaskId);
        Assert.DoesNotContain("marker", view.Text(29));
    }

    [Theory]
    [InlineData(-80, null, "card")]
    [InlineData(-1, OtherRepo, "slot")]
    public void G17_S3_AnInventoryFromBeforeTheAliasGivesNoRepository(double inventoried, string? overview, string source)
    {
        // The slot takes the name at -10. An inventory from before means whatever had the name then.
        var alias = Report37("slot-A", "runner", 311, 7, -10) with
        {
            LaneName = "runner",
            LaneNameSince = At(-10),
            TaskIdSent = false,
            TaskIdAt = At(-150),
            CardSince = At(-150),
            TerminalTail = "clipped",
            SummaryText = "p37 runner PR #7"
        };
        var view = See37(Pc37 with { Lanes = [new("runner", "working", OtherRepo)], InventoryAt = At(inventoried) }, [alias], links: CardLink());
        Assert.Equal(source == "card" ? LaneRepo : OtherRepo, Assert.Single(view.Rows, r => r.SlotId == "slot-A").PullUrl);
        Assert.Equal(overview, Assert.Single(view.Lanes, l => l.Report.SlotId == "slot-A").Report.PullUrl);
    }

    private static Dictionary<int, IReadOnlyList<FleetBoardLink>> CardLink() => new() { [311] = [new(LaneRepo, "PR #7", "open", null)] };

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void G17_S3_TwoRepositoriesInOneReferenceAreToldApartByTheCard(bool structured, bool linked)
    {
        var report = Report37("slot-A", "runner", 311, 7, -25);
        if (!structured) report = report with { SummaryText = null, TerminalTail = "doing PR #7", TaskIdSent = true, TaskIdAt = At(-25) };
        var view = See37(Pc37 with { Lanes = [new("slot-A", "working", OtherRepo + " " + LaneRepo)], InventoryAt = Now }, [report], links: linked ? CardLink() : null);
        Assert.Equal((7, linked ? LaneRepo : null), (Assert.Single(view.Rows).PullNumber, view.Rows[0].PullUrl));
        // Without the links of the card the overview does not guess.
        Assert.Null(Assert.Single(view.Lanes).Report.PullUrl);
    }

    [Theory]
    [InlineData("attachment")]
    [InlineData("handoff")]
    [InlineData("description")]
    [InlineData("none")]
    public async Task G17_S3_TheOverviewUsesTheSameLinksAsTheBoards(string source)
    {
        using var world = Desk(-5, new FleetLane("codex-1", "working", OtherRepo + " " + LaneRepo));
        await world.Preview(-20, 311, "doing PR #7");
        await using (var db = world.Factory.CreateDbContext())
        {
            if (source == "attachment") db.Add(new TaskAttachment { TaskItemId = 311, FileName = "PR", SourceUrl = LaneRepo });
            if (source == "handoff") db.Add(new FleetTaskHandoff { TaskId = 311, AgentName = "a", Summary = "s", PrUrl = LaneRepo });
            if (source == "description") (await db.Tasks.SingleAsync(t => t.Id == 311)).Description =
                "<!-- kanbanflow-sync -->\n**Issue:** https://github.com/acme/lane/issues/1\n**Open PR:** " + LaneRepo + "\n<!-- /kanbanflow-sync -->\n\nText";
            await db.SaveChangesAsync();
        }
        Assert.Equal(source == "none" ? null : LaneRepo, Assert.Single((await world.See()).Lanes).Report.PullUrl);
    }

    // ---- A PC and a VM of one name

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task G08_ATwinThatOnlyTheRegistryKnowsMakesAClaimAmbiguous(bool observed)
    {
        using var world = Desk(-20);
        if (observed) world.Has(new TeamMachine("Desk", true) { IsVm = true });
        world.Enabled = [("pc:Desk", 17), ("vm:Desk", 29)];
        var registry = new FleetAssignmentStore(world.Factory);
        foreach (var kind in new[] { "pc", "vm" }) await registry.HeartbeatAsync(new(kind + ":Desk", "Desk"));
        await world.Preview(-130, 311, "first");
        await world.Claim(-70, 322);
        await world.Preview(-40, null, "marker PR #917");
        (await world.See()).HasOneWorker(17, 311, 917, "marker");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task G08_AnAmbiguousClaimOfTheSameCardStartsNoRun(bool claimed)
    {
        using var world = Desk(-90, new FleetLane("codex-1", "working", "PR #917")).Has(new TeamMachine("Desk", true) { IsVm = true });
        world.Enabled = [("pc:Desk", 17), ("vm:Desk", 17)];
        await world.Preview(-150, 311, "sent");
        if (claimed) await world.Claim(-60, 311);
        await world.Preview(-30, null, "marker");
        (await world.See()).HasOneWorker(17, 311, 917, "marker");
    }

    [Fact]
    public async Task G22_EveryCardThatBecameVisibleFindsItsChange()
    {
        using var world = Desk().Has(new TeamMachine("Desk", true) { IsVm = true });
        await world.AddCards();
        await world.Preview(-150, 311, "sent");
        await world.Claim(-60, 322);
        await world.Preview(-30, null, "continuation");
        await world.Preview(-90, 313, "delayed", arrives: 0);
        await using var db = world.Factory.CreateDbContext();
        var change = Assert.Single(await db.ActivityEvents.AsNoTracking()
            .Where(e => e.EventType == "FleetSlotCardChanged" && (e.TaskId == 313 || e.RelatedTaskId == 313)).ToListAsync());
        Assert.Equal((17, 313, 311), (change.ProjectId, change.TaskId, change.RelatedTaskId));
    }

    // ---- What is kept and repaired

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task G11_PruningChangesNothingAboutAParkedTerminal(bool text)
    {
        using var world = Desk();
        await world.Preview(-2500, 311, "sent");
        if (text)
        {
            await world.Preview(-2400, null, "currently working on card #322");
            await world.Preview(-2300, null, "currently working on card #311");
        }
        else
        {
            await world.Beat(-2400, 322);
            await world.Beat(-2300, 311);
            await world.Beat(-2200, 311);
        }
        await world.Preview(-2100, null, "parked");
        var before = (await world.Stored(), await OutputOf(world, 311), await OutputOf(world, 322));
        for (var write = 0; write < 3; write++) await world.Preview(write, null, "sibling", slot: "codex-2");
        Assert.Equal(before, (await world.Stored(), await OutputOf(world, 311), await OutputOf(world, 322)));
        // Pruning still happens.
        await using var db = world.Factory.CreateDbContext();
        Assert.True(await db.FleetSlotEvents.CountAsync(e => e.LaneId == "codex-1") <= 5);
    }

    [Fact]
    public async Task G12_TheStartupMergeCountsTheEventsThatAreThere()
    {
        using var world = Desk();
        await using var db = world.Factory.CreateDbContext();
        FleetWorkPreview Row(string slot, int card, double claimed, double arrived, string text) => new()
        {
            MachineId = "pc:Desk",
            LaneId = slot,
            TaskId = card,
            TaskIdSent = true,
            TaskIdAt = At(claimed),
            Kind = "terminal",
            TerminalTail = text,
            CapturedAt = At(claimed),
            UpdatedAt = At(arrived)
        };
        await db.Database.ExecuteSqlRawAsync("DROP TABLE FleetWorkPreviews");
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE FleetWorkPreviews (
                Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT, MachineId TEXT NOT NULL, LaneId TEXT NOT NULL, TaskId INTEGER NULL,
                TaskIdSent INTEGER NOT NULL DEFAULT 0, TaskIdAt TEXT NULL, Kind TEXT NOT NULL, SummaryText TEXT NULL, TerminalTail TEXT NULL,
                DiffSummary TEXT NULL, ContentType TEXT NULL, ImageBytes BLOB NULL, CapturedAt TEXT NOT NULL, UpdatedAt TEXT NOT NULL)
            """);
        foreach (var row in new[] { Row("codex-1", 311, 40, 0, "newer capture"), Row("CODEX-1", 322, 20, 5, "older capture") })
            await db.Database.ExecuteSqlRawAsync("""
                INSERT INTO FleetWorkPreviews (MachineId, LaneId, TaskId, TaskIdSent, TaskIdAt, Kind, TerminalTail, CapturedAt, UpdatedAt)
                VALUES ({0}, {1}, {2}, 1, {3}, 'terminal', {4}, {3}, {5})
                """, row.MachineId, row.LaneId, row.TaskId!, row.CapturedAt, row.TerminalTail!, row.UpdatedAt);
        db.Add(new FleetSlotEvent
        {
            Kind = FleetSlotEventKinds.Preview,
            MachineId = "pc:Desk",
            LaneId = "codex-1",
            TaskId = 311,
            TaskIdSent = true,
            At = At(0),
            ReportedAt = At(40),
            ReceivedAt = At(0)
        });
        await db.SaveChangesAsync();
        FleetWorkPreviewSchema.EnsureSchema(db);
        Assert.Equal((311, "newer capture"), (CardOf(await world.Stored()), (await world.Stored()).TerminalTail));
    }

    [Fact]
    public async Task G13_AnEventThatLacksOnlyItsHeaderIsRepaired()
    {
        using var world = Desk();
        await world.Preview(-80, null, Header("runner", 29, 322, 7));
        await using (var db = world.Factory.CreateDbContext())
            await db.FleetSlotEvents.ExecuteUpdateAsync(u => u.SetProperty(e => e.HeaderSent, false).SetProperty(e => e.HeaderTaskId, (int?)null).SetProperty(e => e.TextTaskId, 322));
        await world.Preview(-60, null, "plain");
        Assert.Equal((322, "plain"), (CardOf(await world.Stored()), await OutputOf(world, 322)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task G13_AnEventThatLacksOnlyItsProjectIsRepaired(bool lacks)
    {
        using var world = Desk();
        var first = await world.Preview(-80, null, Header("alpha", 17, null, 7), image: Png);
        if (lacks)
            await using (var db = world.Factory.CreateDbContext())
                await db.FleetSlotEvents.ExecuteUpdateAsync(u => u.SetProperty(e => e.ProjectId, (int?)null));
        var next = await world.Preview(-60, null, Header("alpha", 29, null, 7), image: Png);
        Assert.NotEqual(FleetWorkPreviewStore.RunOf(first.ImageSrc), FleetWorkPreviewStore.RunOf(next.ImageSrc));
        (await world.See()).HasOneWorker(29, null, 7);
    }

    [Fact]
    public async Task G14_DeletingACardGivesItsOutputToNoEarlierOne()
    {
        using var world = Desk();
        await world.Preview(-150, 311, "explicit");
        await world.Preview(-100, null, Header("runner", 29, 322, 7) + "\nmarker");
        await using (var db = world.Factory.CreateDbContext()) await db.Tasks.Where(t => t.Id == 322).ExecuteDeleteAsync();
        for (var write = 0; write < 2; write++)
        {
            Assert.Null(await OutputOf(world, 311));
            Assert.Null(CardOf(await world.Stored()));
            Assert.False((await world.Stored()).CardCleared);
            Assert.DoesNotContain("marker", (await world.See()).Text(17));
            await world.Preview(0, null, "sibling", slot: "codex-2");
        }
    }

    [Fact]
    public async Task G21_AClearThatAnEarlierUpgradeMissedIsRepairedAtEveryStart()
    {
        using var world = Desk();
        await world.Preview(-80, null, "sent", sent: true);
        await world.Preview(-70, 311, "card", slot: "codex-2");
        await using var db = world.Factory.CreateDbContext();
        await db.Tasks.Where(t => t.Id == 311).ExecuteDeleteAsync();
        // The column exists already, but its values were never filled in.
        await db.FleetWorkPreviews.ExecuteUpdateAsync(u => u.SetProperty(p => p.TaskIdCleared, false));
        for (var start = 0; start < 2; start++)
        {
            FleetWorkPreviewSchema.EnsureSchema(db);
            Assert.True((await world.Stored()).CardCleared);
            // A deleted card is no statement that there is none.
            Assert.False((await world.Stored("codex-2")).CardCleared);
        }
    }

    // ---- One reading of a first line

    [Fact]
    public async Task G15_ARejectedFirstLineDisplacesNoCard()
    {
        using var world = Desk();
        await world.Preview(-100, 311, "confirmed");
        await world.Preview(-60, null, Header("runner", 29, 322, 8), "p17 runner PR #7");
        Assert.Equal(311, CardOf(await world.Stored()));
        (await world.See(-50)).HasOneWorker(17, 311, 7);
        await world.Preview(-30, null, "marker");
        Assert.Equal(("marker", null), (await OutputOf(world, 311), await OutputOf(world, 322)));
        var view = await world.See();
        Assert.Equal(311, Assert.Single(view.Rows(17)).TaskId);
        Assert.Empty(view.Rows(29));
    }

    [Theory]
    [InlineData("p37 ")]
    [InlineData("")]
    public void G15_ARejectedFirstLineGivesNoEngineOrPullRequest(string project)
    {
        var report = Report37("slot-A", "runner", 311, 7, -25) with
        {
            TaskIdSent = true,
            TaskIdAt = At(-25),
            SummaryText = project + "runner PR #7",
            TerminalTail = Header("runner", 49, 311, 17, "grok")
        };
        var view = See37(Pc37, [report]);
        view.Shows(("slot-A", 311, 7));
        Assert.NotEqual("grok", view.Rows[0].Engine, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void G15_ARejectedFirstLineGivesNoAddress()
    {
        var report = Report37("slot-A", "alpha", 311, 7, -25) with
        {
            TaskIdSent = true,
            TaskIdAt = At(-25),
            SummaryText = "p37 alpha PR #7",
            TerminalTail = $"beta | project 37 | codex | PR #7 | {OtherRepo} | card #311"
        };
        var view = See37(Pc37, [report], links: CardLink());
        Assert.Equal(("alpha", LaneRepo), (Assert.Single(view.Rows).LaneName, view.Rows[0].PullUrl));
        Assert.Null(Assert.Single(view.Lanes).Report.PullUrl);
    }

    [Fact]
    public async Task G16_CardlessRunsOfOneTimeNeverShareAnImage()
    {
        using var world = Desk();
        async Task<string> Run(string name, int project, double at = -20) =>
            FleetWorkPreviewStore.RunOf((await world.Preview(at, null, Header(name, project, null, 917), $"p{project} {name} PR #917", image: Png)).ImageSrc);
        var runs = new[] { await Run("alpha", 17), await Run("beta", 29), await Run("gamma", 17) };
        Assert.Equal(3, runs.Distinct().Count());
        Assert.Equal(runs[2], await Run("gamma", 17));
        Assert.Equal(runs[2], await Run("gamma", 17, -10));
    }

    // ---- Counted processes, leases and dispatches

    [Theory]
    [InlineData("slot-A", 0)]
    [InlineData("slot-A", 1)]
    [InlineData("codex-1", 1)]
    public void G18_AWorkerTakesOnlyAProcessOfItsOwnEngine(string slot, int claude)
    {
        // The report says Claude, whatever its slot is called.
        var report = Report37(slot, "runner", 311, 7, -25);
        report = report with { TerminalTail = report.TerminalTail!.Replace("codex", "Claude") };
        var view = See37(Pc37 with { ClaudeRuns = claude, CodexRuns = 1 }, [report], cards: [Card37(311), Card37(322, -100, "codex-2")]);
        view.Runs((slot, 311), ("codex-2", 322));
        Assert.Equal(0, Assert.Single(view.Board.LanePcs).UnmatchedProcesses);
        // Without an assignment the heading tells of the other engine's process.
        view = See37(Pc37 with { ClaudeRuns = claude, CodexRuns = 1 }, [report], cards: [Card37(311)]);
        view.Runs((slot, 311));
        Assert.Equal(1, Assert.Single(view.Board.LanePcs).UnmatchedProcesses);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void G24_OneLeaseIsOneWorkingLane(bool both)
    {
        var view = See37(Pc37, [Report37("slot-A", "alpha", 311, 7, -5), Report37("slot-B", "beta", 311, 7, -5)],
            both ? [Lease37("slot-A", 311, -60), Lease37("slot-B", 311, -60)] : [Lease37("slot-A", 311, -60)]);
        Assert.Equal([("slot-A", 311), ("slot-B", 311)], view.Board.LiveStrip.Select(b => (b.LaneId, b.TaskId)).Order());
        // Header counts follow the running bots in Working here, including both lanes on this card.
        Assert.Equal((view.Board.WorkingHere.Count, view.Board.WorkingHere.Count), (view.Board.WorkingCount, view.Board.AgentCount));
        Assert.Equal(2, view.Board.WorkingCount);
        Assert.Equal(0, view.Board.IdleCount);
    }

    [Theory]
    [InlineData(false, "Reserved — slot-A runs other work")]
    [InlineData(true, "PR #2 · open")]
    public void G20_AReservationNeedsYouInEveryStage(bool open, string line)
    {
        var links = open ? new Dictionary<int, IReadOnlyList<FleetBoardLink>> { [311] = [new("https://github.com/acme/lane/pull/2", "PR #2", "open", null)] } : null;
        var view = See37(Pc37, [], [Lease37("slot-A", 311, -120), Lease37("slot-A", 322, -70)], links);
        var tile = Assert.Single(view.Board.Columns.SelectMany(c => c.Tiles), t => t.TaskId == 311);
        Assert.Equal((open ? FleetBoardColumn.Review : FleetBoardColumn.Building, true, "Reserved — slot-A runs other work", line),
            (tile.Column, tile.NeedsYou, tile.NeedsYouReason, tile.StatusLine));
        Assert.True(tile.CanReassign);
    }

    // ---- Undoing a failed assignment

    private sealed class Services : IServiceProvider
    {
        public FleetWorkQueueStore? Queue { get; set; }
        public object? GetService(Type type) => type == typeof(FleetWorkQueueStore) ? Queue : null;
    }

    /// <summary>Runs once, after the assignment looked for a lease and before it takes one.</summary>
    private sealed class BeforeTheLease : DbCommandInterceptor
    {
        public Func<Task>? Then { get; set; }
        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData data, InterceptionResult<DbDataReader> result, CancellationToken ct = default)
        {
            if (Then is { } then && command.CommandText.Contains("MAX(") && command.CommandText.Contains("FleetSlotEvents"))
            {
                Then = null;
                await then();
            }
            return result;
        }
    }

    /// <summary>The assignment service as the server wires it, with the queue, on a database whose links cannot be written.</summary>
    private static async Task<(FleetAssignService Assign, FleetLeaseStore Leases, TestClock Clock)> AssignerThatFails(SqliteFileTestFactory factory, int max = 3)
    {
        await using (var db = factory.CreateDbContext())
        {
            db.Add(new Feature
            {
                Name = "B",
                Project = new Project { Id = 29, Name = "TwentyNine" },
                Tasks = [new TaskItem { Id = 322, Name = "Card 322", Status = WorkStatus.InProgress, CreatedAt = At(-9000), UpdatedAt = At(-9000) }]
            });
            await db.SaveChangesAsync();
            await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER no_links BEFORE INSERT ON TaskAttachments BEGIN SELECT RAISE(FAIL, 'no links'); END;");
        }
        var clock = new TestClock { Time = At(-80) };
        var assignments = new FleetAssignmentStore(factory);
        await assignments.HeartbeatAsync(new("pc:Desk", "Desk"));
        await assignments.UpsertAsync(new("pc:Desk", 29, max, 1, ["Codex"], true));
        var beats = new FleetHeartbeatStore(factory, clock, new FleetWorkerOptions());
        var services = new Services();
        services.Queue = new(factory, clock, assignments, beats, services);
        var leases = new FleetLeaseStore(factory, clock, assignments, services);
        return (new(factory, new TaskService(factory, clock: () => clock.Time), new TaskResourceService(factory, new TaskAttachmentStorage(Path.GetTempPath())),
            leases, assignments, beats, clock, services), leases, clock);
    }

    private static FleetAssignRequest Assign322(string slot, string mode = "assign", bool fails = false) =>
        new(322, "pc:Desk", "codex", slot, "test", mode, fails ? "https://github.com/a/b/pull/1" : null, null);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task G09_AFailedAssignmentUndoesOnlyItsOwnLease(bool taken)
    {
        var hook = new BeforeTheLease();
        using var factory = new SqliteFileTestFactory(hook);
        var (assign, leases, clock) = await AssignerThatFails(factory);
        FleetTaskLeaseView? direct = null;
        if (taken)
            hook.Then = async () =>
            {
                direct = await leases.AcquireAsync(322, new("pc:Desk", "codex-1", "Codex"));
                clock.Time = At(-70);
            };
        await Assert.ThrowsAnyAsync<Exception>(() => assign.ExecuteAsync(Assign322("codex-1", fails: true)));
        await using var db = factory.CreateDbContext();
        if (!taken)
        {
            Assert.Empty(await db.FleetTaskLeases.ToListAsync());
            Assert.Equal(["rolledBack"], await db.FleetTaskLeaseHistories.Select(h => h.EndReason).ToListAsync());
            return;
        }
        var left = await db.FleetTaskLeases.AsNoTracking().SingleAsync();
        Assert.Equal((direct!.Id, direct.AcquiredAt, direct.HeartbeatAt, direct.ExpiresAt), (left.Id, left.AcquiredAt, left.HeartbeatAt, left.ExpiresAt));
        Assert.Empty(await db.FleetTaskLeaseHistories.ToListAsync());
    }

    [Fact]
    public async Task G09_ALeaseThatWasRenewedSinceIsNotUndone()
    {
        using var factory = new SqliteFileTestFactory();
        var (_, leases, clock) = await AssignerThatFails(factory);
        var mine = await leases.TakeAsync(322, new("pc:Desk", "codex-1", "Codex"));
        Assert.Null(mine.Before);
        clock.Time = At(-70);
        var renewed = await leases.TakeAsync(322, new("pc:Desk", "codex-1", "Codex"));
        Assert.Equal(mine.Lease, renewed.Before);
        // The first attempt fails after the second one went through.
        await leases.UndoAsync(mine);
        Assert.Equal(renewed.Lease, await leases.GetAsync(322));
        await leases.UndoAsync(renewed);
        Assert.Equal(mine.Lease, await leases.GetAsync(322));
    }

    [Theory]
    [InlineData("codex-2", "reassign", FleetWorkQueueStatuses.Dispatched)]
    [InlineData("codex-1", "assign", FleetWorkQueueStatuses.Dispatched)]
    [InlineData("codex-1", "assign", FleetWorkQueueStatuses.Queued)]
    public async Task G10_AFailedAttemptLeavesTheDispatchAsItWas(string slot, string mode, string status)
    {
        using var factory = new SqliteFileTestFactory();
        var (assign, _, clock) = await AssignerThatFails(factory);
        var first = await assign.ExecuteAsync(Assign322("codex-1"));
        await using var db = factory.CreateDbContext();
        var dispatched = status == FleetWorkQueueStatuses.Dispatched;
        db.Add(new FleetWorkQueueItem
        {
            TaskId = 322,
            ProjectId = 29,
            Position = 1,
            QueuedBy = "test",
            Status = status,
            PreviousStatus = (int)WorkStatus.Todo,
            DispatchedMachineId = dispatched ? "pc:Desk" : null,
            DispatchedLaneId = dispatched ? "codex-1" : null,
            DispatchedLeaseId = dispatched ? first.LeaseId : null,
            DispatchedAt = dispatched ? At(-80) : null
        });
        await db.SaveChangesAsync();
        // The link fails first. With only the claim's evidence failing, the dispatch has been written by then.
        foreach (var late in new[] { false, true })
        {
            if (late) await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER no_claims BEFORE INSERT ON FleetSlotEvents WHEN NEW.Kind = 'claim' BEGIN SELECT RAISE(FAIL, 'no claims'); END;");
            clock.Time = clock.Time.AddSeconds(15);
            await Assert.ThrowsAnyAsync<Exception>(() => assign.ExecuteAsync(Assign322(slot, mode, fails: !late)));
            var item = await db.FleetWorkQueueItems.AsNoTracking().SingleAsync();
            Assert.Equal((status, dispatched ? "codex-1" : null, dispatched ? first.LeaseId : null, dispatched ? At(-80) : (DateTime?)null, (int)WorkStatus.Todo, 1),
                (item.Status, item.DispatchedLaneId, item.DispatchedLeaseId, item.DispatchedAt, item.PreviousStatus, item.Position));
            var lease = await db.FleetTaskLeases.AsNoTracking().SingleAsync();
            Assert.Equal((first.LeaseId, "codex-1"), (lease.Id, lease.LaneId));
            Assert.Equal(WorkStatus.InProgress, await db.Tasks.Where(t => t.Id == 322).Select(t => t.Status).SingleAsync());
        }
    }

    [Fact]
    public async Task G27_TheAuditEndsWithWhatTheRollbackRestored()
    {
        using var factory = new SqliteFileTestFactory();
        var (assign, _, clock) = await AssignerThatFails(factory);
        await assign.ExecuteAsync(Assign322("codex-1"));
        clock.Time = At(-40);
        await Assert.ThrowsAnyAsync<Exception>(() => assign.ExecuteAsync(Assign322("codex-1", fails: true)));
        await using var db = factory.CreateDbContext();
        async Task<DateTime> Last(string type, string field)
        {
            var json = await db.ActivityEvents.Where(e => e.EntityType == type && e.AfterJson!.Contains(field)).OrderBy(e => e.Id).Select(e => e.AfterJson!).LastAsync();
            return System.Text.Json.JsonDocument.Parse(json).RootElement.GetProperty(field).GetDateTime();
        }
        var lease = await db.FleetTaskLeases.AsNoTracking().SingleAsync();
        Assert.Equal(At(-80), lease.HeartbeatAt);
        Assert.Equal(lease.ExpiresAt, await Last("FleetTaskLease", "expiresAt"));
        Assert.Equal(await db.Tasks.Where(t => t.Id == 322).Select(t => t.ClaimedAt).SingleAsync(), await Last("Task", "claimedAt"));
    }

    // ---- Cost

    [Fact]
    public async Task G23_OneWriteStaysCheapWhenManySlotsShareAName()
    {
        using var world = new World();
        await using (var db = world.Factory.CreateDbContext())
        {
            for (var n = 0; n < 24; n++)
            {
                for (var j = 0; j < 20; j++)
                {
                    var at = At(-600 + j * 28);
                    db.Add(new FleetSlotEvent { Kind = FleetSlotEventKinds.Preview, MachineId = "pc:Desk", LaneId = "slot-" + n, At = at, ReportedAt = at, ReceivedAt = at, LaneName = "runner", HeaderSent = true, HeaderTaskId = 311 });
                    db.Add(new FleetSlotEvent { Kind = FleetSlotEventKinds.Heartbeat, MachineId = "pc:Desk", LaneId = "runner", At = at.AddSeconds(2), ReportedAt = at.AddSeconds(2), ReceivedAt = at.AddSeconds(2), TaskId = 311 });
                }
                db.Add(new FleetWorkPreview { MachineId = "pc:Desk", LaneId = "slot-" + n, CapturedAt = At(-68), UpdatedAt = At(-68), Kind = "terminal", TerminalTail = "sample" });
            }
            await db.SaveChangesAsync();
        }
        // The same limit as for distinct names. This was 160 MiB.
        var (thread, before) = (Environment.CurrentManagedThreadId, GC.GetAllocatedBytesForCurrentThread());
        await world.Preview(0, null, "next", slot: "slot-0");
        var used = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(thread, Environment.CurrentManagedThreadId);
        Assert.InRange(used, 1, 60L << 20);
    }

    [Fact]
    public async Task G26_ListingPreviewsReadsNoImage()
    {
        using var world = new World();
        await using (var db = world.Factory.CreateDbContext())
        {
            var image = new byte[FleetWorkPreviewStore.MaxImageBytes];
            for (var n = 0; n < 16; n++)
                db.Add(new FleetWorkPreview { MachineId = "pc:Desk", LaneId = "slot-" + n, CapturedAt = Now, Kind = "screenshot", ContentType = "image/png", ImageBytes = n == 0 ? null : image });
            await db.SaveChangesAsync();
        }
        await world.Store.ListAsync();
        var (thread, before) = (Environment.CurrentManagedThreadId, GC.GetAllocatedBytesForCurrentThread());
        var views = await world.Store.ListAsync();
        var used = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(thread, Environment.CurrentManagedThreadId);
        Assert.Equal(15, views.Count(v => v.HasImage));
        // The images alone are 3.75 MiB.
        Assert.InRange(used, 1, 1L << 20);
        Assert.Equal(FleetWorkPreviewStore.MaxImageBytes, (await world.Store.GetImageAsync("pc:Desk/slot-1"))!.Value.Bytes.Length);
    }

    [Fact]
    public async Task G26_TheListedMetadataIsComplete()
    {
        using var world = Desk();
        await using var db = world.Factory.CreateDbContext();
        var row = new FleetWorkPreview { MachineId = "pc:Desk", LaneId = "codex-1", Kind = "terminal" };
        var columns = typeof(FleetWorkPreview).GetProperties().Where(p => p.Name is not (nameof(FleetWorkPreview.Id) or nameof(FleetWorkPreview.ImageBytes))).ToArray();
        foreach (var column in columns)
        {
            var type = Nullable.GetUnderlyingType(column.PropertyType) ?? column.PropertyType;
            // A property that is added later has to be read here too.
            column.SetValue(row, type == typeof(bool) ? true : type == typeof(DateTime) ? At(columns.Length) : type == typeof(int) ? column.Name.EndsWith("TaskId") ? 311 : 7 : column.Name);
        }
        db.Add(row);
        await db.SaveChangesAsync();
        var read = (await db.FleetWorkPreviews.AsNoTracking().Select(FleetWorkPreviewStore.WithoutImage).SingleAsync()).Row;
        Assert.All(columns, column => Assert.Equal(column.GetValue(row), column.GetValue(read)));
    }
}
