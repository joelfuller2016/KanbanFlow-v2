#pragma warning disable BL0006 // The frames are the only way to see what the component draws without a browser.
using System.Reflection;
using KanbanFlow.Components.Shared;
using KanbanFlow.Data;
using KanbanFlow.Models;
using KanbanFlow.Services;
using KanbanFlow.Services.ExternalSync;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Tests;

/// <summary>One regression test, with its controls, for every finding of the eighth review (F01 to F25).</summary>
public partial class FleetSlotEvidenceTests
{
    private static readonly TeamMachine Pc37 = new("Desk", true) { FromHeartbeat = true, SampleAt = Now };

    private static TaskItem Card37(int id, double? claimed = null, string slot = "slot-A") => new()
    {
        Id = id, Name = "Card " + id, Status = WorkStatus.InProgress, CreatedAt = At(-90000), UpdatedAt = claimed is double at ? At(at) : Now,
        Assignee = claimed is null ? null : "pc:Desk · Codex · " + slot, ClaimedAt = claimed is double since ? At(since) : null
    };

    /// <summary>A full report of one lane, as the reporter sends it.</summary>
    private static FleetWorkPreviewView Report37(string slot, string name, int? card, int pull, double at, string? url = null) =>
        new(1, "pc:Desk", slot, card, "terminal", $"{name} PR #{pull}",
            $"{name} | codex | PR #{pull} | fix/{name} | {(card is int id ? $"card #{id}" : "no linked card")}\n{url ?? name}", null, null, false, At(at), "pc:Desk/" + slot);

    private static FleetTaskLeaseView Lease37(string slot, int card, double acquired) =>
        new(card, card, 37, "pc:Desk", slot, "Codex", 600, At(acquired), Now, At(480));

    private sealed record View37(FleetBoardModel Board, IReadOnlyList<FleetPlacedLane> Lanes)
    {
        public FleetLaneRow[] Rows => [.. Board.LanePcs.SelectMany(p => p.Rows)];
        public int?[] Building => [.. Board.Columns.Single(c => c.Column == FleetBoardColumn.Building).Tiles.Where(t => !t.NeedsYou).Select(t => t.TaskId)];

        /// <summary>Every view shows exactly these workers: slot, card and pull request.</summary>
        public void Shows(params (string Slot, int? Card, int? Pull)[] workers)
        {
            Assert.Equal(workers.Order(), Rows.Select(r => (r.SlotId, r.TaskId, r.PullNumber)).Order());
            Assert.Equal(workers.Order(), Lanes.Select(l => (l.Report.SlotId, l.Report.TaskId, l.Report.PullNumber)).Order());
        }

        /// <summary>The live strip, both counters and the promoted cards.</summary>
        public void Runs(params (string Slot, int? Card)[] workers)
        {
            Assert.Equal(workers.Order(), Board.LiveStrip.Select(b => (b.LaneId, b.TaskId)).Order());
            Assert.Equal((workers.Length, workers.Length), (Board.RunningLanes(), Board.LiveStrip.Count));
            Assert.Equal(workers.Select(w => w.Card).Order(), Building.Order());
        }
    }

    /// <summary>Both views of one PC of project 37, without the store.</summary>
    private static View37 See37(
        TeamMachine machine, FleetWorkPreviewView[] previews, FleetTaskLeaseView[]? leases = null,
        Dictionary<int, IReadOnlyList<FleetBoardLink>>? links = null, TaskItem[]? cards = null, params int[] queued)
    {
        cards ??= [Card37(311), Card37(322)];
        var owners = cards.ToDictionary(c => c.Id, _ => 37);
        var projects = new Dictionary<string, int> { ["Desk"] = 37 };
        var board = WithQueued(new FleetBoardInput(
            new Project { Id = 37, Name = "P37" }, cards, [machine], leases ?? [], previews, links ?? [], [], null, Now) { CardProjects = owners, MachineProjects = projects }, queued);
        return new(board, FleetLaneReportSet.Place(previews, leases ?? [], owners, projects, Now, [machine],
            cards.Select(c => FleetSlotAssignment.From(c, 37, Now)).OfType<FleetSlotAssignment>().ToArray()));
    }

    [Theory]
    [InlineData(" | SLOW: running 60 min (flag over 48 min)", 60)]
    [InlineData("\nstarted 2026-12-30 13:20, running 2 min", 2)]
    [InlineData("\nstarted 2026-12-30 13:20, running 500000 min", 500000)]
    public async Task F01_ARunningTimeNeverStopsThePreview(string tail, int minutes)
    {
        using var world = Desk();
        await world.Preview(-5, 311, "runner | codex | PR #917 | feat/x | card #311" + tail);
        Assert.Equal((311, "runner"), ((await world.Stored()).TaskId, (await world.Stored()).LaneName));
        Assert.Equal(At(-5).AddMinutes(-minutes), Assert.Single((await world.See()).Lanes).Report.StartedAt);
        // A row from an older version goes through the same reader on the first write of any slot.
        await using (var db = world.Factory.CreateDbContext()) await db.FleetSlotEvents.ExecuteDeleteAsync();
        await world.Preview(-3, 312, "sibling", slot: "codex-2");
        Assert.Equal(2, (await world.Store.ListAsync()).Count);
        // The oldest date there is leaves no room for the running time.
        await world.Store.UpsertAsync(new("pc:Desk", "codex-3", null, "terminal", null, "x | codex | PR #1 | b | no linked card" + tail, null, null, null, DateTimeOffset.MinValue));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task F02_AnEndedLeaseGivesNothingAfterItsEnd(bool earlierEvent, bool overlapping)
    {
        using var world = Desk();
        world.Enabled = [("pc:Desk", 17)];
        if (earlierEvent) await world.Preview(-110, null, "previous");
        if (overlapping) await world.Lease(-100, 311);
        await world.Lease(-80, 322, ended: -60);
        await world.Preview(-5, null, "marker PR #888");
        var stored = await world.Stored();
        Assert.Equal((null, overlapping ? 311 : null), (stored.TaskId, stored.HolderId));
        Assert.Null(await world.Store.GetAsync("task:322"));
        (await world.See()).HasOneWorker(17, overlapping ? 311 : null, 888, "marker");
    }

    [Fact]
    public async Task F02_ACaptureInsideTheLeaseBelongsToIt()
    {
        using var world = Desk();
        await world.Lease(-100, 311);
        await world.Lease(-80, 322, ended: -60);
        await world.Preview(-70, null, "marker PR #888", arrives: -5);
        Assert.Equal(322, (await world.Stored()).HolderId);
    }

    [Fact]
    public async Task F02_AnExpiredLeaseEndsAtItsExpiryAndNotWhenItIsSwept()
    {
        using var world = Desk();
        await world.Preview(-120, null, "before");
        await using (var db = world.Factory.CreateDbContext())
        {
            db.Add(new FleetTaskLeaseHistory
            {
                TaskId = 322, MachineId = "pc:Desk", LaneId = "codex-1", Provider = "Codex", TtlSeconds = 20, AcquiredAt = At(-80),
                HeartbeatAt = At(-80), ExpiresAt = At(-60), EndedAt = At(-4), EndReason = "expired"
            });
            await db.SaveChangesAsync();
        }
        await world.Beat(-15, 311);
        await world.Preview(-5, null, "marker PR #888", arrives: 0);
        Assert.Equal(311, (await world.Stored()).HolderId);
        (await world.See()).HasOneWorker(17, 311, 888, "marker");
    }

    [Fact]
    public async Task F02_TheClaimOfAnEndedLeaseEndsWithIt()
    {
        using var world = Desk();
        world.Enabled = [("pc:Desk", 17)];
        await world.Lease(-80, 322, ended: -60);
        await using (var db = world.Factory.CreateDbContext())
            await FleetSlotLedger.RememberClaimAsync(db, "pc:Desk", "codex-1", 322, At(-79), At(-79), default);
        await world.Preview(-5, null, "marker PR #888");
        Assert.Null((await world.Stored()).HolderId);
        (await world.See()).HasOneWorker(17, null, 888, "marker");
    }

    [Theory]
    [InlineData("header")]
    [InlineData("heartbeat")]
    public async Task F03_OfTwoStatementsWithOneTimeTheLastToArriveCounts(string other)
    {
        foreach (var sentLast in new[] { true, false })
        {
            using var world = Desk();
            Func<Task> card = () => world.Preview(-40, 311, "sent"), rival = () => other == "header"
                ? world.Preview(-40, null, "runner | project 29 | codex | PR #9 | branch | card #322") : world.Beat(-40, 322);
            await (sentLast ? rival : card)();
            await (sentLast ? card : rival)();
            await world.Preview(-10, null, "continuation");
            var stored = await world.Stored();
            Assert.Equal(sentLast ? 311 : 322, stored.TaskId ?? stored.HolderId);
        }
    }

    [Theory]
    [InlineData(311, 322)]
    [InlineData(322, 311)]
    public async Task F03_TheSlotAndThePcAgreeOnTwoHeartbeatsOfOneTime(int first, int last)
    {
        using var world = Desk();
        await world.Beat(-50, first);
        await world.Beat(-50, last);
        var beats = new FleetHeartbeatStore(world.Factory, world.Clock, new FleetWorkerOptions());
        Assert.Equal(last, Assert.Single((await beats.SlotBeatsAsync(default))["Desk"]).CardId);
        Assert.Equal(last, Assert.Single(await beats.ListAsync(default)).CardId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task F03_AClearOfTheSameTimeAsACardIsStillAClear(bool cardFirst)
    {
        using var world = Desk();
        await world.Lease(-80, 322);
        if (cardFirst) await world.Preview(-30, 311, "first");
        await world.Preview(-30, null, "clear marker", sent: true);
        Assert.True((await world.Stored()).CardCleared);
        (await world.See()).HasOneWorker(29, null, null, "clear marker");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task F04_AnotherSlotsFastClockDoesNotOrderThisSlot(bool sibling)
    {
        using var world = Desk();
        if (sibling) await world.Preview(240, 311, "ahead", slot: "codex-2", arrives: 0);
        await world.Preview(5, 311, "old");
        var stored = await world.Preview(100, 322, "new", arrives: 10);
        Assert.Equal((322, "new", At(10)), (stored.TaskId, stored.TerminalTail, stored.CapturedAt));
    }

    /// <summary>The table as an older version made it, which compares slot names by case.</summary>
    private static Task OlderTable(AppDbContext db, params (string Slot, int? Card, bool Sent, double? SentAt, string Text, double At)[] rows) =>
        OlderTableAt(db, null, rows);

    /// <param name="arrived">When every row reached the server, when that is not at its capture.</param>
    private static async Task OlderTableAt(AppDbContext db, double? arrived, (string Slot, int? Card, bool Sent, double? SentAt, string Text, double At)[] rows)
    {
        await db.Database.ExecuteSqlRawAsync("DROP TABLE FleetWorkPreviews");
        await db.Database.ExecuteSqlRawAsync("DROP TABLE FleetSlotEvents");
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE FleetWorkPreviews (
                Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT, MachineId TEXT NOT NULL, LaneId TEXT NOT NULL, TaskId INTEGER NULL,
                TaskIdSent INTEGER NOT NULL DEFAULT 0, TaskIdAt TEXT NULL, Kind TEXT NOT NULL, SummaryText TEXT NULL, TerminalTail TEXT NULL,
                DiffSummary TEXT NULL, ContentType TEXT NULL, ImageBytes BLOB NULL, CapturedAt TEXT NOT NULL, UpdatedAt TEXT NOT NULL)
            """);
        foreach (var row in rows)
            await db.Database.ExecuteSqlRawAsync("""
                INSERT INTO FleetWorkPreviews (MachineId, LaneId, TaskId, TaskIdSent, TaskIdAt, Kind, TerminalTail, CapturedAt, UpdatedAt)
                VALUES ('pc:Desk', {0}, {1}, {2}, {3}, 'terminal', {4}, {5}, {6})
                """, row.Slot, row.Card!, row.Sent, row.SentAt is double at ? At(at) : null!, row.Text, At(row.At), At(arrived ?? row.At));
        FleetWorkPreviewSchema.EnsureSchema(db);
        FleetWorkPreviewSchema.EnsureSchema(db);
    }

    [Theory]
    [InlineData("prior", true)]
    [InlineData("runner | project 29 | codex | PR #9 | branch | card #322", false)]
    public async Task F05_MergingSpellingsKeepsTheCardOfTheOlderOne(string prior, bool sent)
    {
        using var world = Desk();
        await using var db = world.Factory.CreateDbContext();
        await OlderTable(db, ("codex-1", sent ? 322 : null, sent, sent ? -60 : null, prior, -60), ("CODEX-1", null, false, null, "later", -20));
        var stored = await world.Stored();
        Assert.Equal((322, "later"), (stored.TaskId ?? stored.HolderId, stored.TerminalTail));
        await world.Preview(-5, null, "marker PR #888");
        (await world.See()).HasOneWorker(29, 322, 888, "marker");
    }

    [Theory]
    [InlineData("runner | project 29 | codex | PR #995 | old | card #322", 322, false)]
    [InlineData("runner | project 29 | codex | PR #995 | old | no linked card", null, true)]
    public async Task F06_TheFirstLineOfAnOlderRowStillCounts(string line, int? card, bool cleared)
    {
        using var world = Desk();
        world.Enabled = [("pc:Desk", 29)];
        await using (var db = world.Factory.CreateDbContext())
        {
            db.Add(new FleetWorkPreview { MachineId = "pc:Desk", LaneId = "codex-1", Kind = "terminal", TerminalTail = line, CapturedAt = At(-40), UpdatedAt = At(-40) });
            await db.SaveChangesAsync();
        }
        await world.Preview(-5, null, "marker PR #888");
        var stored = await world.Stored();
        Assert.Equal((card, cleared, "runner"), (stored.TaskId ?? stored.HolderId, stored.CardCleared, stored.LaneName));
        (await world.See()).HasOneWorker(29, card, 888, "marker");
    }

    [Theory]
    [InlineData(null)]
    [InlineData(-7200d)]
    public async Task F07_ASlotLongGoneDoesNotOwnItsNameToday(double? former)
    {
        using var world = Desk();
        if (former is double at) await world.Preview(at, 312, "ancient", slot: "runner");
        await world.Preview(-90, 311, "runner | codex | PR #911 | feat/a | card #311", "runner PR #911");
        await world.Beat(-60, 322, "runner");
        await world.Preview(-15, null, "marker PR #922");
        Assert.Equal(322, (await world.Stored()).HolderId);
        (await world.See()).HasOneWorker(29, 322, 922, "marker");
        // The answer stays the same when the heartbeat is too old to help.
        await world.Preview(700, null, "marker PR #922");
        var lane = Assert.Single((await world.See(700)).Lanes);
        Assert.Equal((29, 322, 922), (lane.ProjectId, lane.Report.TaskId, lane.Report.PullNumber));
    }

    [Fact]
    public async Task F07_ANameMeansNoSlotThatHadNotUsedItYet()
    {
        using var world = Desk();
        world.Enabled = [("pc:Desk", 17)];
        await world.Preview(-90, 311, "runner | codex | PR #911 | topic | card #311", "runner PR #911");
        await world.Beat(-60, 322, "runner");
        await world.Preview(-15, null, "other marker", "runner PR #888", slot: "codex-2");
        var stored = await world.Stored("codex-2");
        Assert.Equal((null, null, false), (stored.TaskId, stored.HolderId, stored.CardCleared));
        var view = await world.See();
        Assert.DoesNotContain(view.Lanes, l => l.Report.SlotId == "codex-2" && l.Report.TaskId == 322);
        Assert.DoesNotContain(view.Lanes, l => l.Report.TaskId == 322 && l.Report.PullNumber == 888);
        Assert.DoesNotContain("other marker", view.Text(29));
        Agree(view);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task F08_APreviewDoesNotSettleWhichMachineAClaimMeans(bool twin)
    {
        using var world = Desk(-120, new FleetLane("codex-1", "working", "PR #917"));
        if (twin) world.Has(new TeamMachine("Desk", null) { IsVm = true, Power = "running" });
        await world.Claim(-150, 322);
        for (var i = 0; i < 2; i++)
        {
            var view = await world.See();
            if (twin)
            {
                Assert.Empty(view.Rows(29));
                Assert.DoesNotContain("marker", view.Text(29));
                var lane = Assert.Single(view.Lanes);
                Assert.Equal((null, null, 917), (lane.ProjectId, lane.Report.TaskId, lane.Report.PullNumber));
            }
            else view.HasOneWorker(29, 322, 917);
            await world.Preview(-5 + i, null, "marker PR #917");
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(true, true)]
    public async Task F09_AFailedAssignmentLeavesNoClaim(bool fails, bool leaves = false)
    {
        using var world = Desk();
        await world.Preview(-120, 311, "original");
        var assignments = new FleetAssignmentStore(world.Factory);
        await assignments.HeartbeatAsync(new("pc:Desk", "Desk"));
        await assignments.UpsertAsync(new("pc:Desk", 29, 2, 1, ["Codex"], true));
        using var caller = new CancellationTokenSource();
        var assign = new FleetAssignService(world.Factory, new TaskService(world.Factory, clock: () => { if (leaves) caller.Cancel(); return world.Clock.Time; }),
            new TaskResourceService(world.Factory, new TaskAttachmentStorage(Path.GetTempPath())), new FleetLeaseStore(world.Factory, world.Clock, assignments),
            assignments, new FleetHeartbeatStore(world.Factory, world.Clock, new FleetWorkerOptions()), world.Clock);
        world.Clock.Time = At(-60);
        await using var db = world.Factory.CreateDbContext();
        if (fails && !leaves) await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER no_links BEFORE INSERT ON TaskAttachments BEGIN SELECT RAISE(FAIL, 'no links'); END;");
        var request = new FleetAssignRequest(322, "pc:Desk", "codex", "codex-1", "test", "assign", "https://github.com/a/b/pull/1", null);
        if (fails) await Assert.ThrowsAnyAsync<Exception>(() => assign.ExecuteAsync(request, caller.Token));
        else await assign.ExecuteAsync(request, caller.Token);
        Assert.Equal(fails ? 0 : 1, await db.FleetSlotEvents.CountAsync(v => v.Kind == FleetSlotEventKinds.Claim));
        Assert.Equal(fails ? 0 : 1, await db.FleetTaskLeases.CountAsync());
        await world.Preview(-10, null, "marker PR #917");
        var stored = await world.Stored();
        Assert.Equal(fails ? 0 : 322, stored.HolderId ?? 0);
        // Without its claim or its lease nothing is left of the assignment that failed.
        if (fails) Assert.DoesNotContain((await world.See()).Lanes, l => l.Report.TaskId == 322);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task F10_AFirstLineWithoutACardIsAClear(bool sent, bool continued)
    {
        using var world = Desk();
        world.Enabled = [("pc:Desk", 17)];
        await world.Lease(-80, 322);
        await world.Preview(-15, null, "runner | project 29 | codex | PR #888 | topic | no linked card\nmarker", "p29 runner PR #888", sent);
        if (continued) await world.Preview(-10, null, "marker PR #888", "p29 runner PR #888");
        Assert.Equal((null, null, true), ((await world.Stored()).TaskId, (await world.Stored()).HolderId, (await world.Stored()).CardCleared));
        var view = await world.See();
        view.HasOneWorker(29, null, 888, "marker");
        Assert.False(Assert.Single(view.Rows(29)).CardUnknown);
        // The older lease may still tell the engine.
        Assert.Equal("Codex", view.Rows(29)[0].Engine);
        // A lease from after the line counts again.
        await world.Lease(-5, 333);
        Assert.Equal(333, Assert.Single((await world.See()).Rows(29)).TaskId);
    }

    [Theory]
    [InlineData("runner | project 17 | codex | PR #917 | topic | no linked card\nold", "p17 runner PR #917", true)]
    [InlineData("runner | project 17 | codex | PR #917 | topic | no linked card\nold", "p17 runner PR #917", false)]
    [InlineData("old clipped", "p17 runner PR #917", true)]
    [InlineData("old plain PR #917", null, true)]
    public async Task F11_AHeartbeatAfterAClearStartsNewWork(string text, string? summary, bool sent)
    {
        using var world = Desk();
        world.Enabled = [("pc:Desk", 17)];
        await world.Preview(-40, null, text, summary, sent);
        await world.Beat(-10, 322);
        var view = await world.See();
        view.HasOneWorker(29, 322, null);
        Assert.DoesNotContain("old", view.Text(17) + view.Text(29));
        // A heartbeat of a sibling afterwards changes nothing.
        await world.Beat(-5, 312, "codex-2");
        view = await world.See();
        Assert.Equal((322, null), (Assert.Single(view.Rows(29)).TaskId, view.Rows(29)[0].PullNumber));
        Agree(view);
    }

    [Theory]
    [InlineData("runner | project 17 | codex | PR #917 | topic | card #311\nold", "p17 runner PR #917", false)]
    [InlineData("runner | project 17 | codex | PR #917 | topic | card #311\nold", "p17 runner PR #917", true)]
    [InlineData("old clipped", "p17 runner PR #917", false)]
    [InlineData("old plain PR #917", null, false)]
    [InlineData("old plain PR #917", null, true)]
    public async Task F11_TheSecondRunOfACardDoesNotShowTheFirst(string text, string? summary, bool sibling)
    {
        using var world = Desk();
        await world.Preview(-80, 311, text, summary);
        await world.Beat(-30, 322);
        await world.Beat(-10, 311);
        if (sibling) await world.Beat(-5, 333, "codex-2");
        var view = await world.See();
        Assert.DoesNotContain("old", view.Text(17));
        Assert.Equal((311, null), (Assert.Single(view.Rows(17)).TaskId, view.Rows(17)[0].PullNumber));
        Agree(view);
        // Output from the second run counts.
        await world.Preview(-3, 311, "next PR #918");
        view = await world.See();
        Assert.Equal((311, 918), (Assert.Single(view.Rows(17)).TaskId, view.Rows(17)[0].PullNumber));
        Assert.Contains("next", view.Text(17));
    }

    [Theory]
    [InlineData(-60, false)]
    [InlineData(-400, true)]
    public void F11_ALeaseTakenAgainOnOneCardIsANewRun(double acquired, bool shown)
    {
        var old = Report37("slot-A", "w", 322, 917, -300) with { SummaryText = "PR #917", TerminalTail = "first-run PR #917", TaskIdSent = true, TaskIdAt = At(-300) };
        var view = See37(Pc37, [old], [Lease37("slot-A", 322, acquired)], cards: [Card37(322)]);
        view.Shows(("slot-A", 322, shown ? 917 : null));
        Assert.Equal(shown, Assert.Single(view.Board.LiveStrip).Preview.FallbackText.Contains("first-run"));
    }

    [Theory]
    [InlineData("no linked card")]
    [InlineData("card #411")]
    [InlineData("card #311")]
    public void F12_ASentCardTakesNothingFromAFirstLineThatDisagrees(string card)
    {
        var preview = Report37("slot-A", "runner", 322, 917, -15) with
        {
            TaskIdSent = true, SummaryText = "p37 runner PR #922", TerminalTail = $"runner | project 17 | grok | PR #917 | branch/old | {card}\nold marker"
        };
        var view = See37(Pc37, [preview]);
        view.Shows(("slot-A", 322, 922));
        Assert.Equal((null, null), (view.Rows[0].Engine, view.Rows[0].Branch));
        // What was sent is shown as it was sent.
        Assert.Contains("old marker", Assert.Single(view.Board.LiveStrip).Preview.TerminalTail);
        // A line that agrees still gives all of it.
        view = See37(Pc37, [preview with { TerminalTail = "runner | project 37 | grok | PR #922 | branch/new | card #322" }]);
        view.Shows(("slot-A", 322, 922));
        Assert.Equal(("Grok", "branch/new"), (view.Rows[0].Engine, view.Rows[0].Branch));
    }

    [Theory]
    [InlineData(null, -240)]
    [InlineData("feature/repo", -240)]
    [InlineData("slot-B", -240)]
    [InlineData(null, -20)]
    public void F13_ASiblingsReportLeavesTheHeartbeatOfTheOneRunningSlot(string? named, double reported)
    {
        var machine = Pc37 with { CurrentCardId = 322, EngineStatus = "marker-B PR #922", WorktreeBranch = named, Lanes = [new("slot-B", "working")], InventoryAt = At(-5) };
        See37(machine, []).Shows(("slot-B", 322, 922));
        var view = See37(machine, [Report37("slot-A", "alpha", 311, 917, reported)]);
        view.Shows(("slot-A", 311, 917), ("slot-B", 322, 922));
        if (reported < -180) view.Runs(("slot-B", 322));
        else view.Runs(("slot-A", 311), ("slot-B", 322));
    }

    [Theory]
    [InlineData("beta", false, true)]
    [InlineData("beta", false, false)]
    [InlineData("feat/x", false, false)]
    [InlineData("feat/x", true, false)]
    public async Task F13_ABranchNameOrAClippedReportIsNotAnotherSlot(string branch, bool clipped, bool inventoried)
    {
        using var world = inventoried ? Desk(-45, new("alpha", "working"), new("beta", "working")) : new World();
        await world.Preview(-50, 311, clipped ? "clipped" : $"alpha | project 17 | codex | PR #917 | {branch} | card #311", "p17 alpha PR #917", slot: "alpha");
        await world.Beat(-10, 322, "beta", codex: 0);
        var view = await world.See();
        Assert.Equal(("beta", 322), (Assert.Single(view.Rows(29)).SlotId, view.Rows(29)[0].TaskId));
        Assert.Equal((1, 322), (view.Boards[29].RunningLanes(), Assert.Single(view.Boards[29].LiveStrip).TaskId));
        Assert.Contains(view.Boards[29].Columns.Single(c => c.Column == FleetBoardColumn.Building).Tiles, t => t.TaskId == 322);
        Assert.Equal(("alpha", 311, 917), (Assert.Single(view.Rows(17)).SlotId, view.Rows(17)[0].TaskId, view.Rows(17)[0].PullNumber));
        Agree(view);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void F14_EveryFreshHeartbeatOfANamedSlotIsAWorker(bool inventoried)
    {
        var machine = Pc37 with
        {
            WorktreeBranch = "slot-B", CurrentCardId = 322, EngineStatus = "card #322 PR #922",
            SlotBeats = [new("slot-A", 311, At(-10)), new("slot-B", 322, Now)]
        };
        if (inventoried) machine = machine with { Lanes = [new("slot-A", "working"), new("slot-B", "working")], InventoryAt = Now };
        var view = See37(machine, []);
        view.Shows(("slot-A", 311, null), ("slot-B", 322, 922));
        view.Runs(("slot-A", 311), ("slot-B", 322));
        // One that is quiet, or that a newer inventory shows idle, has ended.
        See37(machine with { SlotBeats = [new("slot-A", 311, At(-200)), new("slot-B", 322, Now)], Lanes = [] }, []).Runs(("slot-B", 322));
        See37(machine with { Lanes = [new("slot-A", "idle"), new("slot-B", "working")], InventoryAt = At(-5) }, []).Runs(("slot-B", 322));
    }

    [Fact]
    public async Task F14_TwoSlotsKnownOnlyFromHeartbeatsAreBothListed()
    {
        using var world = new World();
        await world.Beat(-30, 311, "alpha", codex: 0);
        await world.Beat(-10, 322, "beta", codex: 0);
        var view = await world.See();
        Assert.Equal([("alpha", 17, 311), ("beta", 29, 322)], view.Lanes.Select(l => (l.Report.SlotId, l.ProjectId!.Value, l.Report.TaskId!.Value)).Order());
        Assert.Equal((1, 1), (view.Boards[17].RunningLanes(), view.Boards[29].RunningLanes()));
        Agree(view);
    }

    [Theory]
    [InlineData(2, true)]
    [InlineData(1, false)]
    public void F14_AnAssignedProcessStaysBesideASiblingsReport(int processes, bool shown)
    {
        var view = See37(Pc37 with { CodexRuns = processes }, [Report37("codex-1", "alpha", 311, 917, -20)], cards: [Card37(311), Card37(322, -45, "codex-2")]);
        if (shown)
        {
            view.Shows(("codex-1", 311, 917), ("codex-2", 322, null));
            view.Runs(("codex-1", 311), ("codex-2", 322));
        }
        // The only process is the lane that reports.
        else view.Shows(("codex-1", 311, 917));
    }

    [Theory]
    [InlineData("codex-1")]
    [InlineData(null)]
    [InlineData("feature/repo")]
    public async Task F15_AHeartbeatForTheOnlySlotPlacesItsOutput(string? named)
    {
        using var world = Desk(-65);
        world.Enabled = [("pc:Desk", 17)];
        await world.Preview(-15, null, "marker PR #922");
        await world.Beat(-10, 322, named!);
        var view = await world.See();
        view.HasOneWorker(29, 322, 922, "marker");
        Assert.Empty(view.Scoped[17].Previews);
    }

    [Fact]
    public void F16_AnInventoryFromBeforeTheMoveDoesNotKeepTheOldSlot()
    {
        var old = Report37("slot-A", "runner", 311, 917, -90) with { LaneName = "runner", LaneNameSince = At(-300) };
        var moved = Report37("slot-B", "runner", 322, 917, -30) with { LaneName = "runner", LaneNameSince = At(-30) };
        var machine = Pc37 with { InventoryAt = At(-60), Lanes = [new("slot-A", "working", "PR #917"), new("slot-B", "working", "PR #594")] };
        foreach (var pc in new[] { machine, Pc37 })
        {
            var view = See37(pc, [old, moved], [Lease37("slot-A", 311, -120)]);
            view.Shows(("slot-B", 322, 917));
            view.Runs(("slot-B", 322));
        }
        // One from after it shows two lanes.
        See37(machine with { InventoryAt = At(-10) }, [old, moved], [Lease37("slot-A", 311, -120)]).Runs(("slot-A", 311), ("slot-B", 322));
    }

    [Theory]
    [InlineData(-90)]
    [InlineData(-240)]
    public void F16_ALateReportDoesNotRemoveASlotThatIsInUse(double reported)
    {
        var first = Report37("slot-A", "runner", 311, 917, reported) with { LaneName = "runner", LaneNameSince = At(-300) };
        var second = Report37("slot-B", "runner", 322, 917, -30) with { LaneName = "runner", LaneNameSince = At(-30) };
        var view = See37(Pc37 with { InventoryAt = Now, Lanes = [new("slot-A", "working", "PR #917"), new("slot-B", "working", "PR #594")] },
            [first, second], [Lease37("slot-A", 311, -300), Lease37("slot-B", 322, -65)]);
        view.Shows(("slot-A", 311, 917), ("slot-B", 322, 917));
        view.Runs(("slot-A", 311), ("slot-B", 322));
    }

    [Fact]
    public void ACardThatOnlyAReportNamesIsAmongTheLaneCards()
    {
        // The dashboards load links for these cards as well as for the pipeline, so the row can still link its pull request.
        var input = new FleetBoardInput(new Project { Id = 37, Name = "P37" }, [Card37(311), Card37(322)], [Pc37], [],
            [Report37("slot-A", "w", 322, 922, -2)], new Dictionary<int, IReadOnlyList<FleetBoardLink>>(), [], null, Now)
            { CardProjects = new Dictionary<int, int> { [311] = 37, [322] = 37 }, MachineProjects = new Dictionary<string, int> { ["Desk"] = 37 } };
        Assert.Empty(FleetBoardComposer.GitHubFetchTaskIds(input.Tasks, [], [], input.Machines, 37, Now));
        Assert.Equal([322], FleetBoardComposer.LaneCardIds(input));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void F17_OnlyTheNewestLeaseOfASlotIsAtWork(bool output)
    {
        var machine = Pc37 with { CurrentCardId = 322, WorktreeBranch = "slot-A", EngineStatus = "only-for-322 PR #922" };
        FleetWorkPreviewView[] previews = output ? [Report37("slot-A", "w", 322, 922, -2) with { TaskIdSent = true }] : [];
        var view = See37(machine, previews, [Lease37("slot-A", 311, -120), Lease37("slot-A", 322, -20)]);
        view.Shows(("slot-A", 322, 922));
        view.Runs(("slot-A", 322));
        // The older card keeps its reservation, and none of the other card's text.
        var reserved = Assert.Single(view.Board.Columns.SelectMany(c => c.Tiles), t => t.TaskId == 311);
        Assert.Equal((true, "Reserved — slot-A runs other work"), (reserved.NeedsYou, reserved.StatusLine));
        Assert.Equal(("pc:Desk", "slot-A", true), (reserved.MachineId, reserved.LaneId, reserved.CanReassign));
        Assert.DoesNotContain("322", reserved.Preview.FallbackText);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void F18_ClaimingACardAgainStartsANewRun(bool beat)
    {
        var machine = Pc37 with { SampleAt = At(-90), InventoryAt = At(-90), Lanes = [new("slot-A", "working", "PR #917")] };
        if (beat) machine = machine with { WorktreeBranch = "slot-A", CurrentCardId = 322 };
        See37(machine, [], cards: [Card37(311), Card37(322, -50)]).Shows(("slot-A", 322, null));
        // The claim that the inventory already saw keeps it.
        See37(machine, [], cards: [Card37(311), Card37(322, -100)]).Shows(("slot-A", 322, 917));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void F18_AnInventoryFromBeforeTheFirstKnownCardDoesNotBelongToIt(bool claimed)
    {
        var machine = Pc37 with { SampleAt = At(-90), InventoryAt = At(-90), Lanes = [new("slot-A", "working", "PR #917")] };
        var first = Report37("slot-A", "w", 322, 922, -25) with { TaskIdSent = true, TaskIdAt = At(-25), TerminalTail = "new run", SummaryText = null };
        See37(machine, [first], cards: [Card37(311), claimed ? Card37(322, -50) : Card37(322)]).Shows(("slot-A", 322, null));
        // While no card is known the number is still the best there is.
        See37(machine, []).Shows(("slot-A", null, 917));
        // An inventory from after the card belongs to it.
        See37(machine with { InventoryAt = At(-10) }, [first]).Shows(("slot-A", 322, 917));
    }

    [Theory]
    [InlineData("https://github.com/acme/lane/pull/7", "https://github.com/acme/lane/pull/7")]
    [InlineData("https://github.com/acme/card/pull/7", "https://github.com/acme/card/pull/7")]
    [InlineData("no address", "https://github.com/acme/card/pull/7")]
    [InlineData("https://github.com/acme/lane/pull/7 https://github.com/acme/other/pull/7", null)]
    [InlineData("https://github.com/acme/card/pull/7 https://github.com/acme/other/pull/7", "https://github.com/acme/card/pull/7")]
    public void F19_ACardsLinkDoesNotReplaceTheLanesOwnRepository(string output, string? expected)
    {
        var links = new Dictionary<int, IReadOnlyList<FleetBoardLink>> { [311] = [new("https://github.com/acme/card/pull/7", "PR #7", "open", null)] };
        Assert.Equal(expected, Assert.Single(See37(Pc37, [Report37("slot-A", "worker", 311, 7, -10, output)], links: links).Rows).PullUrl);
        // The inventory is the lane's own evidence too.
        if (output.Contains(' ')) return;
        Assert.Equal(expected, Assert.Single(See37(Pc37 with { Lanes = [new("slot-A", "working", output)] }, [], [Lease37("slot-A", 311, -60)], links).Rows).PullUrl);
    }

    [Theory]
    [InlineData(-172800d, false)]
    [InlineData(-60d, true)]
    public void F20_OutputWithoutACardNeedsEvidenceToJoinOne(double claimed, bool joins)
    {
        var output = Report37("slot-A", "alpha", null, 917, -2) with { SummaryText = null, TerminalTail = "anonymous PR #917" };
        var view = See37(Pc37 with { Lanes = [new("slot-A", "working")] }, [output], cards: [Card37(311, claimed)],
            // An old claim alone keeps a card off the pipeline board.
            queued: joins ? [] : [311]);
        var tile = Assert.Single(view.Board.Columns.SelectMany(c => c.Tiles), t => t.TaskId == 311);
        Assert.Equal(joins, tile.Preview.FallbackText.Contains("anonymous"));
        Assert.Equal(joins ? 0 : 1, view.Board.Columns.SelectMany(c => c.Tiles).Count(t => t.TaskId is null && t.Preview.FallbackText.Contains("anonymous")));
    }

    [Fact]
    public async Task F21_ANewRunNeverShowsTheImageOfTheLastOne()
    {
        using var world = Desk();
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        async Task<string> Address(double at, int card)
        {
            await world.Preview(at, card, "output", image: png);
            return (await world.Stored()).ImageSrc;
        }
        var (first, refreshed, next) = (await Address(-60, 311), await Address(-50, 311), await Address(-40, 322));
        var board = new FleetBoardDashboard();
        var shown = (Dictionary<string, string>)typeof(FleetBoardDashboard).GetField("shownImages", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(board)!;
        (string? Src, object? Key) Drawn(string address)
        {
            shown["live-pc:Desk/codex-1"] = first;
            var markup = (RenderFragment)typeof(FleetBoardDashboard).GetMethod("PreviewMarkup", BindingFlags.NonPublic | BindingFlags.Instance)!
                .Invoke(board, [new FleetBoardPreview("screenshot", address, null, null, "caption", Now), "live-pc:Desk/codex-1"])!;
            using var builder = new RenderTreeBuilder();
            markup(builder);
            var frames = builder.GetFrames().Array.Take(builder.GetFrames().Count).ToArray();
            return (frames.Single(f => f.FrameType == RenderTreeFrameType.Attribute && f.AttributeName == "src").AttributeValue as string,
                frames.First(f => f.FrameType == RenderTreeFrameType.Element).ElementKey);
        }
        // A refresh of the same run keeps the loaded image until the next one is there.
        Assert.Equal(first, Drawn(refreshed).Src);
        Assert.Equal(next, Drawn(next).Src);
        // The browser keeps the pixels of a reused element, so another run gets an element of its own.
        Assert.Equal(Drawn(first).Key, Drawn(refreshed).Key);
        Assert.NotEqual(Drawn(first).Key, Drawn(next).Key);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task F22_EveryWriteHasItsOwnImageAddress(double later)
    {
        using var world = Desk();
        byte[] Png(byte marker) => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, marker];
        var first = await world.Preview(-5, 311, "a", image: Png(1));
        var second = await world.Preview(-5, 311, "a", image: Png(2), arrives: -5 + later);
        Assert.NotEqual(first.Revision, second.Revision);
        Assert.Null(await world.Store.GetImageAsync("pc:Desk/codex-1", first.Revision));
        Assert.Equal(Png(2), (await world.Store.GetImageAsync("pc:Desk/codex-1", second.Revision))!.Value.Bytes);
    }

    [Theory]
    [InlineData(322)]
    [InlineData(null)]
    public async Task F23_ADeletedCardIsUnknownInEveryRead(int? card)
    {
        using var world = Desk();
        await world.Preview(-45, card, "old", sent: true);
        async Task Same()
        {
            var listed = await world.Stored();
            var read = (await world.Store.GetAsync("pc:Desk/codex-1"))!;
            var found = (await world.Store.FindForLaneAsync("pc:Desk", "codex-1"))!;
            Assert.All([listed, read, found], p => Assert.Equal((null, card is null), (p.TaskId, p.CardCleared)));
        }
        await using (var db = world.Factory.CreateDbContext()) await db.Tasks.Where(t => t.Id == 322).ExecuteDeleteAsync();
        await Same();
        await world.Preview(-20, 311, "sibling", slot: "codex-2");
        await Same();
        await world.Preview(-10, null, "next");
        await Same();
    }

    [Fact]
    public async Task F24_GivingStoredOutputToAnotherCardIsRecorded()
    {
        using var world = Desk();
        await world.Preview(-30, 311, "old");
        await world.Preview(-5, null, "secret terminal");
        await using var db = world.Factory.CreateDbContext();
        Assert.Empty(await db.ActivityEvents.ToListAsync());
        await world.Preview(-20, 322, "late", arrives: 0);
        Assert.Equal((322, "secret terminal"), ((await world.Stored()).TaskId, (await world.Stored()).TerminalTail));
        // The cards are of two projects, and each one's history has it.
        var entries = await db.ActivityEvents.AsNoTracking().ToListAsync();
        Assert.Equal([(17, 311, "FleetWorkPreview"), (29, 322, "FleetWorkPreview")], entries.Select(e => (e.ProjectId, e.TaskId!.Value, e.EntityType)).Order());
        foreach (var entry in entries)
        {
            Assert.Contains("311", entry.BeforeJson);
            Assert.Contains("322", entry.AfterJson);
            Assert.DoesNotContain("secret", entry.BeforeJson + entry.AfterJson + entry.Message);
        }
        // A write that changes no card adds nothing.
        await world.Preview(-2, null, "more");
        Assert.Equal(2, await db.ActivityEvents.CountAsync());
    }

    [Fact]
    public async Task F24_AChangeThatCannotBeRecordedIsNotMade()
    {
        using var world = Desk();
        await world.Preview(-30, 311, "old");
        await world.Preview(-5, null, "newer");
        await using var db = world.Factory.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER no_audit BEFORE INSERT ON ActivityEvents BEGIN SELECT RAISE(FAIL, 'no audit'); END;");
        await Assert.ThrowsAnyAsync<Exception>(() => world.Preview(-20, 322, "late", arrives: 0));
        Assert.Equal(311, (await world.Stored()).TaskId);
        Assert.Equal(2, await db.FleetSlotEvents.CountAsync());
    }

    [Fact]
    public async Task F24_MergingSpellingsIsRecorded()
    {
        using var world = Desk();
        await using var db = world.Factory.CreateDbContext();
        await OlderTable(db, ("codex-1", 322, true, -60, "secret prior", -60), ("CODEX-1", null, false, null, "secret later", -20), ("codex-2", 311, true, -9, "single", -9));
        var entry = Assert.Single(await db.ActivityEvents.AsNoTracking().ToListAsync());
        Assert.Equal((29, 322, "FleetWorkPreview"), (entry.ProjectId, entry.TaskId!.Value, entry.EntityType));
        Assert.Contains("codex-1", entry.BeforeJson);
        Assert.Contains("CODEX-1", entry.BeforeJson);
        Assert.DoesNotContain("secret", entry.BeforeJson + entry.AfterJson + entry.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void F25_AnInventoryAloneDoesNotSayThatThereIsNoCard(bool cleared)
    {
        FleetWorkPreviewView[] previews = cleared ? [Report37("slot-A", "x", null, 917, -5) with { TaskIdSent = true, SummaryText = null, TerminalTail = "output" }] : [];
        var view = See37(Pc37 with { Lanes = [new("slot-A", "working", "PR #917")] }, previews);
        Assert.Equal(!cleared, Assert.Single(view.Rows).CardUnknown);
        var tile = Assert.Single(view.Board.Columns.SelectMany(c => c.Tiles), t => t.TaskId is null);
        Assert.Equal("PR #917", tile.Title);
        Assert.EndsWith(cleared ? "no card linked" : "card unknown", tile.StatusLine);
    }
}
