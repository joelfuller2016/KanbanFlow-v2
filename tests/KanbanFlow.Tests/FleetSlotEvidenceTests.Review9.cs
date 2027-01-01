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

/// <summary>
/// One regression test, with its controls, for every finding of the ninth review (R01 to R25) and for each of the five
/// review threads. R17 and R21 are about the rack and are in <see cref="FleetDashboardTests"/>.
/// </summary>
public partial class FleetSlotEvidenceTests
{
    private const string Header322 = "runner | project 29 | codex | PR #995 | topic | card #322";

    private static int? CardOf(FleetWorkPreviewView? preview) => preview?.TaskId ?? preview?.HolderId;


    // ---- Threads ----

    [Theory]
    [InlineData(null, 311, "alpha")]
    [InlineData("slot-B", 311, "alpha")]
    [InlineData(null, 322, "alpha")]
    [InlineData("feature/only", 322, "feature/only")]
    public void Thread1_ASiblingsHeartbeatIsKeptWhateverTheLanesShare(string? named, int card, string branch)
    {
        var alpha = Report37("slot-A", "alpha", 311, 917, -240) with { LaneName = "alpha", LaneNameSince = At(-400) };
        alpha = alpha with { TerminalTail = alpha.TerminalTail!.Replace("fix/alpha", branch) };
        var beta = Pc37 with { WorktreeBranch = named, CurrentCardId = card, EngineStatus = "beta marker PR #922", Lanes = [new("slot-B", "working")], InventoryAt = At(-5) };
        var view = See37(beta, [alpha]);
        view.Shows(("slot-A", 311, 917), ("slot-B", card, 922));
        view.Runs(("slot-B", card));
        Assert.Contains("beta marker", Assert.Single(view.Board.LiveStrip).Preview.FallbackText);
    }

    [Theory]
    [InlineData(311)]
    [InlineData(322)]
    public void Thread2_ADepartedSlotIsNoCandidateForItsOldLane(int movedCard)
    {
        // A's heartbeat from after its last report gives it a card, but the lane moved to B after that.
        FleetWorkPreviewView old = Report37("slot-A", "runner", null, 917, -30), moved = Report37("slot-B", "runner", movedCard, 917, -10) with { LaneName = "runner", LaneNameSince = At(-10) };
        TeamMachine Beat(double at) => Pc37 with { WorktreeBranch = "slot-A", CurrentCardId = 311, EngineStatus = "old beat 311", SampleAt = At(at), SlotBeats = [new("slot-A", 311, At(at))] };
        foreach (var at in new[] { -45d, -25 })
        {
            var view = See37(Beat(at), [old, moved]);
            view.Shows(("slot-B", movedCard, 917));
            view.Runs(("slot-B", movedCard));
        }
        // One from after the move is new work in the old slot.
        Assert.Equal([("slot-A", 311), ("slot-B", movedCard)], See37(Beat(-5), [old, moved]).Board.LiveStrip.Select(b => (b.LaneId, b.TaskId!.Value)).Order());
    }

    [Theory]
    [InlineData(true, -5)]
    [InlineData(false, -5)]
    [InlineData(true, -240)]
    public void Thread3_TheRepositoryOfTheSlotComesBeforeACardsLink(bool structured, double at)
    {
        const string lane = "https://github.com/acme/lane/pull/7", other = "https://github.com/acme/card/pull/7";
        var links = new Dictionary<int, IReadOnlyList<FleetBoardLink>> { [311] = [new(other, "PR #7", "open", null)] };
        var preview = Report37("slot-A", "runner", 311, 7, at) with { TaskIdSent = true, TaskIdAt = At(at) };
        if (!structured) preview = preview with { SummaryText = null, TerminalTail = "doing PR #7" };
        var machine = Pc37 with { Lanes = [new("slot-A", "working", lane)], InventoryAt = Now };
        Assert.Equal((7, lane), (See37(machine, [preview], links: links).Rows.Single().PullNumber, See37(machine, [preview], links: links).Rows.Single().PullUrl));
        Assert.Equal(lane, Assert.Single(See37(machine, [preview], links: links).Lanes).Report.PullUrl);
        // Without an address from the slot the card's own link is still used.
        Assert.Equal(other, Assert.Single(See37(machine with { Lanes = [new("slot-A", "working", "PR #7")] }, [preview], links: links).Rows).PullUrl);
        // An address for another number is another pull request's. It replaces only what a late report said.
        if (at > -180) Assert.Equal(other, Assert.Single(See37(machine with { Lanes = [new("slot-A", "working", "https://github.com/acme/lane/pull/8")] }, [preview], links: links).Rows).PullUrl);
    }

    [Theory]
    [InlineData(-20)]
    [InlineData(-179)]
    [InlineData(-181)]
    [InlineData(-240)]
    [InlineData(-599)]
    public void Thread4_AFirstLineWithoutACardHoldsAsLongAsItsReport(double age)
    {
        var view = See37(Pc37, [Report37("slot-A", "alpha", null, 917, age)], [Lease37("slot-A", 322, -610)]);
        view.Shows(("slot-A", null, 917));
        Assert.False(view.Rows[0].CardUnknown);
        Assert.Empty(view.Building.OfType<int>());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("slot-A")]
    public void Thread5_OldOutputStaysWithTheCardOfItsCapture(string? named)
    {
        var raw = Report37("slot-A", "a", null, 917, -40) with { SummaryText = null, TerminalTail = "ORIGINAL-CAPTURE PR #917" };
        FleetSlotBeat first = new("slot-A", 311, At(-60));
        var machine = Pc37 with
        {
            WorktreeBranch = named, CurrentCardId = 322, EngineStatus = "now", SampleAt = At(-20), Lanes = [new("slot-A", "working")], InventoryAt = At(-100),
            SlotBeats = [new("slot-A", 322, At(-20)) { Earlier = [first] }]
        };
        var view = See37(machine, [raw]);
        view.Shows(("slot-A", 322, null));
        view.Runs(("slot-A", 322));
        Assert.DoesNotContain("ORIGINAL-CAPTURE", Assert.Single(view.Board.LiveStrip).Preview.FallbackText + view.Board.LiveStrip[0].Preview.TerminalTail);
        // Before the next card came the output was the first card's.
        view = See37(machine with { WorktreeBranch = "slot-A", CurrentCardId = 311, SampleAt = At(-60), SlotBeats = [first] }, [raw]);
        view.Shows(("slot-A", 311, 917));
    }

    // ---- High ----

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task R01_ViewsAndStoreAgreeOnStatementsOfOneTime(bool sentLast)
    {
        using var world = Desk();
        Func<Task> sent = () => world.Preview(-40, 311, "sent"), beat = () => world.Beat(-40, 322);
        await (sentLast ? beat : sent)();
        await (sentLast ? sent : beat)();
        await world.Preview(-10, null, "continuation PR #917");
        var card = sentLast ? 311 : 322;
        Assert.Equal(card, CardOf(await world.Stored()));
        (await world.See()).HasOneWorker(sentLast ? 17 : 29, card, 917, "continuation");
    }

    [Theory]
    [InlineData(311, true)]
    [InlineData(311, false)]
    [InlineData(null, true)]
    [InlineData(null, false)]
    public async Task R01_ALeaseOfTheSameTimeDoesNotReplaceWhatWasSent(int? card, bool leaseFirst)
    {
        using var world = Desk();
        if (leaseFirst) await world.Lease(-100, 322);
        await world.Preview(-100, card, "explicit", sent: true);
        if (!leaseFirst) await world.Lease(-100, 322);
        await world.Preview(-10, null, "next");
        var stored = await world.Stored();
        Assert.Equal((card, card is null), (CardOf(stored), stored.CardCleared));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task R02_ACardStatedUnderALeaseOutlivesIt(bool sent, bool overlapping)
    {
        using var world = Desk();
        await world.Preview(-200, null, "old");
        if (overlapping) await world.Lease(-150, 311);
        await world.Lease(-100, 322, ended: -50);
        await world.Preview(-70, sent ? 322 : null, Header322);
        await world.Preview(0, null, "plain continuation");
        Assert.Equal(322, CardOf(await world.Stored()));
        Assert.Equal("plain continuation", (await world.Store.GetAsync("task:322"))?.TerminalTail);
    }

    [Theory]
    [InlineData(-179)]
    [InlineData(-181)]
    public void R03_RenewingAnOldLeaseIsNotNewWork(double age)
    {
        FleetWorkPreviewView[] report = [Report37("slot-A", "alpha", null, 917, age)];
        See37(Pc37, report, [Lease37("slot-A", 322, -610)]).Shows(("slot-A", null, 917));
        // A lease taken since then is.
        See37(Pc37, report, [Lease37("slot-A", 322, -30)]).Shows(("slot-A", 322, null));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("codex-1")]
    public void R04_TheOnlyProcessIsASlotOfItsOwn(string? named)
    {
        var alpha = Report37("slot-A", "alpha", 311, 917, -240) with { LaneName = "alpha", LaneNameSince = At(-400) };
        var view = See37(Pc37 with { WorktreeBranch = named, CurrentCardId = 322, EngineStatus = "beta marker PR #922", CodexRuns = 1 }, [alpha]);
        view.Shows(("slot-A", 311, 917), ("codex-1", 322, 922));
        view.Runs(("codex-1", 322));
    }

    [Theory]
    [InlineData(-130, false)]
    [InlineData(-110, true)]
    [InlineData(-11, true)]
    [InlineData(-9, true)]
    public void R05_ALeaseFromBeforeTheMoveLeavesWithTheLane(double acquired, bool works)
    {
        var old = Report37("slot-A", "alpha", 311, 917, -150) with { LaneName = "alpha", LaneNameSince = At(-400) };
        var moved = Report37("slot-B", "alpha", 322, 917, -10) with { LaneName = "alpha", LaneNameSince = At(-120) };
        var view = See37(Pc37, [old, moved], [Lease37("slot-A", 311, acquired)]);
        if (works) view.Runs(("slot-A", 311), ("slot-B", 322));
        else
        {
            view.Shows(("slot-B", 322, 917));
            view.Runs(("slot-B", 322));
        }
    }

    [Theory]
    [InlineData(7)]
    [InlineData(8)]
    public void R05_TwoLeasedSlotsWithOneLaneNameAreTwoWorkers(int pull)
    {
        var first = Report37("slot-A", "runner", 311, 7, -60, "https://github.com/acme/repo-a/pull/7");
        var second = Report37("slot-B", "runner", 322, pull, -10, "https://github.com/acme/repo-b/pull/" + pull);
        FleetTaskLeaseView[] held = [Lease37("slot-A", 311, -120), Lease37("slot-B", 322, -125)];
        var view = See37(Pc37, [first, second], held);
        view.Shows(("slot-A", 311, 7), ("slot-B", 322, pull));
        view.Runs(("slot-A", 311), ("slot-B", 322));
        // A lease that was not renewed since the move shows nothing about the old slot.
        See37(Pc37, [first, second], [held[0] with { HeartbeatAt = At(-60) }, held[1]]).Runs(("slot-B", 322));
    }

    [Theory]
    [InlineData(311)]
    [InlineData(null)]
    public async Task R06_AnUnnamedHeartbeatTakesOverTheOnlySlot(int? card)
    {
        using var world = Desk();
        await world.Preview(-40, null, $"alpha | project 17 | codex | PR #917 | topic | {(card is null ? "no linked card" : "card #311")}\nold", "p17 alpha PR #917");
        await world.Beat(-10, 322, null!);
        var view = await world.See();
        view.HasOneWorker(29, 322, null);
        Assert.DoesNotContain("old", view.Text(17) + view.Text(29));
    }

    [Theory]
    [InlineData(-60)]
    [InlineData(0)]
    [InlineData(120)]
    public async Task R06_AHandedOverSlotDoesNotGoBackWhenItGoesQuiet(double seen)
    {
        using var world = Desk(-480);
        await world.Beat(-320, 311);
        await world.Preview(-300, 311, "old marker PR #917");
        await world.Beat(-220, 322);
        var view = await world.See(seen);
        Assert.DoesNotContain(view.Lanes, l => l.Report.TaskId == 311);
        Assert.DoesNotContain(view.Lanes, l => l.Report.PullNumber == 917);
        Assert.DoesNotContain("old marker", view.Text(17) + view.Text(29));
        Assert.Empty(view.Boards[17].LiveStrip);
    }

    [Theory]
    [InlineData(-179)]
    [InlineData(-181)]
    [InlineData(-240)]
    public void R06_AQuietHeartbeatStillEndsTheOldOutput(double at)
    {
        var old = Report37("slot-A", "alpha", 311, 917, -350) with { LaneName = "alpha", LaneNameSince = At(-400) };
        var view = See37(Pc37 with { CurrentCardId = 322, WorktreeBranch = "slot-A", EngineStatus = "next beat", SampleAt = At(at) }, [old]);
        Assert.DoesNotContain(view.Lanes, l => l.Report.TaskId == 311 || l.Report.PullNumber == 917);
        Assert.DoesNotContain(view.Rows, r => r.TaskId == 311 || r.PullNumber == 917);
    }

    [Fact]
    public void R07_ACardThatCameBackDoesNotGetThePullRequestOfItsFirstRun()
    {
        var machine = Pc37 with
        {
            CurrentCardId = 311, WorktreeBranch = "slot-A", InventoryAt = At(-80), Lanes = [new("slot-A", "working", "PR #917")],
            SlotBeats = [new("slot-A", 311, At(-5)) { Earlier = [new("slot-A", 311, At(-90)), new("slot-A", 322, At(-50))] }]
        };
        See37(machine, [], cards: [Card37(311, -100), Card37(322)]).Shows(("slot-A", 311, null));
        // Without other work in between it is still the same run.
        See37(machine with { SlotBeats = [new("slot-A", 311, At(-5)) { Earlier = [new("slot-A", 311, At(-90))] }] }, [], cards: [Card37(311, -100), Card37(322)])
            .Shows(("slot-A", 311, 917));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task R07_AClaimUnderALeaseStartsARun(bool leased)
    {
        using var world = Desk();
        if (leased) await world.Lease(-120, 322);
        await world.Preview(-90, 322, "first");
        await world.Claim(-40, 322, "pc:Desk · Codex · codex-1");
        await world.Preview(-10, null, "next");
        Assert.Equal((322, At(-40)), (CardOf(await world.Stored()), (await world.Stored()).CardSince));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("runner PR #988")]
    public async Task R08_ASlotThatIsCalledLikeALaneLaterChangesNoHistory(string? summary)
    {
        using var world = Desk();
        await world.Preview(-280, 311, "marker", "runner PR #988");
        await world.Beat(-180, 322, "runner");
        await world.Preview(-170, null, "marker-two", summary);
        Assert.Equal(322, CardOf(await world.Stored()));
        await world.Preview(-30, 333, "new physical slot", slot: "runner");
        Assert.Equal(322, CardOf(await world.Stored()));
        Assert.Equal("marker-two", (await world.Store.GetAsync("task:322"))?.TerminalTail);
    }

    [Theory]
    [InlineData(-180, -120, null)]
    [InlineData(-80, -20, -16000d)]
    public async Task R08_ANameIsNotBorrowedFromBeforeItsUseOrFromAnEarlierLife(double beat, double named, double? former)
    {
        using var world = Desk();
        if (former is double at) await world.Preview(at, 311, "old", "runner PR #912");
        await world.Beat(beat, 322, "runner");
        await world.Preview(named, null, "marker PR #922", former is null ? "runner PR #988" : null);
        Assert.NotEqual(322, CardOf(await world.Stored()));
        Assert.Null(await world.Store.GetAsync("task:322"));
    }

    [Theory]
    [InlineData(-45, false)]
    [InlineData(-20, true)]
    public void R08_AHeartbeatFromBeforeTheNameIsAnotherLanes(double at, bool same)
    {
        var report = Report37("slot-A", "runner", null, 917, -10) with { SummaryText = "runner PR #917", TerminalTail = "clipped", LaneName = "runner", LaneNameSince = At(-30) };
        var view = See37(Pc37 with { WorktreeBranch = "runner", CurrentCardId = 322, SampleAt = At(at), EngineStatus = "pre-name PR #922" }, [report]);
        Assert.Equal(same ? 322 : null, view.Rows.Single(r => r.SlotId == "slot-A").TaskId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task R09_AnEarlierTypedClaimDoesNotTellWhichTwinAClaimMeans(bool earlier)
    {
        using var world = Desk(-45, new FleetLane("codex-1", "working", "PR #917"));
        world.Has(new TeamMachine("Desk", null) { IsVm = true, Power = "running" });
        if (earlier)
        {
            await using var db = world.Factory.CreateDbContext();
            db.Add(new FleetSlotEvent { Kind = FleetSlotEventKinds.Claim, MachineId = "pc:Desk", LaneId = "codex-1", TaskId = 322, At = At(-18000), ReportedAt = At(-18000), ReceivedAt = At(-18000) });
            await db.SaveChangesAsync();
        }
        await world.Claim(-60, 322);
        var view = await world.See();
        Assert.Empty(view.Rows(29));
        Assert.Null(Assert.Single(view.Lanes).Report.TaskId);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task R09_StoredOutputDoesNotJoinAnAmbiguousClaimThroughAnEarlierOne(bool storedVm, bool confirmed)
    {
        using var world = Desk();
        world.Has(new TeamMachine("Desk", null) { IsVm = true, Power = "running" });
        if (storedVm) await world.Preview(-19000, null, "VM", slot: "codex-9", machine: "vm:Desk");
        await using (var db = world.Factory.CreateDbContext())
        {
            db.Add(new FleetSlotEvent { Kind = FleetSlotEventKinds.Claim, MachineId = "pc:Desk", LaneId = "codex-1", TaskId = 322, At = At(-18000), ReportedAt = At(-18000), ReceivedAt = At(-18000) });
            await db.SaveChangesAsync();
        }
        if (confirmed) await world.Beat(-90, 322);
        await world.Claim(-60, 322);
        await world.Preview(-10, null, "marker PR #922");
        var view = await world.See();
        if (confirmed)
        {
            // A heartbeat comes from the PC itself, so its card stays.
            view.HasOneWorker(29, 322, 922, "marker");
            return;
        }
        Assert.Null(await world.Store.GetAsync("task:322"));
        Assert.Empty(view.Rows(29));
        Assert.Null(Assert.Single(view.Lanes, l => l.Report.MachineId == "pc:Desk").Report.TaskId);
    }

    [Fact]
    public async Task R09_TheStatedCardUnderAnAmbiguousClaimKeepsItsProject()
    {
        using var world = Desk();
        world.Has(new TeamMachine("Desk", null) { IsVm = true, Power = "running" });
        await world.Preview(-120, 311, "explicit");
        await world.Claim(-60, 322);
        await world.Preview(-5, null, "marker PR #988");
        (await world.See()).HasOneWorker(17, 311, 988, "marker");
        Assert.Contains(311, (await world.Store.CardProjectsAsync(await world.Store.ListAsync(), [], default)).Keys);
    }

    [Fact]
    public async Task R09_AVmsSlotIsNotAHeartbeatOfThePcOfThatName()
    {
        using var world = Desk();
        await using (var db = world.Factory.CreateDbContext())
        {
            db.Add(new FleetWorkPreview
            {
                MachineId = "vm:Desk", LaneId = "codex-1", HolderTaskId = 322, HolderAt = At(-90), CapturedAt = At(-30), UpdatedAt = At(-30), Kind = "terminal", TerminalTail = "VM"
            });
            await db.SaveChangesAsync();
        }
        await world.Preview(-15, null, "continued", machine: "vm:Desk");
        await world.Beat(-10, 311, "codex-2");
        var beats = await new FleetHeartbeatStore(world.Factory, world.Clock, new FleetWorkerOptions()).SlotBeatsAsync(default);
        Assert.Equal([("codex-2", 311)], beats["Desk"].Select(b => (b.LaneName, b.CardId)));
    }

    private static async Task<FleetAssignService> Assigner(World world)
    {
        var assignments = new FleetAssignmentStore(world.Factory);
        await assignments.HeartbeatAsync(new("pc:Desk", "Desk"));
        await assignments.UpsertAsync(new("pc:Desk", 29, 2, 1, ["Codex"], true));
        return new(world.Factory, new TaskService(world.Factory, clock: () => world.Clock.Time),
            new TaskResourceService(world.Factory, new TaskAttachmentStorage(Path.GetTempPath())), new FleetLeaseStore(world.Factory, world.Clock, assignments),
            assignments, new FleetHeartbeatStore(world.Factory, world.Clock, new FleetWorkerOptions()), world.Clock);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task R10_AFailedRetryLeavesTheFirstAssignmentAsItWas(bool transfer)
    {
        using var world = Desk();
        var assign = await Assigner(world);
        var request = new FleetAssignRequest(322, "pc:Desk", "codex", "codex-1", "test", "assign", null, null);
        world.Clock.Time = At(-80);
        await assign.ExecuteAsync(request);
        await world.Preview(-60, null, "first run");
        await using var db = world.Factory.CreateDbContext();
        var before = await db.FleetTaskLeases.AsNoTracking().SingleAsync();
        var card = await db.Tasks.AsNoTracking().SingleAsync(t => t.Id == 322);
        await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER no_links BEFORE INSERT ON TaskAttachments BEGIN SELECT RAISE(FAIL, 'no links'); END;");
        world.Clock.Time = At(-40);
        await Assert.ThrowsAnyAsync<Exception>(() => assign.ExecuteAsync(request with
        {
            PrUrl = "https://github.com/a/b/pull/1", LaneId = transfer ? "codex-2" : "codex-1", Mode = transfer ? "reassign" : "assign"
        }));

        var after = await db.FleetTaskLeases.AsNoTracking().SingleAsync();
        Assert.Equal((before.Id, before.LaneId, before.AcquiredAt, before.HeartbeatAt, before.ExpiresAt), (after.Id, after.LaneId, after.AcquiredAt, after.HeartbeatAt, after.ExpiresAt));
        // Only the attempt itself is history.
        Assert.Equal(transfer ? ["rolledBack"] : [], await db.FleetTaskLeaseHistories.Select(h => h.EndReason).ToArrayAsync());
        var restored = await db.Tasks.AsNoTracking().SingleAsync(t => t.Id == 322);
        Assert.Equal((card.Assignee, card.ClaimedBy, card.ClaimedAt), (restored.Assignee, restored.ClaimedBy, restored.ClaimedAt));
        var claim = Assert.Single(await db.FleetSlotEvents.AsNoTracking().Where(v => v.Kind == FleetSlotEventKinds.Claim).ToListAsync());
        Assert.Equal(("codex-1", At(-80)), (claim.LaneId, claim.At));
        await world.Preview(-20, null, "same run");
        Assert.Equal("same run", (await world.Store.GetAsync("task:322"))?.TerminalTail);
        Assert.Equal(At(-80), (await world.Stored()).CardSince);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task R11_MergingSpellingsKeepsTheNewerCaptureOfOneArrival(bool newerFirst)
    {
        using var world = Desk();
        await using var db = world.Factory.CreateDbContext();
        (string, int?, bool, double?, string, double)[] rows = [("codex-1", 322, true, 40, "newer clock", 40), ("CODEX-1", 311, true, 20, "older clock", 20)];
        if (!newerFirst) rows = [("codex-1", 311, true, 20, "older clock", 20), ("CODEX-1", 322, true, 40, "newer clock", 40)];
        await OlderTableAt(db, 0, rows);
        world.Clock.Time = Now;
        Assert.Equal((322, "newer clock"), (CardOf(await world.Stored()), (await world.Stored()).TerminalTail));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task R11_AMergeAtStartupCountsTheLiveLease(bool leased)
    {
        using var world = Desk();
        if (leased) await world.Lease(-60, 322);
        await using var db = world.Factory.CreateDbContext();
        await OlderTable(db, ("codex-1", 311, true, -120, "311 active", -120), ("CODEX-1", null, false, null, "plain retained", -10));
        var row = await db.FleetWorkPreviews.AsNoTracking().SingleAsync();
        Assert.Equal((leased ? 322 : 311, "plain retained"), (row.HolderTaskId ?? row.TaskId, row.TerminalTail));
        Assert.Equal(leased ? 322 : 311, CardOf(await world.Stored()));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task R12_AnOlderRowGivesItsHeaderToAnEventWithoutOne(bool existing)
    {
        using var world = Desk();
        await using (var db = world.Factory.CreateDbContext())
        {
            db.Add(new FleetWorkPreview { MachineId = "pc:Desk", LaneId = "codex-1", Kind = "terminal", CapturedAt = At(-50), UpdatedAt = At(-50), TerminalTail = Header322, LaneName = "runner" });
            if (existing) db.Add(new FleetSlotEvent { Kind = FleetSlotEventKinds.Preview, MachineId = "pc:Desk", LaneId = "codex-1", At = At(-50), ReceivedAt = At(-50), ReportedAt = At(-50), LaneName = "runner" });
            await db.SaveChangesAsync();
        }
        await world.Preview(0, null, "plain PR #999");
        Assert.Equal(322, CardOf(await world.Stored()));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task R13_WritesOfSiblingsKeepWhatAParkedTerminalNeeds(bool twice)
    {
        using var world = Desk();
        await world.Beat(-2300, 322);
        await world.Preview(-2200, null, "parked");
        await world.Beat(-2050, 311);
        await world.Beat(-2000, 333);
        if (twice) await world.Preview(-10, null, "other", slot: "codex-2");
        await world.Preview(0, null, "another", slot: "codex-3");
        Assert.Equal(322, (await world.Stored()).HolderId);
        Assert.Equal("parked", (await world.Store.GetAsync("task:322"))?.TerminalTail);
    }

    [Fact]
    public async Task R14_ADeletedCardFromAFirstLineIsUnknownEverywhere()
    {
        using var world = Desk();
        world.Enabled = [("pc:Desk", 29)];
        await world.Preview(-45, null, "runner | project 29 | codex | PR #917 | fix/old | card #322", "p29 runner PR #917");
        await using (var db = world.Factory.CreateDbContext()) await db.Tasks.Where(t => t.Id == 322).ExecuteDeleteAsync();
        var stored = await world.Stored();
        Assert.Equal((null, null, false), (stored.TaskId, stored.HolderId, stored.CardCleared));
        Assert.Null(await world.Store.GetAsync("task:322"));
        var view = await world.See();
        var row = Assert.Single(view.Rows(29));
        Assert.Equal((null, true, 917), (row.TaskId, row.CardUnknown, row.PullNumber));
        var lane = Assert.Single(view.Lanes).Report;
        Assert.Equal((null, false), (lane.TaskId, lane.CardKnown));
        Agree(view);
    }

    [Theory]
    [InlineData("card #311")]
    [InlineData("no linked card")]
    public void R15_AFirstLineOfAnotherProjectGivesNothing(string card)
    {
        var preview = Report37("slot-A", "runner", 311, 7, -5) with
        {
            TaskIdSent = true, TaskIdAt = At(-5), SummaryText = "p37 runner PR #7", TerminalTail = $"runner | project 49 | Grok | PR #17 | fix/previous | {card}"
        };
        var view = See37(Pc37, [preview]);
        view.Shows(("slot-A", 311, 7));
        Assert.Equal((null, null), (view.Rows[0].Engine, view.Rows[0].Branch));
    }

    [Theory]
    [InlineData("no linked card")]
    [InlineData("card #311")]
    [InlineData("card #322")]
    public void R15_TheAddressOfARejectedFirstLineIsNotUsed(string card)
    {
        const string current = "https://github.com/org/current/pull/7";
        var preview = Report37("slot-A", "runner", 322, 7, -10) with
        {
            TaskIdSent = true, TaskIdAt = At(-10), SummaryText = "p37 runner PR #7",
            TerminalTail = $"runner | project 17 | grok | PR #7 | https://github.com/org/other/pull/7 | {card}"
        };
        var view = See37(Pc37, [preview], links: new() { [322] = [new(current, "PR #7", "open", null)] });
        Assert.Equal((322, 7, current), (view.Rows.Single().TaskId, view.Rows[0].PullNumber, view.Rows[0].PullUrl));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task R15_ACardThatTheTextReplacedDoesNotComeBack(bool sent)
    {
        using var world = Desk();
        await world.Preview(-60, sent ? 322 : null, Header322);
        await world.Preview(-10, null, "currently working on card #311 PR #888");
        Assert.NotEqual(322, CardOf(await world.Stored()));
        await world.Preview(0, null, "another marker");
        Assert.NotEqual(322, CardOf(await world.Stored()));
        Assert.Null(await world.Store.GetAsync("task:322"));
    }

    [Fact]
    public async Task R16_CardlessRunsOfOneSlotNeverShareAnImage()
    {
        using var world = Desk();
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        async Task<string> Address(double at, string lane, int project, int pull) =>
            (await world.Preview(at, null, $"{lane} | project {project} | codex | PR #{pull} | fix/{lane} | no linked card", $"p{project} {lane} PR #{pull}", image: png)).ImageSrc;
        string[] runs = [await Address(-60, "alpha", 17, 7), await Address(-50, "beta", 17, 8), await Address(-40, "beta", 29, 20)];
        var again = await Address(-30, "beta", 29, 20);
        Assert.Equal(3, runs.Select(FleetWorkPreviewStore.RunOf).Distinct().Count());
        Assert.Equal(FleetWorkPreviewStore.RunOf(runs[2]), FleetWorkPreviewStore.RunOf(again));

        var board = new FleetBoardDashboard();
        var shown = (Dictionary<string, string>)typeof(FleetBoardDashboard).GetField("shownImages", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(board)!;
        string? Drawn(string last, string next)
        {
            shown["live-pc:Desk/codex-1"] = last;
            using var builder = new RenderTreeBuilder();
            ((RenderFragment)typeof(FleetBoardDashboard).GetMethod("PreviewMarkup", BindingFlags.NonPublic | BindingFlags.Instance)!
                .Invoke(board, [new FleetBoardPreview("screenshot", next, null, null, "caption", Now), "live-pc:Desk/codex-1"])!)(builder);
            return builder.GetFrames().Array.Take(builder.GetFrames().Count)
                .Single(f => f.FrameType == RenderTreeFrameType.Attribute && f.AttributeName == "src").AttributeValue as string;
        }
        Assert.Equal(runs[1], Drawn(runs[0], runs[1]));
        Assert.Equal(runs[2], Drawn(runs[1], runs[2]));
        Assert.Equal(runs[2], Drawn(runs[2], again));
    }

    // ---- Medium and low ----

    [Theory]
    [InlineData(7)]
    [InlineData(8)]
    public void R18_AnInventoryAddressCountsOnlyForItsOwnNumber(int listed)
    {
        var address = "https://github.com/acme/lane/pull/" + listed;
        var view = See37(Pc37 with { Lanes = [new("slot-A", "working", address)], InventoryAt = Now }, [Report37("slot-A", "runner", 311, 7, -5)]);
        Assert.Equal((7, listed == 7 ? address : null), (view.Rows.Single().PullNumber, view.Rows[0].PullUrl));
        Assert.Equal(view.Rows[0].PullUrl, Assert.Single(view.Lanes).Report.PullUrl);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task R19_ALaneThatSaidItStoppedIsNoWorker(bool stopped)
    {
        using var world = new World();
        await world.Beat(-90, 322, "alpha");
        if (stopped)
        {
            await world.Beat(-60, null, "alpha", codex: 0, status: "idle");
            Assert.DoesNotContain((await world.See(-59)).Lanes, l => l.Report.TaskId == 322);
        }
        await world.Beat(-20, 311, "beta");
        var view = await world.See();
        Assert.Equal(stopped ? [("beta", 311)] : [("alpha", 322), ("beta", 311)], view.Lanes.Select(l => (l.Report.SlotId, l.Report.TaskId!.Value)).Order());
        Assert.Equal((1, stopped ? 0 : 1), (view.Boards[17].RunningLanes(), view.Boards[29].RunningLanes()));
        Agree(view);
    }

    [Theory]
    [InlineData("idle", false)]
    [InlineData("working", true)]
    public void R19_ANewerIdleInventoryEndsALateTerminal(string state, bool works)
    {
        var late = Report37("slot-A", "a", 311, 7, -240) with { SummaryText = null, TerminalTail = "old only PR #7", TaskIdSent = true, TaskIdAt = At(-240) };
        var view = See37(Pc37 with { Lanes = [new("slot-A", state)], InventoryAt = Now }, [late]);
        Assert.Equal(works ? 1 : 0, view.Lanes.Count);
        Assert.Equal(works ? 1 : 0, view.Board.RunningLanes());
        Assert.Equal(works ? 1 : 0, view.Rows.Length);
    }

    [Theory]
    [InlineData(311, 322, "codex-2", -190)]
    [InlineData(311, 322, "codex-2", -350)]
    [InlineData(322, 311, "codex-1", -181)]
    [InlineData(322, 311, "codex-1", -350)]
    [InlineData(311, 322, "codex-2", -610)]
    [InlineData(322, 311, "codex-1", -610)]
    public void R20_ALateReportDoesNotUseUpTheProcessOfAnotherSlot(int reported, int assigned, string slot, double at)
    {
        var view = See37(Pc37 with { CodexRuns = 1 }, [Report37("slot-A", "alpha", reported, 917, at)], cards: [Card37(reported), Card37(assigned, -70, slot)]);
        view.Runs((slot, assigned));
        Assert.Equal(view.Rows.Select(r => (r.SlotId, r.TaskId)).Order(), view.Lanes.Select(l => (l.Report.SlotId, l.Report.TaskId)).Order());
    }

    [Theory]
    [InlineData("codex-1")]
    [InlineData("codex-2")]
    public void R20_BothCountedProcessesAreWorkersWhicheverSlotIsKnown(string known)
    {
        var view = See37(Pc37 with { CodexRuns = 2, Lanes = [new(known, "working")], InventoryAt = Now }, []);
        Assert.Equal((2, 2), (view.Board.RunningLanes(), view.Board.LiveStrip.Count));
    }

    [Theory]
    [InlineData(-240, 2)]
    [InlineData(-20, 1)]
    public void R20_TheHeadingSubtractsOnlyRunningRows(double at, int unmatched) =>
        Assert.Equal(unmatched, Assert.Single(See37(Pc37 with { CodexRuns = 2 }, [Report37("slot-A", "a", 311, 7, at)]).Board.LanePcs).UnmatchedProcesses);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task R22_AnInterruptedUpgradeOfClearsIsRepeated(bool interrupted)
    {
        using var world = Desk();
        await using var db = world.Factory.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE FleetWorkPreviews DROP COLUMN TaskIdCleared");
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO FleetWorkPreviews (MachineId, LaneId, Kind, TerminalTail, CapturedAt, UpdatedAt, TaskIdSent, TaskIdAt)
            VALUES ('pc:Desk', 'codex-1', 'terminal', 'explicit clear', {0}, {0}, 1, {0})
            """, At(-60));
        if (interrupted)
        {
            await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER stop_once BEFORE UPDATE ON FleetWorkPreviews BEGIN SELECT RAISE(ABORT, 'interrupted'); END;");
            Assert.ThrowsAny<Exception>(() => FleetWorkPreviewSchema.EnsureSchema(db));
            await db.Database.ExecuteSqlRawAsync("DROP TRIGGER stop_once");
        }
        FleetWorkPreviewSchema.EnsureSchema(db);
        FleetWorkPreviewSchema.EnsureSchema(db);
        Assert.True((await world.Stored()).CardCleared);
    }

    [Fact]
    public async Task R23_AChangeOfTheCardThatIsShownIsRecorded()
    {
        using var world = Desk();
        world.Has(new TeamMachine("Desk", null) { IsVm = true, Power = "running" });
        await world.Preview(-90, 311, "sent");
        await world.Claim(-60, 322);
        await world.Preview(-10, null, "secret marker", "runner PR #988");
        await using var db = world.Factory.CreateDbContext();
        var before = await db.ActivityEvents.CountAsync();
        // The holder stays the ambiguous claim, but what the views fall back to changes.
        await world.Preview(-70, 333, "delayed", arrives: 0);
        var row = await db.FleetWorkPreviews.AsNoTracking().SingleAsync();
        Assert.Equal((322, 333), (row.HolderTaskId, row.StatedTaskId));
        // The hub has discovered the VM, so the stored output is shown for what the lane itself said.
        Assert.Equal((null, "secret marker"), (await OutputOf(world, 322), await OutputOf(world, 333)));
        // The cards are of two projects, and each one's history has it.
        var entries = (await db.ActivityEvents.AsNoTracking().OrderBy(e => e.Id).ToListAsync()).Skip(before).ToArray();
        Assert.Equal([(17, 311), (29, 333)], entries.Select(e => (e.ProjectId, e.TaskId!.Value)).Order());
        var entry = entries[0];
        Assert.Contains("311", entry.BeforeJson);
        Assert.Contains("333", entry.AfterJson);
        Assert.DoesNotContain("secret", entry.BeforeJson + entry.AfterJson + entry.Message);
    }

    [Fact]
    public async Task R24_OneWriteStaysCheapBesideManyNamedSlots()
    {
        using var world = new World();
        const int slots = 24, samples = 20;
        await using (var db = world.Factory.CreateDbContext())
        {
            for (var n = 0; n < slots; n++)
            {
                for (var j = 0; j < samples; j++)
                {
                    var at = At(-600 + j * 28);
                    db.Add(new FleetSlotEvent { Kind = FleetSlotEventKinds.Preview, MachineId = "pc:Desk", LaneId = "slot-" + n, At = at, ReportedAt = at, ReceivedAt = at, LaneName = "runner-" + n, HeaderSent = true, HeaderTaskId = 311 });
                    db.Add(new FleetSlotEvent { Kind = FleetSlotEventKinds.Heartbeat, MachineId = "pc:Desk", LaneId = "runner-" + n, At = at.AddSeconds(2), ReportedAt = at.AddSeconds(2), ReceivedAt = at.AddSeconds(2), TaskId = 311 });
                }
                var last = At(-600 + (samples - 1) * 28);
                db.Add(new FleetWorkPreview { MachineId = "pc:Desk", LaneId = "slot-" + n, CapturedAt = last, UpdatedAt = last, Kind = "terminal", TerminalTail = "sample" });
            }
            await db.SaveChangesAsync();
        }
        // What a write allocates does not depend on how busy the computer is, as its time does. This was 404 MiB.
        for (var write = 0; write < 2; write++)
        {
            var (thread, before) = (Environment.CurrentManagedThreadId, GC.GetAllocatedBytesForCurrentThread());
            await world.Preview(write, null, "next", slot: "slot-0");
            var used = GC.GetAllocatedBytesForCurrentThread() - before;
            // SQLite answers on the calling thread, or this would measure another one.
            Assert.Equal(thread, Environment.CurrentManagedThreadId);
            Assert.InRange(used, 1, 60L << 20);
        }
        Assert.Equal(311, CardOf(await world.Stored("slot-0")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void R25_ACardlessTileWithoutAPullRequestSaysSo(bool cleared)
    {
        var preview = Report37("slot-A", "x", null, 7, -5) with { TaskIdSent = cleared, SummaryText = null, TerminalTail = "still busy" };
        var view = See37(Pc37 with { Lanes = [new("slot-A", "working")] }, [preview]);
        var tile = Assert.Single(view.Board.Columns.SelectMany(c => c.Tiles), t => t.TaskId is null);
        Assert.Equal(!cleared, Assert.Single(view.Rows).CardUnknown);
        if (cleared) Assert.DoesNotContain("unknown", tile.Title + tile.StatusLine + view.Board.LiveStrip.Single().StatusLine, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith(cleared ? "no card linked" : "card unknown", tile.StatusLine);
    }
}
